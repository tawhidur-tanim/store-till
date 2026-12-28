using Dapper;
using Microsoft.Data.SqlClient;

namespace StoreTill.Api.Support;

public record TillRow(string Store, int Till, string? Problem, DateTime? LastSeen, string? Version, int Waiting, int Refused);
public record RefundRow(DateTime SoldAt, string Payment, decimal Total, string? SoldBy, string? ApprovedBy, string? Problem);
public record TillEvent(DateTime At, string What, string Who);

/// <summary>What support needs to know about the tills.</summary>
public class TillReport(string connectionString)
{
    // Tills report every five minutes, so three missed reports means something is wrong.
    private const string Rows = """
        select store as Store, till as Till,
               case when key_hash is null then 'Not set up'
                    when blocked_at is not null then 'Blocked'
                    when refused > 0 then 'Sales refused'
                    when last_seen_at is null or last_seen_at < dateadd(minute, -15, sysutcdatetime()) then 'Not heard from'
               end as Problem,
               last_seen_at as LastSeen, version as Version, waiting as Waiting, refused as Refused
        from dbo.tills
        """;

    /// <summary>One store's tills, or without a store the first 100 that have a problem.</summary>
    public async Task<IEnumerable<TillRow>> TillsAsync(string? store)
    {
        await using var db = new SqlConnection(connectionString);
        return await db.QueryAsync<TillRow>($"""
            select top 100 *
            from ({Rows}) as t
            where (@store is null and Problem is not null) or Store = @store
            order by case Problem when 'Sales refused' then 1 when 'Not heard from' then 2 when 'Blocked' then 3 else 4 end, Store, Till
            """, new { store = Store(store) });
    }

    public async Task<TillRow?> TillAsync(string store, int till)
    {
        await using var db = new SqlConnection(connectionString);
        return await db.QuerySingleOrDefaultAsync<TillRow>($"{Rows} where store = @store and till = @till", new { store = Store(store), till });
    }

    public async Task<IEnumerable<TillEvent>> EventsAsync(string store, int till)
    {
        await using var db = new SqlConnection(connectionString);
        return await db.QueryAsync<TillEvent>("""
            select top 20 e.at as At, e.what as What, e.who as Who
            from dbo.till_events as e
            join dbo.tills as t on t.id = e.till_id
            where t.store = @store and t.till = @till
            order by e.at desc
            """, new { store = Store(store), till });
    }

    /// <summary>The day's refunds, with who approved them. A problem means the till paid one out that head office could not accept.</summary>
    public async Task<IEnumerable<RefundRow>> RefundsAsync(string store, int till, DateOnly day)
    {
        await using var db = new SqlConnection(connectionString);
        return await db.QueryAsync<RefundRow>("""
            select r.sold_at as SoldAt, r.payment as Payment, r.total as Total, seller.name as SoldBy, approver.name as ApprovedBy, r.problem as Problem
            from (select store, till, trading_day, sold_at, payment, total, sold_by, approved_by, null as problem
                  from dbo.sales
                  where refund_of is not null
                  union all
                  select store, till, trading_day, sold_at, payment, total, sold_by, approved_by, reason
                  from dbo.refund_exceptions) as r
            left join dbo.shop_staff as seller on seller.store = r.store and seller.number = r.sold_by
            left join dbo.shop_staff as approver on approver.store = r.store and approver.number = r.approved_by
            where r.trading_day = cast(@day as date) and r.store = @store and r.till = @till
            order by r.sold_at
            """, new { store = Store(store), till, day = day.ToString("yyyy-MM-dd") });
    }

    private static DbString Store(string? store) => new() { Value = store, IsAnsi = true, Length = 10 };
}
