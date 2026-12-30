using System.Diagnostics;
using System.Transactions;
using StoreTill.Api.Data;
using StoreTill.Api.Support;
using StoreTill.Core;

namespace StoreTill.Load;

public class Timings(string connectionString)
{
    private const int Runs = 20;
    private const string TimingStore = "TIMING";

    public async Task RunAsync(DateOnly to)
    {
        var settings = new DatabaseSettings(connectionString);
        var report = new SalesReport(settings);
        var store = Shop.StoreCode(250);
        var month = to.AddDays(-29);

        Console.WriteLine($"Median and slowest of {Runs} runs, after one that isn't counted.");
        await TimeAsync("Best and worst sellers, one store, 30 days", () => report.BestAndWorstAsync(store, month, to));
        await TimeAsync("Best and worst sellers, one store, 100 days", () => report.BestAndWorstAsync(store, to.AddDays(-99), to));
        await TimeAsync("Sales per day, one store, 30 days", () => report.DaysAsync(store, month, to));
        await TimeAsync("Best and worst sellers, all stores, 30 days", () => report.BestAndWorstAsync(null, month, to));
        await TimeAsync("Best and worst sellers, all stores, 100 days", () => report.BestAndWorstAsync(null, to.AddDays(-99), to));
        await TimeAsync("Sales per day, all stores, 30 days", () => report.DaysAsync(null, month, to));
        await TimeAsync("Stores in order, 30 days", () => report.ShopsAsync(month, to));
        await TimeAsync("Refunds, all stores, 30 days", () => report.RefundsAsync(null, month, to));
        await TimeAsync("Sales by hour, one store, one day", () => report.HoursAsync(store, to));
        await SavingAsync(to);
    }

    private static async Task TimeAsync(string name, Func<Task> work)
    {
        var (middle, slowest) = await MiddleAndSlowestAsync(work);
        Console.WriteLine($"{name}: {middle:N1} ms, slowest {slowest:N1} ms");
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

    private async Task SavingAsync(DateOnly day)
    {
        var shop = new Shop(1);
        var sales = new SaleRepository(new DatabaseSettings(connectionString));
        List<Sale> Batch() => shop.Day(TimingStore, 1, day, 220).Where(s => s.RefundOf is null).Take(200).ToList();

        // Not completed, so nothing is kept.
        using var undone = new TransactionScope(TransactionScopeOption.Required,
            new TransactionOptions { IsolationLevel = IsolationLevel.ReadCommitted, Timeout = TimeSpan.FromMinutes(10) },
            TransactionScopeAsyncFlowOption.Enabled);
        await TimeAsync("Saving 200 sales, daily totals included", () => sales.SaveSalesAsync(Batch()));
    }
}
