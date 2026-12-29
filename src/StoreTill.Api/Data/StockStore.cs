using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;

namespace StoreTill.Api.Data;

public class StockStore(DatabaseSettings settings) : IStockStore
{
    public Task<bool> CountAsync(Guid formId, string store, IReadOnlyCollection<CountLine> lines, string who)
    {
        Check(lines.Select(l => l.Barcode), lines.Select(l => l.CountedAt));
        return Sql.InStoresAsync(settings, [store], (db, transaction) => db.ExecuteScalarAsync<bool>("""
            if exists (select 1 from dbo.stock_counts where form_id = @formId)
            begin
                select cast(0 as bit);
                return;
            end

            insert into dbo.stock_counts (form_id, store, who) values (@formId, @store, @who);
            insert into dbo.stock_count_lines (form_id, barcode, quantity, counted_at)
            select @formId, barcode, quantity,
                   -- Nothing was counted in the future.
                   case when counted_at > sysutcdatetime() then sysutcdatetime() else counted_at end
            from openjson(@lines) with (barcode varchar(20) '$.Barcode', quantity int '$.Quantity', counted_at datetime2(3) '$.CountedAt');

            -- An older count never replaces a newer one.
            declare @count table (barcode varchar(20) not null primary key, quantity int not null, counted_at datetime2(3) not null);
            insert into @count (barcode, quantity, counted_at)
            select l.barcode, l.quantity, l.counted_at
            from dbo.stock_count_lines as l
            left join dbo.stock as t on t.store = @store and t.barcode = l.barcode
            where l.form_id = @formId and (t.counted_at is null or t.counted_at <= l.counted_at);

            -- The sales since are read a day at a time, as they are kept in that order. The till's day can be one
            -- either side of the day here, and a till with a fast clock can be further ahead.
            declare @last date = dateadd(day, 1, sysutcdatetime());
            declare @days table (day date not null primary key);
            declare @day date = (select dateadd(day, -1, min(counted_at)) from @count);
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
            -- Sales, less the refunds that went back on the shelf.
            sold as
            (
                select c.barcode, sum(cast(l.quantity as bigint)) as quantity
                from later as s
                join dbo.sale_lines as l on l.trading_day = s.trading_day and l.sale_id = s.id
                join @count as c on c.barcode = l.barcode
                where s.sold_at > c.counted_at and s.received_at > c.counted_at and (s.refund_of is null or s.restock = 1)
                group by c.barcode
            ),
            delivered as
            (
                select c.barcode, sum(cast(l.quantity as bigint)) as quantity
                from dbo.deliveries as d
                join dbo.delivery_lines as l on l.form_id = d.form_id
                join @count as c on c.barcode = l.barcode
                where d.store = @store and d.arrived_at > c.counted_at
                group by c.barcode
            )
            merge dbo.stock as t
            using (select c.barcode, c.quantity - coalesce(s.quantity, 0) + coalesce(d.quantity, 0) as quantity, c.counted_at
                   from @count as c
                   left join sold as s on s.barcode = c.barcode
                   left join delivered as d on d.barcode = c.barcode) as c
            on t.store = @store and t.barcode = c.barcode
            when matched then
                update set quantity = c.quantity, counted_at = c.counted_at
            when not matched then
                insert (store, barcode, quantity, counted_at) values (@store, c.barcode, c.quantity, c.counted_at);

            select cast(1 as bit);
            """, new { formId, store = Sql.Ansi(store), who, lines = JsonSerializer.Serialize(lines) }, transaction));
    }

    public Task<bool> DeliverAsync(Guid formId, string store, string note, DateTime arrivedAt, IReadOnlyCollection<DeliveryLine> lines, string who)
    {
        Check(lines.Select(l => l.Barcode), [arrivedAt]);
        return Sql.InStoresAsync(settings, [store], (db, transaction) => db.ExecuteScalarAsync<bool>("""
            if exists (select 1 from dbo.deliveries where form_id = @formId or (store = @store and note = @note))
            begin
                select cast(0 as bit);
                return;
            end

            -- Nothing has arrived in the future.
            if @arrivedAt > sysutcdatetime()
                set @arrivedAt = sysutcdatetime();
            insert into dbo.deliveries (form_id, store, note, arrived_at, who) values (@formId, @store, @note, @arrivedAt, @who);
            insert into dbo.delivery_lines (form_id, barcode, quantity)
            select @formId, barcode, quantity
            from openjson(@lines) with (barcode varchar(20) '$.Barcode', quantity int '$.Quantity');

            update t
            set quantity += l.quantity
            from dbo.stock as t
            join dbo.delivery_lines as l on l.form_id = @formId and l.barcode = t.barcode
            join dbo.deliveries as d on d.form_id = l.form_id
            -- The saved time, rounded the same way as the count's.
            where t.store = @store and d.arrived_at > t.counted_at;

            select cast(1 as bit);
            """, new { formId, store = Sql.Ansi(store), note, arrivedAt, who, lines = JsonSerializer.Serialize(lines) }, transaction));
    }

    // Checked before the lock is taken. A count reads the sales day by day since its time, so a very old one
    // would hold up the shop for a long while.
    private static void Check(IEnumerable<string> barcodes, IEnumerable<DateTime> times)
    {
        if (barcodes.GroupBy(b => b).FirstOrDefault(g => g.Count() > 1) is { } twice)
            throw new ArgumentException($"Item {twice.Key} is there twice.");
        if (times.Any(t => t.Year < 2020))
            throw new ArgumentException("Times before 2020 are not accepted.");
    }

    public async Task<List<Recount>> ToRecountAsync(string store, CancellationToken cancel = default)
    {
        await using var db = new SqlConnection(settings.ConnectionString);
        return await db.ReadAsync<Recount>("""
            select barcode as Barcode, 'Below zero' as Why
            from dbo.stock
            where store = @store and quantity < 0
            union
            select l.barcode, 'A refund did not say if the item went back on the shelf'
            from dbo.sales as s
            join dbo.sale_lines as l on l.trading_day = s.trading_day and l.sale_id = s.id
            join dbo.stock as c on c.store = s.store and c.barcode = l.barcode
            where s.store = @store and s.refund_of is not null and s.restock is null
              and s.sold_at > c.counted_at and s.received_at > c.counted_at
            union
            select l.barcode, 'A refund could not be accepted'
            from dbo.refund_exceptions as e
            join dbo.refund_exception_lines as l on l.id = e.id
            join dbo.stock as c on c.store = e.store and c.barcode = l.barcode
            where e.store = @store and e.sold_at > c.counted_at and e.received_at > c.counted_at
              -- A damaged one couldn't have added to the stock anyway.
              and (e.restock is null or e.restock = 1)
            order by Barcode, Why
            """, new { store = Sql.Ansi(store) }, cancel);
    }
}
