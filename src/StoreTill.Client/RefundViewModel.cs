using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Data.Sqlite;
using StoreTill.Core;

namespace StoreTill.Client;

/// <summary>A sale that still has something left to refund.</summary>
public record RefundableSale(Sale Sale, string Time, string Paid, decimal Total, List<SaleLine> Left);

/// <summary>Refunds one item at a time from a sale made on this till.</summary>
public partial class RefundViewModel(int till, LocalSales sales, Sync sync, TimeProvider clock) : ObservableObject
{
    private const int DaysToReturn = 28;

    [ObservableProperty] private string _message = "Choose the sale, then the item.";
    [ObservableProperty] private RefundableSale? _selectedSale;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefundCommand))]
    private SaleLine? _selectedItem;

    public ObservableCollection<RefundableSale> Sales { get; } = [];

    [RelayCommand]
    private void Load()
    {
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
        foreach (var sale in recent.Where(s => s.RefundOf is null))
        {
            var left = sale.LeftToRefund(recent);
            if (left.Count > 0)
                Sales.Add(new RefundableSale(sale, TimeZoneInfo.ConvertTime(sale.SoldAt, clock.LocalTimeZone).ToString("dd MMM HH:mm"),
                    sale.Payment.ToString(), sale.Total, left));
        }
    }

    [RelayCommand(CanExecute = nameof(CanRefund), AllowConcurrentExecutions = true)]
    private async Task RefundAsync(PaymentMethod payment)
    {
        var item = SelectedItem!;
        try
        {
            sales.Save(SelectedSale!.Sale.Refund(item, till, payment, clock.GetLocalNow()));
        }
        catch (SqliteException)
        {
            Message = "This till could not save the refund. Do not pay it out.";
            return;
        }
        Load();
        Message = $"Refunded {item.Name}, {item.UnitPrice.Pounds()} by {payment.ToString().ToLowerInvariant()}.";
        await sync.RunAsync();
    }

    private bool CanRefund(PaymentMethod payment) => SelectedSale is not null && SelectedItem is not null;
}
