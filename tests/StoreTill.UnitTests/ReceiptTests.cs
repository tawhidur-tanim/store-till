using Microsoft.Data.Sqlite;
using StoreTill.Client;
using StoreTill.Core;

namespace StoreTill.UnitTests;

public sealed class ReceiptTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 12, 29);
    private readonly string _file = Path.GetTempFileName();
    private string Receipts => _file + ".receipts";

    [Fact]
    public void A_name_cannot_send_the_printer_a_command()
    {
        var sale = Make.Sale("T25", name: "a\u001Bp\u2190p\nb", day: Today) with { Receipt = 1 };
        Assert.True(new ReceiptPrinter(Receipts).Print(sale, "Sam\u001Bp\nx", TimeZoneInfo.Utc));
        var bytes = File.ReadAllBytes(Directory.GetFiles(Receipts).Single());
        Assert.DoesNotContain((byte)0x1B, bytes[1..]);
        Assert.Contains("Served by Sam?p x\n", System.Text.Encoding.ASCII.GetString(bytes));
    }

    [Fact]
    public void Receipt_numbers_carry_on_after_a_restart()
    {
        Sale Sale() => Make.Sale("T24", day: Today);
        Assert.Equal([1, 2], new LocalSales(_file).SaveAll([Sale(), Sale()]).Select(s => s.Receipt!.Value));
        Assert.Equal(3, new LocalSales(_file).Save(Sale()).Receipt);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_file);
        if (Directory.Exists(Receipts))
            Directory.Delete(Receipts, true);
    }
}
