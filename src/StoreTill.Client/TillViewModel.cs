using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Data.Sqlite;
using StoreTill.Core;

namespace StoreTill.Client;

public partial class TillViewModel(ThisTill me, ILocalSales sales, IReceiptPrinter printer, TimeProvider clock,
    Sync sync, SignInViewModel signIn, RefundViewModel refunds, CashViewModel cash) : ObservableObject
{
    private const int MostTiles = 16;

    private readonly Basket _basket = new();
    private bool _searching;

    [ObservableProperty] private string _barcode = "";
    [ObservableProperty] private string _message = "Scan an item to start.";
    [ObservableProperty] private decimal _total;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveCommand))]
    private SaleLine? _selected;

    public event Action<SaleLine>? Added;

    public string Title => $"Store {me.Store}, till {me.Number}";
    public ObservableCollection<SaleLine> Lines { get; } = [];

    public ObservableCollection<Product> Tiles { get; } = [];
    public Sync Sync { get; } = sync;
    public SignInViewModel SignIn { get; } = signIn;
    public RefundViewModel Refunds { get; } = refunds;
    public CashViewModel Cash { get; } = cash;

    [RelayCommand]
    private void Scan()
    {
        var barcode = Barcode.Trim();
        if (barcode.Length > 0 && Add(barcode))
            Barcode = "";
    }

    [RelayCommand]
    private void Press(Product tile)
    {
        Barcode = "";
        Add(tile.Barcode);
    }

    private bool Add(string barcode)
    {
        Product? product;
        try
        {
            product = sales.Find(barcode) ?? FindAtEnd(barcode);
        }
        catch (SqliteException)
        {
            Message = "This till can't read its product list. Call support.";
            return true;
        }
        if (product is null)
        {
            if (_searching && Tiles.Count > 0)
            {
                Message = "Press an item to add it.";
                return false;
            }
            Message = $"{barcode} is not in the product list.";
        }
        else if (!_basket.Add(product))
            Message = "This sale is full. Take payment, then start a new one.";
        else
        {
            ShowBasket($"{product.Name} {product.Price.Pounds()}");
            Added?.Invoke(_basket.Lines.Last(l => l.Barcode == product.Barcode && l.UnitPrice == product.Price));
        }
        return true;
    }

    // A barcode can be scanned while a name is half typed.
    private Product? FindAtEnd(string typed)
    {
        var digits = typed.Reverse().TakeWhile(char.IsAsciiDigit).Count();
        var name = typed[..^digits].Trim();
        if (name.Length < 2 || !name.Any(char.IsLetter) || sales.Search(name, 1).Count == 0)
            return null;
        for (var length = Math.Min(digits, 14); length >= 8; length--)
            if (sales.Find(typed[^length..]) is { } product)
                return product;
        return null;
    }

    partial void OnBarcodeChanged(string value)
    {
        if (_searching || value.Trim().Length > 1 && value.Any(char.IsLetter))
            ShowTiles();
    }

    [RelayCommand]
    private void ShowTiles()
    {
        var typed = Barcode.Trim();
        _searching = typed.Length > 1 && typed.Any(char.IsLetter);
        List<Product> products;
        try
        {
            products = _searching
                ? sales.Search(typed, MostTiles)
                : sales.BestSellers(DateOnly.FromDateTime(clock.GetLocalNow().DateTime).AddDays(-30), MostTiles);
        }
        catch (SqliteException)
        {
            products = [];
        }
        Tiles.Clear();
        foreach (var product in products)
            Tiles.Add(product);
    }

    [RelayCommand(CanExecute = nameof(CanRemove))]
    private void Remove()
    {
        _basket.RemoveOne(Selected!);
        ShowBasket("Item removed.");
    }

    private bool CanRemove() => Selected is not null;

    [RelayCommand(CanExecute = nameof(CanPay), AllowConcurrentExecutions = true)]
    private async Task PayAsync(PaymentMethod payment)
    {
        var now = clock.GetLocalNow();
        if (!Sale.IsSensible(DateOnly.FromDateTime(now.DateTime)))
        {
            Message = "The clock is wrong. Set the date and time before selling.";
            return;
        }
        var sale = _basket.ToSale(me.Store, me.Number, payment, now) with { SoldBy = SignIn.User!.Number };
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
        ShowTiles();
        ShowBasket($"Paid {sale.Total.Pounds()} by {payment.ToString().ToLowerInvariant()}." + (printed ? "" : " The receipt did not print."));
        await Sync.RunAsync();
    }

    private bool CanPay(PaymentMethod payment) => _basket.Lines.Count > 0;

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

    [RelayCommand(CanExecute = nameof(CanSignOut))]
    private void SignOut()
    {
        SignIn.User = null;
        Refunds.Clear();
        Cash.Clear();
    }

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
