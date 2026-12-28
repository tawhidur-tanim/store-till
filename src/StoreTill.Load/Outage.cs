using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using StoreTill.Client;
using StoreTill.Core;

namespace StoreTill.Load;

/// <summary>
/// Plays many tills coming back online together. It uses the till's own code and its own SQLite files.
/// 1 reply in 20 is lost on the way back. 1 till in 10 also loses its first reply and is restarted before it can try again.
/// Afterwards it compares every sale on the tills with what SQL Server has.
/// </summary>
public class Outage(string connectionString, Uri api, string key)
{
    // The day after the history ends. Each run uses its own store codes, so runs don't mix.
    private static readonly DateOnly Day = new(2026, 12, 25);
    private readonly string _run = Random.Shared.Next(1000, 9999).ToString();
    private readonly ConcurrentBag<double> _times = [];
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
                var sales = new Shop(i).Day(stores[i].Store, stores[i].Till, Day, salesPerTill);
                new LocalSales(stores[i].File).SaveAll(sales);
                foreach (var sale in sales)
                    expected[sale.Id] = Describe(sale).GetHashCode();
            });

            Console.WriteLine($"The network is back. {expected.Count:N0} sales are waiting.");
            using var connections = new SocketsHttpHandler();
            var watch = Stopwatch.StartNew();
            await Task.WhenAll(stores.Select((s, i) => EmptyTillAsync(s.File, restart: i % 10 == 0, connections)));
            var seconds = watch.Elapsed.TotalSeconds;

            var times = _times.Order().ToList();
            Console.WriteLine($"All tills empty after {seconds:N1} s, {expected.Count / seconds:N0} sales a second.");
            Console.WriteLine($"Batches saved: {times.Count:N0}. Middle time {times[times.Count / 2]:N0} ms, slowest 1 in 20 over {times[(int)(times.Count * 0.95)]:N0} ms.");
            Console.WriteLine($"Told to wait: {_busy:N0}. Timed out: {_timeouts:N0}. Other errors: {_errors:N0}. Replies lost on purpose: {_lost:N0}. Tills restarted: {_restarts:N0}.");
            return await CheckAsync(expected);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(folder, true);
        }
    }

    private async Task EmptyTillAsync(string file, bool restart, SocketsHttpHandler connections)
    {
        var network = new BadNetwork(this, loseNext: restart) { InnerHandler = connections };
        using var http = HeadOffice.Connect(api, key, network);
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
            return new Sync(sales, new HeadOffice(http, sales), TimeProvider.System);
        }
    }

    /// <summary>The API could be using another database. A count written straight to ours has to come back through it.</summary>
    private async Task CheckDatabaseAsync()
    {
        var store = $"{_run}-000";
        await using var db = new SqlConnection(connectionString);
        await db.ExecuteAsync("insert into dbo.cash_counts (store, trading_day, till, counted, counted_by) values (@store, @day, 1, 0, 'Load tool')",
            new { store, day = Day.ToDateTime(default) });
        using var http = HeadOffice.Connect(api, key, new SocketsHttpHandler());
        if ((await http.GetFromJsonAsync<List<TillTotals>>($"banking/{store}/{Day:yyyy-MM-dd}"))!.Count == 0)
            throw new InvalidOperationException("The API is using a different database.");
    }

    // Everything about a sale in one line, written the same way by CheckAsync, so any change shows up.
    // SQL Server rounds the time to a millisecond, and the 5,000 ticks do the same here.
    private static string Describe(Sale s) =>
        $"{s.Store} {s.Till} {s.TradingDay:yyyy-MM-dd} {s.SoldAt.UtcDateTime.AddTicks(5_000):HH:mm:ss.fff} {s.Payment} {s.Total:0.00} {s.RefundOf} "
        + string.Join(",", s.Lines.Select(l => $"{l.Barcode} {l.Name} {l.Quantity} {l.UnitPrice:0.00}"));

    private async Task<bool> CheckAsync(ConcurrentDictionary<Guid, int> expected)
    {
        await using var db = new SqlConnection(connectionString);
        var run = new { day = Day.ToDateTime(default), run = new DbString { Value = _run + "-%", IsAnsi = true, Length = 10 } };
        var stored = db.QueryUnbufferedAsync<(Guid Id, string Text)>("""
            select s.id, concat(s.store, ' ', s.till, ' ', convert(char(10), s.trading_day, 23), ' ', convert(char(12), cast(s.sold_at as time(3)), 114), ' ',
                                s.payment, ' ', s.total, ' ', lower(s.refund_of), ' ',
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
