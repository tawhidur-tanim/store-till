using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using StoreTill.Api.Data;

namespace StoreTill.Api.Support;

/// <summary>An item in a shop. OnHand is empty until it has been counted.</summary>
public record StockRow(string Barcode, string Name, long? OnHand, DateTime? CountedAt, string? CountedBy);

/// <summary>Something that changed an item's stock: Sold, Back, Delivered or Counted.</summary>
public record StockEvent(DateTime At, string Kind, long Quantity, string? Who);

/// <summary>One day of an item's history. OnHand is what there was at the end of it, empty before the first count.</summary>
public record StockDay(DateOnly Day, long Sold, long Back, long Delivered, IReadOnlyList<StockEvent> Counts, long? OnHand);

/// <summary>Who booked a delivery note in, and when.</summary>
public record BookedDelivery(Guid FormId, DateTime SavedAt, string Who);

/// <summary>A counted item that may run out soon. Sold is what went, less returns, in the days looked at.</summary>
public record LowStock(string Barcode, string Name, long OnHand, long Sold)
{
    public decimal SoldADay => (decimal)Sold / StockReport.SalesDays;
    // Multiplied first, so whole numbers stay whole. Below zero there is nothing on the shelf.
    public decimal DaysLeft => (decimal)Math.Max(OnHand, 0) * StockReport.SalesDays / Sold;
    public long Order => (long)Math.Ceiling((decimal)Sold * StockReport.CoverDays / StockReport.SalesDays - Math.Max(OnHand, 0));
}

/// <summary>What the stock pages show.</summary>
public class StockReport(DatabaseSettings settings, IStockStore stock)
{
    public const int PageSize = 50;
    public const int HistoryDays = 30;
    // Low stock: the average comes from this many days of sales, and an order should last this many.
    public const int SalesDays = 28;
    public const int CoverDays = 14;

    private const string Items = """
        select p.barcode as Barcode, p.name as Name, s.quantity as OnHand, s.counted_at as CountedAt
        from dbo.products as p
        left join dbo.stock as s on s.store = @store and s.barcode = p.barcode
        """;

    // Looks up who counted only the items picked. Done for every item of a big shop, it is many times slower.
    private static string WithWho(string picked, string order) => $"""
        select i.Barcode, i.Name, i.OnHand, i.CountedAt,
               (select top 1 c.who
                from dbo.stock_counts as c
                join dbo.stock_count_lines as l on l.form_id = c.form_id
                where c.store = @store and l.barcode = i.Barcode and l.counted_at = i.CountedAt
                order by c.saved_at desc) as CountedBy
        from ({picked}) as i
        order by {order}
        """;

    private const string Matches = " (@search is null or p.name like @like escape '\\' or p.barcode = @code) ";

    /// <summary>One page of a shop's items, those to count again first, with how many items there are in all.</summary>
    public async Task<(List<(StockRow Item, string? Recount)> Rows, int Total)> PageAsync(string store, string? search, int page, CancellationToken cancel = default)
    {
        var recount = (await stock.ToRecountAsync(store, cancel)).GroupBy(r => r.Barcode)
            .ToDictionary(g => g.Key, g => string.Join(". ", g.Select(r => r.Why)));
        // Sent as one value, as there can be more of them than a query takes parameters.
        var values = Values(store, search, new { first = JsonSerializer.Serialize(recount.Keys), skip = (page - 1) * PageSize, PageSize });
        await using var db = new SqlConnection(settings.ConnectionString);
        var total = (await db.ReadAsync<int>($"select count(*) from dbo.products as p where {Matches}", values, cancel)).Single();
        var rows = await db.ReadAsync<StockRow>(WithWho($"""
            select p.barcode as Barcode, p.name as Name, s.quantity as OnHand, s.counted_at as CountedAt,
                   case when p.barcode in (select barcode from openjson(@first) with (barcode varchar(20) '$')) then 0 else 1 end as Later
            from dbo.products as p
            left join dbo.stock as s on s.store = @store and s.barcode = p.barcode
            where {Matches}
            order by Later, p.name, p.barcode
            offset @skip rows fetch next @PageSize rows only
            """, "i.Later, i.Name, i.Barcode"), values, cancel);
        return (rows.Select(r => (r, recount.GetValueOrDefault(r.Barcode))).ToList(), total);
    }

    /// <summary>The first items that match, for choosing what to count or what was delivered.</summary>
    public async Task<(List<StockRow> Rows, int Total)> FindAsync(string store, string? search, int most, CancellationToken cancel = default)
    {
        var values = Values(store, search, new { most });
        await using var db = new SqlConnection(settings.ConnectionString);
        var total = (await db.ReadAsync<int>($"select count(*) from dbo.products as p where {Matches}", values, cancel)).Single();
        var rows = await db.ReadAsync<StockRow>(
            WithWho($"{Items} where {Matches} order by p.name, p.barcode offset 0 rows fetch next @most rows only", "i.Name, i.Barcode"), values, cancel);
        return (rows.ToList(), total);
    }

    public async Task<List<StockRow>> ItemsAsync(string store, IEnumerable<string> barcodes, CancellationToken cancel = default)
    {
        await using var db = new SqlConnection(settings.ConnectionString);
        // Read as varchar, like the column. Compared as nvarchar, the index on it isn't used.
        return await db.ReadAsync<StockRow>(WithWho($"""
            {Items}
            where p.barcode in (select barcode from openjson(@barcodes) with (barcode varchar(20) '$'))
            """, "i.Name, i.Barcode"), new { store = Sql.Ansi(store), barcodes = JsonSerializer.Serialize(barcodes) }, cancel);
    }

    /// <summary>The counted items that will run out before an order would be expected to last, soonest first.</summary>
    public async Task<List<LowStock>> LowAsync(string store, DateOnly today, CancellationToken cancel = default)
    {
        await using var db = new SqlConnection(settings.ConnectionString);
        var sold = await db.ReadAsync<LowStock>("""
            select p.barcode as Barcode, p.name as Name, s.quantity as OnHand, sum(d.quantity) as Sold
            from dbo.stock as s
            join dbo.products as p on p.barcode = s.barcode
            join dbo.daily_items as d on d.store = s.store and d.barcode = s.barcode
            where s.store = @store and d.trading_day between cast(@from as date) and cast(@to as date)
            group by p.barcode, p.name, s.quantity
            having sum(d.quantity) > 0
            """, new { store = Sql.Ansi(store), from = today.AddDays(1 - SalesDays).ToDateTime(default), to = today.ToDateTime(default) }, cancel);
        return sold.Where(i => i.Order > 0).OrderBy(i => i.DaysLeft).ThenBy(i => i.Name).ToList();
    }

    public async Task<BookedDelivery?> DeliveryAsync(string store, string note, CancellationToken cancel = default)
    {
        await using var db = new SqlConnection(settings.ConnectionString);
        return (await db.ReadAsync<BookedDelivery>(
            "select form_id as FormId, saved_at as SavedAt, who as Who from dbo.deliveries where store = @store and note = @note", new { store = Sql.Ansi(store), note }, cancel)).SingleOrDefault();
    }

    private static DynamicParameters Values(string store, string? search, object more)
    {
        var values = new DynamicParameters(more);
        values.Add("store", Sql.Ansi(store));
        values.Add("search", search);
        values.Add("code", new DbString { Value = search is { Length: <= 20 } ? search : null, IsAnsi = true, Length = 20 });
        // What was typed is looked for as it is, not as a pattern.
        values.Add("like", search is null ? null : $"%{search.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_").Replace("[", @"\[")}%");
        return values;
    }

    /// <summary>
    /// The last days of an item, newest first, worked out again from the sales, counts and deliveries.
    /// It follows the same rules as dbo.stock, so today ends on the number kept there.
    /// </summary>
    public async Task<List<StockDay>> HistoryAsync(string store, string barcode, DateOnly today, CancellationToken cancel = default)
    {
        var first = today.AddDays(1 - HistoryDays);
        var events = await EventsAsync(store, barcode, first.ToDateTime(default).ToUtc(), cancel);
        var days = new List<StockDay>();
        long? onHand = null;
        var next = 0;
        for (var day = first; day <= today; day = day.AddDays(1))
        {
            long sold = 0, back = 0, delivered = 0;
            var counts = new List<StockEvent>();
            // The first day also takes in what happened since the count before it.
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

    // In the order they happened. A count comes after anything at the same moment, because it already saw it.
    private async Task<List<StockEvent>> EventsAsync(string store, string barcode, DateTime from, CancellationToken cancel)
    {
        await using var db = new SqlConnection(settings.ConnectionString);
        return await db.ReadAsync<StockEvent>("""
            -- From the last count before the first day shown, if there is one.
            declare @since datetime2(3) = coalesce(
                (select max(l.counted_at)
                 from dbo.stock_counts as c
                 join dbo.stock_count_lines as l on l.form_id = c.form_id
                 where c.store = @store and l.barcode = @barcode and l.counted_at <= @from), @from);

            -- Sales are read a day at a time, as they are kept in that order.
            declare @last date = dateadd(day, 1, sysutcdatetime());
            declare @days table (day date not null primary key);
            declare @day date = dateadd(day, -1, @since);
            while @day <= @last
            begin
                insert into @days values (@day);
                set @day = dateadd(day, 1, @day);
            end;

            with later as
            (
                select s.id, s.trading_day, s.sold_at, s.received_at, s.refund_of, s.restock
                from @days as d
                join dbo.sales as s on s.trading_day = d.day and s.store = @store
                union all
                select id, trading_day, sold_at, received_at, refund_of, restock
                from dbo.sales
                where trading_day > @last and store = @store
            ),
            events as
            (
                -- Sales, and the refunds that went back on the shelf. It happened at the earlier of the two times.
                select case when s.sold_at < s.received_at then s.sold_at else s.received_at end as at,
                       case when s.refund_of is null then 'Sold' else 'Back' end as kind,
                       cast(abs(l.quantity) as bigint) as quantity, cast(null as nvarchar(256)) as who, 0 as counted, cast(null as datetime2(3)) as saved_at
                from later as s
                join dbo.sale_lines as l on l.trading_day = s.trading_day and l.sale_id = s.id
                where l.barcode = @barcode and (s.refund_of is null or s.restock = 1)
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
