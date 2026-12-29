using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;

namespace StoreTill.Api.Data;

public class StockStore(DatabaseSettings settings) : IStockStore
{
    public Task<bool> CountAsync(Guid formId, string store, IReadOnlyCollection<CountLine> lines, string who) =>
        Sql.InStoresAsync(settings, [store], (db, transaction) => db.ExecuteScalarAsync<bool>("""
            if exists (select 1 from dbo.stock_counts where form_id = @formId)
            begin
                select cast(0 as bit);
                return;
            end

            insert into dbo.stock_counts (form_id, store, who) values (@formId, @store, @who);
            insert into dbo.stock_count_lines (form_id, barcode, quantity, counted_at)
            select @formId, barcode, quantity, counted_at
            from openjson(@lines) with (barcode varchar(20) '$.Barcode', quantity int '$.Quantity', counted_at datetime2(3) '$.CountedAt');

            merge dbo.stock as t
            using (select @store as store, barcode, quantity, counted_at from dbo.stock_count_lines where form_id = @formId) as c
            on t.store = c.store and t.barcode = c.barcode
            when matched then
                update set quantity = c.quantity, counted_at = c.counted_at
            when not matched then
                insert (store, barcode, quantity, counted_at) values (c.store, c.barcode, c.quantity, c.counted_at);

            select cast(1 as bit);
            """, new { formId, store = Sql.Ansi(store), who, lines = JsonSerializer.Serialize(lines) }, transaction));

    public Task<bool> DeliverAsync(Guid formId, string store, string note, DateTime arrivedAt, IReadOnlyCollection<DeliveryLine> lines, string who) =>
        Sql.InStoresAsync(settings, [store], (db, transaction) => db.ExecuteScalarAsync<bool>("""
            if exists (select 1 from dbo.deliveries where form_id = @formId or (store = @store and note = @note))
            begin
                select cast(0 as bit);
                return;
            end

            insert into dbo.deliveries (form_id, store, note, arrived_at, who) values (@formId, @store, @note, @arrivedAt, @who);
            insert into dbo.delivery_lines (form_id, barcode, quantity)
            select @formId, barcode, quantity
            from openjson(@lines) with (barcode varchar(20) '$.Barcode', quantity int '$.Quantity');

            update t
            set quantity += l.quantity
            from dbo.stock as t
            join dbo.delivery_lines as l on l.form_id = @formId and l.barcode = t.barcode
            where t.store = @store;

            select cast(1 as bit);
            """, new { formId, store = Sql.Ansi(store), note, arrivedAt, who, lines = JsonSerializer.Serialize(lines) }, transaction));

    public async Task<List<Recount>> ToRecountAsync(string store)
    {
        await using var db = new SqlConnection(settings.ConnectionString);
        return (await db.QueryAsync<Recount>("""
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
            """, new { store = Sql.Ansi(store) })).ToList();
    }
}
