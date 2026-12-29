using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Data.Sqlite;
using StoreTill.Core;

namespace StoreTill.Client;

/// <summary>A sale that still has something left to refund.</summary>
public record RefundableSale(Sale Sale, string Time, string Paid, decimal Total, List<SaleLine> Left);

/// <summary>Refunds one item at a time from a sale made on this till.</summary>
public partial class RefundViewModel(ThisTill me, ILocalSales sales, SignInViewModel signIn, StaffCheck check, IReceiptPrinter printer, Sync sync, TimeProvider clock) : ObservableObject
{
    private const int DaysToReturn = 28;

    [ObservableProperty] private string _message = "Choose the sale, then the item.";
    [ObservableProperty] private RefundableSale? _selectedSale;
    [ObservableProperty] private string _managerNumber = "";
    [ObservableProperty] private string _managerPin = "";
    // Neither is picked to start with, so someone has to look at the item.
    [ObservableProperty] private bool _backOnShelf;
    [ObservableProperty] private bool _damaged;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefundCommand))]
    private SaleLine? _selectedItem;

    public ObservableCollection<RefundableSale> Sales { get; } = [];

    [RelayCommand]
    private void Load()
    {
        ManagerNumber = "";
        ManagerPin = "";
        SelectedSale = null;
        SelectedItem = null;
        Sales.Clear();
        List<Sale> recent;
        try
        {
            recent = sales.Recent(DateOnly.FromDateTime(clock.GetLocalNow().DateTime).AddDays(-DaysToReturn));
        }
        catch (SqliteException)
        {
            Message = "This till can't read its sales. Call support.";
            return;
        }
        var refunds = recent.Where(s => s.RefundOf is not null).ToLookup(s => s.RefundOf!.Value);
        foreach (var sale in recent.Where(s => s.RefundOf is null))
        {
            var left = sale.LeftToRefund(refunds[sale.Id]);
            if (left.Count > 0)
                Sales.Add(new RefundableSale(sale, TimeZoneInfo.ConvertTime(sale.SoldAt, clock.LocalTimeZone).ToString("dd MMM HH:mm"),
                    sale.Payment.ToString(), sale.Total, left));
        }
    }

    [RelayCommand(CanExecute = nameof(CanRefund), AllowConcurrentExecutions = true)]
    private async Task RefundAsync(PaymentMethod payment)
    {
        var item = SelectedItem!;
        var now = clock.GetLocalNow();
        if (!Sale.IsSensible(DateOnly.FromDateTime(now.DateTime)))
        {
            Message = "The clock is wrong. Set the date and time before refunding.";
            return;
        }
        if (!BackOnShelf && !Damaged)
        {
            Message = "Choose whether the item is going back on the shelf or is damaged.";
            return;
        }
        if (ManagerNumber.Trim() == "")
        {
            Message = "A manager has to approve this refund.";
            return;
        }
        // Asked for even when a manager is signed in, in case they have walked away from the till.
        var (manager, problem) = check.Check(ManagerNumber, ManagerPin);
        ManagerPin = "";
        if (manager is not { Manager: true })
        {
            Message = manager is null ? problem : $"{manager.Name} is not a manager.";
            return;
        }
        Sale refund;
        try
        {
            refund = sales.Save(SelectedSale!.Sale.Refund(item, me.Number, payment, now)
                with { SoldBy = signIn.User!.Number, ApprovedBy = manager.Number, Restock = BackOnShelf });
        }
        catch (SqliteException)
        {
            Message = "This till could not save the refund. Do not pay it out.";
            return;
        }
        Load();
        Message = $"Refunded {item.Name}, {item.UnitPrice.Pounds()} by {payment.ToString().ToLowerInvariant()}."
            + (printer.Print(refund, signIn.User!.Name, clock.LocalTimeZone) ? "" : " The receipt did not print.");
        await sync.RunAsync();
    }

    // Two sales can have lines that are equal, and the list would keep the item picked, with the choice made for it.
    partial void OnSelectedSaleChanged(RefundableSale? value)
    {
        SelectedItem = null;
        BackOnShelf = Damaged = false;
    }

    // So the choice for one item isn't used for the next.
    partial void OnSelectedItemChanged(SaleLine? value) => BackOnShelf = Damaged = false;

    private bool CanRefund(PaymentMethod payment) => SelectedSale is not null && SelectedItem is not null;
}
