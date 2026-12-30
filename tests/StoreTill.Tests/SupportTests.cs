using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.SqlClient;
using StoreTill.Api;
using StoreTill.Api.Data;
using StoreTill.Api.Support;
using StoreTill.Core;

namespace StoreTill.Tests;

public partial class SupportTests(SqlServer sql)
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static async Task<HttpResponseMessage> SendFormAsync(HttpClient browser, string page, string form, params (string Name, string Value)[] fields)
    {
        var html = await browser.GetStringAsync(page, Cancel);
        var token = Token().Match(html).Groups[1].Value;
        return await browser.PostAsync(page, new FormUrlEncodedContent(
            fields.Append(("_handler", form)).Append(("__RequestVerificationToken", token)).Select(f => KeyValuePair.Create(f.Item1, f.Item2))), Cancel);
    }

    private async Task<HttpClient> SignInAsync(string role)
    {
        var name = $"{role}{Guid.NewGuid():N}";
        var browser = sql.Browser();
        var answer = await SendFormAsync(browser, "/support/login", "sign-in", ("Form.Name", name), ("Form.Password", await sql.AddAccountAsync(name, role)));
        Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        return browser;
    }

    [Fact]
    public async Task Signed_out_visitors_go_to_the_sign_in_page()
    {
        foreach (var page in new[] { "/support", "/support/tills/S1/1", "/support/stores/S1/day", "/support/sales", "/support/stock",
            "/support/stores/S1/stock" })
        {
            var answer = await sql.Browser().GetAsync(page, Cancel);
            Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
            Assert.Equal("/support/login", answer.Headers.Location!.AbsolutePath);
        }
    }

    [Fact]
    public async Task Till_keys_and_staff_cookies_stay_apart()
    {
        var till = sql.Browser();
        SqlServer.Use(till, await sql.KeyAsync("S2", 1));
        Assert.Equal(HttpStatusCode.Redirect, (await till.GetAsync("/support", Cancel)).StatusCode);

        var admin = await SignInAsync("Admin");
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/support", Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await admin.GetAsync("/cash/2026-12-24", Cancel)).StatusCode);
    }

    [Fact]
    public async Task A_new_accounts_password_is_16_letters_and_digits() =>
        Assert.Matches("^[A-Za-z0-9]{16}$", await sql.AddAccountAsync("typist", "Support"));

    [Fact]
    public async Task Five_wrong_passwords_lock_the_account()
    {
        var password = await sql.AddAccountAsync("locked", "Support");
        var browser = sql.Browser();
        for (var i = 0; i < 5; i++)
            await SendFormAsync(browser, "/support/login", "sign-in", ("Form.Name", "locked"), ("Form.Password", "wrong"));

        var answer = await SendFormAsync(browser, "/support/login", "sign-in", ("Form.Name", "locked"), ("Form.Password", password));

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Contains("locked for a while", await answer.Content.ReadAsStringAsync(Cancel));
    }

    [Fact]
    public async Task A_leaver_cannot_sign_in()
    {
        var password = await sql.AddAccountAsync("leaver", "Admin");
        Assert.Null((await sql.RemoveAccountAsync("leaver")).Problem);
        Assert.NotNull((await sql.RemoveAccountAsync("leaver")).Problem);
        var answer = await SendFormAsync(sql.Browser(), "/support/login", "sign-in", ("Form.Name", "leaver"), ("Form.Password", password));
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
    }

    [Fact]
    public async Task Counting_again_keeps_the_counts_before()
    {
        await sql.KeyAsync("S30", 1);
        var cash = new CashRepository(sql.Db);
        var day = new DateOnly(2026, 12, 24);
        var support = await SignInAsync("Support");
        const string page = "/support/tills/S30/1?day=2026-12-24";

        await cash.CountAsync("S30", day, 1, new CashCount(10m, "Sam"));
        await cash.CountAsync("S30", day, 1, new CashCount(10m, "Sam"));
        Assert.DoesNotContain("Counted before", await support.GetStringAsync(page, Cancel));
        const string dayPage = "/support/stores/S30/day?day=2026-12-24";
        Assert.DoesNotContain("counted again", await support.GetStringAsync(dayPage, Cancel));
        foreach (var (amount, who) in new[] { (10m, "Sam"), (11m, "Alex"), (10m, "Sam"), (12m, "Kim") })
            await cash.CountAsync("S30", day, 1, new CashCount(amount, who));

        var text = WebUtility.HtmlDecode(await support.GetStringAsync(page, Cancel));
        Assert.Contains("Counted £12.00 by Kim", text);
        Assert.Matches(@"Counted before: £10\.00 by Sam at [^,<]+, £11\.00 by Alex at [^,<]+\.</p>", text);
        Assert.Contains("counted again", await support.GetStringAsync(dayPage, Cancel));
    }

    [Fact]
    public async Task A_longer_store_code_is_another_store()
    {
        var key = await sql.KeyAsync("LONGSTORE1", 1);
        var admin = await SignInAsync("Admin");

        Assert.Contains("There is no such till.", await admin.GetStringAsync("/support/tills/LONGSTORE1X/1", Cancel));
        Assert.Contains("No tills found.", await admin.GetStringAsync("/support?store=LONGSTORE1X", Cancel));
        foreach (var page in new[] { "staff", "stock", "stock/count", "stock/delivery", "stock/low" })
            Assert.Contains("There are no tills in store", await admin.GetStringAsync($"/support/stores/LONGSTORE1X/{page}", Cancel));
        Assert.Contains("There is no such item", await admin.GetStringAsync("/support/stores/LONGSTORE1X/stock/5000000000017", Cancel));
        Assert.Contains("There are no tills in store", await admin.GetStringAsync("/support/stores/LONGSTORE1X/day", Cancel));
        var day = new DateOnly(2031, 1, 5);
        await new SaleRepository(sql.Db).SaveSalesAsync([new Sale(Guid.NewGuid(), "LONGSTORE1", 1, day,
            new DateTimeOffset(day, new TimeOnly(12, 0), TimeSpan.Zero),
            PaymentMethod.Cash, 8m, [new SaleLine("5000000000017", "White T-shirt", 1, 8m)])]);
        Assert.Contains("There are no sales in these dates.",
            await admin.GetStringAsync("/support/sales?store=LONGSTORE1X&from=2031-01-05&to=2031-01-05", Cancel));
        await sql.Tills.BlockAsync("LONGSTORE1X", 1, "test");

        Assert.NotNull(await sql.Tills.CheckAsync(key.Id, key.Key));
    }

    [Fact]
    public async Task An_admin_blocks_a_till_and_gives_it_a_new_code()
    {
        var key = await sql.KeyAsync("S3", 1);
        var admin = await SignInAsync("Admin");

        Assert.Equal(HttpStatusCode.Redirect, (await SendFormAsync(admin, "/support/tills/S3/1", "block")).StatusCode);
        var page = await admin.GetStringAsync("/support/tills/S3/1", Cancel);
        Assert.Contains("Blocked", page);
        Assert.Null(await sql.Tills.CheckAsync(key.Id, key.Key));

        page = await (await SendFormAsync(admin, "/support/tills/S3/1", "code")).Content.ReadAsStringAsync(Cancel);
        var renewed = await sql.Tills.EnrolAsync(Code().Match(page).Groups[1].Value);
        Assert.NotNull(await sql.Tills.CheckAsync(renewed!.Id, renewed.Key));
    }

    [Fact]
    public async Task Removing_or_blocking_twice_does_no_harm()
    {
        await sql.KeyAsync("S11", 1);
        var staff = new ShopStaffRepository(sql.Db);
        await staff.AddAsync("S11", "Ann", false, "test");
        var admin = await SignInAsync("Admin");

        foreach (var (page, form, fields) in new[]
        {
            ("/support/stores/S11/staff", "remove", new[] { ("number", "101") }),
            ("/support/tills/S11/1", "block", [])
        })
        {
            Assert.Equal(HttpStatusCode.Redirect, (await SendFormAsync(admin, page, form, fields)).StatusCode);
            Assert.Equal(HttpStatusCode.Redirect, (await SendFormAsync(admin, page, form, fields)).StatusCode);
        }

        Assert.Empty(await staff.ListAsync("S11", Cancel));
        Assert.Single(await new TillReport(sql.Db).EventsAsync("S11", 1, Cancel), e => e.What == "Blocked");
    }

    [Fact]
    public async Task A_new_till_can_be_blocked_to_cancel_codes()
    {
        await sql.Tills.NewCodeAsync("S19", 1, "test");
        await sql.Tills.BlockAsync("S19", 1, "test");
        var code = await sql.Tills.NewCodeAsync("S19", 1, "test");

        await sql.Tills.BlockAsync("S19", 1, "test");

        Assert.Null(await sql.Tills.EnrolAsync(code));
    }

    [Fact]
    public async Task Sending_the_code_form_again_makes_a_new_code()
    {
        await sql.KeyAsync("S12", 1);
        var admin = await SignInAsync("Admin");
        async Task<string> SendAsync() => Code().Match(await (await SendFormAsync(admin, "/support/tills/S12/1",
            "code")).Content.ReadAsStringAsync(Cancel)).Groups[1].Value;

        var first = await SendAsync();
        var second = await SendAsync();

        Assert.Null(await sql.Tills.EnrolAsync(first));
        Assert.NotNull(await sql.Tills.EnrolAsync(second));
    }

    [Fact]
    public async Task Support_can_look_but_not_block()
    {
        var key = await sql.KeyAsync("S4", 1);
        var support = await SignInAsync("Support");

        Assert.DoesNotContain("Block this till", await support.GetStringAsync("/support/tills/S4/1", Cancel));
        await SendFormAsync(support, "/support/tills/S4/1", "block");
        await SendFormAsync(support, "/support/tills/S4/1", "code");

        Assert.NotNull(await sql.Tills.CheckAsync(key.Id, key.Key));
    }

    [Fact]
    public async Task A_form_without_its_hidden_token_is_refused()
    {
        var key = await sql.KeyAsync("S5", 1);
        var admin = await SignInAsync("Admin");
        var answer = await admin.PostAsync("/support/tills/S5/1", new FormUrlEncodedContent([KeyValuePair.Create("_handler", "block")]), Cancel);
        Assert.Equal(HttpStatusCode.BadRequest, answer.StatusCode);
        Assert.NotNull(await sql.Tills.CheckAsync(key.Id, key.Key));
    }

    private static DateTimeOffset On(DateOnly day) => new(day.ToDateTime(TimeOnly.FromDateTime(DateTime.UtcNow)), TimeSpan.Zero);

    [Fact]
    public async Task The_till_page_explains_a_cash_difference()
    {
        using var api = await sql.TillClientAsync("S6");
        var day = new DateOnly(2026, 12, 24);
        await api.PostAsJsonAsync("sales", new[] { new Sale(Guid.NewGuid(), "S6", 1, day, On(day), PaymentMethod.Cash, 28m,
            [new SaleLine("1", "Slim jeans", 1, 28m)]) }, Cancel);
        await api.PutAsJsonAsync("cash/2026-12-24", new CashCount(0m, "Sam"), Cancel);

        var page = WebUtility.HtmlDecode(await (await SignInAsync("Support")).GetStringAsync("/support/tills/S6/1?day=2026-12-24", Cancel));

        Assert.Contains("£28.00 short", page);
        Assert.Contains("The customer may have paid by card.", page);
    }

    [Fact]
    public async Task Later_sales_mean_count_again_not_short()
    {
        using var api = await sql.TillClientAsync("S10");
        var day = new DateOnly(2026, 12, 24);
        Task SellAsync(PaymentMethod payment = PaymentMethod.Cash) =>
            api.PostAsJsonAsync("sales", new[] { new Sale(Guid.NewGuid(), "S10", 1, day, On(day), payment, 28m,
            [new SaleLine("1", "Slim jeans", 1, 28m)]) }, Cancel);
        async Task<List<CashClue>> CluesAsync() => (await api.GetFromJsonAsync<List<CashClue>>("cash/2026-12-24/clues", SqlServer.Json, Cancel))!;
        var support = await SignInAsync("Support");
        async Task<string> PageAsync() => WebUtility.HtmlDecode(await support.GetStringAsync("/support/tills/S10/1?day=2026-12-24", Cancel));

        await SellAsync();
        await api.PutAsJsonAsync("cash/2026-12-24", new CashCount(0m, "Sam"), Cancel);
        Assert.Contains("£28.00 short", await PageAsync());
        Assert.NotEmpty(await CluesAsync());

        await SellAsync(PaymentMethod.Card);
        Assert.Contains("£28.00 short", await PageAsync());

        await SellAsync();
        var page = await PageAsync();
        Assert.Contains("Sales were made after this count. Count again.", page);
        Assert.DoesNotContain("short", page);
        Assert.DoesNotContain("paid by card", page);
        Assert.Empty(await CluesAsync());
    }

    [Fact]
    public async Task The_till_page_says_why_sales_were_refused()
    {
        using var api = await sql.TillClientAsync("S16");
        var sale = new Sale(Guid.NewGuid(), "S16", 1, new DateOnly(2026, 12, 24), On(new(2026, 12, 24)), PaymentMethod.Cash, 8m,
            [new SaleLine("1", "T-shirt", 1, 8m)], Receipt: 7);
        var wrongTotal = sale with { Id = Guid.NewGuid(), Total = 1_000_000_000m, Receipt = 8 };
        Task SendAsync(params Sale[] sales) => api.PostAsJsonAsync("sales", sales, Cancel);
        await SendAsync(sale with { Total = 9m }, wrongTotal);
        await SendAsync(sale with { Total = 9m }, wrongTotal);

        var page = WebUtility.HtmlDecode(await (await SignInAsync("Support")).GetStringAsync("/support/tills/S16/1", Cancel));

        Assert.Single(Regex.Matches(page, "<td>7</td><td>24 Dec 2026</td><td>£9.00</td><td>The total does not match the items.</td>"));
        Assert.Single(Regex.Matches(page, "<td>8</td><td>24 Dec 2026</td><td></td><td>The total does not match the items.</td>"));
    }

    [Fact]
    public async Task A_refused_sale_accepted_later_is_not_shown()
    {
        using var api = await sql.TillClientAsync("S20");
        var (sam, _) = await new ShopStaffRepository(sql.Db).AddAsync("S20", "Sam", false, "test");
        var sale = new Sale(Guid.NewGuid(), "S20", 1, new DateOnly(2026, 12, 24), On(new(2026, 12, 24)), PaymentMethod.Cash, 8m,
            [new SaleLine("1", "T-shirt", 1, 8m)], Receipt: 7, SoldBy: sam);
        var other = sale with { Id = Guid.NewGuid(), Receipt = 8 };
        Task SendAsync(params Sale[] sales) => api.PostAsJsonAsync("sales", sales, Cancel);
        await SendAsync(sale with { Total = 9m }, other);
        await SendAsync(sale);
        await SendAsync(other with { Payment = PaymentMethod.Card });

        var refused = await new TillReport(sql.Db).RefusedAsync("S20", 1, Cancel);

        Assert.Equal(SaleRules.UsedId, Assert.Single(refused).Reason);
        var page = WebUtility.HtmlDecode(await (await SignInAsync("Support")).GetStringAsync("/support/tills/S20/1?day=2026-12-24&receipt=7", Cancel));
        Assert.Contains("£8.00 by cash, served by Sam.", page);
    }

    [Fact]
    public async Task Only_the_newest_hundred_refused_sales_are_kept()
    {
        using var api = await sql.TillClientAsync("S21");
        var sale = new Sale(Guid.NewGuid(), "S21", 1, new DateOnly(2026, 12, 24), On(new(2026, 12, 24)), PaymentMethod.Cash, 9m,
            [new SaleLine("1", "T-shirt", 1, 8m)]);
        var sales = Enumerable.Range(1, 101).Select(n => sale with { Id = Guid.NewGuid(), Receipt = n });

        (await api.PostAsJsonAsync("sales", sales, Cancel)).EnsureSuccessStatusCode();

        await using var db = new SqlConnection(sql.ConnectionString);
        Assert.Equal((100, 2), await db.QuerySingleAsync<(int, int)>("select count(*), min(receipt) from dbo.refused_sales where store = 'S21'"));
    }

    [Fact]
    public async Task The_sales_report_matches_and_checks_dates()
    {
        // Years no other test uses.
        var day = new DateOnly(2020, 6, 10);
        Sale Sale(string store, int hour, string barcode, string name, int quantity, decimal price) =>
            new(Guid.NewGuid(), store, 1, day, new DateTimeOffset(2020, 6, 10, hour, 30, 0, TimeSpan.Zero), PaymentMethod.Cash,
                quantity * price, [new SaleLine(barcode, name, quantity, price)]);
        var coat = Sale("S27", 8, "s27-1", "Coat", 2, 40m);
        var sales = new List<Sale> { coat, Sale("S27", 13, "s27-2", "Sock", 3, 2m), Sale("S28", 9, "s27-2", "Sock", 50, 2m) };
        foreach (var shop in sales.GroupBy(s => s.Store))
            await new SaleRepository(sql.Db).SaveSalesAsync([.. shop]);
        await new RefundRepository(sql.Db).SaveRefundAsync(coat.Refund(coat.Lines[0], 1, PaymentMethod.Cash, coat.SoldAt) with { TradingDay = day });
        var support = await SignInAsync("Support");
        async Task<string> PageAsync(string query) =>
            Regex.Replace(WebUtility.HtmlDecode(await support.GetStringAsync($"/support/sales?{query}", Cancel)), @">\s+<", "><");

        var page = await PageAsync("store=S27&from=2020-06-09&to=2020-06-11&day=2020-06-10");
        Assert.Contains("<td>£86.00</td><td>1, £40.00</td><td>£46.00</td><td>4</td>", page);
        Assert.Contains("<th scope=\"row\">Tue 9 Jun</th><td aria-hidden=\"true\"><span style=\"width: 0%\"></span></td><td>£0.00</td>", page);
        Assert.Contains("<th scope=\"row\">Wed 10 Jun</th><td aria-hidden=\"true\"><span style=\"width: 100%\"></span></td><td>£46.00</td>", page);
        Assert.Contains(
            "<td>s27-1</td><td class=\"number\">1</td><td class=\"number\">£40.00</td></tr>"
            + "<tr><td>s27-2</td><td class=\"number\">3</td><td class=\"number\">£6.00</td>", page);
        Assert.Contains(
            "<td>s27-2</td><td class=\"number\">3</td><td class=\"number\">£6.00</td></tr>"
            + "<tr><td>s27-1</td><td class=\"number\">1</td><td class=\"number\">£40.00</td>", page);
        Assert.Contains("<th scope=\"row\">09:00</th>", page);
        Assert.Contains("<td>£40.00</td></tr><tr><th scope=\"row\">14:00</th>", page);

        page = await PageAsync("from=2020-06-10&to=2020-06-10");
        Assert.Contains("<td>£186.00</td><td>1, £40.00</td><td>£146.00</td><td>54</td>", page);
        Assert.Matches("S28</a></td><td>50</td><td>£100.00</td></tr><tr><td><a [^>]+>S27</a></td><td>4</td><td>£46.00</td>", page);

        Assert.Contains("There are no sales in these dates.", await PageAsync("store=S29"));
        Assert.Contains("There are no sales that day.", await PageAsync("store=S29"));
        Assert.Contains("The from date is after the to date.", await PageAsync("from=2020-06-11&to=2020-06-10"));
        Assert.Contains("Choose a year at most.", await PageAsync("from=2020-06-10&to=2021-06-10"));
        Assert.DoesNotContain("Choose a year", await PageAsync("from=2020-06-11&to=2021-06-10"));
        foreach (var dates in new[] { "to=0001-01-10", "from=9999-12-31", "from=9999-12-01&to=9999-12-31", "store=S27&day=0001-01-01" })
            Assert.Contains("Choose dates from 2020 to 2099.", await PageAsync(dates));
    }

    [Fact]
    public async Task End_of_day_adds_up_every_till()
    {
        var day = new DateOnly(2026, 12, 24);
        async Task SellAsync(int till, PaymentMethod payment, decimal price, bool refund = false, bool unknown = false)
        {
            using var api = await sql.TillClientAsync("S22", till);
            var sale = new Sale(Guid.NewGuid(), "S22", till, day, On(day), payment, price, [new SaleLine("1", "Item", 1, price)]);
            List<Sale> sent = unknown ? [] : [sale];
            if (refund || unknown)
                sent.Add(sale.Refund(sale.Lines[0], till, payment, sale.SoldAt) with { TradingDay = day });
            (await api.PostAsJsonAsync("sales", sent, Cancel)).EnsureSuccessStatusCode();
        }
        async Task CountAsync(int till, decimal counted)
        {
            using var api = await sql.TillClientAsync("S22", till);
            (await api.PutAsJsonAsync("cash/2026-12-24", new CashCount(counted, "Sam"), Cancel)).EnsureSuccessStatusCode();
        }
        var support = await SignInAsync("Support");
        async Task<string> PageAsync(string path) =>
            Regex.Replace(WebUtility.HtmlDecode(await support.GetStringAsync(path, Cancel)), @">\s+<", "><");
        static string Row(params string[] cells) => string.Concat(cells.Select(c => $"<td>{c}</td>"));

        await SellAsync(1, PaymentMethod.Cash, 28m);
        await SellAsync(1, PaymentMethod.Cash, 8m, refund: true);
        await SellAsync(2, PaymentMethod.Card, 12m);
        await SellAsync(2, PaymentMethod.Cash, 5m, unknown: true);
        await sql.KeyAsync("S22", 3);
        await CountAsync(1, 20m);

        var page = await PageAsync("/support/stores/S22/day?day=2026-12-24");
        Assert.Contains(Row("2", "£28.00", "£0.00", "1", "£8.00", "0", "£20.00", "£8.00 short"), page);
        Assert.Contains(Row("1", "-£5.00", "£12.00", "1", "£5.00", "1, £5.00", "", "Not counted yet"), page);
        Assert.Contains("<td colspan=\"8\">No sales</td>", page);
        Assert.Contains(Row("Total", "3", "£23.00", "£12.00", "2", "£13.00", "1, £5.00", "", "Not all counted"), page);
        Assert.Contains("href=\"/support/tills/S22/3?day=2026-12-24\"", page);
        Assert.Contains("After refunds: cash £28.00, card £0.00.", await PageAsync("/support/tills/S22/1?day=2026-12-24"));
        Assert.Contains("After refunds: cash -£5.00, card £12.00.", await PageAsync("/support/tills/S22/2?day=2026-12-24"));

        await CountAsync(2, 0m);
        page = await PageAsync("/support/stores/S22/day?day=2026-12-24");
        Assert.Contains(Row("Total", "3", "£23.00", "£12.00", "2", "£13.00", "1, £5.00", "£20.00", "£3.00 short"), page);

        await SellAsync(1, PaymentMethod.Cash, 1m);
        page = await PageAsync("/support/stores/S22/day?day=2026-12-24");
        Assert.Contains("Sales were made after this count. Count again.", page);
        Assert.Contains("Not all counted", page);

        Assert.Contains("href=\"/support/stores/S22/day\"", await PageAsync("/support?store=S22"));
        Assert.Contains("There are no tills in store S23.", await PageAsync("/support/stores/S23/day"));
    }

    [Fact]
    public async Task End_of_day_says_a_till_has_unsent_sales()
    {
        await sql.KeyAsync("S24", 1);
        await sql.KeyAsync("S24", 2);
        await sql.Tills.SeenAsync("S24", 1, new TillStatus("1.0.0", 3, 0));
        await sql.Tills.SeenAsync("S24", 2, new TillStatus("1.0.0", 0, 0));
        var support = await SignInAsync("Support");
        var today = UkTime.Today;
        async Task<string> PageAsync(DateOnly day) => Regex.Replace(WebUtility.HtmlDecode(
            await support.GetStringAsync($"/support/stores/S24/day?day={day:yyyy-MM-dd}", Cancel)), @">\s+<", "><");

        var page = await PageAsync(today);
        Assert.Contains("1</a> 3 waiting</td><td colspan=\"8\">Nothing received yet</td>", page);
        Assert.Contains("2</a></td><td colspan=\"8\">No sales</td>", page);
        Assert.Contains("these totals may be short", page);
        Assert.Contains("<td>Total so far</td>", page);
        Assert.Contains("Not all sales are in", page);

        page = await PageAsync(today.AddDays(-10));
        Assert.DoesNotContain("waiting", page);
        Assert.Contains("<td>Total</td>", page);

        await sql.Tills.SeenAsync("S24", 1, new TillStatus("1.0.0", 0, 0));
        await using var db = new SqlConnection(sql.ConnectionString);
        await db.ExecuteAsync("update dbo.tills set last_seen_at = dateadd(day, -2, sysutcdatetime()) where store = 'S24' and till = 2");

        page = await PageAsync(today.AddDays(-1));
        Assert.Contains("2</a> Not heard from</td><td colspan=\"8\">Nothing received yet</td>", page);
        Assert.Contains("<td>Total so far</td>", page);
    }

    [Fact]
    public async Task A_till_closed_after_its_count_has_finished_its_day()
    {
        using var api = await sql.TillClientAsync("S25");
        var today = UkTime.Today;
        await api.PostAsJsonAsync("sales", new[] { new Sale(Guid.NewGuid(), "S25", 1, today, DateTimeOffset.UtcNow, PaymentMethod.Cash, 8m,
            [new SaleLine("1", "T-shirt", 1, 8m)]) }, Cancel);
        await api.PutAsJsonAsync($"cash/{today:yyyy-MM-dd}", new CashCount(8m, "Sam"), Cancel);
        await sql.Tills.SeenAsync("S25", 1, new TillStatus("1.0.0", 0, 0));
        await using var db = new SqlConnection(sql.ConnectionString);
        await db.ExecuteAsync("update dbo.tills set last_seen_at = dateadd(hour, -1, sysutcdatetime()) where store = 'S25'");
        var support = await SignInAsync("Support");

        var page = Regex.Replace(WebUtility.HtmlDecode(await support.GetStringAsync($"/support/stores/S25/day?day={today:yyyy-MM-dd}", Cancel)), @">\s+<",
            "><");

        Assert.Contains("Not heard from", page);
        Assert.Contains("<td>Matches</td>", page);
        Assert.Contains("<td>Total</td>", page);
        Assert.DoesNotContain("Not all sales are in", page);
    }

    [Fact]
    public async Task A_blocked_till_holds_up_only_nearby_days()
    {
        await sql.KeyAsync("S26", 1);
        await sql.Tills.SeenAsync("S26", 1, new TillStatus("1.0.0", 5, 0));
        await sql.Tills.BlockAsync("S26", 1, "test");
        await using var db = new SqlConnection(sql.ConnectionString);
        await db.ExecuteAsync("update dbo.tills set last_seen_at = dateadd(day, -3, sysutcdatetime()) where store = 'S26'");
        var support = await SignInAsync("Support");
        async Task<string> PageAsync(int daysAgo) => Regex.Replace(WebUtility.HtmlDecode(
            await support.GetStringAsync($"/support/stores/S26/day?day={UkTime.Today.AddDays(-daysAgo):yyyy-MM-dd}", Cancel)), @">\s+<", "><");

        Assert.Contains("<td>Total so far</td>", await PageAsync(2));
        Assert.Contains("<td>Total</td>", await PageAsync(1));
        Assert.Contains("<td>Total</td>", await PageAsync(0));
    }

    [Theory]
    [InlineData("2026-06-10T00:20:00", "2026-06-10T00:19:00")]
    [InlineData("2026-06-11T09:00:00", "2026-06-11T08:59:00")]
    [InlineData("2026-06-12T22:00:00", "2026-06-12T16:31:00")]
    public async Task The_demo_day_has_no_sales_in_the_future(string now, string lastSale)
    {
        await using var db = new SqlConnection(sql.ConnectionString);
        var script = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "demo.sql"), Cancel);
        var at = DateTime.Parse(now).AddHours(-1);
        await db.ExecuteAsync(script.Replace("sysutcdatetime() at", $"cast('{at:s}' as datetime2) at"));

        var (count, last) = await db.QuerySingleAsync<(int, DateTime)>(
            "select count(*), max(sold_at) from dbo.sales where store = '0116' and trading_day = @day", new { day = DateTime.Parse(now).Date });

        Assert.Equal(18, count);
        Assert.Equal(DateTime.Parse(lastSale).AddHours(-1), last);
        var sales = new CashRepository(sql.Db);
        var date = DateOnly.FromDateTime(DateTime.Parse(now));
        var cash = Assert.Single(await sales.DayAsync("0116", date, Cancel)).Cash;
        await sales.CountAsync("0116", date, 1, new CashCount(cash - 28, "Sam"));
        var totals = Assert.Single(await sales.DayAsync("0116", date, Cancel));
        Assert.Equal((-28m, false), (totals.Difference, totals.SoldSinceCount));
    }

    [Fact]
    public async Task A_till_with_a_wrong_clock_is_shown()
    {
        var report = new TillReport(sql.Db);
        async Task<string?> SendAsync(int till, object status)
        {
            using var api = await sql.TillClientAsync("S17", till);
            (await api.PutAsJsonAsync("tills/status", status, Cancel)).EnsureSuccessStatusCode();
            return (await report.TillAsync("S17", till))!.Problem;
        }
        object At(int minutes) => new { version = "1.0.0", waiting = 0, refused = 0, time = DateTimeOffset.UtcNow.AddMinutes(minutes) };

        Assert.Equal("Clock wrong", await SendAsync(1, At(10)));
        Assert.Equal("Clock wrong", await SendAsync(2, At(-10)));
        Assert.Null(await SendAsync(3, At(2)));
        Assert.Null(await SendAsync(4, new { version = "1.0.0", waiting = 0, refused = 0 }));
    }

    [Fact]
    public async Task The_till_page_counts_future_dated_sales()
    {
        using var api = await sql.TillClientAsync("S18");
        Sale Sale(int minutes) => new(Guid.NewGuid(), "S18", 1, UkTime.Today, DateTimeOffset.UtcNow.AddMinutes(minutes), PaymentMethod.Cash, 8m,
            [new SaleLine("1", "T-shirt", 1, 8m)]);
        await api.PostAsJsonAsync("sales", new[] { Sale(10), Sale(2), Sale(-60) }, Cancel);
        var unknown = Sale(10);
        await api.PostAsJsonAsync("sales", new[] { unknown.Refund(unknown.Lines[0], 1, PaymentMethod.Cash,
            unknown.SoldAt) with { TradingDay = unknown.TradingDay } }, Cancel);

        var page = WebUtility.HtmlDecode(await (await SignInAsync("Support")).GetStringAsync($"/support/tills/S18/1?day={UkTime.Today:yyyy-MM-dd}", Cancel));

        Assert.Contains("Dated more than 5 minutes after head office got them: 2.", page);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("")]
    public async Task A_day_that_makes_no_sense_shows_today(string day)
    {
        await sql.KeyAsync("S7", 1);
        Assert.Contains($"value=\"{UkTime.Today:yyyy-MM-dd}\"", await (await SignInAsync("Support")).GetStringAsync($"/support/tills/S7/1?day={day}", Cancel));
    }

    [Fact]
    public void Summer_times_are_an_hour_ahead() =>
        Assert.Equal(new DateTime(2026, 7, 1, 14, 12, 0), new DateTime(2026, 7, 1, 13, 12, 0).ToUk());

    [Fact]
    public async Task Tills_with_problems_come_first()
    {
        foreach (var (till, waiting, refused) in new[] { (1, 0, 1), (2, 99, 0), (3, 100, 0), (4, 0, 1) })
        {
            await sql.KeyAsync("S14", till);
            await sql.Tills.SeenAsync("S14", till, new TillStatus("1.0.0", waiting, refused));
        }
        await using var db = new SqlConnection(sql.ConnectionString);
        await db.ExecuteAsync("update dbo.tills set last_seen_at = dateadd(hour, -1, sysutcdatetime()) where store = 'S14' and till = 4");

        var tills = await new TillReport(sql.Db).TillsAsync("S14", Cancel);

        Assert.Equal([(4, "Not heard from"), (3, "Sales waiting"), (1, "Sales refused"), (2, null)], tills.Select(t => (t.Till, t.Problem)));
    }

    [Fact]
    public async Task A_cut_list_says_how_many_there_are()
    {
        await using var db = new SqlConnection(sql.ConnectionString);
        await db.ExecuteAsync("insert into dbo.tills (store, till) select top 101 'S15', row_number() over (order by object_id) from sys.all_objects");

        var page = await (await SignInAsync("Support")).GetStringAsync("/support?store=S15", Cancel);

        Assert.Contains("Showing 100 of 101.", page);
    }

    [Fact]
    public async Task An_admin_changes_the_staff_a_till_gets()
    {
        using var till = await sql.TillClientAsync("S8");
        var admin = await SignInAsync("Admin");

        var page = await (await SendFormAsync(admin, "/support/stores/S8/staff", "add", ("Form.Name", "Alex"),
            ("Form.Manager", "true"))).Content.ReadAsStringAsync(Cancel);

        var alex = Assert.Single((await till.GetFromJsonAsync<List<StaffMember>>("staff", Cancel))!);
        Assert.Equal((101, "Alex", true), (alex.Number, alex.Name, alex.Manager));
        Assert.True(Pin.Matches(PinShown().Match(page).Groups[1].Value, alex.PinHash));

        await SendFormAsync(admin, "/support/stores/S8/staff", "add", ("Form.Name", "Alex"), ("Form.Manager", "true"));
        // Sent again, it adds them again.
        Assert.Equal([101, 102], (await till.GetFromJsonAsync<List<StaffMember>>("staff", Cancel))!.Select(s => s.Number));
        await SendFormAsync(admin, "/support/stores/S8/staff", "remove", ("number", "102"));

        await SendFormAsync(await SignInAsync("Support"), "/support/stores/S8/staff", "remove", ("number", "101"));
        Assert.Single((await till.GetFromJsonAsync<List<StaffMember>>("staff", Cancel))!);
        await SendFormAsync(admin, "/support/stores/S8/staff", "remove", ("number", "101"));
        Assert.Empty((await till.GetFromJsonAsync<List<StaffMember>>("staff", Cancel))!);
    }

    [Fact]
    public async Task Staff_cannot_be_added_to_a_store_with_no_tills()
    {
        var admin = await SignInAsync("Admin");
        Assert.DoesNotContain("Staff in this store", await admin.GetStringAsync("/support?store=S13", Cancel));
        Assert.Contains("There are no tills in store S13.", await admin.GetStringAsync("/support/stores/S13/staff", Cancel));

        await SendFormAsync(admin, "/support/stores/S13/staff", "add", ("Form.Name", "Alex"));

        Assert.Empty(await new ShopStaffRepository(sql.Db).ListAsync("S13", Cancel));
    }

    [Fact]
    public async Task New_staff_never_share_or_reuse_numbers()
    {
        var staff = new ShopStaffRepository(sql.Db);
        var both = await Task.WhenAll(staff.AddAsync("S9", "Ann", false, "test"), staff.AddAsync("S9", "Bea", false, "test"));
        Assert.Equal([101, 102], both.Select(b => b.Number).Order());
        await staff.RemoveAsync("S9", 102, "test");
        Assert.Equal(103, (await staff.AddAsync("S9", "Cat", false, "test")).Number);
    }

    [GeneratedRegex("PIN <strong>([0-9]{6})</strong>")]
    private static partial Regex PinShown();

    [GeneratedRegex("name=\"__RequestVerificationToken\" value=\"([^\"]+)\"")]
    private static partial Regex Token();

    [GeneratedRegex("Code: <strong>([A-Z0-9]{10})</strong>")]
    private static partial Regex Code();
}
