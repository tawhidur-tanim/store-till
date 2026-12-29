using System.Diagnostics;
using System.Transactions;
using Dapper;
using Microsoft.Data.SqlClient;
using StoreTill.Api.Data;
using StoreTill.Api.Support;
using StoreTill.Core;

namespace StoreTill.Load;

/// <summary>Times the sales report's queries, and saving a batch, with and without the daily totals.</summary>
public class Timings(string connectionString)
{
    // The same report reading every sale instead of the daily totals.
    private const string EverySale = """
        (select s.store, s.trading_day, l.barcode, cast(l.quantity as bigint) as quantity, l.quantity * l.unit_price as amount
         from dbo.sales as s
         join dbo.sale_lines as l on l.trading_day = s.trading_day and l.sale_id = s.id)
        """;

    private const int Runs = 20;
    private const string TimingStore = "TIMING";

    public async Task RunAsync(DateOnly to)
    {
        var settings = new DatabaseSettings(connectionString);
        var daily = new SalesReport(settings);
        var sales = new SalesReport(settings) { Totals = EverySale };
        var store = Shop.StoreCode(250);
        var month = to.AddDays(-29);

        Console.WriteLine($"Median and slowest of {Runs} runs, after one that isn't counted.");
        await CompareAsync("Best and worst sellers, one store, 30 days", daily, sales, r => r.BestAndWorstAsync(store, month, to));
        await CompareAsync("Best and worst sellers, one store, 100 days", daily, sales, r => r.BestAndWorstAsync(store, to.AddDays(-99), to));
        await CompareAsync("Sales per day, one store, 30 days", daily, sales, r => r.DaysAsync(store, month, to));
        await CompareAsync("Best and worst sellers, all stores, 30 days", daily, sales, r => r.BestAndWorstAsync(null, month, to));
        await CompareAsync("Best and worst sellers, all stores, 100 days", daily, sales, r => r.BestAndWorstAsync(null, to.AddDays(-99), to));
        await CompareAsync("Sales per day, all stores, 30 days", daily, sales, r => r.DaysAsync(null, month, to));
        await CompareAsync("Stores in order, 30 days", daily, sales, r => r.ShopsAsync(month, to));
        Console.WriteLine($"Refunds, all stores, 30 days: {await TimeAsync(() => daily.RefundsAsync(null, month, to))}");
        Console.WriteLine($"Sales by hour, one store, one day: {await TimeAsync(() => daily.HoursAsync(store, to))}");
        await SavingAsync(to);
    }

    private static async Task CompareAsync(string name, SalesReport daily, SalesReport sales, Func<SalesReport, Task> query)
    {
        Console.WriteLine($"{name}");
        Console.WriteLine($"  daily totals: {await TimeAsync(() => query(daily))}");
        Console.WriteLine($"  every sale:   {await TimeAsync(() => query(sales))}");
    }

    private static async Task<string> TimeAsync(Func<Task> work)
    {
        var (middle, slowest) = await MiddleAndSlowestAsync(work);
        return $"{middle:N1} ms, slowest {slowest:N1} ms";
    }

    private static async Task<(double Middle, double Slowest)> MiddleAndSlowestAsync(Func<Task> work)
    {
        await work();
        var times = new List<double>();
        for (var i = 0; i < Runs; i++)
        {
            var watch = Stopwatch.StartNew();
            await work();
            times.Add(watch.Elapsed.TotalMilliseconds);
        }
        times.Sort();
        return ((times[Runs / 2 - 1] + times[Runs / 2]) / 2, times[^1]);
    }

    // Saves 200 sales as a till would. The daily totals part is timed by doing it again by itself,
    // less the time the same batch takes without it. It is all undone at the end.
    private async Task SavingAsync(DateOnly day)
    {
        var shop = new Shop(1);
        var store = new SaleStore(new DatabaseSettings(connectionString));
        var date = day.ToDateTime(default);
        List<Sale> Batch() => shop.Day(TimingStore, 1, day, 220).Where(s => s.RefundOf is null).Take(200).ToList();

        // Never completed, so nothing is kept.
        using var undone = new TransactionScope(TransactionScopeOption.Required,
            new TransactionOptions { IsolationLevel = IsolationLevel.ReadCommitted, Timeout = TimeSpan.FromMinutes(10) },
            TransactionScopeAsyncFlowOption.Enabled);
        Console.WriteLine($"Saving 200 sales, daily totals included: {await TimeAsync(() => store.SaveSalesAsync(Batch()))}");

        await using var db = new SqlConnection(connectionString);
        Task RedoAsync(string added) => db.ExecuteAsync($"""
            declare @new table (id uniqueidentifier primary key);
            declare @sales table (id uniqueidentifier primary key, store varchar(10), trading_day date);
            declare @lines table (sale_id uniqueidentifier, barcode varchar(20), quantity int, unit_price decimal(9, 2), primary key (sale_id, barcode));
            insert into @sales select top 200 id, store, trading_day from dbo.sales where trading_day = cast(@date as date) and store = @TimingStore;
            insert into @new select id from @sales;
            insert into @lines
            select sale_id, barcode, quantity, unit_price from dbo.sale_lines
            where trading_day = cast(@date as date) and sale_id in (select id from @new);

            save transaction redo;
            {added}
            rollback transaction redo;
            """, new { date, TimingStore });

        var (without, _) = await MiddleAndSlowestAsync(() => RedoAsync(""));
        var (with, _) = await MiddleAndSlowestAsync(() => RedoAsync(DailyTotals.Added));
        Console.WriteLine($"  of which the daily totals: {with - without:N1} ms");
    }
}
