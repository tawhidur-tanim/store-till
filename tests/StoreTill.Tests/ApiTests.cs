using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using StoreTill.Core;

namespace StoreTill.Tests;

public class ApiTests(SqlServer sql)
{
    private static readonly DateOnly Day = new(2026, 12, 24);
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // Sold on the day, at this time of day.
    private static Sale NewSale(string store, PaymentMethod payment = PaymentMethod.Cash, decimal price = 8m, int till = 1) =>
        new(Guid.NewGuid(), store, till, Day, new DateTimeOffset(Day.ToDateTime(TimeOnly.FromDateTime(DateTime.UtcNow)), TimeSpan.Zero), payment, price, [new SaleLine("5000000000017", "White T-shirt", 1, price)]);

    private async Task<List<SaleReply>> SendAllAsync(params Sale[] sales)
    {
        using var api = await sql.TillClientAsync(sales[0].Store, sales[0].Till);
        var response = await api.PostAsJsonAsync("sales", sales, Cancel);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<List<SaleReply>>(SqlServer.Json, Cancel))!;
    }

    private async Task<SaleResult> SendAsync(Sale sale) => Assert.Single(await SendAllAsync(sale)).Result;

    [Fact]
    public async Task Every_call_a_till_makes_is_described()
    {
        await using var app = sql.In("Development");

        var document = await app.CreateClient().GetFromJsonAsync<JsonElement>("openapi/v1.json", Cancel);

        var calls = document.GetProperty("paths").EnumerateObject()
            .SelectMany(path => path.Value.EnumerateObject().Select(method => $"{method.Name} {path.Name}")).ToList();
        string[] tillCalls = ["get /health", "post /tills/enrol", "put /tills/status", "get /products", "get /staff", "post /sales",
            "get /banking/{day}", "put /banking/{day}", "get /banking/{day}/clues"];
        Assert.Equal(tillCalls.Order(), calls.Order());
        Assert.Contains("till's key", document.GetProperty("info").GetProperty("description").GetString());
    }

    [Fact]
    public async Task The_description_is_not_served_in_production()
    {
        await using var app = sql.In("Production");
        var till = app.CreateClient();
        var key = await sql.KeyAsync("T90", 1);
        till.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Till", $"{key.Id}.{key.Key}");

        Assert.Equal(HttpStatusCode.NotFound, (await till.GetAsync("openapi/v1.json", Cancel)).StatusCode);
    }

    [Fact]
    public async Task A_read_stops_when_the_till_gives_up_and_nothing_is_logged_as_an_error()
    {
        var errors = new Errors();
        var finished = new TaskCompletionSource<int>();
        await using var app = sql.With(host => host
            .ConfigureLogging(logging => logging.AddProvider(errors))
            .ConfigureServices(services => services.AddSingleton<IStartupFilter>(new Finished(finished))));
        var till = app.CreateClient();
        var key = await sql.KeyAsync("T91", 1);
        till.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Till", $"{key.Id}.{key.Key}");
        // Holds the staff list, so the read is still waiting when the till gives up.
        await using var db = new SqlConnection(sql.ConnectionString);
        await db.OpenAsync(Cancel);
        await using var held = await db.BeginTransactionAsync(Cancel);
        await db.ExecuteAsync("alter table dbo.shop_staff rebuild", transaction: held);

        using var givingUp = new CancellationTokenSource();
        var reading = till.GetAsync("staff", givingUp.Token);
        await db.UntilBlockingAsync(held);
        await givingUp.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);

        Assert.Equal(StatusCodes.Status499ClientClosedRequest, await finished.Task.WaitAsync(TimeSpan.FromSeconds(10), Cancel));
        Assert.Empty(errors.Lines);
    }

    /// <summary>Says how a request ended.</summary>
    private sealed class Finished(TaskCompletionSource<int> status) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, rest) =>
            {
                await rest(context);
                status.TrySetResult(context.Response.StatusCode);
            });
            next(app);
        };
    }

    private sealed class Errors : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string name) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Error;

        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? problem, Func<TState, Exception?, string> text)
        {
            if (IsEnabled(level))
                Lines.Enqueue($"{text(state, problem)} {problem}");
        }

        public void Dispose() { }
    }

    private async Task<TillTotals> TotalsAsync(string store) =>
        Assert.Single((await (await sql.TillClientAsync(store)).GetFromJsonAsync<List<TillTotals>>("banking/2026-12-24", Cancel))!);

    private async Task CountAsync(string store, int till, decimal counted) =>
        (await (await sql.TillClientAsync(store, till)).PutAsJsonAsync("banking/2026-12-24", new CashCount(counted, "Sam"), Cancel)).EnsureSuccessStatusCode();

    [Fact]
    public async Task The_same_sale_sent_twice_is_stored_once()
    {
        var sale = NewSale("A1");

        Assert.Equal(SaleResult.Stored, await SendAsync(sale));
        Assert.Equal(SaleResult.AlreadyStored, await SendAsync(sale));

        Assert.Equal(new TillTotals(1, 1, 8m, 0m, null, null), await TotalsAsync("A1"));
    }

    [Fact]
    public async Task Twenty_copies_arriving_together_are_stored_once()
    {
        var sale = NewSale("A2");

        var replies = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => SendAsync(sale)));

        Assert.Single(replies, SaleResult.Stored);
        Assert.Equal(19, replies.Count(r => r == SaleResult.AlreadyStored));
        await using var db = new SqlConnection(sql.ConnectionString);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("select count(*) from dbo.sale_lines where sale_id = @Id", new { sale.Id }));
    }

    [Fact]
    public async Task Batches_still_arriving_do_not_hold_up_the_rest()
    {
        var slow = Enumerable.Range(0, 16).Select(_ => new SlowBatch()).ToList();
        using var other = await sql.TillClientAsync("A20");
        var held = slow.Select(batch => other.PostAsync("sales", batch, Cancel)).ToList();
        await Task.WhenAll(slow.Select(b => b.Started.Task));
        await Task.Delay(500, Cancel);
        try
        {
            Assert.Equal(SaleResult.Stored, await SendAsync(NewSale("A21")).WaitAsync(TimeSpan.FromSeconds(10), Cancel));
        }
        finally
        {
            slow.ForEach(b => b.Finish.SetResult());
            await Task.WhenAll(held);
        }
    }

    [Fact]
    public async Task One_till_cannot_take_all_the_places()
    {
        await using var app = sql.With("UploadsPerTill", "4");
        using var one = app.CreateDefaultClient();
        using var two = app.CreateDefaultClient();
        SqlServer.Use(one, await sql.KeyAsync("A24", 1));
        SqlServer.Use(two, await sql.KeyAsync("A24", 2));
        var slow = Enumerable.Range(0, 4).Select(_ => new SlowBatch()).ToList();
        var held = slow.Select(batch => one.PostAsync("sales", batch, Cancel)).ToList();
        try
        {
            await Task.WhenAll(slow.Select(b => b.Started.Task));
            await Task.Delay(500, Cancel);

            var fifth = await one.PostAsJsonAsync("sales", new[] { NewSale("A24") }, Cancel);
            var other = await two.PostAsJsonAsync("sales", new[] { NewSale("A24", till: 2) }, Cancel);

            Assert.Equal(HttpStatusCode.ServiceUnavailable, fifth.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(2), fifth.Headers.RetryAfter!.Delta);
            Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        }
        finally
        {
            slow.ForEach(b => b.Finish.SetResult());
            await Task.WhenAll(held);
        }
    }

    [Fact]
    public async Task One_bad_sale_does_not_hold_up_the_rest_of_the_batch()
    {
        var good = NewSale("A11");
        var bad = NewSale("A11") with { Total = 7m };
        var refund = good.Refund(good.Lines[0], 1, PaymentMethod.Cash, good.SoldAt) with { TradingDay = Day };

        var replies = (await SendAllAsync(refund, bad, good)).ToDictionary(r => r.Id, r => r.Result);

        Assert.Equal((SaleResult.Stored, SaleResult.Invalid, SaleResult.Stored), (replies[good.Id], replies[bad.Id], replies[refund.Id]));
        Assert.Equal(new TillTotals(1, 1, 0m, 0m, null, null), await TotalsAsync("A11"));
    }

    [Fact]
    public async Task Batches_that_overlap_and_arrive_together_store_each_sale_once()
    {
        var sales = Enumerable.Range(0, 300).Select(_ => NewSale("A12")).ToArray();

        var replies = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => SendAllAsync(sales[(i * 10)..(i * 10 + 200)])));

        Assert.All(replies.SelectMany(r => r), r => Assert.True(r.IsKept));
        Assert.Equal(290, replies.SelectMany(r => r).Count(r => r.Result == SaleResult.Stored));
        Assert.Equal(290 * 8m, (await TotalsAsync("A12")).Cash);
    }

    [Fact]
    public async Task A_different_sale_with_a_used_id_is_refused()
    {
        var sale = NewSale("A3");
        await SendAsync(sale);

        Assert.Equal(SaleResult.DifferentSale, await SendAsync(NewSale("A3", price: 9m) with { Id = sale.Id }));
        Assert.Equal(8m, (await TotalsAsync("A3")).Cash);
    }

    [Fact]
    public async Task A_total_that_does_not_match_its_items_is_refused() =>
        Assert.Equal(SaleResult.Invalid, await SendAsync(NewSale("A4") with { Total = 7m }));

    [Fact]
    public async Task Banking_compares_the_count_with_cash_sales_only()
    {
        await SendAsync(NewSale("A5"));
        await SendAsync(NewSale("A5", price: 14.50m));
        await SendAsync(NewSale("A5", PaymentMethod.Card, 28m));

        await CountAsync("A5", 1, 20m);
        await CountAsync("A5", 1, 22m);

        var totals = await TotalsAsync("A5");
        Assert.Equal(new TillTotals(1, 3, 22.50m, 28m, 22m, "Sam"), totals);
        Assert.Equal(-0.50m, totals.Difference);
    }

    [Fact]
    public async Task A_till_that_sold_nothing_can_still_be_counted()
    {
        await CountAsync("A6", 3, 5m);

        Assert.Equal(new TillTotals(3, 0, 0m, 0m, 5m, "Sam"), await TotalsAsync("A6"));
    }

    [Fact]
    public async Task A_refund_comes_off_the_totals_and_can_be_sent_twice()
    {
        var sale = NewSale("A7");
        var refund = sale.Refund(sale.Lines[0], 1, PaymentMethod.Cash, sale.SoldAt) with { TradingDay = Day };
        await SendAsync(sale);

        Assert.Equal(SaleResult.Stored, await SendAsync(refund));
        Assert.Equal(SaleResult.AlreadyStored, await SendAsync(refund));

        Assert.Equal(new TillTotals(1, 1, 0m, 0m, null, null), await TotalsAsync("A7"));
    }

    [Fact]
    public async Task Ten_refunds_of_one_item_arriving_together_are_accepted_once_and_all_count_in_the_cash()
    {
        var sale = NewSale("A8");
        await SendAsync(sale);

        var replies = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ =>
            SendAsync(sale.Refund(sale.Lines[0], 1, PaymentMethod.Cash, sale.SoldAt) with { TradingDay = Day })));

        Assert.Single(replies, SaleResult.Stored);
        Assert.Equal(9, replies.Count(r => r == SaleResult.KeptAsException));
        Assert.Equal(-72m, (await TotalsAsync("A8")).Cash);
    }

    [Fact]
    public async Task Refunds_from_many_stores_at_once_do_not_block_each_other()
    {
        var sales = Enumerable.Range(1, 40).Select(i => NewSale($"M{i}")).ToList();
        await Task.WhenAll(sales.Select(SendAsync));

        // Two copies of each refund, so half are resends.
        var refunds = sales.Select(s => s.Refund(s.Lines[0], 1, PaymentMethod.Cash, DateTimeOffset.UtcNow)).ToList();
        var replies = await Task.WhenAll(refunds.Concat(refunds).Select(SendAsync));

        Assert.Equal(40, replies.Count(r => r == SaleResult.Stored));
        Assert.Equal(40, replies.Count(r => r == SaleResult.AlreadyStored));
    }

    [Fact]
    public async Task A_refund_that_arrives_before_its_sale_counts_once()
    {
        var sale = NewSale("A9");
        var refund = sale.Refund(sale.Lines[0], 1, PaymentMethod.Cash, sale.SoldAt) with { TradingDay = Day };

        Assert.Equal(SaleResult.KeptAsException, await SendAsync(refund));
        Assert.Equal(SaleResult.KeptAsException, await SendAsync(refund));
        Assert.Equal(SaleResult.DifferentSale, await SendAsync(refund with { Till = 2 }));

        await SendAsync(sale);
        Assert.Equal(SaleResult.Stored, await SendAsync(refund));
        Assert.Equal(SaleResult.AlreadyStored, await SendAsync(refund));
        Assert.Equal(0m, (await TotalsAsync("A9")).Cash);
    }

    [Fact]
    public async Task A_refund_for_a_busy_store_is_told_to_try_again()
    {
        var sale = NewSale("A23");
        await SendAsync(sale);
        var refund = sale.Refund(sale.Lines[0], 1, PaymentMethod.Cash, sale.SoldAt) with { TradingDay = Day };
        using var api = await sql.TillClientAsync("A23");
        await using var db = new SqlConnection(sql.ConnectionString);
        await db.OpenAsync(Cancel);
        await using (var hold = await db.BeginTransactionAsync(Cancel))
        {
            await db.ExecuteAsync("exec sp_getapplock @Resource = 'store-A23', @LockMode = 'Exclusive'", transaction: hold);

            var reply = await api.PostAsJsonAsync("sales", new[] { refund }, Cancel);

            Assert.Equal(HttpStatusCode.ServiceUnavailable, reply.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(2), reply.Headers.RetryAfter!.Delta);
        }

        Assert.Equal(SaleResult.Stored, await SendAsync(refund));
    }

    [Fact]
    public async Task A_refund_from_another_store_is_kept_as_an_exception_and_shown_as_a_clue()
    {
        var sale = NewSale("A15");
        await SendAsync(sale);
        var refund = sale.Refund(sale.Lines[0], 1, PaymentMethod.Cash, sale.SoldAt) with { Store = "B15", TradingDay = Day };
        Assert.Equal(SaleResult.KeptAsException, await SendAsync(refund));

        // It went back to a card, so no cash left the till.
        await CountAsync("B15", 1, 0m);
        var clue = Assert.Single((await (await sql.TillClientAsync("B15")).GetFromJsonAsync<List<CashClue>>("banking/2026-12-24/clues", SqlServer.Json, Cancel))!);
        Assert.Equal((ClueKind.CashShouldBeCard, -8m), (clue.Kind, clue.Amount));
    }

    [Fact]
    public async Task A_refund_keeps_its_time_to_the_millisecond()
    {
        var sale = NewSale("A17");
        await SendAsync(sale);
        var at = new DateTimeOffset(2026, 12, 24, 12, 0, 0, 518, TimeSpan.Zero);
        await SendAsync(sale.Refund(sale.Lines[0], 1, PaymentMethod.Cash, at));

        await using var db = new SqlConnection(sql.ConnectionString);
        Assert.Equal(at.UtcDateTime, await db.ExecuteScalarAsync<DateTime>("select sold_at from dbo.sales where refund_of = @Id", new { sale.Id }));
    }

    [Fact]
    public async Task A_very_old_day_is_just_empty() =>
        Assert.Empty((await (await sql.TillClientAsync("A16")).GetFromJsonAsync<List<TillTotals>>("banking/1700-01-01", Cancel))!);

    [Theory]
    [InlineData("payment")]
    [InlineData("till")]
    [InlineData("soldAt")]
    public async Task A_sale_with_a_field_missing_is_refused(string field)
    {
        var sale = JsonSerializer.SerializeToNode(NewSale("A13"), SqlServer.Json)!.AsObject();
        sale.Remove(field);
        Assert.Equal(HttpStatusCode.BadRequest, (await (await sql.TillClientAsync("A13")).PostAsJsonAsync("sales", new[] { sale }, Cancel)).StatusCode);
    }

    [Fact]
    public async Task A_date_far_in_the_past_is_refused()
    {
        Assert.Equal(SaleResult.Invalid, await SendAsync(NewSale("A14") with { TradingDay = new DateOnly(1700, 1, 1) }));
        // A day either side is as far as a time zone can move it.
        var sale = NewSale("A14");
        Assert.Equal(SaleResult.Stored, await SendAsync(sale with { Id = Guid.NewGuid(), TradingDay = Day.AddDays(1) }));
        Assert.Equal(SaleResult.Invalid, await SendAsync(sale with { TradingDay = Day.AddDays(2) }));
        Assert.Equal(SaleResult.Invalid, await SendAsync(sale with { TradingDay = Day.AddDays(-2) }));
        Assert.Equal(SaleResult.Invalid, await SendAsync(NewSale("A14") with { SoldAt = default }));
    }

    [Fact]
    public async Task Negative_quantities_are_only_for_refunds()
    {
        var sale = NewSale("A10");
        Assert.Equal(SaleResult.Invalid,
            await SendAsync(sale with { Total = -8m, Lines = [sale.Lines[0] with { Quantity = -1 }] }));
    }
}

// A batch that starts to arrive and then stops, as on a very slow line.
internal sealed class SlowBatch : HttpContent
{
    public TaskCompletionSource Started { get; } = new();
    public TaskCompletionSource Finish { get; } = new();

    public SlowBatch() => Headers.ContentType = new("application/json");

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
    {
        await stream.WriteAsync("["u8.ToArray());
        await stream.FlushAsync();
        Started.SetResult();
        await Finish.Task;
        await stream.WriteAsync("]"u8.ToArray());
    }

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }
}
