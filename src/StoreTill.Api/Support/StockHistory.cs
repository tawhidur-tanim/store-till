using Dapper;
using Microsoft.Data.SqlClient;
using StoreTill.Api.Data;

namespace StoreTill.Api.Support;

public record StockEvent(DateTime At, string Kind, long Quantity, string? Who);

public record StockDay(DateOnly Day, long Sold, long Back, long Delivered, IReadOnlyList<StockEvent> Counts, long? OnHand);

// How one item's stock moved, day by day.
public class StockHistory(DatabaseSettings settings)
{
    public const int Days = 30;

    public async Task<List<StockDay>> DaysAsync(string store, string barcode, DateOnly today, CancellationToken cancel = default)
    {
        var first = today.AddDays(1 - Days);
        var events = await EventsAsync(store, barcode, first.ToDateTime(default).ToUtc(), cancel);
        var days = new List<StockDay>();
        long? onHand = null;
        var next = 0;
        for (var day = first; day <= today; day = day.AddDays(1))
        {
            long sold = 0, back = 0, delivered = 0;
            var counts = new List<StockEvent>();
            for (; next < events.Count && DateOnly.FromDateTime(events[next].At.ToUk()) <= day; next++)
            {
                var e = events[next];
                var shown = DateOnly.FromDateTime(e.At.ToUk()) == day;
                switch (e.Kind)
                {
                    case "Counted":
                        onHand = e.Quantity;
                        if (shown)
                            counts.Add(e);
                        break;
                    case "Sold":
                        onHand -= e.Quantity;
                        sold += shown ? e.Quantity : 0;
                        break;
                    case "Back":
                        onHand += e.Quantity;
                        back += shown ? e.Quantity : 0;
                        break;
                    default:
                        onHand += e.Quantity;
                        delivered += shown ? e.Quantity : 0;
                        break;
                }
            }
            days.Add(new StockDay(day, sold, back, delivered, counts, onHand));
        }
        days.Reverse();
        return days;
    }

    // A count comes after anything at the same moment.
    private async Task<List<StockEvent>> EventsAsync(string store, string barcode, DateTime from, CancellationToken cancel)
    {
        await using var db = new SqlConnection(settings.ConnectionString);
        return await db.ReadAsync<StockEvent>("""
            declare @since datetime2(3) = coalesce(
                (select max(l.counted_at)
                 from dbo.stock_counts as c
                 join dbo.stock_count_lines as l on l.form_id = c.form_id
                 where c.store = @store and l.barcode = @barcode and l.counted_at <= @from), @from);

            -- The till's day can be one out.
            declare @first date = dateadd(day, -1, @since);

            with events as
            (
                select case when s.sold_at < s.received_at then s.sold_at else s.received_at end as at,
                       case when s.refund_of is null then 'Sold' else 'Back' end as kind,
                       cast(abs(l.quantity) as bigint) as quantity, cast(null as nvarchar(256)) as who, 0 as counted, cast(null as datetime2(3)) as saved_at
                from dbo.sales as s
                join dbo.sale_lines as l on l.trading_day = s.trading_day and l.sale_id = s.id
                where s.store = @store and s.trading_day >= @first and l.barcode = @barcode and (s.refund_of is null or s.restock = 1)
                union all
                select d.arrived_at, 'Delivered', l.quantity, d.who, 0, null
                from dbo.deliveries as d
                join dbo.delivery_lines as l on l.form_id = d.form_id
                where d.store = @store and l.barcode = @barcode
                union all
                select l.counted_at, 'Counted', l.quantity, c.who, 1, c.saved_at
                from dbo.stock_counts as c
                join dbo.stock_count_lines as l on l.form_id = c.form_id
                where c.store = @store and l.barcode = @barcode
            )
            select at as At, kind as Kind, quantity as Quantity, who as Who
            from events
            where at >= @since
            order by at, counted, saved_at
            """, new { store = Sql.Ansi(store), barcode = new DbString { Value = barcode, IsAnsi = true, Length = 20 }, from }, cancel);
    }
}
