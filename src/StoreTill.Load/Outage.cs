using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Dapper;
using Microsoft.Data.SqlClient;
using StoreTill.Api.Data;
using StoreTill.Client;
using StoreTill.Core;

namespace StoreTill.Load;

/// <summary>
/// Plays many tills coming back online together. It uses the till's own code and its own SQLite files.
/// 1 reply in 20 is lost on the way back. 1 till in 10 also loses its first reply and is restarted before it can try again.
/// Every shop counts its stock before the sales. Afterwards it compares every sale on the tills with what SQL Server has,
/// and the stock and daily totals with what the tills sold.
/// </summary>
public class Outage(string connectionString, Uri api)
{
    // The day after the history ends. Each run uses its own store codes, so runs don't mix.
    private static readonly DateOnly Day = new(2026, 12, 25);
    private const int Counted = 10_000;
    private readonly string _run = Random.Shared.Next(1000, 9999).ToString();
    private readonly ConcurrentBag<double> _times = [];
    // What the tills sold of each item. Damaged refunds come off the takings but don't go back on the shelf.
    private readonly ConcurrentDictionary<(string Store, string Barcode), (long Sold, decimal Amount, long OffShelf)> _sold = new();
    private int _busy, _timeouts, _errors, _lost, _restarts;

    public async Task<bool> RunAsync(int tills, int salesPerTill)
    {
        await CheckDatabaseAsync();
        var folder = Directory.CreateTempSubdirectory("store-till-outage").FullName;
        try
        {
            Console.WriteLine($"Filling {tills:N0} tills with {salesPerTill} sales each...");
            var stores = Enumerable.Range(0, tills).Select(i => (Store: $"{_run}-{i / 5 + 1:000}", Till: i % 5 + 1, File: Path.Combine(folder, $"{i}.db"))).ToList();
            var expected = new ConcurrentDictionary<Guid, int>();
            Parallel.For(0, tills, new ParallelOptions { MaxDegreeOfParallelism = 6 }, i =>
            {
                var sales = new LocalSales(stores[i].File).SaveAll(new Shop(i).Day(stores[i].Store, stores[i].Till, Day, salesPerTill));
                foreach (var sale in sales)
                {
                    expected[sale.Id] = Describe(sale).GetHashCode();
                    Add(sale);
                }
            });

            Console.WriteLine("Counting the stock in each shop...");
            await CountStockAsync(stores.Select(s => s.Store).Distinct());

            var keys = await MakeKeysAsync(stores.Select(s => (s.Store, s.Till)));

            Console.WriteLine($"The network is back. {expected.Count:N0} sales are waiting.");
            using var connections = new SocketsHttpHandler();
            var watch = Stopwatch.StartNew();
            await Task.WhenAll(stores.Select((s, i) => EmptyTillAsync(s.File, keys[i], restart: i % 10 == 0, connections)));
            var seconds = watch.Elapsed.TotalSeconds;

            var times = _times.Order().ToList();
            Console.WriteLine($"All tills empty after {seconds:N1} s, {expected.Count / seconds:N0} sales a second.");
            Console.WriteLine($"Batches saved: {times.Count:N0}. Middle time {times[times.Count / 2]:N0} ms, slowest 1 in 20 over {times[(int)(times.Count * 0.95)]:N0} ms.");
            Console.WriteLine($"Told to wait: {_busy:N0}. Timed out: {_timeouts:N0}. Other errors: {_errors:N0}. Replies lost on purpose: {_lost:N0}. Tills restarted: {_restarts:N0}.");
            var sales = await CheckAsync(expected);
            return await CheckStockAsync(stores.Select(s => s.Store).Distinct().ToList()) && sales;
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(folder, true);
        }
    }

    private async Task EmptyTillAsync(string file, TillKey key, bool restart, SocketsHttpHandler connections)
    {
        var network = new BadNetwork(this, loseNext: restart) { InnerHandler = connections };
        using var http = HeadOffice.Connect(api, network);
        var sync = Start();
        while (true)
        {
            await sync.RunAsync();
            if (sync.AllSent)
                return;
            if (restart && network.HasLost)
            {
                restart = false;
                Interlocked.Increment(ref _restarts);
                sync = Start();
                continue;
            }
            await Task.Delay(sync.Wait);
        }

        // Opening the file again is what a restart looks like.
        Sync Start()
        {
            var sales = new LocalSales(file);
            var headOffice = new HeadOffice(http, sales);
            headOffice.Use(key);
            return new Sync(sales, headOffice, TimeProvider.System, new ScreenLog());
        }
    }

    /// <summary>The key is made in our database, so an API that uses another one doesn't know it.</summary>
    private async Task CheckDatabaseAsync()
    {
        using var http = HeadOffice.Connect(api, new SocketsHttpHandler());
        new HeadOffice(http, null!).Use((await MakeKeysAsync([($"{_run}-000", 1)]))[0]);
        using var response = await http.GetAsync("products");
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new InvalidOperationException("The API is using a different database.");
        response.EnsureSuccessStatusCode();
    }

    private void Add(Sale sale)
    {
        foreach (var line in sale.Lines)
        {
            var offShelf = sale.RefundOf is null || sale.Restock == true ? line.Quantity : 0;
            _sold.AddOrUpdate((sale.Store, line.Barcode), (line.Quantity, line.LineTotal, offShelf),
                (_, sum) => (sum.Sold + line.Quantity, sum.Amount + line.LineTotal, sum.OffShelf + offShelf));
        }
    }

    /// <summary>Every product in every shop, counted just before the day's sales.</summary>
    private async Task CountStockAsync(IEnumerable<string> stores)
    {
        var stock = new StockStore(new DatabaseSettings(connectionString));
        var lines = Shop.Products.Select(p => new CountLine(p.Barcode, Counted, Day.ToDateTime(default))).ToList();
        foreach (var store in stores)
            await stock.CountAsync(Guid.NewGuid(), store, lines, "Load tool");
    }

    private async Task<bool> CheckStockAsync(List<string> stores)
    {
        await using var db = new SqlConnection(connectionString);
        var run = new { day = Day.ToDateTime(default), run = new DbString { Value = _run + "-%", IsAnsi = true, Length = 10 } };

        var stock = (await db.QueryAsync<(string Store, string Barcode, long Quantity)>(
                "select store, barcode, quantity from dbo.stock where store like @run", run, commandTimeout: 300))
            .ToDictionary(r => (r.Store, r.Barcode), r => r.Quantity);
        var wrong = (from store in stores
                     from product in Shop.Products
                     let key = (store, product.Barcode)
                     where !stock.TryGetValue(key, out var onHand) || onHand != Counted - _sold.GetValueOrDefault(key).OffShelf
                     select key).Count();
        Console.WriteLine($"Stock: {stock.Count:N0} items counted before the sales, {wrong:N0} wrong afterwards.");

        var totals = (await db.QueryAsync<(string Store, string Barcode, long Quantity, decimal Amount)>(
                "select store, barcode, quantity, amount from dbo.daily_items where store like @run and trading_day = @day", run, commandTimeout: 300))
            .ToList();
        var wrongTotals = totals.Count(t => !_sold.TryGetValue((t.Store, t.Barcode), out var sum) || (sum.Sold, sum.Amount) != (t.Quantity, t.Amount))
            + Math.Abs(_sold.Count - totals.Count);
        Console.WriteLine($"Daily totals: {totals.Count:N0} rows, {wrongTotals:N0} wrong.");
        return wrong == 0 && stock.Count == stores.Count * Shop.Products.Count && wrongTotals == 0;
    }

    /// <summary>Gives each till a key without going through 2,500 codes.</summary>
    private async Task<List<TillKey>> MakeKeysAsync(IEnumerable<(string Store, int Till)> tills)
    {
        await using var db = new SqlConnection(connectionString);
        await db.OpenAsync();
        await using var transaction = await db.BeginTransactionAsync();
        var keys = new List<TillKey>();
        foreach (var (store, till) in tills)
        {
            var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var id = await db.ExecuteScalarAsync<int>("insert into dbo.tills (store, till, key_hash) output inserted.id values (@store, @till, @hash)",
                new { store, till, hash = Tills.Hash(key) }, transaction);
            keys.Add(new TillKey(id, store, till, key));
        }
        await transaction.CommitAsync();
        return keys;
    }

    // Everything about a sale in one line, written the same way by CheckAsync, so any change shows up.
    // SQL Server rounds the time to a millisecond, and the 5,000 ticks do the same here.
    private static string Describe(Sale s) =>
        $"{s.Store} {s.Till} {s.Receipt} {s.TradingDay:yyyy-MM-dd} {s.SoldAt.UtcDateTime.AddTicks(5_000):HH:mm:ss.fff} {s.Payment} {s.Total:0.00} {s.RefundOf} {(s.Restock is { } back ? back ? "1" : "0" : "")} "
        + string.Join(",", s.Lines.Select(l => $"{l.Barcode} {l.Name} {l.Quantity} {l.UnitPrice:0.00}"));

    private async Task<bool> CheckAsync(ConcurrentDictionary<Guid, int> expected)
    {
        await using var db = new SqlConnection(connectionString);
        var run = new { day = Day.ToDateTime(default), run = new DbString { Value = _run + "-%", IsAnsi = true, Length = 10 } };
        var stored = db.QueryUnbufferedAsync<(Guid Id, string Text)>("""
            select s.id, concat(s.store, ' ', s.till, ' ', s.receipt, ' ', convert(char(10), s.trading_day, 23), ' ', convert(char(12), cast(s.sold_at as time(3)), 114), ' ',
                                s.payment, ' ', s.total, ' ', lower(s.refund_of), ' ', s.restock, ' ',
                                (select string_agg(concat(l.barcode, ' ', l.name, ' ', l.quantity, ' ', l.unit_price), ',') within group (order by l.line_number)
                                 from dbo.sale_lines as l
                                 where l.trading_day = s.trading_day and l.sale_id = s.id))
            from dbo.sales as s
            where s.trading_day = @day and s.store like @run
            """, run, commandTimeout: 300);

        int found = 0, extra = 0, changed = 0;
        await foreach (var (id, text) in stored)
        {
            if (!expected.TryGetValue(id, out var hash))
                extra++;
            else if (hash != text.GetHashCode())
                changed++;
            found++;
        }
        var missing = expected.Count - (found - extra);
        var exceptions = await db.ExecuteScalarAsync<int>("select count(*) from dbo.refund_exceptions where trading_day = @day and store like @run", run);
        Console.WriteLine($"Checked in SQL Server: {found:N0} sales, {missing} missing, {extra} not from these tills, {changed} changed, {exceptions} refunds not accepted.");
        return missing == 0 && extra == 0 && changed == 0 && exceptions == 0;
    }

    private sealed class BadNetwork(Outage run, bool loseNext) : DelegatingHandler
    {
        private bool _loseNext = loseNext;

        public bool HasLost { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            var start = Stopwatch.GetTimestamp();
            HttpResponseMessage response;
            try
            {
                response = await base.SendAsync(request, cancel);
            }
            catch (Exception e)
            {
                Interlocked.Increment(ref e is OperationCanceledException ? ref run._timeouts : ref run._errors);
                throw;
            }
            if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
                Interlocked.Increment(ref run._busy);
            else if (!response.IsSuccessStatusCode)
                Interlocked.Increment(ref run._errors);
            if (!response.IsSuccessStatusCode || request.Method != HttpMethod.Post)
                return response;

            run._times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            if (!_loseNext && Random.Shared.Next(20) > 0)
                return response;
            _loseNext = false;
            HasLost = true;
            Interlocked.Increment(ref run._lost);
            response.Dispose();
            throw new HttpRequestException("The reply was lost.");
        }
    }
}

internal class ScreenLog : ITillLog
{
    public void Write(string text) => Console.WriteLine(text);
}
