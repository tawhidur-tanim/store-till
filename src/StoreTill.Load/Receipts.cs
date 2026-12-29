using System.Diagnostics;
using Dapper;
using Microsoft.Data.SqlClient;
using StoreTill.Api.Data;
using StoreTill.Api.Support;

namespace StoreTill.Load;

/// <summary>Times the support page's receipt search on random receipts.</summary>
public class Receipts(string connectionString)
{
    private const int CannotOpenDatabase = 4060;

    private record Printed(DateTime Day, string Store, int Till, int Receipt);

    public async Task<bool> RunAsync(int searches)
    {
        var picked = await PickAsync(searches + 100);
        if (picked.Count == 0)
        {
            Console.WriteLine("There is no history to search. Load some with: history <days> <sales per till>");
            return false;
        }
        var report = new TillReport(new DatabaseSettings(connectionString));
        // The first hundred are a warm-up.
        foreach (var p in picked.Take(100))
            await report.ReceiptAsync(p.Store, p.Till, DateOnly.FromDateTime(p.Day), p.Receipt);

        var times = new List<double>();
        foreach (var p in picked.Skip(100))
        {
            var watch = Stopwatch.StartNew();
            if (await report.ReceiptAsync(p.Store, p.Till, DateOnly.FromDateTime(p.Day), p.Receipt) is null)
                throw new InvalidOperationException($"Receipt {p.Store}-{p.Till}-{p.Receipt} on {p.Day:d MMM} was not found.");
            times.Add(watch.Elapsed.TotalMilliseconds);
        }
        times.Sort();
        Console.WriteLine($"{times.Count:N0} searches. Middle {times[times.Count / 2]:N1} ms, 95% under {times[times.Count * 95 / 100]:N1} ms, slowest {times[^1]:N1} ms.");
        return true;
    }

    /// <summary>Picks numbers without reading the sales themselves, so the search has to find them on its own.</summary>
    private async Task<List<Printed>> PickAsync(int count)
    {
        await using var db = new SqlConnection(connectionString);
        // Before any history is loaded there is no table, or not even a database.
        try
        {
            await db.OpenAsync();
        }
        catch (SqlException e) when (e.Number == CannotOpenDatabase)
        {
            return [];
        }
        if (await db.ExecuteScalarAsync<int?>("select object_id('dbo.planted_mistakes')") is null)
            return [];
        // Every till has the same number of sales on a day, numbered from 1.
        var days = new List<(DateTime Day, int Last)>();
        foreach (var day in await db.QueryAsync<DateTime>("select distinct trading_day from dbo.planted_mistakes"))
            if (await db.ExecuteScalarAsync<int?>(
                    "select max(receipt) from dbo.sales where trading_day = cast(@day as date) and store = cast(@store as varchar(10)) and till = 1",
                    new { day, store = Shop.StoreCode(1) }) is { } last)
                days.Add((day, last));
        if (days.Count == 0)
            return [];
        var random = new Random();
        return Enumerable.Range(0, count)
            .Select(_ => days[random.Next(days.Count)])
            .Select(d => new Printed(d.Day, Shop.StoreCode(random.Next(Shop.Stores) + 1), random.Next(Shop.TillsPerStore) + 1, random.Next(d.Last) + 1))
            .ToList();
    }
}
