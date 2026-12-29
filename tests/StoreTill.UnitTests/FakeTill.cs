using Microsoft.Data.Sqlite;
using StoreTill.Client;
using StoreTill.Core;

namespace StoreTill.UnitTests;

// The till's disk, head office and printer, held in memory.

public class FakeSales : ILocalSales
{
    public static readonly Product Shirt = new("5000000000017", "White T-shirt", 8m);
    public static readonly StaffMember Sam = new(101, "Sam", false, Pin.Hash("111111")), Alex = new(102, "Alex", true, Pin.Hash("222222"));

    private readonly Dictionary<int, WrongPins> _wrongPins = [];

    public List<Sale> Saved { get; } = [];
    public Dictionary<Guid, SaleResult> Replies { get; } = [];
    public bool CannotSave { get; set; }

    public Sale Save(Sale sale)
    {
        if (CannotSave)
            throw new SqliteException("disk full", 13);
        Saved.Add(sale with { Receipt = Saved.Count + 1 });
        return Saved[^1];
    }

    public List<Sale> Waiting(int most) => Saved.Where(s => !Replies.ContainsKey(s.Id)).Take(most).ToList();
    public List<Sale> Recent(DateOnly since) => Enumerable.Reverse(Saved).ToList();
    public Sale? Last() => Saved.LastOrDefault();

    public void Mark(IEnumerable<SaleReply> replies)
    {
        foreach (var reply in replies)
            Replies[reply.Id] = reply.Result;
    }

    public int Count(SaleState state) => state == SaleState.Waiting
        ? Waiting(int.MaxValue).Count
        : Replies.Values.Count(r => r is SaleResult.Invalid or SaleResult.DifferentSale);

    public bool AnyRefused(DateOnly day) => Count(SaleState.Refused) > 0;
    public Product? Find(string barcode) => barcode == Shirt.Barcode ? Shirt : null;
    public List<Product> BestSellers(DateOnly since, int most) => [Shirt];
    public List<Product> Search(string part, int most) => [];
    public void ReplaceProducts(IEnumerable<Product> products) { }
    public bool HasStaff() => true;
    public StaffMember? FindStaff(int number) => new[] { Sam, Alex }.SingleOrDefault(s => s.Number == number);
    public void ReplaceStaff(IEnumerable<StaffMember> staff) { }
    public WrongPins? WrongPins(int number) => _wrongPins.GetValueOrDefault(number);

    public void SaveWrongPins(int number, WrongPins? wrong)
    {
        if (wrong is null)
            _wrongPins.Remove(number);
        else
            _wrongPins[number] = wrong;
    }
}

public class FakeHeadOffice(FakeSales sales) : IHeadOffice
{
    /// <summary>Thrown by everything while it is set.</summary>
    public Exception? Problem { get; set; }

    /// <summary>Sales with this many items or more are refused.</summary>
    public int RefuseFrom { get; set; } = int.MaxValue;

    public int Calls { get; private set; }
    public TillTotals Totals { get; set; } = new(1, 1, 8m, 0m, 8m, "Sam");
    public List<CashClue> Clues { get; } = [];

    public Task PingAsync() => Answer();
    public Task SendStatusAsync(DateTimeOffset time) => Answer();
    public Task RefreshProductsAsync() => Answer();
    public Task RefreshStaffAsync() => Answer();

    public async Task UploadAsync()
    {
        await Answer();
        sales.Mark(sales.Waiting(int.MaxValue)
            .Select(s => new SaleReply(s.Id, s.Lines.Sum(l => l.Quantity) >= RefuseFrom ? SaleResult.Invalid : SaleResult.Stored)).ToList());
    }

    public async Task<TillTotals> CountCashAsync(DateOnly day, int till, CashCount count)
    {
        await Answer();
        return Totals;
    }

    public async Task<List<CashClue>> CluesAsync(DateOnly day)
    {
        await Answer();
        return Clues;
    }

    private Task Answer()
    {
        Calls++;
        return Problem is null ? Task.CompletedTask : Task.FromException(Problem);
    }
}

public class FakePrinter : IReceiptPrinter
{
    public bool Works { get; set; } = true;

    public bool Print(Sale sale, string? servedBy, TimeZoneInfo zone) => Works;
}

public class Clock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 6, 30, 12, 0, 0, TimeSpan.Zero);
    private long _timestamp;

    public override DateTimeOffset GetUtcNow() => _now;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => _timestamp;

    public void Pass(TimeSpan time)
    {
        _now += time;
        _timestamp += time.Ticks;
    }
}

/// <summary>A till built from the fakes, with someone signed in.</summary>
public class FakeTill
{
    public FakeTill()
    {
        HeadOffice = new(Sales);
        Till = TestTill.Build("0116", Sales, HeadOffice, Printer, Clock, Log);
        SignIn(FakeSales.Sam, "111111");
    }

    public FakeSales Sales { get; } = new();
    public FakeHeadOffice HeadOffice { get; }
    public FakePrinter Printer { get; } = new();
    public Clock Clock { get; } = new();
    public TestLog Log { get; } = new();
    public TillViewModel Till { get; }

    public void SignIn(StaffMember person, string pin)
    {
        Till.SignIn.Number = $"{person.Number}";
        Till.SignIn.SignInCommand.Execute(pin);
    }

    public void Scan()
    {
        Till.Barcode = FakeSales.Shirt.Barcode;
        Till.ScanCommand.Execute(null);
    }

    public Task SellAsync(PaymentMethod payment = PaymentMethod.Cash)
    {
        Scan();
        return Till.PayCommand.ExecuteAsync(payment);
    }
}
