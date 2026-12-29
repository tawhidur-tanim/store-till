using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using StoreTill.Api.Support;
using StoreTill.Client;
using StoreTill.Core;
using StoreTill.Api.Data;

namespace StoreTill.Tests;

/// <summary>The whole path: the till's view model, its SQLite file, the API and SQL Server.</summary>
public sealed class TillTests(SqlServer sql) : IDisposable
{
    private const string TShirt = "5000000000017";
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
    private NetworkState _network = NetworkState.Up;
    private string Receipts => _file + ".receipts";

    private async Task<(TillViewModel Till, LocalSales Sales)> OpenAsync(string store, TimeProvider? clock = null, DelegatingHandler? between = null)
    {
        var sales = new LocalSales(_file);
        var network = new Network(() => _network);
        var headOffice = new HeadOffice(between is null ? sql.Client(network) : sql.Client(between, network), sales);
        headOffice.Use(await sql.KeyAsync(store, 1));
        return (SignedIn(TestTill.Build(store, sales, headOffice, new ReceiptPrinter(Receipts), clock ?? TimeProvider.System), sales), sales);
    }

    private static readonly StaffMember Sam = new(101, "Sam", false, Pin.Hash("111111")), Alex = new(102, "Alex", true, Pin.Hash("222222"));

    private static TillViewModel SignedIn(TillViewModel till, LocalSales sales)
    {
        sales.ReplaceStaff([Sam, Alex]);
        till.SignIn.Number = "102";
        till.SignIn.SignInCommand.Execute("222222");
        return till;
    }

    private static DateOnly Today => DateOnly.FromDateTime(DateTime.Now);

    private static DateTimeOffset Noon => new DateTimeOffset(Today.ToDateTime(new TimeOnly(12, 0))).ToUniversalTime();

    private static async Task SellAsync(TillViewModel till, PaymentMethod payment = PaymentMethod.Cash)
    {
        till.Barcode = TShirt;
        till.ScanCommand.Execute(null);
        await till.PayCommand.ExecuteAsync(payment);
    }

    private async Task<TillTotals> HeadOfficeTotalsAsync(string store) =>
        Assert.Single((await (await sql.TillClientAsync(store)).GetFromJsonAsync<List<TillTotals>>(
            $"banking/{Today:yyyy-MM-dd}", TestContext.Current.CancellationToken))!);

    [Fact]
    public async Task Sales_made_offline_go_up_when_the_network_is_back_even_after_a_restart()
    {
        var (till, _) = await OpenAsync("T1");
        await till.Sync.RunAsync();

        _network = NetworkState.Down;
        await SellAsync(till);
        await SellAsync(till);
        Assert.Equal("Offline, 2 waiting to upload", till.Sync.Status);

        // A new view model on the same file is what a restart looks like.
        (till, _) = await OpenAsync("T1");
        await SellAsync(till);
        Assert.Equal("Offline, 3 waiting to upload", till.Sync.Status);

        _network = NetworkState.Up;
        await till.Sync.RunAsync();
        Assert.Equal("Online", till.Sync.Status);
        Assert.Equal(3, (await HeadOfficeTotalsAsync("T1")).Sales);
    }

    [Fact]
    public async Task A_sale_whose_reply_was_lost_is_counted_once()
    {
        var (till, _) = await OpenAsync("T2");
        await till.Sync.RunAsync();

        _network = NetworkState.LosesReplies;
        await SellAsync(till);
        Assert.Equal("Offline, 1 waiting to upload", till.Sync.Status);
        Assert.Equal(1, (await HeadOfficeTotalsAsync("T2")).Sales);

        _network = NetworkState.Up;
        await till.Sync.RunAsync();
        Assert.Equal("Online", till.Sync.Status);
        Assert.Equal(1, (await HeadOfficeTotalsAsync("T2")).Sales);
    }

    [Fact]
    public async Task The_status_light_is_green_only_when_nothing_is_left_behind()
    {
        var (till, _) = await OpenAsync("T48");
        Assert.Equal(Health.Warning, till.Sync.Health);
        await till.Sync.RunAsync();
        Assert.Equal(Health.Good, till.Sync.Health);

        _network = NetworkState.Down;
        await SellAsync(till);
        await till.Sync.RunAsync();
        Assert.Equal(Health.Warning, till.Sync.Health);

        _network = NetworkState.Up;
        await till.Sync.RunAsync();
        Assert.Equal(Health.Good, till.Sync.Health);

        await sql.Tills.BlockAsync("T48", 1, "test");
        await SellAsync(till);
        await till.Sync.RunAsync();
        Assert.Equal(Health.Bad, till.Sync.Health);
    }

    [Fact]
    public async Task A_name_typed_shows_matches_to_press_and_scanning_works_as_before()
    {
        var (till, sales) = await OpenAsync("T49");
        sales.ReplaceProducts([new(TShirt, "White T-shirt", 8m), new("5000000000024", "Slim jeans", 28m)]);
        till.ShowTilesCommand.Execute(null);
        Assert.Equal(["Slim jeans", "White T-shirt"], till.Tiles.Select(p => p.Name));

        till.Barcode = "shirt";
        var shirt = Assert.Single(till.Tiles);
        till.ScanCommand.Execute(null);
        Assert.Equal(("shirt", "Press an item to add it."), (till.Barcode, till.Message));

        sales.ReplaceProducts([new(TShirt, "White T-shirt", 9m), new("5000000000024", "Slim jeans", 28m)]);
        till.PressCommand.Execute(shirt);
        Assert.Equal(("", 9m), (till.Barcode, till.Total));
        Assert.Equal(2, till.Tiles.Count);

        // Digits are a barcode, so the tiles stay as they are.
        till.Tiles.Clear();
        till.Barcode = "500000000002";
        till.Barcode = "5000000000024";
        Assert.Empty(till.Tiles);
        till.ScanCommand.Execute(null);
        Assert.Equal(37m, till.Total);
    }

    [Fact]
    public async Task A_barcode_scanned_while_a_name_is_half_typed_still_adds_the_item()
    {
        var (till, sales) = await OpenAsync("T51");
        sales.ReplaceProducts([new(TShirt, "White T-shirt", 8m), new("5000000000024", "Slim jeans", 28m)]);
        till.ShowTilesCommand.Execute(null);

        // One letter is not searched for yet.
        till.Tiles.Clear();
        till.Barcode = "s";
        Assert.Empty(till.Tiles);

        till.Barcode = "shi";
        till.Barcode = "shi5000000000024";
        till.ScanCommand.Execute(null);

        Assert.Equal(("", 28m), (till.Barcode, till.Total));
        Assert.Equal(2, till.Tiles.Count);

        // A code that isn't listed must not sell the product whose barcode it ends in.
        sales.ReplaceProducts([new("12345678", "Belt", 9m)]);
        till.Barcode = "x9900012345678";
        till.ScanCommand.Execute(null);

        Assert.Equal(("x9900012345678 is not in the product list.", 28m), (till.Message, till.Total));
    }

    [Fact]
    public async Task The_cash_result_says_if_it_matches_is_short_or_is_over()
    {
        var (till, _) = await OpenAsync("T50");
        await till.Sync.RunAsync();
        await SellAsync(till);
        async Task<CashResult> CountAsync(string cash)
        {
            till.Cash.CountedCash = cash;
            await till.Cash.CheckCommand.ExecuteAsync(null);
            return till.Cash.Result;
        }

        Assert.Equal(CashResult.Short, await CountAsync("5"));
        Assert.Equal(CashResult.Over, await CountAsync("9"));
        Assert.Equal(CashResult.Matches, await CountAsync("8"));
        Assert.Equal(CashResult.None, await CountAsync("abc"));

        await CountAsync("8");
        till.Cash.Day = till.Cash.Day!.Value.AddDays(-1);
        Assert.Equal(CashResult.None, till.Cash.Result);
    }

    [Fact]
    public async Task A_refused_sale_does_not_hold_up_the_next_one()
    {
        var (till, sales) = await OpenAsync("T3");
        await till.Sync.RunAsync();
        sales.Save(new Sale(Guid.NewGuid(), "T3", 1, DateOnly.FromDateTime(DateTime.Now), DateTimeOffset.UtcNow,
            PaymentMethod.Cash, 1m, [new SaleLine(TShirt, "White T-shirt", 1, 8m)]));

        await SellAsync(till);

        Assert.Equal("Online, 1 refused by head office", till.Sync.Status);
        till.Cash.CountedCash = "8";
        await till.Cash.CheckCommand.ExecuteAsync(null);
        Assert.Equal("The cash matches the sales. Head office refused some sales, so this may be wrong.", till.Cash.Message);
        Assert.Equal(1, (await HeadOfficeTotalsAsync("T3")).Sales);
    }

    [Fact]
    public async Task Cash_is_not_checked_until_every_sale_is_uploaded()
    {
        var (till, _) = await OpenAsync("T4");
        await till.Sync.RunAsync();
        _network = NetworkState.Down;
        await SellAsync(till);

        till.Cash.CountedCash = "£7.50";
        await till.Cash.CheckCommand.ExecuteAsync(null);
        Assert.StartsWith("Some sales have not reached head office", till.Cash.Message);

        _network = NetworkState.Up;
        await till.Cash.CheckCommand.ExecuteAsync(null);
        Assert.StartsWith("The till is £0.50 short.", till.Cash.Message);
    }

    [Fact]
    public async Task An_unknown_barcode_adds_nothing_and_an_empty_basket_cannot_be_paid()
    {
        var (till, _) = await OpenAsync("T5");
        await till.Sync.RunAsync();

        till.Barcode = "999";
        till.ScanCommand.Execute(null);

        Assert.Equal("999 is not in the product list.", till.Message);
        Assert.Empty(till.Lines);
        Assert.False(till.PayCommand.CanExecute(PaymentMethod.Cash));
    }

    [Fact]
    public async Task An_item_can_be_refunded_offline_but_only_as_often_as_it_was_sold()
    {
        var (till, sales) = await OpenAsync("T6");
        await till.Sync.RunAsync();
        await SellAsync(till);
        _network = NetworkState.Down;

        till.Refunds.LoadCommand.Execute(null);
        till.Refunds.SelectedSale = Assert.Single(till.Refunds.Sales);
        till.Refunds.SelectedItem = Assert.Single(till.Refunds.SelectedSale.Left);
        // The list from head office is empty for this store.
        sales.ReplaceStaff([Alex]);
        till.Refunds.BackOnShelf = true;
        (till.Refunds.ManagerNumber, till.Refunds.ManagerPin) = ("102", "222222");
        await till.Refunds.RefundCommand.ExecuteAsync(PaymentMethod.Cash);

        Assert.Equal("Refunded White T-shirt, £8.00 by cash.", till.Refunds.Message);
        Assert.Empty(till.Refunds.Sales);
        Assert.False(till.Refunds.RefundCommand.CanExecute(PaymentMethod.Cash));

        _network = NetworkState.Up;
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
        // Made while the till's clock was wrong.
        sales.Save(sale.Refund(sale.Lines[0], 1, PaymentMethod.Cash, DateTimeOffset.Now.AddYears(-1)));

        till.Refunds.LoadCommand.Execute(null);

        Assert.Empty(till.Refunds.Sales);
    }

    [Fact]
    public async Task Nothing_is_sold_or_refunded_while_the_clock_is_wrong()
    {
        var clock = new Clock();
        var (till, sales) = await OpenAsync("T29", clock);
        await till.Sync.RunAsync();
        await SellAsync(till);
        clock.Now = new DateTimeOffset(2019, 12, 31, 12, 0, 0, TimeSpan.Zero);

        await SellAsync(till);
        Assert.Equal("The clock is wrong. Set the date and time before selling.", till.Message);
        Assert.Single(till.Lines);

        till.Refunds.LoadCommand.Execute(null);
        till.Refunds.SelectedSale = Assert.Single(till.Refunds.Sales);
        till.Refunds.SelectedItem = till.Refunds.SelectedSale.Left[0];
        till.Refunds.BackOnShelf = true;
        (till.Refunds.ManagerNumber, till.Refunds.ManagerPin) = ("102", "222222");
        await till.Refunds.RefundCommand.ExecuteAsync(PaymentMethod.Cash);
        Assert.Equal("The clock is wrong. Set the date and time before refunding.", till.Refunds.Message);
        Assert.Equal(1, sales.Last()!.Receipt);
    }

    [Fact]
    public async Task Correcting_a_fast_clock_does_not_stop_check_ins()
    {
        var clock = new Clock();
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
    public async Task Correcting_a_fast_clock_does_not_stop_uploads_after_a_busy_reply()
    {
        var clock = new Clock();
        var (till, _) = await OpenAsync("T31", clock);
        await till.Sync.RunAsync();
        var right = clock.Now;
        clock.Now = right.AddDays(30);
        _network = NetworkState.Busy;
        await SellAsync(till);

        clock.Now = right;
        _network = NetworkState.Up;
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
    public async Task The_till_notices_the_network_has_gone_with_nothing_to_send(NetworkState answer)
    {
        var (till, _) = await OpenAsync($"N{(int)answer}");
        await till.Sync.RunAsync();

        _network = answer;
        await till.Sync.RunAsync();
        Assert.Equal("Offline", till.Sync.Status);

        _network = NetworkState.Up;
        await till.Sync.RunAsync();
        Assert.Equal("Online", till.Sync.Status);
    }

    [Fact]
    public async Task Asking_if_head_office_is_there_does_not_send_the_key()
    {
        var sent = new List<HttpRequestMessage>();
        var sales = new LocalSales(_file);
        var headOffice = new HeadOffice(sql.Client(new Record(sent)), sales);
        headOffice.Use(await sql.KeyAsync("T34", 1));
        var sync = new Sync(sales, headOffice, TimeProvider.System, new TestLog());
        await sync.RunAsync();
        sent.Clear();

        await sync.RunAsync();

        var request = Assert.Single(sent);
        Assert.Equal("/health", request.RequestUri!.AbsolutePath);
        Assert.NotEqual("Till", request.Headers.Authorization?.Scheme);
    }

    private sealed class AfterCount(Func<Task> happens) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            var response = await base.SendAsync(request, cancel);
            if (request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.StartsWith("/banking/"))
            {
                // Head office times are to the millisecond, and no real sale follows that closely.
                await Task.Delay(20, cancel);
                await happens();
            }
            return response;
        }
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
    public void Only_one_till_can_be_open_on_a_folder()
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        var other = Directory.CreateTempSubdirectory().FullName;

        using (var open = OneTill.Claim(folder))
        {
            Assert.NotNull(open);
            Assert.Null(OneTill.Claim(folder));
            using var another = OneTill.Claim(other);
            Assert.NotNull(another);
        }

        using (var again = OneTill.Claim(folder))
            Assert.NotNull(again);
        Directory.Delete(folder, true);
        Directory.Delete(other, true);
    }

    [Fact]
    public async Task A_full_sale_says_so()
    {
        var (till, sales) = await OpenAsync("T37");
        sales.ReplaceProducts(Enumerable.Range(1, 201).Select(i => new Product($"{i}", "Socks", 1m)));

        for (var i = 1; i <= 201; i++)
        {
            till.Barcode = $"{i}";
            till.ScanCommand.Execute(null);
        }

        Assert.Equal("This sale is full. Take payment, then start a new one.", till.Message);
        Assert.Equal(200, till.Lines.Count);
    }

    [Fact]
    public async Task A_sale_after_the_count_means_counting_again()
    {
        var other = await sql.TillClientAsync("T39");
        var sale = new Sale(Guid.NewGuid(), "T39", 1, Today, DateTimeOffset.UtcNow, PaymentMethod.Cash, 8m, [new SaleLine(TShirt, "White T-shirt", 1, 8m)]);
        // Sold while the count was on its way, so it reaches head office after the count does.
        var (till, _) = await OpenAsync("T39", between: new AfterCount(() => other.PostAsJsonAsync("sales", new[] { sale })));
        await till.Sync.RunAsync();

        till.Cash.CountedCash = "0";
        await till.Cash.CheckCommand.ExecuteAsync(null);

        Assert.Equal("Sales were made after this count. Count again.", till.Cash.Message);
        Assert.Empty(till.Cash.Clues);
    }

    [Fact]
    public async Task A_fast_clock_does_not_ask_for_a_new_count_every_time()
    {
        var clock = new Clock();
        // From noon, so that the sale can't be dated tomorrow.
        clock.Now = Noon.AddMinutes(4);
        var (till, _) = await OpenAsync("T46", clock);
        await till.Sync.RunAsync();
        await SellAsync(till);
        clock.Pass(TimeSpan.FromMinutes(1));

        till.Cash.CountedCash = "0";
        await till.Cash.CheckCommand.ExecuteAsync(null);
        Assert.StartsWith("The till is £8.00 short.", till.Cash.Message);

        // Counted first, then another sale before anyone looks at head office.
        clock.Pass(TimeSpan.FromMinutes(1));
        // Head office stamps both with its own clock, which only moves every few milliseconds.
        await Task.Delay(50, TestContext.Current.CancellationToken);
        await SellAsync(till);
        await till.Sync.RunAsync();
        Assert.True((await HeadOfficeTotalsAsync("T46")).SoldSinceCount);
    }

    [Fact]
    public async Task A_clock_put_right_after_a_sale_does_not_ask_for_a_new_count()
    {
        var clock = new Clock();
        clock.Now = Noon.AddHours(1);
        var (till, _) = await OpenAsync("T47", clock);
        await till.Sync.RunAsync();
        await SellAsync(till);
        await till.Sync.RunAsync();
        clock.Now = clock.Now.AddHours(-1);

        till.Cash.CountedCash = "0";
        await till.Cash.CheckCommand.ExecuteAsync(null);

        Assert.StartsWith("The till is £8.00 short.", till.Cash.Message);
    }

    [Fact]
    public async Task The_till_tells_head_office_what_time_it_thinks_it_is()
    {
        var clock = new Clock();
        clock.Now = clock.Now.AddMinutes(10);
        var (till, _) = await OpenAsync("T40", clock);

        await till.Sync.RunAsync();

        Assert.Equal("Clock wrong", (await new TillReport(sql.Db).TillAsync("T40", 1, TestContext.Current.CancellationToken))!.Problem);
    }

    [Fact]
    public async Task A_short_till_points_to_the_card_sale_entered_as_cash()
    {
        var (till, _) = await OpenAsync("T7");
        await till.Sync.RunAsync();
        await SellAsync(till);

        till.Cash.CountedCash = "0";
        await till.Cash.CheckCommand.ExecuteAsync(null);

        Assert.Equal("The till is £8.00 short. Any one of these would explain it.", till.Cash.Message);
        var clue = Assert.Single(till.Cash.Clues);
        Assert.Equal("1 x White T-shirt", clue.Items);
        Assert.StartsWith("Entered as cash.", clue.Explanation);

        till.Cash.CountedCash = "8";
        await till.Cash.CheckCommand.ExecuteAsync(null);
        Assert.Equal("The cash matches the sales.", till.Cash.Message);
        Assert.Empty(till.Cash.Clues);
    }

    [Theory]
    [InlineData(NetworkState.LoginPage, "Offline")]
    [InlineData(NetworkState.Busy, "Head office busy")]
    public async Task The_till_keeps_selling_whatever_the_network_answers(NetworkState answer, string status)
    {
        var (till, _) = await OpenAsync(answer == NetworkState.Busy ? "T8" : "T9");
        await till.Sync.RunAsync();
        _network = answer;
        await SellAsync(till);
        await SellAsync(till);

        Assert.Equal($"{status}, 2 waiting to upload", till.Sync.Status);
    }

    [Fact]
    public async Task The_next_customer_can_pay_while_the_last_sale_is_uploading()
    {
        var (till, sales) = await OpenAsync("T10");
        await till.Sync.RunAsync();
        _network = NetworkState.Slow;

        var first = SellAsync(till);
        till.Barcode = TShirt;
        till.ScanCommand.Execute(null);

        Assert.False(first.IsCompleted);
        Assert.True(till.PayCommand.CanExecute(PaymentMethod.Cash));
        await first;
    }

    [Fact]
    public async Task A_refund_head_office_cannot_accept_is_not_offered_again()
    {
        var (till, sales) = await OpenAsync("T11");
        await till.Sync.RunAsync();
        await SellAsync(till);
        var sale = Assert.Single(sales.Recent(Today));
        // Someone else has already refunded it at head office.
        var other = await (await sql.TillClientAsync("T11", 2)).PostAsJsonAsync("sales", new[] { sale.Refund(sale.Lines[0], 2, PaymentMethod.Cash, DateTimeOffset.Now) },
            TestContext.Current.CancellationToken);
        Assert.Contains("Stored", await other.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        sales.Save(sale.Refund(sale.Lines[0], 1, PaymentMethod.Cash, DateTimeOffset.Now));
        await till.Sync.RunAsync();
        till.Refunds.LoadCommand.Execute(null);

        Assert.Equal("Online", till.Sync.Status);
        Assert.Empty(till.Refunds.Sales);
        // Both refunds took cash out, and only one was allowed.
        var totals = await (await sql.TillClientAsync("T11")).GetFromJsonAsync<List<TillTotals>>($"banking/{Today:yyyy-MM-dd}", TestContext.Current.CancellationToken);
        Assert.Equal(-8m, totals!.Sum(t => t.Cash));
    }

    [Fact]
    public async Task One_sale_head_office_cannot_read_does_not_hold_up_the_others()
    {
        var (till, sales) = await OpenAsync("T12");
        await till.Sync.RunAsync();
        _network = NetworkState.Down;
        await SellAsync(till);
        sales.Save(new Sale(Guid.NewGuid(), "T12", 1, Today, DateTimeOffset.UtcNow, PaymentMethod.Cash, 8m, [new SaleLine(TShirt, "unreadable", 1, 8m)]));
        await SellAsync(till);

        _network = NetworkState.Unreadable;
        await till.Sync.RunAsync();

        Assert.Equal("Online, 1 refused by head office", till.Sync.Status);
        Assert.Equal(2, (await HeadOfficeTotalsAsync("T12")).Sales);
    }

    [Theory]
    [InlineData(NetworkState.Proxy)]
    [InlineData(NetworkState.Broken)]
    public async Task An_error_that_is_not_about_the_sale_keeps_it_waiting(NetworkState answer)
    {
        var (till, _) = await OpenAsync("T13");
        await till.Sync.RunAsync();
        _network = answer;
        await SellAsync(till);
        Assert.Equal("Head office has a problem, 1 waiting to upload", till.Sync.Status);
    }

    [Fact]
    public async Task A_blocked_till_keeps_selling_and_sends_its_sales_once_it_has_a_new_key()
    {
        var sales = new LocalSales(_file);
        var headOffice = new HeadOffice(sql.Client(), sales);
        headOffice.Use((await sql.Tills.EnrolAsync(await sql.Tills.NewCodeAsync("T14", 1, "test")))!);
        var till = SignedIn(TestTill.Build("T14", sales, headOffice, new ReceiptPrinter(Receipts), TimeProvider.System), sales);
        await till.Sync.RunAsync();

        await sql.Tills.BlockAsync("T14", 1, "test");
        await SellAsync(till);
        Assert.Equal("Head office has blocked this till or changed its key, 1 waiting to upload", till.Sync.Status);
        Assert.True(till.Sync.KeyRefused);

        var enrol = new EnrolViewModel(sql.Client(), new TillKey(0, "T14", 1, ""), new TestLog()) { Code = (await sql.Tills.NewCodeAsync("T14", 1, "test")).ToLowerInvariant() };
        await enrol.EnrolCommand.ExecuteAsync(null);
        headOffice.Use(enrol.Key!);
        await till.Sync.RunAsync();

        Assert.Equal("Online", till.Sync.Status);
        Assert.False(till.Sync.KeyRefused);
        using var api = sql.Client();
        SqlServer.Use(api, enrol.Key!);
        Assert.Equal(1, Assert.Single((await api.GetFromJsonAsync<List<TillTotals>>($"banking/{Today:yyyy-MM-dd}", TestContext.Current.CancellationToken))!).Sales);
    }

    [Fact]
    public async Task Another_tills_code_changes_nothing()
    {
        var other = await sql.KeyAsync("T18", 2);
        var code = await sql.Tills.NewCodeAsync("T18", 2, "test");
        var enrol = new EnrolViewModel(sql.Client(), new TillKey(0, "T18", 1, ""), new TestLog()) { Code = code };

        await enrol.EnrolCommand.ExecuteAsync(null);

        Assert.Null(enrol.Key);
        Assert.Contains("or for another till", enrol.Message);
        Assert.NotNull(await sql.Tills.CheckAsync(other.Id, other.Key));
        Assert.NotNull(await sql.Tills.EnrolAsync(code));
    }

    [Fact]
    public async Task Setting_up_without_a_network_says_so()
    {
        _network = NetworkState.Down;
        var enrol = new EnrolViewModel(sql.Client(new Network(() => _network)), null, new TestLog()) { Code = "ANYTHING22" };
        await enrol.EnrolCommand.ExecuteAsync(null);
        Assert.Equal("Head office can't be reached. Try again in a moment.", enrol.Message);
    }

    [Fact]
    public async Task Support_sees_what_is_waiting_while_uploads_fail()
    {
        var (till, sales) = await OpenAsync("T19");
        sales.ReplaceProducts([new Product(TShirt, "White T-shirt", 8m)]);
        _network = NetworkState.SalesFail;
        await SellAsync(till);
        var row = Assert.Single(await new TillReport(sql.Db).TillsAsync("T19", TestContext.Current.CancellationToken));
        Assert.Equal(1, row.Waiting);
    }

    [Fact]
    public async Task A_cashier_needs_a_managers_pin_for_a_refund()
    {
        var (till, sales) = await OpenAsync("T20");
        await till.Sync.RunAsync();
        // The list from head office is empty for this store.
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

        await using var db = new SqlConnection(sql.ConnectionString);
        Assert.Equal((101, 102), await db.QuerySingleAsync<(int, int)>("select sold_by, approved_by from dbo.sales where id = @Id", new { refund.Id }));
        Assert.Equal(101, await db.QuerySingleAsync<int>("select sold_by from dbo.sales where id = @RefundOf", new { refund.RefundOf }));
    }

    [Fact]
    public void Five_wrong_pins_lock_the_number_even_after_a_restart_but_nobody_else()
    {
        new LocalSales(_file).ReplaceStaff([Sam, Alex]);
        var clock = new Clock();
        // A new one each time is what a restart looks like.
        StaffMember? Try(string number, string pin) => new StaffCheck(new LocalSales(_file), clock).Check(number, pin).Person;

        for (var i = 0; i < 5; i++)
            Assert.Null(Try("101", "000000"));
        Assert.Null(Try("101", "111111"));
        Assert.Equal(Alex, Try("102", "222222"));

        clock.Now += TimeSpan.FromMinutes(6);
        Assert.Equal(Sam, Try("101", "111111"));
    }

    [Fact]
    public void A_pin_lock_made_while_the_clock_was_fast_is_cleared()
    {
        var sales = new LocalSales(_file);
        sales.ReplaceStaff([Sam]);
        var clock = new Clock();
        var check = new StaffCheck(sales, clock);
        var right = clock.Now;
        clock.Now = right.AddDays(1);
        for (var i = 0; i < 5; i++)
            check.Check("101", "000000");

        clock.Now = right;

        Assert.Equal(Sam, check.Check("101", "111111").Person);
    }

    [Fact]
    public void Putting_the_clock_back_a_little_does_not_give_more_pin_tries()
    {
        var sales = new LocalSales(_file);
        sales.ReplaceStaff([Sam]);
        var clock = new Clock();
        var check = new StaffCheck(sales, clock);
        for (var i = 0; i < 5; i++)
            check.Check("101", "000000");

        clock.Now -= TimeSpan.FromMinutes(2);

        Assert.Null(check.Check("101", "111111").Person);
    }

    [Fact]
    public void Someone_taken_off_the_list_cannot_sign_in()
    {
        var sales = new LocalSales(_file);
        var check = new StaffCheck(sales, TimeProvider.System);
        Assert.StartsWith("This till has no staff list.", check.Check("101", "111111").Problem);
        sales.ReplaceStaff([Sam, Alex]);
        sales.ReplaceStaff([Alex]);
        Assert.Null(check.Check("101", "111111").Person);
    }

    [Fact]
    public async Task Signing_out_during_a_cash_check_keeps_the_right_name()
    {
        var (till, _) = await OpenAsync("T21");
        await till.Sync.RunAsync();
        await SellAsync(till);
        _network = NetworkState.Slow;
        till.Cash.CountedCash = "8";
        var check = till.Cash.CheckCommand.ExecuteAsync(null);
        till.SignOutCommand.Execute(null);
        await check;
        Assert.Equal("The cash matches the sales.", till.Cash.Message);
        Assert.Equal("Alex", (await HeadOfficeTotalsAsync("T21")).CountedBy);
    }

    [Fact]
    public async Task Nobody_signs_out_in_the_middle_of_a_sale()
    {
        var (till, _) = await OpenAsync("T22");
        await till.Sync.RunAsync();
        till.Barcode = TShirt;
        till.ScanCommand.Execute(null);
        Assert.False(till.SignOutCommand.CanExecute(null));
        await till.PayCommand.ExecuteAsync(PaymentMethod.Card);
        Assert.True(till.SignOutCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_receipt_can_be_printed_again_and_found_by_its_number()
    {
        var (till, sales) = await OpenAsync("T23");
        await till.Sync.RunAsync();
        // A file where the folder should be, so nothing can be printed.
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
        // Head office has no staff for this store, so the name is gone and the number is printed.
        Assert.Contains("Receipt T23-1-1\nServed by 102", text);
        Assert.Contains("1 x White T-shirt", text);
        Assert.Matches(@"\d\d/\d\d/\d{4} \d\d:\d\d", text);

        var sale = Assert.Single(sales.Recent(Today));
        await (await sql.TillClientAsync("T23")).PostAsJsonAsync("sales", new[] { sale.Refund(sale.Lines[0], 1, PaymentMethod.Cash, DateTimeOffset.Now) }, TestContext.Current.CancellationToken);
        var report = new TillReport(sql.Db);
        var found = await report.ReceiptAsync("T23", 1, Today, 1, TestContext.Current.CancellationToken);
        Assert.Equal((sale.Id, 8m), (found!.Value.Sale.Id, found.Value.Sale.Total));
        Assert.Equal(1, Assert.Single(found.Value.Lines).Returned);
        Assert.Null(await report.ReceiptAsync("T23", 1, Today, 2, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void A_name_cannot_send_the_printer_a_command()
    {
        var sale = new Sale(Guid.NewGuid(), "T25", 1, Today, DateTimeOffset.UtcNow, PaymentMethod.Cash, 8m, [new SaleLine(TShirt, "a\u001Bp\u2190p\nb", 1, 8m)], Receipt: 1);
        Assert.True(new ReceiptPrinter(Receipts).Print(sale, "Sam\u001Bp\nx", TimeZoneInfo.Utc));
        var bytes = File.ReadAllBytes(Directory.GetFiles(Receipts).Single());
        Assert.DoesNotContain((byte)0x1B, bytes[1..]);
        Assert.Contains("Served by Sam?p x\n", System.Text.Encoding.ASCII.GetString(bytes));
    }

    [Fact]
    public async Task Support_can_find_the_receipt_of_a_refused_refund()
    {
        var api = await sql.TillClientAsync("T26");
        var sale = new Sale(Guid.NewGuid(), "T26", 1, Today, DateTimeOffset.UtcNow, PaymentMethod.Cash, 8m, [new SaleLine(TShirt, "White T-shirt", 1, 8m)], Receipt: 1);
        var first = sale.Refund(sale.Lines[0], 1, PaymentMethod.Cash, DateTimeOffset.UtcNow) with { Receipt = 2 };
        var second = sale.Refund(sale.Lines[0], 1, PaymentMethod.Cash, DateTimeOffset.UtcNow) with { Receipt = 3 };
        foreach (var sent in new[] { sale, first, second })
            (await api.PostAsJsonAsync("sales", new[] { sent }, TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();

        var report = new TillReport(sql.Db);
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
        // Saved but not printed, as when the printer fails or the till is restarted.
        sales.Save(sale.Refund(sale.Lines[0], 1, PaymentMethod.Cash, DateTimeOffset.Now) with { SoldBy = sale.SoldBy });

        till.PrintAgainCommand.Execute(null);

        Assert.Equal("Printed receipt 2 again.", till.Message);
        Assert.Contains("Served by 102\n\nREFUND", File.ReadAllText(Directory.GetFiles(Receipts, "*-2.prn").Single()));
    }

    [Fact]
    public void Receipt_numbers_carry_on_after_a_restart()
    {
        Sale Sale() => new(Guid.NewGuid(), "T24", 1, Today, DateTimeOffset.UtcNow, PaymentMethod.Cash, 8m, [new SaleLine(TShirt, "White T-shirt", 1, 8m)]);
        Assert.Equal([1, 2], new LocalSales(_file).SaveAll([Sale(), Sale()]).Select(s => s.Receipt!.Value));
        Assert.Equal(3, new LocalSales(_file).Save(Sale()).Receipt);
    }

    // Now can be set wrong. The timestamp only moves when time passes, as on a real till.
    private sealed class Clock : TimeProvider
    {
        private long _timestamp;
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;

        public void Pass(TimeSpan time)
        {
            Now += time;
            _timestamp += time.Ticks;
        }
    }

    [Fact]
    public async Task A_broken_disk_is_reported_and_the_basket_is_kept()
    {
        var (till, _) = await OpenAsync("T15");
        await till.Sync.RunAsync();
        till.Barcode = TShirt;
        till.ScanCommand.Execute(null);
        using (var db = new SqliteConnection($"Data Source={_file}"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "drop table sales";
            command.ExecuteNonQuery();
        }

        await till.PayCommand.ExecuteAsync(PaymentMethod.Cash);
        await till.Sync.RunAsync();
        till.Refunds.LoadCommand.Execute(null);

        Assert.Equal("This till could not save the sale. Do not take payment.", till.Message);
        Assert.Single(till.Lines);
        Assert.Equal("This till can't use its disk. Call support.", till.Sync.Status);
        Assert.Equal("This till can't read its sales. Call support.", till.Refunds.Message);
        till.PrintAgainCommand.Execute(null);
        Assert.Equal("This till can't read its sales. Call support.", till.Message);
    }

    [Fact]
    public async Task Cash_can_be_counted_for_the_day_before()
    {
        var (till, sales) = await OpenAsync("T16");
        await till.Sync.RunAsync();
        var yesterday = Today.AddDays(-1);
        sales.Save(new Sale(Guid.NewGuid(), "T16", 1, yesterday, DateTimeOffset.UtcNow.AddDays(-1), PaymentMethod.Cash, 8m, [new SaleLine(TShirt, "White T-shirt", 1, 8m)]));

        till.Cash.Day = yesterday.ToDateTime(default);
        till.Cash.CountedCash = "8";
        await till.Cash.CheckCommand.ExecuteAsync(null);
        Assert.Equal("The cash matches the sales.", till.Cash.Message);

        till.Cash.Day = null;
        await till.Cash.CheckCommand.ExecuteAsync(null);
        Assert.Equal("Choose the day.", till.Cash.Message);
    }

    [Fact]
    public async Task Yesterdays_cash_check_is_cleared_on_a_new_day()
    {
        var clock = new Clock();
        var (till, _) = await OpenAsync("T35", clock);
        await till.Sync.RunAsync();
        await SellAsync(till);
        till.Cash.CountedCash = "0";
        await till.Cash.CheckCommand.ExecuteAsync(null);

        till.Cash.OpenCommand.Execute(null);
        Assert.Equal("0", till.Cash.CountedCash);
        Assert.NotEmpty(till.Cash.Clues);

        clock.Pass(TimeSpan.FromDays(1));
        till.Cash.OpenCommand.Execute(null);
        AssertCleared(till.Cash);

        // Yesterday counted after midnight, then opened again.
        till.Cash.Day = till.Cash.Day!.Value.AddDays(-1);
        till.Cash.CountedCash = "8";
        await till.Cash.CheckCommand.ExecuteAsync(null);
        till.Cash.OpenCommand.Execute(null);
        AssertCleared(till.Cash);

        // Yesterday checked, then the day put back to today by hand.
        var today = till.Cash.Day;
        till.Cash.Day = today!.Value.AddDays(-1);
        till.Cash.CountedCash = "8";
        await till.Cash.CheckCommand.ExecuteAsync(null);
        till.Cash.Day = today;
        Assert.Equal("Count the cash, without the float.", till.Cash.Message);
        Assert.Empty(till.Cash.Clues);
    }

    [Fact]
    public async Task A_check_given_up_on_leaves_no_message()
    {
        var (till, _) = await OpenAsync("T41");
        await till.Sync.RunAsync();
        till.Cash.CountedCash = "5";
        await till.Cash.CheckCommand.ExecuteAsync(null);
        _network = NetworkState.Slow;
        var check = till.Cash.CheckCommand.ExecuteAsync(null);

        till.Cash.Day = till.Cash.Day!.Value.AddDays(-1);
        await check;

        Assert.Equal("Count the cash, without the float.", till.Cash.Message);
        Assert.Empty(till.Cash.Clues);
    }

    [Fact]
    public async Task A_check_that_fails_after_the_day_was_changed_says_nothing()
    {
        var (till, _) = await OpenAsync("T45");
        await till.Sync.RunAsync();
        _network = NetworkState.Slow;
        till.Cash.CountedCash = "5";
        var check = till.Cash.CheckCommand.ExecuteAsync(null);

        till.Cash.Day = till.Cash.Day!.Value.AddDays(-1);
        _network = NetworkState.LosesReplies;
        await check;

        Assert.Equal("Count the cash, without the float.", till.Cash.Message);
    }

    [Fact]
    public async Task A_check_still_waiting_does_not_show_on_the_new_day()
    {
        var clock = new Clock();
        var (till, _) = await OpenAsync("T38", clock);
        await till.Sync.RunAsync();
        _network = NetworkState.Slow;
        till.Cash.CountedCash = "5";
        var check = till.Cash.CheckCommand.ExecuteAsync(null);

        clock.Pass(TimeSpan.FromDays(1));
        till.Cash.OpenCommand.Execute(null);
        await check;

        AssertCleared(till.Cash);
    }

    private static void AssertCleared(CashViewModel cash)
    {
        Assert.Equal("", cash.CountedCash);
        Assert.Equal("Count the cash, without the float.", cash.Message);
        Assert.Empty(cash.Clues);
    }

    [Fact]
    public async Task An_empty_product_list_from_head_office_is_ignored()
    {
        var (till, sales) = await OpenAsync("T17");
        await till.Sync.RunAsync();
        _network = NetworkState.NoProducts;

        // A restarted till asks for the list again.
        (till, sales) = await OpenAsync("T17");
        await till.Sync.RunAsync();

        Assert.Equal("Online", till.Sync.Status);
        Assert.NotNull(sales.Find(TShirt));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_file);
        if (Directory.Exists(Receipts))
            Directory.Delete(Receipts, true);
    }

    public enum NetworkState { Up, Down, LosesReplies, LoginPage, Busy, Slow, Proxy, Broken, Unreadable, NoProducts, SalesFail, OddLoginPage }

    private sealed class Network(Func<NetworkState> state) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            if (state() == NetworkState.Down)
                throw new HttpRequestException("No network.");
            if (state() == NetworkState.LoginPage)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>Log in to the wifi</html>", null, "application/json") };
            if (state() == NetworkState.OddLoginPage)
            {
                var page = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>Log in to the wifi</html>") };
                page.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("text/html; charset=utf8");
                return page;
            }
            if (state() == NetworkState.Busy)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            if (state() == NetworkState.Proxy)
                return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("Bad request") };
            if (state() == NetworkState.Broken)
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            if (state() == NetworkState.SalesFail && request.RequestUri!.AbsolutePath == "/sales")
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            if (state() == NetworkState.Unreadable && request.Content is not null && (await request.Content.ReadAsStringAsync(cancel)).Contains("unreadable"))
                return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{}", null, "application/problem+json") };
            if (state() == NetworkState.NoProducts)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", null, "application/json") };
            if (state() == NetworkState.Slow)
                await Task.Delay(300, cancel);
            var response = await base.SendAsync(request, cancel);
            return state() == NetworkState.LosesReplies ? throw new HttpRequestException("The reply was lost.") : response;
        }
    }
}
