using Dapper;
using Microsoft.Data.SqlClient;
using StoreTill.Core;

namespace StoreTill.Api.Data;

public class SaleStore(DatabaseSettings settings) : ISaleStore
{
    public async Task<IEnumerable<Product>> ProductsAsync(CancellationToken cancel = default)
    {
        await using var db = new SqlConnection(settings.ConnectionString);
        return await db.ReadAsync<Product>("select barcode, name, price from dbo.products order by name", null, cancel);
    }

    /// <summary>
    /// Stores new sales with their items, and says what happened to each.
    /// A till that never got our reply sends the batch again, and the sales already here are left alone.
    /// </summary>
    public async Task<List<SaleReply>> SaveSalesAsync(IReadOnlyCollection<Sale> sales)
    {
        var replies = new List<SaleReply>();
        foreach (var part in Sql.Parts(sales))
            replies.AddRange(await SavePartAsync(part));
        return replies;
    }

    private Task<List<SaleReply>> SavePartAsync(List<Sale> sales) =>
        Sql.InStoresAsync(settings, sales.Select(x => x.Store), async (db, transaction) =>
            (await db.QueryAsync<(Guid Id, string Result)>($"""
                set xact_abort on;
                declare @new table (id uniqueidentifier not null primary key, received_at datetime2(3) not null);

                insert into dbo.sales (id, store, till, trading_day, sold_at, payment, total, sold_by, receipt)
                output inserted.id, inserted.received_at into @new
                select id, store, till, trading_day, sold_at, payment, total, sold_by, receipt
                from @sales as sent
                where not exists (select 1 from dbo.sales as s where s.id = sent.id);

                insert into dbo.sale_lines (trading_day, sale_id, line_number, barcode, name, quantity, unit_price)
                select s.trading_day, l.sale_id, l.line_number, l.barcode, l.name, l.quantity, l.unit_price
                from @lines as l
                join @new as n on n.id = l.sale_id
                join @sales as s on s.id = l.sale_id;

                {Sql.TakeFromStock}

                {Sql.AddToDailyItems}

                select sent.id,
                       case when n.id is not null then 'Stored'
                            when s.refund_of is null and s.store = sent.store and s.till = sent.till and s.trading_day = sent.trading_day
                                 and s.payment = sent.payment and s.total = sent.total then 'AlreadyStored'
                            else 'DifferentSale'
                       end
                from @sales as sent
                join dbo.sales as s on s.id = sent.id
                left join @new as n on n.id = sent.id;
                """, new
                {
                    sales = Sql.SaleRows(sales).AsTableValuedParameter("dbo.sale_rows_3"),
                    lines = Sql.LineRows(sales).AsTableValuedParameter("dbo.sale_line_rows")
                }, transaction)).Select(r => new SaleReply(r.Id, Enum.Parse<SaleResult>(r.Result))).ToList());

    /// <summary>Notes why sales were refused, for support. One sent again is only noted once.</summary>
    public async Task KeepRefusedAsync(string store, int till, IEnumerable<(Sale Sale, string Reason)> refused)
    {
        await using var db = new SqlConnection(settings.ConnectionString);
        await db.ExecuteAsync("""
            insert into dbo.refused_sales (store, till, id, receipt, trading_day, total, reason)
            select @store, @till, @Id, @Receipt, @TradingDay, @Total, @Reason
            where not exists (select 1 from dbo.refused_sales with (updlock, serializable) where store = @store and till = @till and id = @Id)
            """, refused.Select(r => new
        {
            store = Sql.Ansi(store), till, r.Sale.Id, r.Sale.Receipt, TradingDay = r.Sale.TradingDay.ToDateTime(default),
            // The total can be what was wrong with it.
            Total = SaleRules.IsMoney(r.Sale.Total) ? r.Sale.Total : (decimal?)null, r.Reason
        }));
        // Only the newest are kept, so a till's key in the wrong hands can't fill the database.
        await db.ExecuteAsync("""
            delete from dbo.refused_sales
            where store = @store and till = @till
              and id not in (select top 100 id from dbo.refused_sales where store = @store and till = @till order by refused_at desc, receipt desc)
            """, new { store = Sql.Ansi(store), till });
    }
}
