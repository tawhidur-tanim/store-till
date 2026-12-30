using System.Net.Http.Json;
using StoreTill.Api.Support;
using StoreTill.Client;
using StoreTill.Core;

namespace StoreTill.Tests;

public sealed class TillSyncTests(SqlServer sql) : TillTestBase(sql)
{
    [Fact]
    public async Task Offline_sales_survive_a_restart()
    {
        var (till, _) = await OpenAsync("T1");
        await till.Sync.RunAsync();

        State = NetworkState.Down;
        await SellAsync(till);
        await SellAsync(till);
        Assert.Equal("Offline, 2 waiting to upload", till.Sync.Status);

        (till, _) = await OpenAsync("T1");
        await SellAsync(till);
        Assert.Equal("Offline, 3 waiting to upload", till.Sync.Status);

        State = NetworkState.Up;
        await till.Sync.RunAsync();
        Assert.Equal("Online", till.Sync.Status);
        Assert.Equal(3, (await HeadOfficeTotalsAsync("T1")).Sales);
    }

    [Fact]
    public async Task A_sale_whose_reply_was_lost_is_counted_once()
    {
        var (till, _) = await OpenAsync("T2");
        await till.Sync.RunAsync();

        State = NetworkState.LosesReplies;
        await SellAsync(till);
        Assert.Equal("Offline, 1 waiting to upload", till.Sync.Status);
        Assert.Equal(1, (await HeadOfficeTotalsAsync("T2")).Sales);

        State = NetworkState.Up;
        await till.Sync.RunAsync();
        Assert.Equal("Online", till.Sync.Status);
        Assert.Equal(1, (await HeadOfficeTotalsAsync("T2")).Sales);
    }

    [Fact]
    public async Task The_light_is_green_only_with_nothing_left()
    {
        var (till, _) = await OpenAsync("T48");
        Assert.Equal(Health.Warning, till.Sync.Health);
        await till.Sync.RunAsync();
        Assert.Equal(Health.Good, till.Sync.Health);

        State = NetworkState.Down;
        await SellAsync(till);
        await till.Sync.RunAsync();
        Assert.Equal(Health.Warning, till.Sync.Health);

        State = NetworkState.Up;
        await till.Sync.RunAsync();
        Assert.Equal(Health.Good, till.Sync.Health);

        await Sql.Tills.BlockAsync("T48", 1, "test");
        await SellAsync(till);
        await till.Sync.RunAsync();
        Assert.Equal(Health.Bad, till.Sync.Health);
    }

    [Fact]
    public async Task A_refused_sale_does_not_hold_up_the_next_one()
    {
        var (till, sales) = await OpenAsync("T3");
        await till.Sync.RunAsync();
        sales.Save(Make.Sale("T3", barcode: TShirt, name: "White T-shirt", day: Today) with { Total = 1m });

        await SellAsync(till);

        Assert.Equal("Online, 1 refused by head office", till.Sync.Status);
        till.Cash.CountedCash = "8";
        await till.Cash.CheckCommand.ExecuteAsync(null);
        Assert.Equal("The cash matches the sales. Head office refused some sales, so this may be wrong.", till.Cash.Message);
        Assert.Equal(1, (await HeadOfficeTotalsAsync("T3")).Sales);
    }

    [Fact]
    public async Task Correcting_a_fast_clock_does_not_stop_check_ins()
    {
        var clock = new Clock { Now = DateTimeOffset.UtcNow };
        var right = clock.Now;
        clock.Now = right.AddDays(30);
        var (till, sales) = await OpenAsync("T30", clock);
        sales.ReplaceProducts([]);
        await till.Sync.RunAsync();

        clock.Now = right;
        clock.Pass(TimeSpan.FromMinutes(6));
        sales.ReplaceProducts([]);
        await till.Sync.RunAsync();

        Assert.NotNull(sales.Find(TShirt));
    }

    [Fact]
    public async Task A_fixed_clock_does_not_stop_uploads()
    {
        var clock = new Clock { Now = DateTimeOffset.UtcNow };
        var (till, _) = await OpenAsync("T31", clock);
        await till.Sync.RunAsync();
        var right = clock.Now;
        clock.Now = right.AddDays(30);
        State = NetworkState.Busy;
        await SellAsync(till);

        clock.Now = right;
        State = NetworkState.Up;
        await till.Sync.RunAsync();
        Assert.Equal("Head office busy, 1 waiting to upload", till.Sync.Status);

        clock.Pass(TimeSpan.FromMinutes(1));
        await till.Sync.RunAsync();
        Assert.Equal("Online", till.Sync.Status);
    }

    [Theory]
    [InlineData(NetworkState.Down)]
    [InlineData(NetworkState.LoginPage)]
    [InlineData(NetworkState.OddLoginPage)]
    public async Task The_till_notices_a_lost_network_when_idle(NetworkState answer)
    {
        var (till, _) = await OpenAsync($"N{(int)answer}");
        await till.Sync.RunAsync();

        State = answer;
        await till.Sync.RunAsync();
        Assert.Equal("Offline", till.Sync.Status);

        State = NetworkState.Up;
        await till.Sync.RunAsync();
        Assert.Equal("Online", till.Sync.Status);
    }

    [Fact]
    public async Task The_ping_does_not_send_the_key()
    {
        var sent = new List<HttpRequestMessage>();
        var sales = new LocalSales(TillFile);
        var headOffice = new HeadOffice(Sql.Client(new Record(sent)), sales);
        headOffice.Use(await Sql.KeyAsync("T34", 1));
        var sync = new Sync(sales, headOffice, TimeProvider.System, new TestLog());
        await sync.RunAsync();
        sent.Clear();

        await sync.RunAsync();

        var request = Assert.Single(sent);
        Assert.Equal("/health", request.RequestUri!.AbsolutePath);
        Assert.NotEqual("Till", request.Headers.Authorization?.Scheme);
    }

    private sealed class Record(List<HttpRequestMessage> sent) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            sent.Add(request);
            return base.SendAsync(request, cancel);
        }
    }

    [Fact]
    public async Task The_till_sends_its_own_time()
    {
        var clock = new Clock { Now = DateTimeOffset.UtcNow };
        clock.Now = clock.Now.AddMinutes(10);
        var (till, _) = await OpenAsync("T40", clock);

        await till.Sync.RunAsync();

        Assert.Equal("Clock wrong", (await new TillReport(Sql.Db).TillAsync("T40", 1, TestContext.Current.CancellationToken))!.Problem);
    }

    [Theory]
    [InlineData(NetworkState.LoginPage, "Offline")]
    [InlineData(NetworkState.Busy, "Head office busy")]
    public async Task The_till_sells_whatever_the_network_says(NetworkState answer, string status)
    {
        var (till, _) = await OpenAsync(answer == NetworkState.Busy ? "T8" : "T9");
        await till.Sync.RunAsync();
        State = answer;
        await SellAsync(till);
        await SellAsync(till);

        Assert.Equal($"{status}, 2 waiting to upload", till.Sync.Status);
    }

    [Fact]
    public async Task The_next_customer_can_pay_during_upload()
    {
        var (till, sales) = await OpenAsync("T10");
        await till.Sync.RunAsync();
        State = NetworkState.Slow;

        var first = SellAsync(till);
        till.Barcode = TShirt;
        till.ScanCommand.Execute(null);

        Assert.False(first.IsCompleted);
        Assert.True(till.PayCommand.CanExecute(PaymentMethod.Cash));
        await first;
    }

    [Fact]
    public async Task An_unreadable_sale_does_not_hold_up_others()
    {
        var (till, sales) = await OpenAsync("T12");
        await till.Sync.RunAsync();
        State = NetworkState.Down;
        await SellAsync(till);
        sales.Save(Make.Sale("T12", barcode: TShirt, name: "unreadable", day: Today));
        await SellAsync(till);

        State = NetworkState.Unreadable;
        await till.Sync.RunAsync();

        Assert.Equal("Online, 1 refused by head office", till.Sync.Status);
        Assert.Equal(2, (await HeadOfficeTotalsAsync("T12")).Sales);
    }

    [Theory]
    [InlineData(NetworkState.Proxy)]
    [InlineData(NetworkState.Broken)]
    public async Task Another_kind_of_error_keeps_the_sale(NetworkState answer)
    {
        var (till, _) = await OpenAsync("T13");
        await till.Sync.RunAsync();
        State = answer;
        await SellAsync(till);
        Assert.Equal("Head office has a problem, 1 waiting to upload", till.Sync.Status);
    }

    [Fact]
    public async Task A_new_key_sends_a_blocked_tills_sales()
    {
        var sales = new LocalSales(TillFile);
        var headOffice = new HeadOffice(Sql.Client(), sales);
        headOffice.Use((await Sql.Tills.EnrolAsync(await Sql.Tills.NewCodeAsync("T14", 1, "test")))!);
        var till = SignedIn(TestTill.Build("T14", sales, headOffice, new ReceiptPrinter(Receipts), TimeProvider.System), sales);
        await till.Sync.RunAsync();

        await Sql.Tills.BlockAsync("T14", 1, "test");
        await SellAsync(till);
        Assert.Equal("Head office has blocked this till or changed its key, 1 waiting to upload", till.Sync.Status);
        Assert.True(till.Sync.KeyRefused);

        var enrol = new EnrolViewModel(Sql.Client(), new TillKey(0, "T14", 1, ""),
            new TestLog()) { Code = (await Sql.Tills.NewCodeAsync("T14", 1, "test")).ToLowerInvariant() };
        await enrol.EnrolCommand.ExecuteAsync(null);
        headOffice.Use(enrol.Key!);
        await till.Sync.RunAsync();

        Assert.Equal("Online", till.Sync.Status);
        Assert.False(till.Sync.KeyRefused);
        using var api = Sql.Client();
        SqlServer.Use(api, enrol.Key!);
        Assert.Equal(1, Assert.Single((await api.GetFromJsonAsync<List<TillTotals>>($"cash/{Today:yyyy-MM-dd}",
            TestContext.Current.CancellationToken))!).Sales);
    }

    [Fact]
    public async Task Support_sees_what_is_waiting_while_uploads_fail()
    {
        var (till, sales) = await OpenAsync("T19");
        sales.ReplaceProducts([new Product(TShirt, "White T-shirt", 8m)]);
        State = NetworkState.SalesFail;
        await SellAsync(till);
        var row = Assert.Single(await new TillReport(Sql.Db).TillsAsync("T19", TestContext.Current.CancellationToken));
        Assert.Equal(1, row.Waiting);
    }

    [Fact]
    public async Task An_empty_product_list_from_head_office_is_ignored()
    {
        var (till, sales) = await OpenAsync("T17");
        await till.Sync.RunAsync();
        State = NetworkState.NoProducts;

        (till, sales) = await OpenAsync("T17");
        await till.Sync.RunAsync();

        Assert.Equal("Online", till.Sync.Status);
        Assert.NotNull(sales.Find(TShirt));
    }
}
