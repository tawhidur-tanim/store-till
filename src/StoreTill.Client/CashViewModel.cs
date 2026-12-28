using System.Collections.ObjectModel;
using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Data.Sqlite;
using StoreTill.Core;

namespace StoreTill.Client;

public record ClueRow(string Time, string Amount, string Items, string Explanation);

/// <summary>Compares the cash counted with the sales. If they differ, lists what would explain it.</summary>
public partial class CashViewModel(string store, int till, LocalSales sales, HeadOffice headOffice, Sync sync, TimeProvider clock) : ObservableObject
{
    [ObservableProperty] private string _countedCash = "";
    [ObservableProperty] private string _countedBy = "";
    // Cash is sometimes counted after midnight, so the day can be changed.
    [ObservableProperty] private DateTime? _day = clock.GetLocalNow().Date;
    [ObservableProperty] private string _message = "Count the cash, without the float.";

    public ObservableCollection<ClueRow> Clues { get; } = [];

    /// <summary>A till can stay on overnight, so the day is set again each time the cash check is opened.</summary>
    [RelayCommand]
    private void Open() => Day = clock.GetLocalNow().Date;

    [RelayCommand]
    private async Task CheckAsync()
    {
        Clues.Clear();
        if (Day is not { } chosen)
        {
            Message = "Choose the day.";
            return;
        }
        if (!Money.TryRead(CountedCash, out var counted) || string.IsNullOrWhiteSpace(CountedBy))
        {
            Message = "Enter the cash counted and your name.";
            return;
        }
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
            var totals = await headOffice.CountCashAsync(store, day, till, new CashCount(counted, CountedBy.Trim()));
            var difference = totals.Difference!.Value;
            var refused = sales.AnyRefused(day) ? " Head office refused some sales, so this may be wrong." : "";
            if (difference == 0)
            {
                Message = "The cash matches the sales." + refused;
                return;
            }
            foreach (var clue in await headOffice.CluesAsync(store, day, till))
                Clues.Add(Row(clue));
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
    }

    private ClueRow Row(CashClue clue) => new(
        clue.SoldAt is { } at ? TimeZoneInfo.ConvertTime(at, clock.LocalTimeZone).ToString("HH:mm") : "",
        clue.Amount.Pounds(),
        clue.Items ?? "",
        (clue.Kind, clue.Amount < 0) switch
        {
            (ClueKind.EnteredTwice, _) => "The same items were sold for cash moments earlier. It may have been entered twice.",
            (ClueKind.CashShouldBeCard, false) => "Entered as cash. The customer may have paid by card.",
            (ClueKind.CashShouldBeCard, true) => "Entered as a cash refund. It may have gone back to a card.",
            (ClueKind.CardShouldBeCash, false) => "Entered as card. The customer may have paid in cash.",
            (ClueKind.CardShouldBeCash, true) => "Entered as a card refund. It may have been paid out in cash.",
            (ClueKind.DigitsSwapped, _) => "Expected cash. It has the same digits as your count, with two swapped. Check what you typed.",
            _ => "Exactly one note. Look for one missed in the count, or wrong change."
        });
}
