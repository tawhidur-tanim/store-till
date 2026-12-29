using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using StoreTill.Api;
using StoreTill.Api.Data;
using StoreTill.Api.Support;
using StoreTill.Core;

namespace StoreTill.Tests;

/// <summary>Tests that would get in the way of the others, so they run by themselves.</summary>
[CollectionDefinition(DisableParallelization = true)]
public class Alone;

[Collection(typeof(Alone))]
public class AloneTests(SqlServer sql)
{
    [Fact]
    public async Task The_stock_list_comes_in_pages()
    {
        await using var db = new SqlConnection(sql.ConnectionString);
        await db.ExecuteAsync("insert into dbo.products (barcode, name, price) values (@barcode, @name, 1)",
            Enumerable.Range(10, 60).Select(i => new { barcode = $"77{i}", name = $"Paged {i}" }));
        try
        {
            var report = new StockReport(sql.Db, new StockStore(sql.Db));

            var (first, total) = await report.PageAsync("PAGES", "Paged", 1, Cancel);
            var (second, _) = await report.PageAsync("PAGES", "Paged", 2, Cancel);

            Assert.Equal((60, 50, 10), (total, first.Count, second.Count));
            Assert.Equal("Paged 60", second[0].Item.Name);
        }
        finally
        {
            await db.ExecuteAsync("delete from dbo.products where barcode like '77%'");
        }
    }

    [Fact]
    public async Task The_stock_list_copes_with_thousands_of_items_to_count_again()
    {
        await using var db = new SqlConnection(sql.ConnectionString);
        var items = Enumerable.Range(10_000, 2_200).Select(i => new { barcode = $"66{i}", name = $"Many {i}" }).ToList();
        await db.ExecuteAsync("insert into dbo.products (barcode, name, price) values (@barcode, @name, 1)", items);
        await db.ExecuteAsync("insert into dbo.stock (store, barcode, quantity, counted_at) values ('MANY', @barcode, -1, sysutcdatetime())", items);
        try
        {
            var (rows, _) = await new StockReport(sql.Db, new StockStore(sql.Db)).PageAsync("MANY", null, 1, Cancel);

            Assert.Equal(("Many 10000", "Below zero"), (rows[0].Item.Name, rows[0].Recount));
        }
        finally
        {
            await db.ExecuteAsync("delete from dbo.stock where store = 'MANY'; delete from dbo.products where barcode like '66%'");
        }
    }

    // Store 0116 as if it were new, whatever other tests left in it.
    private const string EmptyShop = """
        delete from dbo.sale_lines where sale_id in (select id from dbo.sales where store = '0116');
        delete from dbo.sales where store = '0116';
        delete from dbo.daily_items where store = '0116';
        delete from dbo.stock where store = '0116';
        delete from dbo.stock_count_lines where form_id in (select form_id from dbo.stock_counts where store = '0116');
        delete from dbo.stock_counts where store = '0116';
        delete from dbo.delivery_lines where form_id in (select form_id from dbo.deliveries where store = '0116');
        delete from dbo.deliveries where store = '0116';
        """;

    [Fact]
    public async Task The_demos_stock_has_a_delivery_already_booked_in()
    {
        var cancel = TestContext.Current.CancellationToken;
        await using var db = new SqlConnection(sql.ConnectionString);
        await db.ExecuteAsync(EmptyShop);
        var stock = new StockStore(sql.Db);
        // Before anything was counted, and after the time the demo's count is dated.
        await stock.DeliverAsync(Guid.NewGuid(), "0116", "DN-7", new DateTime(2026, 6, 15, 8, 0, 0, DateTimeKind.Utc), [new("5000000000017", 12)], "Sam");
        var script = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "demo.sql"), cancel);

        await db.ExecuteAsync(script.Replace("sysutcdatetime() at", "cast('2026-06-15T18:00:00' as datetime2) at"));

        Assert.Equal(45, await db.ExecuteScalarAsync<long>("select quantity from dbo.stock where store = '0116' and barcode = '5000000000017'"));
        var history = await new StockReport(sql.Db, stock).HistoryAsync("0116", "5000000000017", new DateOnly(2026, 6, 15), Cancel);
        Assert.Equal(45, history[0].OnHand);
    }

    [Fact]
    public async Task A_demo_receipt_can_be_found_and_says_who_served()
    {
        await using var db = new SqlConnection(sql.ConnectionString);
        await db.ExecuteAsync(EmptyShop);
        var staff = new ShopStaff(sql.Db);
        foreach (var (name, manager) in new[] { ("Alex", true), ("Sam", false) })
            await staff.AddAsync("0116", name, manager, "test", await staff.LastNumberAsync("0116"));
        var script = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "demo.sql"), Cancel);
        await db.ExecuteAsync(script.Replace("sysutcdatetime() at", "cast('2026-06-15T18:00:00' as datetime2) at"));
        var report = new TillReport(sql.Db);
        var day = new DateOnly(2026, 6, 15);

        var first = (await report.ReceiptAsync("0116", 1, day, 1001, Cancel))!.Value.Sale;
        var last = (await report.ReceiptAsync("0116", 1, day, 1018, Cancel))!.Value.Sale;
        var refund = Assert.Single(await report.RefundsAsync("0116", 1, day, Cancel));

        Assert.Equal("Sam", first.SoldBy);
        Assert.True(first.SoldAt < last.SoldAt);
        Assert.Equal(("Sam", "Alex"), (refund.SoldBy, refund.ApprovedBy));
        var fixes = new List<TotalFix>();
        await new DailyTotals(sql.Db).CheckAsync(fixes.Add, Cancel);
        Assert.DoesNotContain(fixes, f => f.Store == "0116");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_demo_keeps_the_stock_right_day_after_day(bool countedFirst)
    {
        var cancel = TestContext.Current.CancellationToken;
        await using var db = new SqlConnection(sql.ConnectionString);
        await db.ExecuteAsync(EmptyShop);

        var stock = new StockStore(sql.Db);
        if (countedFirst)
            await stock.CountAsync(Guid.NewGuid(), "0116", [new("5000000000017", 100, new DateTime(2026, 6, 14, 12, 0, 0, DateTimeKind.Utc))], "Sam");
        var script = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "demo.sql"), cancel);
        Task RunAsync(string now) => db.ExecuteAsync(script.Replace("sysutcdatetime() at", $"cast('{now}' as datetime2) at"));
        Task<IEnumerable<(string, long)>> KeptAsync() => db.QueryAsync<(string, long)>("select barcode, quantity from dbo.stock where store = '0116' order by barcode");

        await RunAsync("2026-06-15T18:00:00");
        if (!countedFirst)
        {
            // Towels nearly gone and the refunded jeans back on the shelf.
            Assert.Equal([33, 22, 26, 24, 2], (await KeptAsync()).Select(k => (int)k.Item2));
            Assert.Empty(await stock.ToRecountAsync("0116", Cancel));
        }
        await RunAsync("2026-06-16T18:00:00");

        var report = new StockReport(sql.Db, stock);
        var kept = (await KeptAsync()).ToList();
        Assert.Equal(countedFirst ? 1 : 5, kept.Count);
        foreach (var (barcode, quantity) in kept)
            Assert.Equal(quantity, (await report.HistoryAsync("0116", barcode, new DateOnly(2026, 6, 16), Cancel))[0].OnHand);
        if (countedFirst)
            Assert.Equal(("5000000000017", 86L), kept[0]);
    }

    [Fact]
    public async Task A_big_batch_lets_the_shop_go_between_parts()
    {
        var cancel = TestContext.Current.CancellationToken;
        await using var db = new SqlConnection(sql.ConnectionString);
        await db.ExecuteAsync("create table dbo.saved_in (id uniqueidentifier primary key, number bigint not null)");
        await db.ExecuteAsync("create trigger dbo.note_saved on dbo.sales after insert as insert into dbo.saved_in select id, current_transaction_id() from inserted");
        try
        {
            var sales = Enumerable.Range(0, 450).Select(_ => new Sale(Guid.NewGuid(), "PARTS", 1, new DateOnly(2022, 8, 8), DateTimeOffset.UtcNow,
                PaymentMethod.Cash, 8m, [new SaleLine("1", "White T-shirt", 1, 8m)])).ToList();
            var replies = await new SaleStore(sql.Db).SaveSalesAsync(sales);
            var refunds = await new RefundStore(sql.Db).SaveRefundsAsync(
                sales.Select(s => s.Refund(s.Lines[0], 1, PaymentMethod.Cash, s.SoldAt) with { TradingDay = s.TradingDay }).ToList());

            Assert.All(replies.Concat(refunds), r => Assert.Equal(SaleResult.Stored, r.Result));
            var parts = await db.QueryAsync<int>("""
                select count(*) from dbo.saved_in as i join dbo.sales as s on s.id = i.id
                group by case when s.refund_of is null then 0 else 1 end, i.number
                order by case when s.refund_of is null then 0 else 1 end, count(*) desc
                """);
            Assert.Equal([200, 200, 50, 200, 200, 50], parts);
        }
        finally
        {
            await db.ExecuteAsync("drop trigger dbo.note_saved; drop table dbo.saved_in");
        }
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Only_so_many_batches_can_be_arriving_at_once()
    {
        using var api = await sql.TillClientAsync("W1");
        var slow = Enumerable.Range(0, 500).Select(_ => new SlowBatch()).ToList();
        var held = slow.Select(batch => api.PostAsync("sales", batch, Cancel)).ToList();
        try
        {
            await Task.WhenAll(slow.Select(b => b.Started.Task));
            await Task.Delay(500, Cancel);

            var extra = new SlowBatch();
            extra.Finish.SetResult();
            var reply = await api.PostAsync("sales", extra, Cancel).WaitAsync(TimeSpan.FromSeconds(10), Cancel);

            Assert.Equal(HttpStatusCode.ServiceUnavailable, reply.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(2), reply.Headers.RetryAfter!.Delta);
        }
        finally
        {
            slow.ForEach(b => b.Finish.SetResult());
            await Task.WhenAll(held);
        }
    }

    // Here because its lock is on the whole staff table, so another test could be the one found waiting.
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

    // The check goes through every shop, so it would also repair what another test has just broken.
    [Fact]
    public async Task The_check_puts_right_a_wrong_total_and_says_what_it_changed()
    {
        Sale Sale(string barcode, int quantity) => new(Guid.NewGuid(), "D4", 1, new DateOnly(2026, 12, 24), DateTimeOffset.UtcNow,
            PaymentMethod.Cash, quantity * 8m, [new SaleLine(barcode, "Item", quantity, 8m)]);
        await new SaleStore(sql.Db).SaveSalesAsync([Sale("1", 2), Sale("2", 1)]);
        await using var db = new SqlConnection(sql.ConnectionString);
        await db.ExecuteAsync("""
            update dbo.daily_items set quantity = 7 where store = 'D4' and barcode = '1';
            delete from dbo.daily_items where store = 'D4' and barcode = '2';
            insert into dbo.daily_items values ('D4', '2026-12-24', '3', 1, 8);
            """);
        var check = new DailyTotals(sql.Db);
        var fixes = new List<TotalFix>();

        await check.CheckAsync(fixes.Add, Cancel);

        var totals = await db.QueryAsync<(string, long, decimal)>("select barcode, quantity, amount from dbo.daily_items where store = 'D4' order by barcode");
        Assert.Equal([("1", 2L, 16m), ("2", 1L, 8m)], totals);
        Assert.Equal(3, Assert.Single(fixes, f => f.Store == "D4").Rows);

        fixes.Clear();
        await check.CheckAsync(fixes.Add, Cancel);
        Assert.DoesNotContain(fixes, f => f.Store == "D4");
    }

    [Fact]
    public async Task A_refund_being_kept_as_an_exception_while_its_sale_arrives_counts_once()
    {
        var sale = new Sale(Guid.NewGuid(), "W3", 1, new DateOnly(2026, 12, 24), DateTimeOffset.UtcNow, PaymentMethod.Cash, 8m, [new SaleLine("1", "T-shirt", 1, 8m)]);
        var refund = sale.Refund(sale.Lines[0], 1, PaymentMethod.Cash, DateTimeOffset.UtcNow);
        var database = new RefundStore(sql.Db);
        await using var db = new SqlConnection(sql.ConnectionString);
        await db.OpenAsync(Cancel);
        // Stops the first copy after it has found no sale, before its exception is written.
        await using var hold = await db.BeginTransactionAsync(Cancel);
        await db.ExecuteAsync("select count(*) from dbo.refund_exceptions with (tablockx, holdlock)", transaction: hold);

        var first = database.SaveRefundAsync(refund);
        await Task.Delay(1000, Cancel);
        // The sale waits for the store's lock, which the refund holds.
        var arriving = new SaleStore(sql.Db).SaveSalesAsync([sale]);
        var second = database.SaveRefundAsync(refund);
        await Task.Delay(1000, Cancel);
        Assert.False(arriving.IsCompleted);
        await hold.CommitAsync(Cancel);
        await Task.WhenAll(first, arriving, second);

        Assert.Equal(1, await db.ExecuteScalarAsync<int>("""
            select (select count(*) from dbo.sales where id = @Id) + (select count(*) from dbo.refund_exceptions where id = @Id)
            """, new { refund.Id }));
    }

    [Fact]
    public async Task A_refund_picked_to_end_a_deadlock_is_tried_again()
    {
        var sale = new Sale(Guid.NewGuid(), "W2", 1, new DateOnly(2026, 12, 24), DateTimeOffset.UtcNow, PaymentMethod.Cash, 8m, [new SaleLine("1", "T-shirt", 1, 8m)]);
        var database = new RefundStore(sql.Db);
        await new SaleStore(sql.Db).SaveSalesAsync([sale]);
        await using var db = new SqlConnection(sql.ConnectionString);
        await db.OpenAsync(Cancel);
        await db.ExecuteAsync("set deadlock_priority high");
        Task<SaleReply> saving;
        await using (var other = await db.BeginTransactionAsync(Cancel))
        {
            // The refund takes the store's lock, then waits for this table. Asking for that lock now is a deadlock.
            await db.ExecuteAsync("select count(*) from dbo.refund_exceptions with (tablockx, holdlock)", transaction: other);
            saving = database.SaveRefundAsync(sale.Refund(sale.Lines[0], 1, PaymentMethod.Cash, DateTimeOffset.UtcNow));
            await db.UntilBlockingAsync(other);
            await db.ExecuteAsync("exec sp_getapplock @Resource = 'store-W2', @LockMode = 'Exclusive'", transaction: other);
        }

        Assert.Equal(SaleResult.Stored, (await saving).Result);
    }

    [Fact]
    public async Task A_database_made_by_hand_gets_the_setting_without_cutting_anyone_off()
    {
        await using var master = new SqlConnection(new SqlConnectionStringBuilder(sql.ConnectionString) { InitialCatalog = "master" }.ConnectionString);
        await master.OpenAsync(Cancel);
        await master.ExecuteAsync("alter database store_till_test set read_committed_snapshot off with rollback immediate");
        SqlConnection.ClearAllPools();
        var database = new DatabaseSetup(sql.Db);

        // Put back whatever happens, or every test after this one would run without it.
        try
        {
            await using var someone = new SqlConnection(sql.ConnectionString);
            await someone.OpenAsync(Cancel);
            var problem = await Assert.ThrowsAsync<InvalidOperationException>(() => database.CreateAsync().WaitAsync(TimeSpan.FromSeconds(20), Cancel));
            Assert.Contains("read_committed_snapshot", problem.Message);
            Assert.Equal(1, await someone.ExecuteScalarAsync<int>("select 1"));
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await database.CreateAsync();
        }
        Assert.True(await master.ExecuteScalarAsync<bool>("select is_read_committed_snapshot_on from sys.databases where name = 'store_till_test'"));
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
}
