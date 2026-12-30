using System.Net.Http.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using StoreTill.Client;
using StoreTill.Core;

namespace StoreTill.Tests;

public sealed class TillRefundTests(SqlServer sql) : TillTestBase(sql)
{
    [Fact]
    public async Task An_item_is_refunded_only_as_often_as_sold()
    {
        var (till, sales) = await OpenAsync("T6");
        await till.Sync.RunAsync();
        await SellAsync(till);
        State = NetworkState.Down;

        till.Refunds.LoadCommand.Execute(null);
        till.Refunds.SelectedSale = Assert.Single(till.Refunds.Sales);
        till.Refunds.SelectedItem = Assert.Single(till.Refunds.SelectedSale.Left);
        sales.ReplaceStaff([Alex]);
        till.Refunds.BackOnShelf = true;
        (till.Refunds.ManagerNumber, till.Refunds.ManagerPin) = ("102", "222222");
        await till.Refunds.RefundCommand.ExecuteAsync(PaymentMethod.Cash);

        Assert.Equal("Refunded White T-shirt, £8.00 by cash.", till.Refunds.Message);
        Assert.Empty(till.Refunds.Sales);
        Assert.False(till.Refunds.RefundCommand.CanExecute(PaymentMethod.Cash));

        State = NetworkState.Up;
        await till.Sync.RunAsync();
        Assert.Equal("Online", till.Sync.Status);
        Assert.Equal(0m, (await HeadOfficeTotalsAsync("T6")).Cash);
    }

    [Fact]
    public async Task A_refund_dated_long_ago_still_counts()
    {
        var (till, sales) = await OpenAsync("T28");
        await till.Sync.RunAsync();
        await SellAsync(till);
        var sale = Assert.Single(sales.Recent(Today));
        sales.Save(sale.Refund(sale.Lines[0], 1, PaymentMethod.Cash, DateTimeOffset.Now.AddYears(-1)));

        till.Refunds.LoadCommand.Execute(null);

        Assert.Empty(till.Refunds.Sales);
    }

    [Fact]
    public async Task A_refused_refund_is_not_offered_again()
    {
        var (till, sales) = await OpenAsync("T11");
        await till.Sync.RunAsync();
        await SellAsync(till);
        var sale = Assert.Single(sales.Recent(Today));
        var other = await (await Sql.TillClientAsync("T11", 2)).PostAsJsonAsync("sales",
            new[] { sale.Refund(sale.Lines[0], 2, PaymentMethod.Cash, DateTimeOffset.Now) },
            TestContext.Current.CancellationToken);
        Assert.Contains("Stored", await other.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        sales.Save(sale.Refund(sale.Lines[0], 1, PaymentMethod.Cash, DateTimeOffset.Now));
        await till.Sync.RunAsync();
        till.Refunds.LoadCommand.Execute(null);

        Assert.Equal("Online", till.Sync.Status);
        Assert.Empty(till.Refunds.Sales);
        var totals = await (await Sql.TillClientAsync("T11")).GetFromJsonAsync<List<TillTotals>>($"cash/{Today:yyyy-MM-dd}",
            TestContext.Current.CancellationToken);
        Assert.Equal(-8m, totals!.Sum(t => t.Cash));
    }

    [Fact]
    public async Task A_cashier_needs_a_managers_pin_for_a_refund()
    {
        var (till, sales) = await OpenAsync("T20");
        await till.Sync.RunAsync();
        sales.ReplaceStaff([Sam, Alex]);
        till.SignOutCommand.Execute(null);
        till.SignIn.Number = "101";
        till.SignIn.SignInCommand.Execute("111111");
        await SellAsync(till);

        async Task RefundAsync(string number, string pin)
        {
            till.Refunds.LoadCommand.Execute(null);
            till.Refunds.SelectedSale = till.Refunds.Sales[0];
            till.Refunds.SelectedItem = till.Refunds.SelectedSale.Left[0];
            till.Refunds.BackOnShelf = true;
            (till.Refunds.ManagerNumber, till.Refunds.ManagerPin) = (number, pin);
            await till.Refunds.RefundCommand.ExecuteAsync(PaymentMethod.Cash);
        }

        await RefundAsync("", "");
        Assert.Equal("A manager has to approve this refund.", till.Refunds.Message);
        await RefundAsync("102", "999999");
        Assert.Equal("That number and PIN don't match.", till.Refunds.Message);
        await RefundAsync("101", "111111");
        Assert.Equal("Sam is not a manager.", till.Refunds.Message);
        Assert.DoesNotContain(sales.Recent(Today), s => s.RefundOf is not null);

        await RefundAsync("102", "222222");
        Assert.StartsWith("Refunded", till.Refunds.Message);
        Assert.Equal("", till.Refunds.ManagerPin);
        var refund = Assert.Single(sales.Recent(Today), s => s.RefundOf is not null);
        Assert.Equal((101, 102), (refund.SoldBy, refund.ApprovedBy));

        await using var db = new SqlConnection(Sql.ConnectionString);
        Assert.Equal((101, 102), await db.QuerySingleAsync<(int, int)>("select sold_by, approved_by from dbo.sales where id = @Id", new { refund.Id }));
        Assert.Equal(101, await db.QuerySingleAsync<int>("select sold_by from dbo.sales where id = @RefundOf", new { refund.RefundOf }));
    }
}
