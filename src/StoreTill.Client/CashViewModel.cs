using System.Collections.ObjectModel;
using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Data.Sqlite;
using StoreTill.Core;

namespace StoreTill.Client;

public record ClueRow(string Time, string Amount, string Items, string Explanation)
{
    public override string ToString() => string.Join(", ", new[] { Time, Amount, Items, Explanation }.Where(part => part != ""));
}

public enum CashResult { None, Matches, Short, Over }

public partial class CashViewModel(ThisTill me, ILocalSales sales, IHeadOffice headOffice, SignInViewModel signIn, Sync sync, TimeProvider clock, ITillLog log) : ObservableObject
{
    private const string Start = "Count the cash, without the float.";
    [ObservableProperty] private string _countedCash = "";
    [ObservableProperty] private DateTime? _day = clock.GetLocalNow().Date;
    [ObservableProperty] private string _message = Start;
    [ObservableProperty] private CashResult _result;

    public ObservableCollection<ClueRow> Clues { get; } = [];

    [RelayCommand]
    private void Open()
    {
        var today = clock.GetLocalNow().Date;
        if (Day == today)
            return;
        Day = today;
        Clear();
    }

    public void Clear()
    {
        CountedCash = "";
        OnDayChanged(Day);
    }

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
        // Read now, as they could sign out during the await.
        var user = signIn.User!;
        try
        {
            if (!await SendSalesAsync())
            {
                Message = "Some sales have not reached head office yet, so the cash can't be checked.";
                return;
            }
            await CompareAsync(DateOnly.FromDateTime(chosen), new CashCount(counted, user.Name));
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
            // The day or the person changed while this was waiting.
            if (Day != chosen || signIn.User != user)
                OnDayChanged(Day);
        }
    }

    private async Task<bool> SendSalesAsync()
    {
        await sync.RunAsync();
        // The first run may have started before the last sale.
        if (!sync.AllSent)
            await sync.RunAsync();
        return sync.AllSent;
    }

    private async Task CompareAsync(DateOnly day, CashCount count)
    {
        var totals = await headOffice.CountCashAsync(day, me.Number, count);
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
        Message = $"The till is {TillTotals.OverOrShort(difference)}. "
            + (Clues.Count > 0 ? "Any one of these would explain it." : "No single sale or refund explains it. Count again.") + refused;
    }

    private ClueRow Row(CashClue clue) => new(
        clue.SoldAt is { } at ? TimeZoneInfo.ConvertTime(at, clock.LocalTimeZone).ToString("HH:mm") : "",
        clue.Amount.Pounds(),
        clue.Items ?? "",
        clue.Kind.Explain(clue.Amount));
}
