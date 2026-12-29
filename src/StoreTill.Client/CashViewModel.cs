using System.Collections.ObjectModel;
using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Data.Sqlite;
using StoreTill.Core;

namespace StoreTill.Client;

public record ClueRow(string Time, string Amount, string Items, string Explanation);

/// <summary>Colours the result. The message says the same in words.</summary>
public enum CashResult { None, Matches, Short, Over }

/// <summary>Compares the cash counted with the sales. If they differ, lists what would explain it.</summary>
public partial class CashViewModel(ThisTill me, ILocalSales sales, IHeadOffice headOffice, SignInViewModel signIn, Sync sync, TimeProvider clock, ITillLog log) : ObservableObject
{
    private const string Start = "Count the cash, without the float.";
    [ObservableProperty] private string _countedCash = "";
    // Cash is sometimes counted after midnight, so the day can be changed.
    [ObservableProperty] private DateTime? _day = clock.GetLocalNow().Date;
    [ObservableProperty] private string _message = Start;
    [ObservableProperty] private CashResult _result;

    public ObservableCollection<ClueRow> Clues { get; } = [];

    /// <summary>A till can stay on overnight, so the day is set again each time the cash check is opened.</summary>
    [RelayCommand]
    private void Open()
    {
        var today = clock.GetLocalNow().Date;
        if (Day == today)
            return;
        Day = today;
        CountedCash = "";
    }

    // What is on screen was about the other day.
    partial void OnDayChanged(DateTime? value)
    {
        Message = Start;
        Result = CashResult.None;
        Clues.Clear();
    }

    [RelayCommand]
    private async Task CheckAsync()
    {
        Clues.Clear();
        Result = CashResult.None;
        if (Day is not { } chosen)
        {
            Message = "Choose the day.";
            return;
        }
        if (!Money.TryRead(CountedCash, out var counted))
        {
            Message = "Enter the cash counted.";
            return;
        }
        // Taken now, because they could sign out while this waits for the network.
        var countedBy = signIn.User!.Name;
        try
        {
            await sync.RunAsync();
            // The first run may have started before the last sale was made.
            if (!sync.AllSent)
                await sync.RunAsync();
            if (!sync.AllSent)
            {
                Message = "Some sales have not reached head office yet, so the cash can't be checked.";
                return;
            }
            var day = DateOnly.FromDateTime(chosen);
            var totals = await headOffice.CountCashAsync(day, me.Number, new CashCount(counted, countedBy));
            var difference = totals.Difference!.Value;
            var clues = difference == 0 ? [] : await headOffice.CluesAsync(day);
            var refused = sales.AnyRefused(day) ? " Head office refused some sales, so this may be wrong." : "";
            if (totals.SoldSinceCount)
            {
                Message = TillTotals.CountAgain + refused;
                return;
            }
            if (difference == 0)
            {
                Result = CashResult.Matches;
                Message = "The cash matches the sales." + refused;
                return;
            }
            foreach (var clue in clues)
                Clues.Add(Row(clue));
            Result = difference > 0 ? CashResult.Over : CashResult.Short;
            Message = $"The till is {Math.Abs(difference).Pounds()} {(difference > 0 ? "over" : "short")}. "
                + (Clues.Count > 0 ? "Any one of these would explain it." : "No single sale or refund explains it. Count again.") + refused;
        }
        catch (HttpRequestException e) when (e.StatusCode is >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError)
        {
            Message = "Head office did not accept the count. Call support.";
        }
        catch (Exception e) when (HeadOffice.IsNetworkProblem(e))
        {
            Message = "Head office can't be reached. Try again in a moment.";
        }
        catch (SqliteException)
        {
            Message = "This till can't read its sales. Call support.";
        }
        catch (Exception e)
        {
            log.Write($"Could not check the cash: {e}");
            Message = "This till has a problem. Call support.";
        }
        finally
        {
            // The day was changed while this was waiting, so none of it is about the day on screen.
            if (Day != chosen)
                OnDayChanged(Day);
        }
    }

    private ClueRow Row(CashClue clue) => new(
        clue.SoldAt is { } at ? TimeZoneInfo.ConvertTime(at, clock.LocalTimeZone).ToString("HH:mm") : "",
        clue.Amount.Pounds(),
        clue.Items ?? "",
        clue.Kind.Explain(clue.Amount));
}
