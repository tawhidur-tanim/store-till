using System.Globalization;
using Dapper;
using Microsoft.Data.SqlClient;
using StoreTill.Api.Data;

namespace StoreTill.Api.Support;

public record TillRow(string Store, int Till, string? Problem, DateTime? LastSeen, string? Version, int Waiting, int Refused);
public record RefundRow(DateTime SoldAt, string Payment, decimal Total, string? SoldBy, string? ApprovedBy, string? Problem);
public record ReceiptRow(Guid Id, DateTime SoldAt, string Payment, decimal Total, string? SoldBy, bool IsRefund, string? Problem, int Found);
public record ReceiptLine(string Name, int Quantity, decimal UnitPrice, int Returned);
public record RefundTotal(int Till, int Number, decimal Value, int Kept, decimal KeptValue);
public record RefusedRow(int? Receipt, DateTime TradingDay, decimal? Total, string Reason);
public record TillEvent(long Id, DateTime At, string What, string Who);

/// <summary>What support needs to know about the tills.</summary>
public class TillReport(DatabaseSettings settings)
{
    // Tills report every five minutes, so three missed reports means something is wrong.
    // A till sends 200 sales at a time, so only a few should ever be waiting. 100 is hours of selling that haven't arrived.
    private const string Rows = """
        select store as Store, till as Till,
               case when key_hash is null then 'Not set up'
                    when blocked_at is not null then 'Blocked'
                    when last_seen_at is null or last_seen_at < dateadd(minute, -15, sysutcdatetime()) then 'Not heard from'
                    when waiting >= 100 then 'Sales waiting'
                    when clock_ahead not between -300 and 300 then 'Clock wrong'
                    when refused > 0 then 'Sales refused'
               end as Problem,
               last_seen_at as LastSeen, version as Version, waiting as Waiting, refused as Refused
        from dbo.tills
        """;
    // A till with no key and no code isn't waiting to be set up, like the ones the load tool adds. It is left off the problem list.
    private const string Listed = $"""
        from ({Rows} where @store is not null or key_hash is not null or code_hash is not null) as t
        where (@store is null and Problem is not null) or Store = @store
        """;

    /// <summary>One store's tills, or without a store the first 100 that have a problem.</summary>
    public async Task<IEnumerable<TillRow>> TillsAsync(string? store, CancellationToken cancel = default)
    {
        await using var db = new SqlConnection(settings.ConnectionString);
        return await db.ReadAsync<TillRow>($"""
            select top 100 *
            {Listed}
            order by case Problem when 'Not heard from' then 1 when 'Sales waiting' then 2 when 'Clock wrong' then 3 when 'Sales refused' then 4 when 'Blocked' then 5 else 6 end, Store, Till
            """, new { store = Store(store) }, cancel);
    }

    /// <summary>How many tills the list would have if it wasn't cut.</summary>
    public async Task<int> CountAsync(string? store, CancellationToken cancel = default)
    {
        await using var db = new SqlConnection(settings.ConnectionString);
        return (await db.ReadAsync<int>($"select count(*) {Listed}", new { store = Store(store) }, cancel)).Single();
    }

    public async Task<TillRow?> TillAsync(string store, int till, CancellationToken cancel = default)
    {
        await using var db = new SqlConnection(settings.ConnectionString);
        return (await db.ReadAsync<TillRow>($"{Rows} where store = @store and till = @till", new { store = Store(store), till }, cancel)).SingleOrDefault();
    }

    public async Task<IEnumerable<TillEvent>> EventsAsync(string store, int till, CancellationToken cancel = default)
    {
        await using var db = new SqlConnection(settings.ConnectionString);
        return await db.ReadAsync<TillEvent>("""
            select top 20 e.id as Id, e.at as At, e.what as What, e.who as Who
            from dbo.till_events as e
            join dbo.tills as t on t.id = e.till_id
            where t.store = @store and t.till = @till
            order by e.id desc
            """, new { store = Store(store), till }, cancel);
    }

    /// <summary>Sales and refunds of that day which the till dated more than 5 minutes after head office got them.</summary>
    public async Task<int> DatedAheadAsync(string store, int till, DateOnly day, CancellationToken cancel = default)
    {
        await using var db = new SqlConnection(settings.ConnectionString);
        return (await db.ReadAsync<int>("""
            select count(*)
            from (select store, till, trading_day, sold_at, received_at from dbo.sales
                  union all
                  select store, till, trading_day, sold_at, received_at from dbo.refund_exceptions) as s
            where trading_day = cast(@day as date) and store = @store and till = @till and sold_at > dateadd(minute, 5, received_at)
            """, new { store = Store(store), till, day = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) }, cancel)).Single();
    }

    /// <summary>
    /// The newest 20 sales that were refused, whatever day is being looked at. One accepted since is left out,
    /// unless it was refused because another sale already had its id.
    /// </summary>
    public async Task<IEnumerable<RefusedRow>> RefusedAsync(string store, int till, CancellationToken cancel = default)
    {
        await using var db = new SqlConnection(settings.ConnectionString);
        return await db.ReadAsync<RefusedRow>("""
            select top 20 receipt as Receipt, cast(trading_day as datetime2) as TradingDay, total as Total, reason as Reason
            from dbo.refused_sales as r
            where store = @store and till = @till
              and (reason = @usedId
                   or (not exists (select 1 from dbo.sales where id = r.id) and not exists (select 1 from dbo.refund_exceptions where id = r.id)))
            order by refused_at desc, receipt desc
            """, new { store = Store(store), till, usedId = SaleRules.UsedId }, cancel);
    }

    /// <summary>The day's refunds, with who approved them. A problem means the till paid one out that head office could not accept.</summary>
    public async Task<IEnumerable<RefundRow>> RefundsAsync(string store, int till, DateOnly day, CancellationToken cancel = default)
    {
        await using var db = new SqlConnection(settings.ConnectionString);
        return await db.ReadAsync<RefundRow>("""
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
            """, new { store = Store(store), till, day = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) }, cancel);
    }

    /// <summary>
    /// What each till of a store paid back that day. Kept counts the refunds head office could not accept,
    /// which are part of the number too, because the money has gone.
    /// </summary>
    public async Task<IEnumerable<RefundTotal>> RefundTotalsAsync(string store, DateOnly day, CancellationToken cancel = default)
    {
        await using var db = new SqlConnection(settings.ConnectionString);
        return await db.ReadAsync<RefundTotal>("""
            select till as Till, count(*) as Number, -sum(total) as Value,
                   sum(kept) as Kept, -sum(case when kept = 1 then total else 0 end) as KeptValue
            from (select till, total, 0 as kept
                  from dbo.sales
                  where store = @store and trading_day = cast(@day as date) and refund_of is not null
                  union all
                  select till, total, 1
                  from dbo.refund_exceptions
                  where store = @store and trading_day = cast(@day as date)) as refunds
            group by till
            """, new { store = Store(store), day = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) }, cancel);
    }

    /// <summary>The sale on a receipt, and how many of each item have come back since.</summary>
    public async Task<(ReceiptRow Sale, List<ReceiptLine> Lines)?> ReceiptAsync(string store, int till, DateOnly day, int receipt, CancellationToken cancel = default)
    {
        await using var db = new SqlConnection(settings.ConnectionString);
        // A till whose file was replaced starts its numbers again, so there can be more than one. The newest wins.
        var sale = (await db.ReadAsync<ReceiptRow>("""
            select s.id as Id, s.sold_at as SoldAt, s.payment as Payment, s.total as Total, seller.name as SoldBy,
                   cast(case when s.refund_of is null then 0 else 1 end as bit) as IsRefund, s.reason as Problem, count(*) over () as Found
            from
            (
                select id, store, till, trading_day, sold_at, payment, total, refund_of, sold_by, receipt, null as reason from dbo.sales
                union all
                select id, store, till, trading_day, sold_at, payment, total, refund_of, sold_by, receipt, reason from dbo.refund_exceptions
            ) as s
            left join dbo.shop_staff as seller on seller.store = s.store and seller.number = s.sold_by
            where s.trading_day = cast(@day as date) and s.store = @store and s.till = @till and s.receipt = @receipt
            order by s.sold_at desc
            """, new { store = Store(store), till, day = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), receipt }, cancel)).FirstOrDefault();
        if (sale is null)
            return null;
        var lines = await db.ReadAsync<ReceiptLine>("""
            select l.name as Name, l.quantity as Quantity, l.unit_price as UnitPrice,
                   (select coalesce(-sum(back.quantity), 0)
                    from dbo.sales as r
                    join dbo.sale_lines as back on back.trading_day = r.trading_day and back.sale_id = r.id
                    where r.refund_of = l.sale_id and back.barcode = l.barcode and back.unit_price = l.unit_price) as Returned
            from dbo.sale_lines as l
            where l.trading_day = cast(@day as date) and l.sale_id = @Id
            order by l.line_number
            """, new { sale.Id, day = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) }, cancel);
        return (sale, lines.ToList());
    }

    private static DbString Store(string? store) => new() { Value = store, IsAnsi = true, Length = 10 };
}
