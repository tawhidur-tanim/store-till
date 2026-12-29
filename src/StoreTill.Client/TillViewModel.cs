using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Data.Sqlite;
using StoreTill.Core;

namespace StoreTill.Client;

public partial class TillViewModel(string store, int till, LocalSales sales, HeadOffice headOffice, ReceiptPrinter printer, TimeProvider clock) : ObservableObject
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

    public string Title => $"Store {store}, till {till}";
    public ObservableCollection<SaleLine> Lines { get; } = [];

    /// <summary>The products that can be pressed: the best sellers, or what matches the name being typed.</summary>
    public ObservableCollection<Product> Tiles { get; } = [];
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
        if (barcode.Length > 0 && Add(barcode))
            Barcode = "";
    }

    [RelayCommand]
    private void Press(Product tile)
    {
        Barcode = "";
        // Read again, in case the price has changed since the tile was drawn.
        Add(tile.Barcode);
    }

    // False when it was a name being typed and not a barcode, so it stays in the box.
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
            ShowBasket($"{product.Name} {product.Price.Pounds()}");
        return true;
    }

    // Something can be scanned while a name is half typed, so a name that ends in a barcode counts as that barcode.
    // Only when what comes before the digits finds something by name. Otherwise an unknown code with a letter
    // in it could be taken for a shorter one.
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

    // A scanner only types digits, so scanning never searches. One letter is too little to search for.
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
            // Add says so when something is scanned.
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
        ShowTiles();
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
