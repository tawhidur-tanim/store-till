using System.Net;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.SqlClient;
using StoreTill.Api.Data;
using StoreTill.Api.Support;
using StoreTill.Core;

namespace StoreTill.Tests;

public partial class SupportTests
{
    private const string Shirt = "5000000000017", Jeans = "5000000000024";

    private static readonly Dictionary<string, HttpClient> SignedIn = [];

    private StockRepository Stock => new(sql.Db);

    // Only so many sign-ins a minute are allowed.
    private async Task<HttpClient> StaffAsync(string role) =>
        SignedIn.TryGetValue(role, out var browser) ? browser : SignedIn[role] = await SignInAsync(role);

    private static DateTime Ago(int minutes) => DateTime.UtcNow.AddMinutes(-minutes);

    private static Sale Sold(string store, int quantity, string barcode, DateTime at)
    {
        var soldAt = new DateTimeOffset(at, TimeSpan.Zero);
        return new(Guid.NewGuid(), store, 1, DateOnly.FromDateTime(at), soldAt, PaymentMethod.Cash,
            quantity * 8m, [new SaleLine(barcode, "Item", quantity, 8m)]);
    }

    private static async Task<string> TextAsync(HttpClient browser, string page) =>
        Regex.Replace(WebUtility.HtmlDecode(await browser.GetStringAsync(page, Cancel)), @"\s+", " ");

    [Fact]
    public async Task The_stock_page_lists_items_to_count_again_first()
    {
        await sql.KeyAsync("P1", 1);
        var support = await StaffAsync("Support");
        var page = await TextAsync(support, "/support/stores/P1/stock");
        Assert.Contains("Not counted yet", page);
        Assert.DoesNotContain("warn", page);

        await Stock.CountAsync(Guid.NewGuid(), "P1", [new(Shirt, 1, Ago(60)), new(Jeans, 7, Ago(60))], "Sam");
        await new SaleRepository(sql.Db).SaveSalesAsync([Sold("P1", 3, Shirt, Ago(30))]);

        page = await TextAsync(support, "/support/stores/P1/stock");
        Assert.Contains("<strong class=\"warn\">-2</strong>", page);
        Assert.Contains("Below zero", page);
        Assert.Contains(", Sam</td>", page);
        Assert.True(page.IndexOf("White T-shirt") < page.IndexOf("Ankle socks"));

        page = await TextAsync(support, "/support/stores/P1/stock?q=jeans");
        Assert.Contains("Slim jeans", page);
        Assert.DoesNotContain("White T-shirt", page);
        Assert.Contains("Slim jeans", await TextAsync(support, $"/support/stores/P1/stock?q={Jeans}"));
        Assert.Contains("No items match.", await TextAsync(support, "/support/stores/P1/stock?q=%25"));
        Assert.Contains("There are no tills in store P2.", await TextAsync(support, "/support/stores/P2/stock"));
        Assert.Contains("There is no such item", await TextAsync(support, "/support/stores/P1/stock/123"));
        page = await TextAsync(support, $"/support/stores/P1/stock/{Shirt}");
        Assert.Contains("-2</strong> on hand", page);
        Assert.Contains("Count it again: the number is below zero.", page);

        var menu = await support.GetAsync("/support/stock?store=P1", Cancel);
        Assert.Equal("/support/stores/P1/stock", menu.Headers.Location!.OriginalString.Replace("https://localhost", ""));
    }

    [Fact]
    public async Task An_items_history_ends_on_the_number_in_stock()
    {
        var sales = new SaleRepository(sql.Db);
        var refunds = new RefundRepository(sql.Db);
        var report = new StockReport(sql.Db, Stock);
        var history = new StockHistory(sql.Db);
        var today = UkTime.Today;
        for (var seed = 1; seed <= 8; seed++)
        {
            var random = new Random(seed);
            var store = $"H{seed}";
            DateTime Time() => Ago(random.Next(1, 45 * 24 * 60));
            var sold = new List<Sale>();
            var changes = new List<(DateTime At, int Quantity)>();
            var counts = new List<(DateTime At, int Quantity)>();
            for (var step = 0; step < 80; step++)
            {
                switch (random.Next(8))
                {
                    case 0:
                        counts.Add((Time(), random.Next(100)));
                        await Stock.CountAsync(Guid.NewGuid(), store, [new(Shirt, counts[^1].Quantity, counts[^1].At)], "Sam");
                        break;
                    case 1:
                        changes.Add((Time(), 1 + random.Next(20)));
                        await Stock.DeliverAsync(Guid.NewGuid(), store, $"{step}", changes[^1].At, [new(Shirt, changes[^1].Quantity)], "Sam");
                        break;
                    case 2 when sold.Count > 0:
                        var sale = sold[random.Next(sold.Count)];
                        var back = random.Next(2) == 0;
                        var at = Time();
                        var refund = sale.Refund(sale.Lines[0], 1, PaymentMethod.Cash, new DateTimeOffset(at, TimeSpan.Zero)) with { Restock = back };
                        if ((await refunds.SaveRefundAsync(refund)).Result == SaleResult.Stored && back)
                            changes.Add((at, 1));
                        break;
                    default:
                        sold.Add(Sold(store, 1 + random.Next(3), Shirt, Time()));
                        await sales.SaveSalesAsync([sold[^1]]);
                        changes.Add((sold[^1].SoldAt.UtcDateTime, -sold[^1].Lines[0].Quantity));
                        break;
                }
            }

            var days = await history.DaysAsync(store, Shirt, today, TestContext.Current.CancellationToken);

            Assert.Equal(StockHistory.Days, days.Count);
            var kept = Assert.Single(await report.ItemsAsync(store, [Shirt], TestContext.Current.CancellationToken)).OnHand;
            Assert.Equal(kept, days[0].OnHand);
            foreach (var day in days)
            {
                bool ByThen(DateTime at) => DateOnly.FromDateTime(at.ToUk()) <= day.Day;
                var last = counts.Where(c => ByThen(c.At)).OrderBy(c => c.At).Cast<(DateTime At, int Quantity)?>().LastOrDefault();
                long? expected = last is not { } count ? null : count.Quantity + changes.Where(c => c.At > count.At && ByThen(c.At)).Sum(c => c.Quantity);
                Assert.Equal((seed, day.Day, expected), (seed, day.Day, day.OnHand));
            }
        }
    }

    private static (string, string)[] Form(string save, DateTime at, Guid? id = null, string lines = "", params (string, string)[] more) =>
        [("form", $"{id ?? Guid.NewGuid()}"), ("at", at.ToUk().ToString("yyyy-MM-dd'T'HH:mm")), ("lines", lines), ("q", ""), ("do", save), .. more];

    private static async Task<string> SentAsync(HttpClient browser, string page, string form, params (string, string)[] fields)
    {
        var answer = await SendFormAsync(browser, page, form, fields);
        return answer.StatusCode == HttpStatusCode.Redirect
            ? answer.Headers.Location!.OriginalString.Replace("https://localhost", "")
            : Regex.Replace(WebUtility.HtmlDecode(await answer.Content.ReadAsStringAsync(Cancel)), @"\s+", " ");
    }

    private async Task<long?> OnHandAsync(string store, string barcode) =>
        Assert.Single(await new StockReport(sql.Db, Stock).ItemsAsync(store, [barcode])).OnHand;

    [Fact]
    public async Task An_admin_counts_and_it_is_recorded_who_did()
    {
        await sql.KeyAsync("P3", 1);
        var admin = await StaffAsync("Admin");
        const string page = "/support/stores/P3/stock/count";
        var id = Guid.NewGuid();
        var count = Form("save", Ago(10), id, $"{Jeans}, 7\n\n", ($"n_{Shirt}", "12"), ("n_5000000000031", ""));

        Assert.Equal("/support/stores/P3/stock?counted=2&after=0", await SentAsync(admin, page, "count", count));
        Assert.Equal((12, 7), (await OnHandAsync("P3", Shirt), await OnHandAsync("P3", Jeans)));
        Assert.Null(await OnHandAsync("P3", "5000000000031"));
        Assert.Contains("Saved the count of 2 items.", await TextAsync(admin, "/support/stores/P3/stock?counted=2"));

        await new SaleRepository(sql.Db).SaveSalesAsync([Sold("P3", 2, Shirt, DateTime.UtcNow)]);
        Assert.Equal("/support/stores/P3/stock?already=1", await SentAsync(admin, page, "count", count));
        Assert.Equal(10, await OnHandAsync("P3", Shirt));
        var row = Assert.Single(await new StockReport(sql.Db, Stock).ItemsAsync("P3", [Shirt], TestContext.Current.CancellationToken));
        Assert.StartsWith("Admin", row.CountedBy);
    }

    [Fact]
    public async Task A_bad_count_saves_nothing_and_stays_typed()
    {
        await sql.KeyAsync("P4", 1);
        var admin = await StaffAsync("Admin");
        const string page = "/support/stores/P4/stock/count";

        var answer = await SentAsync(admin, page, "count",
            Form("save", DateTime.UtcNow.AddHours(2), lines: $"{Jeans}, -1\n123, 4\n{Shirt}, 5", more: ($"n_{Shirt}", "100001")));

        Assert.Contains("Nothing was saved.", answer);
        Assert.Contains("That time hasn't happened yet.", answer);
        Assert.Contains($"Barcode {Shirt}: give a whole number from 0 to 100,000.", answer);
        Assert.Contains("Line 1: give a whole number", answer);
        Assert.Contains("Line 2: there is no item with that barcode.", answer);
        Assert.Contains("value=\"100001\"", answer);
        Assert.Contains("123, 4", answer);
        Assert.Null(await OnHandAsync("P4", Shirt));

        Assert.Contains("Line 1: White T-shirt is entered twice.",
            await SentAsync(admin, page, "count", Form("save", Ago(1), lines: $"{Shirt}, 5", more: ($"n_{Shirt}", "5"))));
        Assert.Contains("Type a number for at least one item.", await SentAsync(admin, page, "count", Form("save", Ago(1))));
        Assert.Contains("from 2020 on", await SentAsync(admin, page, "count",
            Form("save", new DateTime(2019, 6, 1, 12, 0, 0, DateTimeKind.Utc), lines: $"{Shirt}, 5")));
        Assert.Contains("At most 500 items", await SentAsync(admin, page, "count",
            Form("save", Ago(1), lines: string.Join("\n", Enumerable.Repeat($"{Shirt}, 1", 501)))));

        answer = await SentAsync(admin, page, "count", [("form", $"{Guid.NewGuid()}"), ("at", "x"), ("lines", ""), ("q", "scarf"), ("do", "find"),
            ($"n_{Shirt}", "3")]);
        Assert.Contains("Wool scarf", answer);
        Assert.Contains("value=\"3\"", answer);
        Assert.DoesNotContain("Nothing was saved.", answer);
        Assert.Null(await OnHandAsync("P4", Shirt));
    }

    [Fact]
    public async Task Counting_in_a_busy_shop_says_save_again()
    {
        await sql.KeyAsync("P8", 1);
        var admin = await StaffAsync("Admin");
        const string page = "/support/stores/P8/stock/count";
        Assert.Matches(@"name=""at"" value=""[\d-]+T\d\d:\d\d:\d\d"" min=""[^""]+"" step=""1""", await TextAsync(admin, page));

        await using var db = new SqlConnection(sql.ConnectionString);
        await db.OpenAsync(Cancel);
        await using var other = await db.BeginTransactionAsync(Cancel);
        await db.ExecuteAsync("exec sp_getapplock @Resource = 'store-P8', @LockMode = 'Exclusive'", transaction: other);

        var answer = await SentAsync(admin, page, "count", Form("save", Ago(1), lines: $"{Shirt}, 5"));

        Assert.Contains("The shop is busy. Press Save again.", answer);
        Assert.Contains($"{Shirt}, 5", answer);
    }

    [Fact]
    public async Task An_address_with_no_page_says_so_once_signed_in()
    {
        var support = await StaffAsync("Support");
        foreach (var address in new[] { "/support/stores/0116", "/support/tills/x/y", "/support/nothing" })
        {
            var answer = await support.GetAsync(address, Cancel);
            Assert.Equal(HttpStatusCode.NotFound, answer.StatusCode);
            Assert.Contains("There is no page here.", await answer.Content.ReadAsStringAsync(Cancel));

            answer = await sql.Browser().GetAsync(address, Cancel);
            Assert.Equal((HttpStatusCode.Redirect, "/support/login"), (answer.StatusCode, answer.Headers.Location!.AbsolutePath));
        }

        foreach (var address in new[] { "/nothing", "/supporting" })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await support.GetAsync(address, Cancel)).StatusCode);
            var answer = await sql.Client().GetAsync(address, Cancel);
            Assert.Equal((HttpStatusCode.Unauthorized, "application/problem+json"), (answer.StatusCode, answer.Content.Headers.ContentType?.MediaType));
            Assert.Equal(HttpStatusCode.NotFound, (await (await sql.TillClientAsync("P10")).GetAsync(address, Cancel)).StatusCode);
        }
    }

    [Theory]
    [InlineData("count")]
    [InlineData("delivery")]
    public async Task Support_is_told_only_an_admin_can_do_this(string page)
    {
        await sql.KeyAsync("P11", 1);
        var support = await StaffAsync("Support");

        var sent = await support.GetAsync($"/support/stores/P11/stock/{page}", Cancel);
        Assert.Equal("/support/admin-only", sent.Headers.Location!.AbsolutePath);
        var answer = await support.GetAsync(sent.Headers.Location, Cancel);

        Assert.Equal(HttpStatusCode.Forbidden, answer.StatusCode);
        var html = await answer.Content.ReadAsStringAsync(Cancel);
        Assert.Contains("Only an admin can do this.", html);
        Assert.Contains("Sign out", html);
    }

    [Fact]
    public async Task An_account_with_no_role_does_not_loop()
    {
        var name = $"nobody{Guid.NewGuid():N}";
        var password = await sql.AddAccountAsync(name, "Support");
        await using var db = new SqlConnection(sql.ConnectionString);
        await db.ExecuteAsync("delete r from dbo.AspNetUserRoles as r join dbo.AspNetUsers as u on u.Id = r.UserId where u.UserName = @name", new { name });
        var browser = sql.Browser();
        await SendFormAsync(browser, "/support/login", "sign-in", ("Form.Name", name), ("Form.Password", password));

        var sent = await browser.GetAsync("/support", Cancel);
        var answer = await browser.GetAsync(sent.Headers.Location, Cancel);

        Assert.Equal(HttpStatusCode.Forbidden, answer.StatusCode);
        Assert.Contains("Only an admin can do this.", await answer.Content.ReadAsStringAsync(Cancel));
    }

    // 01:30 happened twice on 25 October 2026.
    [Theory]
    [InlineData("2026-10-25T00:45:00", "2026-10-25T00:30:00")]
    [InlineData("2026-10-25T03:00:00", "2026-10-25T01:30:00")]
    public void The_repeated_hour_is_not_in_the_future(string now, string utc)
    {
        var (at, problem) = StockForm.Time("2026-10-25T01:30", DateTime.Parse(now));

        Assert.Equal((DateTime.Parse(utc), null), (at, problem));
    }

    [Fact]
    public async Task Support_cannot_count()
    {
        await sql.KeyAsync("P5", 1);
        var support = await StaffAsync("Support");

        Assert.Equal(HttpStatusCode.Redirect, (await support.GetAsync("/support/stores/P5/stock/count", Cancel)).StatusCode);
        var answer = await support.PostAsync("/support/stores/P5/stock/count",
            new FormUrlEncodedContent(Form("save", Ago(1), lines: $"{Shirt}, 5").Append(("_handler", "count")).Select(f =>
                KeyValuePair.Create(f.Item1, f.Item2))), Cancel);
        Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        Assert.Null(await OnHandAsync("P5", Shirt));
        Assert.DoesNotContain("stock/count", await TextAsync(support, "/support/stores/P5/stock"));
    }

    [Fact]
    public async Task A_delivery_note_is_booked_once_and_says_who_did()
    {
        await sql.KeyAsync("P6", 1);
        var admin = await StaffAsync("Admin");
        const string page = "/support/stores/P6/stock/delivery";
        await Stock.CountAsync(Guid.NewGuid(), "P6", [new(Shirt, 10, Ago(60))], "Sam");
        var id = Guid.NewGuid();
        var delivery = Form("save", Ago(10), id, $"{Shirt}, 24", ("note", "DN 77"));

        Assert.Equal("/support/stores/P6/stock?delivered=1&after=0", await SentAsync(admin, page, "delivery", delivery));
        Assert.Equal(34, await OnHandAsync("P6", Shirt));
        Assert.Equal("/support/stores/P6/stock?already=1", await SentAsync(admin, page, "delivery", delivery));

        var answer = await SentAsync(admin, page, "delivery", Form("save", Ago(5), lines: $"{Shirt}, 24", more: ("note", "DN 77")));
        Assert.Matches(@"Delivery note DN 77 was already booked in on \d+ \w+ \d{4} at \d\d:\d\d by Admin", answer);
        Assert.Contains($"{Shirt}, 24", answer);
        Assert.Equal(34, await OnHandAsync("P6", Shirt));

        answer = await SentAsync(admin, page, "delivery", Form("save", Ago(5), lines: $"{Shirt}, 0", more: ("note", " ")));
        Assert.Contains("Give the delivery note number", answer);
        Assert.Contains("give a whole number from 1 to 100,000.", answer);

        var support = await StaffAsync("Support");
        Assert.Equal(HttpStatusCode.Redirect, (await support.GetAsync(page, Cancel)).StatusCode);
    }

    [Fact]
    public async Task A_count_older_than_the_last_one_says_so()
    {
        await sql.KeyAsync("P10", 1);
        var admin = await StaffAsync("Admin");
        const string page = "/support/stores/P10/stock/count";
        await Stock.CountAsync(Guid.NewGuid(), "P10", [new(Shirt, 10, Ago(1))], "Sam");

        var next = await SentAsync(admin, page, "count", Form("save", Ago(60), lines: $"{Shirt}, 5\n{Jeans}, 5"));

        Assert.Equal("/support/stores/P10/stock?counted=2&after=1", next);
        var text = await TextAsync(admin, next);
        Assert.Contains("Saved the count of 2 items.", text);
        Assert.Contains("1 item has a newer count, so its number stays the same.", text);
        var none = await TextAsync(admin, "/support/stores/P10/stock?counted=1&after=1");
        Assert.DoesNotContain("Saved the count", none);
    }

    [Fact]
    public async Task A_delivery_lists_items_counted_since()
    {
        await sql.KeyAsync("P9", 1);
        var admin = await StaffAsync("Admin");
        const string page = "/support/stores/P9/stock/delivery";
        Assert.Contains("step=\"1\"", await TextAsync(admin, page));
        await Stock.CountAsync(Guid.NewGuid(), "P9", [new(Shirt, 10, Ago(60)), new(Jeans, 10, Ago(1))], "Sam");

        var next = await SentAsync(admin, page, "delivery", Form("save", Ago(10), lines: $"{Shirt}, 5\n{Jeans}, 5", more: ("note", "DN 1")));

        Assert.Equal("/support/stores/P9/stock?delivered=2&after=1", next);
        Assert.Contains("1 item was counted after it arrived, so its number stays the same.", await TextAsync(admin, next));
        Assert.Equal((15, 10), (await OnHandAsync("P9", Shirt), await OnHandAsync("P9", Jeans)));

        await using var db = new SqlConnection(sql.ConnectionString);
        await db.OpenAsync(Cancel);
        await using var other = await db.BeginTransactionAsync(Cancel);
        await db.ExecuteAsync("exec sp_getapplock @Resource = 'store-P9', @LockMode = 'Exclusive'", transaction: other);
        var answer = await SentAsync(admin, page, "delivery", Form("save", Ago(1), lines: $"{Shirt}, 5", more: ("note", "DN 2")));
        Assert.Contains("The shop is busy. Press Book in again.", answer);
        Assert.Contains("value=\"DN 2\"", answer);
    }

    [Fact]
    public async Task Low_stock_is_worked_out_from_the_last_28_days()
    {
        await sql.KeyAsync("P7", 1);
        var support = await StaffAsync("Support");
        const string scarf = "5000000000031", socks = "5000000000048", towel = "5000000000055";
        await Stock.CountAsync(Guid.NewGuid(), "P7",
            [new(Shirt, 100, Ago(10)), new(Jeans, 100, Ago(10)), new(scarf, 100, Ago(10)), new(socks, 100, Ago(10))], "Sam");
        var today = UkTime.Today;
        await using var db = new SqlConnection(sql.ConnectionString);
        await db.ExecuteAsync("""
            update dbo.stock set quantity = 7 where store = 'P7' and barcode = @Shirt;
            update dbo.stock set quantity = -2 where store = 'P7' and barcode = @Jeans;
            insert into dbo.daily_items (store, trading_day, barcode, quantity, amount)
            values ('P7', cast(@today as date), @Shirt, 30, 0), ('P7', cast(@first as date), @Shirt, 26, 0),
                   ('P7', cast(@before as date), @Shirt, 900, 0), ('P7', cast(@today as date), @Jeans, 1, 0),
                   ('P7', cast(@today as date), @scarf, 56, 0), ('P7', cast(@today as date), @socks, -3, 0),
                   ('P7', cast(@today as date), @towel, 56, 0);
            """, new
        {
            Shirt, Jeans, scarf, socks, towel, today = today.ToDateTime(default),
            first = today.AddDays(-27).ToDateTime(default), before = today.AddDays(-28).ToDateTime(default)
        });

        var low = await new StockReport(sql.Db, Stock).LowAsync("P7", today, TestContext.Current.CancellationToken);

        Assert.Equal([(Jeans, -2L, 0m, 1L), (Shirt, 7L, 3.5m, 21L)], low.Select(i => (i.Barcode, i.OnHand, i.DaysLeft, i.Order)));
        var page = await TextAsync(support, "/support/stores/P7/stock/low");
        Assert.Contains("simple average", page);
        Assert.Contains("<strong>21</strong>", page);
    }

    [Theory]
    [InlineData("2026-03-29T01:30", "That time was skipped when the clocks went forward.")]
    [InlineData("2026-03-29T02:30", null)]
    [InlineData("yesterday", "Give the date and time, from 2020 on.")]
    public void A_typed_time_is_uk_time(string typed, string? problem) => Assert.Equal(problem, StockForm.Time(typed).Problem);
}
