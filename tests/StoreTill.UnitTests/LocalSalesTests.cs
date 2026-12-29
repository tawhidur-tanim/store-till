using Microsoft.Data.Sqlite;
using StoreTill.Client;
using StoreTill.Core;

namespace StoreTill.UnitTests;

public sealed class LocalSalesTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 12, 29);
    private readonly string _file = Path.GetTempFileName();

    [Fact]
    public void Recent_sales_are_every_refund_and_the_sales_since_that_day_that_were_not_refused()
    {
        var sales = new LocalSales(_file);
        var random = new Random(1);
        var made = new List<Sale>();
        for (var i = 0; i < 500; i++)
        {
            var refundOf = i > 0 && random.Next(5) == 0 ? made[random.Next(i)].Id : (Guid?)null;
            // Dated in any order, as a wrong clock can leave them.
            made.Add(new Sale(Guid.NewGuid(), "0116", 1, Today.AddDays(-random.Next(60)), DateTimeOffset.UtcNow, PaymentMethod.Cash, 8m,
                [new SaleLine("5000000000017", "White T-shirt", 1, 8m)], refundOf));
        }
        sales.SaveAll(made);
        var refused = made.Where(_ => random.Next(5) == 0).Select(s => s.Id).ToHashSet();
        sales.Mark(refused.Select(id => new SaleReply(id, SaleResult.Invalid)));

        foreach (var since in new[] { Today, Today.AddDays(-28), Today.AddDays(-100), Today.AddDays(1) })
        {
            var expected = made.Where(s => s.RefundOf is not null || s.TradingDay >= since && !refused.Contains(s.Id)).Reverse();

            Assert.Equal(expected.Select(s => s.Id), sales.Recent(since).Select(s => s.Id));
        }
    }

    [Fact]
    public void A_file_from_before_gets_the_new_indexes_when_it_is_opened()
    {
        _ = new LocalSales(_file);
        Run("drop index sales_day; drop index sales_refunds");

        _ = new LocalSales(_file);

        Assert.Equal(2L, Run("select count(*) from sqlite_master where name in ('sales_day', 'sales_refunds')"));
    }

    private object? Run(string sql)
    {
        using var db = new SqliteConnection($"Data Source={_file};Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_file);
    }
}
