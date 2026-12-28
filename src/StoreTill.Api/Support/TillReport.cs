using Dapper;
using Microsoft.Data.SqlClient;

namespace StoreTill.Api.Support;

public record TillRow(string Store, int Till, string? Problem, DateTime? LastSeen, string? Version, int Waiting, int Refused);
public record PaidOutRefund(DateTime SoldAt, string Payment, decimal Total, string Reason);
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

    /// <summary>Refunds the till paid out that head office could not accept.</summary>
    public async Task<IEnumerable<PaidOutRefund>> PaidOutRefundsAsync(string store, int till, DateOnly day)
    {
        await using var db = new SqlConnection(connectionString);
        return await db.QueryAsync<PaidOutRefund>("""
            select sold_at as SoldAt, payment as Payment, total as Total, reason as Reason
            from dbo.refund_exceptions
            where trading_day = cast(@day as date) and store = @store and till = @till
            order by sold_at
            """, new { store = Store(store), till, day = day.ToString("yyyy-MM-dd") });
    }

    private static DbString Store(string? store) => new() { Value = store, IsAnsi = true, Length = 10 };
}
