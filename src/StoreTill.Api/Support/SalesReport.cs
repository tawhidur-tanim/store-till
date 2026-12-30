using Dapper;
using Microsoft.Data.SqlClient;
using StoreTill.Api.Data;

namespace StoreTill.Api.Support;

public record DaySales(DateTime Day, long Quantity, decimal Amount);
public record ShopSales(string Store, long Quantity, decimal Amount);
public record ItemSales(string Name, long Quantity, decimal Amount, long Best, long Worst);
public record RefundsMade(int Number, decimal Value);
public record HourSales(int Hour, decimal Amount);

public class SalesReport(DatabaseSettings settings)
{
    public string Totals { get; init; } = "dbo.daily_items";

    private static string Where(string? store) =>
        (store is null ? "" : "store = @store and ") + "trading_day between cast(@from as date) and cast(@to as date)";

    public Task<List<DaySales>> DaysAsync(string? store, DateOnly from, DateOnly to, CancellationToken cancel = default) => QueryAsync<DaySales>($"""
        select cast(trading_day as datetime2) as Day, sum(quantity) as Quantity, sum(amount) as Amount
        from {Totals} as totals
        where {Where(store)}
        group by trading_day
        order by trading_day
        """, store, from, to, cancel);

    public async Task<RefundsMade> RefundsAsync(string? store, DateOnly from, DateOnly to, CancellationToken cancel = default) => (await QueryAsync<RefundsMade>($"""
        select count(*) as Number, coalesce(-sum(total), 0) as Value
        from dbo.sales
        where refund_of is not null and {Where(store)}
        """, store, from, to, cancel))[0];

    public Task<List<ItemSales>> BestAndWorstAsync(string? store, DateOnly from, DateOnly to, CancellationToken cancel = default) => QueryAsync<ItemSales>($"""
        with sold as
        (
            select barcode, sum(quantity) as quantity, sum(amount) as amount
            from {Totals} as totals
            where {Where(store)}
            group by barcode
        ),
        ranked as
        (
            select *, row_number() over (order by amount desc, barcode) as best,
                      row_number() over (order by amount, barcode desc) as worst
            from sold
        )
        select coalesce(p.name, r.barcode) as Name, r.quantity as Quantity, r.amount as Amount, r.best as Best, r.worst as Worst
        from ranked as r
        left join dbo.products as p on p.barcode = r.barcode
        where r.best <= 10 or r.worst <= 10
        """, store, from, to, cancel);

    public Task<List<ShopSales>> ShopsAsync(DateOnly from, DateOnly to, CancellationToken cancel = default) => QueryAsync<ShopSales>($"""
        select store as Store, sum(quantity) as Quantity, sum(amount) as Amount
        from {Totals} as totals
        where {Where(null)}
        group by store
        order by sum(amount) desc, store
        """, null, from, to, cancel);

    public async Task<List<HourSales>> HoursAsync(string store, DateOnly day, CancellationToken cancel = default)
    {
        var sales = await QueryAsync<(DateTime SoldAt, decimal Total)>($"select sold_at, total from dbo.sales where {Where(store)}", store, day, day, cancel);
        return sales.GroupBy(s => s.SoldAt.ToUk().Hour)
            .Select(h => new HourSales(h.Key, h.Sum(s => s.Total)))
            .OrderBy(h => h.Hour)
            .ToList();
    }

    private async Task<List<T>> QueryAsync<T>(string sql, string? store, DateOnly from, DateOnly to, CancellationToken cancel)
    {
        await using var db = new SqlConnection(settings.ConnectionString);
        return await db.ReadAsync<T>(sql, new { store = Sql.Ansi(store), from = from.ToDateTime(default), to = to.ToDateTime(default) }, cancel);
    }
}
