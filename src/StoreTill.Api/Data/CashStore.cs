using Dapper;
using Microsoft.Data.SqlClient;
using StoreTill.Core;

namespace StoreTill.Api.Data;

public class CashStore(DatabaseSettings settings) : ICashStore
{
    public async Task<IEnumerable<TillTotals>> DayAsync(string store, DateOnly day)
    {
        await using var db = new SqlConnection(settings.ConnectionString);
        // The full join keeps a till that was counted but sold nothing, and one that sold but was not counted.
        // A till only counts once all its sales are uploaded, so cash that arrives after the count was taken after it.
        // Both times are head office's, because a till's clock can be wrong.
        return await db.QueryAsync<TillTotals>("""
            select coalesce(s.till, c.till) as Till,
                   coalesce(s.sales, 0)     as Sales,
                   coalesce(s.cash, 0)      as Cash,
                   coalesce(s.card, 0)      as Card,
                   c.counted                as Counted,
                   c.counted_by             as CountedBy,
                   cast(case when s.last_received > c.counted_at then 1 else 0 end as bit) as SoldSinceCount
            from (select till,
                         sum(case when refund_of is null then 1 else 0 end)    as sales,
                         sum(case when payment = 'Cash' then total else 0 end) as cash,
                         sum(case when payment = 'Card' then total else 0 end) as card,
                         max(case when payment = 'Cash' then received_at end) as last_received
                  from (select till, received_at, payment, total, refund_of
                        from dbo.sales
                        where store = @store and trading_day = cast(@day as date)
                        union all
                        select till, received_at, payment, total, refund_of
                        from dbo.refund_exceptions
                        where store = @store and trading_day = cast(@day as date)) as entries
                  group by till) as s
            full join (select till, counted, counted_by, counted_at
                       from dbo.cash_counts
                       where store = @store and trading_day = cast(@day as date)) as c on c.till = s.till
            order by Till
            """, new { store = Sql.Ansi(store), day = day.ToString("yyyy-MM-dd") });
    }

    /// <summary>What could explain a till's difference. Empty if it wasn't counted or matches.</summary>
    public async Task<List<CashClue>> ExplainAsync(string store, DateOnly day, TillTotals? totals)
    {
        if (totals is not { SoldSinceCount: false, Difference: { } difference } || difference == 0)
            return [];
        var clues = await CluesAsync(store, day, totals.Till, difference);
        return clues.Concat(CountMistakes.Find(totals.Cash, totals.Counted!.Value)).ToList();
    }

    /// <summary>
    /// Finds sales and refunds that would explain the difference on their own.
    /// Something entered as cash that wasn't cash makes the till short by its total.
    /// Something entered as card that was cash makes it over by its total. Refunds have negative totals, so they work the other way round.
    /// </summary>
    private async Task<IEnumerable<CashClue>> CluesAsync(string store, DateOnly day, int till, decimal difference)
    {
        await using var db = new SqlConnection(settings.ConnectionString);
        var rows = await db.QueryAsync<ClueSale>("""
            with day_sales as
            (
                select s.id, s.sold_at, s.payment, s.total, i.items
                from dbo.sales as s
                cross apply (select string_agg(cast(concat(abs(l.quantity), ' x ', l.name) as nvarchar(max)), ', ')
                                    within group (order by l.barcode, l.unit_price) as items
                             from dbo.sale_lines as l
                             where l.trading_day = s.trading_day and l.sale_id = s.id) as i
                where s.store = @store and s.trading_day = cast(@day as date) and s.till = @till
                union all
                select id, sold_at, payment, total, null
                from dbo.refund_exceptions
                where store = @store and trading_day = cast(@day as date) and till = @till
            )
            select d.payment as Payment, d.total as Total, d.sold_at as SoldAt, d.items as Items,
                   cast(case when exists (select 1
                                          from day_sales as earlier
                                          where earlier.id <> d.id
                                            and earlier.payment = d.payment
                                            and earlier.total = d.total
                                            and earlier.items = d.items
                                            and earlier.sold_at between dateadd(minute, -2, d.sold_at) and d.sold_at)
                             then 1 else 0 end as bit) as Repeated
            from day_sales as d
            where (d.payment = 'Cash' and d.total = -@difference)
               or (d.payment = 'Card' and d.total = @difference)
            order by Repeated desc, d.sold_at
            """, new { store = Sql.Ansi(store), day = day.ToString("yyyy-MM-dd"), till, difference });

        return rows.Select(r => new CashClue(
            r.Payment == "Card" ? ClueKind.CardShouldBeCash
                : r.Repeated && r.Total > 0 ? ClueKind.EnteredTwice
                : ClueKind.CashShouldBeCard,
            r.Total, new DateTimeOffset(r.SoldAt, TimeSpan.Zero), r.Items));
    }

    private record ClueSale(string Payment, decimal Total, DateTime SoldAt, string? Items, bool Repeated);

    /// <summary>Counting the same till again replaces the first count.</summary>
    public async Task CountAsync(string store, DateOnly day, int till, CashCount count)
    {
        await using var db = new SqlConnection(settings.ConnectionString);
        await db.ExecuteAsync("""
            set xact_abort on;
            begin transaction;
            update dbo.cash_counts with (updlock, serializable)
            set counted = @Counted, counted_by = @CountedBy, counted_at = sysutcdatetime()
            where store = @store and trading_day = cast(@day as date) and till = @till;
            if @@rowcount = 0
                insert into dbo.cash_counts (store, trading_day, till, counted, counted_by)
                values (@store, @day, @till, @Counted, @CountedBy);
            commit;
            """, new { store = Sql.Ansi(store), day = day.ToString("yyyy-MM-dd"), till, count.Counted, count.CountedBy });
    }
}
