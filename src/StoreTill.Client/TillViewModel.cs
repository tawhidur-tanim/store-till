using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Data.Sqlite;
using StoreTill.Core;

namespace StoreTill.Client;

public partial class TillViewModel(string store, int till, LocalSales sales, HeadOffice headOffice, ReceiptPrinter printer, TimeProvider clock) : ObservableObject
{
    private readonly Basket _basket = new();

    [ObservableProperty] private string _barcode = "";
    [ObservableProperty] private string _message = "Scan an item to start.";
    [ObservableProperty] private decimal _total;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveCommand))]
    private SaleLine? _selected;

    public string Title => $"Store {store}, till {till}";
    public ObservableCollection<SaleLine> Lines { get; } = [];
    public Sync Sync { get; } = new(sales, headOffice, clock);
    public SignInViewModel SignIn { get; } = new(new StaffCheck(sales, clock));
    public RefundViewModel Refunds => _refunds ??= new(till, sales, SignIn, new StaffCheck(sales, clock), printer, Sync, clock);
    public CashViewModel Cash => _cash ??= new(till, sales, headOffice, SignIn, Sync, clock);
    private RefundViewModel? _refunds;
    private CashViewModel? _cash;

    /// <summary>A barcode scanner types the number and presses Enter, which runs this command.</summary>
    [RelayCommand]
    private void Scan()
    {
        var barcode = Barcode.Trim();
        Barcode = "";
        if (barcode.Length == 0)
            return;
        Product? product;
        try
        {
            product = sales.Find(barcode);
        }
        catch (SqliteException)
        {
            Message = "This till can't read its product list. Call support.";
            return;
        }
        if (product is null)
        {
            Message = $"{barcode} is not in the product list.";
            return;
        }
        if (!_basket.Add(product))
        {
            Message = "This sale is full. Take payment, then start a new one.";
            return;
        }
        ShowBasket($"{product.Name} {product.Price.Pounds()}");
    }

    [RelayCommand(CanExecute = nameof(CanRemove))]
    private void Remove()
    {
        _basket.RemoveOne(Selected!);
        ShowBasket("Item removed.");
    }

    private bool CanRemove() => Selected is not null;

    // Can run again while the last sale is still uploading, so the next customer doesn't wait.
    [RelayCommand(CanExecute = nameof(CanPay), AllowConcurrentExecutions = true)]
    private async Task PayAsync(PaymentMethod payment)
    {
        var now = clock.GetLocalNow();
        if (!Sale.IsSensible(DateOnly.FromDateTime(now.DateTime)))
        {
            Message = "The clock is wrong. Set the date and time before selling.";
            return;
        }
        // Saved on this till before anything is sent, so the customer never waits for the network.
        var sale = _basket.ToSale(store, till, payment, now) with { SoldBy = SignIn.User!.Number };
        try
        {
            sale = sales.Save(sale);
        }
        catch (SqliteException)
        {
            Message = "This till could not save the sale. Do not take payment.";
            return;
        }
        _basket.Clear();
        var printed = printer.Print(sale, SignIn.User!.Name, clock.LocalTimeZone);
        ShowBasket($"Paid {sale.Total.Pounds()} by {payment.ToString().ToLowerInvariant()}." + (printed ? "" : " The receipt did not print."));
        await Sync.RunAsync();
    }

    private bool CanPay(PaymentMethod payment) => _basket.Lines.Count > 0;

    /// <summary>The newest sale or refund, even if the till was restarted since.</summary>
    [RelayCommand]
    private void PrintAgain()
    {
        try
        {
            if (sales.Last() is not { } last)
            {
                Message = "Nothing to print yet.";
                return;
            }
            var servedBy = last.SoldBy is { } number ? sales.FindStaff(number)?.Name ?? $"{number}" : null;
            Message = printer.Print(last, servedBy, clock.LocalTimeZone) ? $"Printed receipt {last.Receipt} again." : "The receipt did not print.";
        }
        catch (SqliteException)
        {
            Message = "This till can't read its sales. Call support.";
        }
    }

    // A sale has one seller, so it has to be finished first.
    [RelayCommand(CanExecute = nameof(CanSignOut))]
    private void SignOut() => SignIn.User = null;

    private bool CanSignOut() => _basket.Lines.Count == 0;

    private void ShowBasket(string message)
    {
        Lines.Clear();
        foreach (var line in _basket.Lines)
            Lines.Add(line);
        Total = _basket.Total;
        PayCommand.NotifyCanExecuteChanged();
        SignOutCommand.NotifyCanExecuteChanged();
        Message = message;
    }
}
