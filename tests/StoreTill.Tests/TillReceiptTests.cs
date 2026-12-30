using System.Net.Http.Json;
using StoreTill.Api.Support;
using StoreTill.Client;
using StoreTill.Core;

namespace StoreTill.Tests;

public sealed class TillReceiptTests(SqlServer sql) : TillTestBase(sql)
{
    [Fact]
    public async Task A_receipt_can_be_reprinted_and_found()
    {
        var (till, sales) = await OpenAsync("T23");
        await till.Sync.RunAsync();
        File.WriteAllText(Receipts, "");
        await SellAsync(till);
        Assert.Equal("Paid £8.00 by cash. The receipt did not print.", till.Message);
        File.Delete(Receipts);

        till.PrintAgainCommand.Execute(null);

        Assert.Equal("Printed receipt 1 again.", till.Message);
        var bytes = File.ReadAllBytes(Directory.GetFiles(Receipts).Single());
        Assert.Equal([0x1B, (byte)'@'], bytes[..2]);
        Assert.Contains((byte)0x9C, bytes);
        var text = System.Text.Encoding.ASCII.GetString(bytes);
        Assert.Contains("Receipt T23-1-1\nServed by 102", text);
        Assert.Contains("1 x White T-shirt", text);
        Assert.Matches(@"\d\d/\d\d/\d{4} \d\d:\d\d", text);

        var sale = Assert.Single(sales.Recent(Today));
        await (await Sql.TillClientAsync("T23")).PostAsJsonAsync("sales", new[] { sale.Refund(sale.Lines[0], 1, PaymentMethod.Cash, DateTimeOffset.Now) },
            TestContext.Current.CancellationToken);
        var report = new TillReport(Sql.Db);
        var found = await report.ReceiptAsync("T23", 1, Today, 1, TestContext.Current.CancellationToken);
        Assert.Equal((sale.Id, 8m), (found!.Value.Sale.Id, found.Value.Sale.Total));
        Assert.Equal(1, Assert.Single(found.Value.Lines).Returned);
        Assert.Null(await report.ReceiptAsync("T23", 1, Today, 2, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Support_can_find_the_receipt_of_a_refused_refund()
    {
        var api = await Sql.TillClientAsync("T26");
        var sale = Make.Sale("T26", barcode: TShirt, name: "White T-shirt", day: Today) with { Receipt = 1 };
        var first = sale.Refund(sale.Lines[0], 1, PaymentMethod.Cash, DateTimeOffset.UtcNow) with { Receipt = 2 };
        var second = sale.Refund(sale.Lines[0], 1, PaymentMethod.Cash, DateTimeOffset.UtcNow) with { Receipt = 3 };
        foreach (var sent in new[] { sale, first, second })
            (await api.PostAsJsonAsync("sales", new[] { sent }, TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();

        var report = new TillReport(Sql.Db);
        Assert.Null((await report.ReceiptAsync("T26", 1, Today, 2, TestContext.Current.CancellationToken))!.Value.Sale.Problem);
        var refused = (await report.ReceiptAsync("T26", 1, Today, 3, TestContext.Current.CancellationToken))!.Value.Sale;
        Assert.Equal((second.Id, -8m, 1), (refused.Id, refused.Total, refused.Found));
        Assert.NotNull(refused.Problem);
    }

    [Fact]
    public async Task Printing_again_after_a_refund_prints_the_refund()
    {
        var (till, sales) = await OpenAsync("T27");
        till.PrintAgainCommand.Execute(null);
        Assert.Equal("Nothing to print yet.", till.Message);
        await till.Sync.RunAsync();
        await SellAsync(till);
        var sale = sales.Last()!;
        sales.Save(sale.Refund(sale.Lines[0], 1, PaymentMethod.Cash, DateTimeOffset.Now) with { SoldBy = sale.SoldBy });

        till.PrintAgainCommand.Execute(null);

        Assert.Equal("Printed receipt 2 again.", till.Message);
        Assert.Contains("Served by 102\n\nREFUND", File.ReadAllText(Directory.GetFiles(Receipts, "*-2.prn").Single()));
    }
}
