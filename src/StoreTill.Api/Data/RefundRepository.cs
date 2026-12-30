using System.Data.Common;
using Dapper;
using Microsoft.Data.SqlClient;
using StoreTill.Core;

namespace StoreTill.Api.Data;

public class StoreBusyException : Exception;

public class RefundRepository(DatabaseSettings settings) : IRefundRepository
{
    static RefundRepository() => Sql.UsePreciseTimes();

    public async Task<List<SaleReply>> SaveRefundsAsync(IReadOnlyCollection<Sale> refunds)
    {
        if (refunds.Count == 0)
            return [];
        return await Sql.InStoreAsync(settings, refunds.First().Store, async (db, transaction) =>
        {
            var replies = new List<SaleReply>();
            foreach (var refund in refunds)
                replies.Add(await SaveOrNoteRefundAsync(db, refund, transaction));
            var stored = refunds.Where((_, i) => replies[i].Result == SaleResult.Stored).ToList();
            if (stored.Count > 0)
                await AddToTotalsAsync(db, stored, transaction);
            return replies;
        });
    }

    private static Task AddToTotalsAsync(SqlConnection db, List<Sale> refunds, SqlTransaction transaction) => db.ExecuteAsync($"""
        declare @new table (id uniqueidentifier not null primary key, received_at datetime2(3) not null);
        insert into @new (id, received_at)
        select s.id, s.received_at from @sales as r join dbo.sales as s on s.id = r.id where s.restock = 1;

        {Sql.TakeFromStock}

        delete from @new;
        insert into @new (id, received_at) select s.id, s.received_at from @sales as r join dbo.sales as s on s.id = r.id;

        {Sql.AddToDailyItems}
        """, new
        {
            sales = Sql.SaleRows(refunds).AsTableValuedParameter("dbo.sale_rows_3"),
            lines = Sql.LineRows(refunds).AsTableValuedParameter("dbo.sale_line_rows")
        }, transaction);

    private static async Task<SaleReply> SaveOrNoteRefundAsync(SqlConnection db, Sale refund, SqlTransaction transaction)
    {
        // The lock is held, so its sale and refunds can't change.
        var noted = await IsSameRefundAsync(db, "dbo.refund_exceptions", refund, transaction);
        var stored = await IsSameRefundAsync(db, "dbo.sales", refund, transaction);
        if (noted == false || stored == false)
            return new SaleReply(refund.Id, SaleResult.DifferentSale, SaleRules.UsedId);
        if (stored == true)
            return new SaleReply(refund.Id, SaleResult.AlreadyStored);

        var problem = !await HasItsSaleAsync(db, refund, transaction) ? "Its sale is not here."
            : await RefundsTooMuchAsync(db, refund, transaction) ? "It is for more than was sold."
            : null;
        if (problem is null)
        {
            await InsertAsync(db, refund, transaction);
            return new SaleReply(refund.Id, SaleResult.Stored);
        }
        if (noted is null)
            await NoteExceptionAsync(db, refund, problem, transaction);
        return new SaleReply(refund.Id, SaleResult.NotAccepted, problem);
    }

    private static async Task<bool> HasItsSaleAsync(SqlConnection db, Sale refund, DbTransaction transaction) =>
        await db.ExecuteScalarAsync<int>("""
            select count(*) from dbo.sales
            where id = @RefundOf and store = @Store and refund_of is null
            """, Sql.Row(refund), transaction) > 0;

    private static async Task<bool> RefundsTooMuchAsync(SqlConnection db, Sale refund, DbTransaction transaction) =>
        await db.ExecuteScalarAsync<int>("""
            with lines as
            (
                select l.barcode, l.unit_price, l.quantity
                from (select id, trading_day from dbo.sales where id = @RefundOf
                      union all
                      select id, trading_day from dbo.sales where refund_of = @RefundOf) as s
                join dbo.sale_lines as l on l.trading_day = s.trading_day and l.sale_id = s.id
                union all
                select barcode, unit_price, quantity from @lines
            )
            select count(*)
            from (select barcode, unit_price from lines group by barcode, unit_price having sum(quantity) < 0) as below_zero
            """, new { refund.RefundOf, lines = Lines(refund) }, transaction) > 0;

    private static async Task InsertAsync(SqlConnection db, Sale refund, SqlTransaction transaction)
    {
        await db.ExecuteAsync("""
            insert into dbo.sales (id, store, till, trading_day, sold_at, payment, total, refund_of, sold_by, approved_by, receipt, restock, received_at)
            values (@Id, @Store, @Till, @TradingDay, @SoldAt, @Payment, @Total, @RefundOf, @SoldBy, @ApprovedBy, @Receipt, @Restock,
                    -- A refused one accepted later counts from when it first arrived.
                    coalesce((select received_at from dbo.refund_exceptions where id = @Id), sysutcdatetime()))
            """, Sql.Row(refund), transaction);
        await db.ExecuteAsync("""
            insert into dbo.sale_lines (trading_day, sale_id, line_number, barcode, name, quantity, unit_price)
            select @day, sale_id, line_number, barcode, name, quantity, unit_price from @lines
            """, new { day = Sql.Date(refund.TradingDay), lines = Lines(refund) }, transaction);
        // It is stored now, so the exception goes or it would count twice.
        await db.ExecuteAsync("delete from dbo.refund_exceptions where id = @Id", Sql.Row(refund), transaction);
    }

    private static async Task NoteExceptionAsync(SqlConnection db, Sale refund, string problem, SqlTransaction transaction)
    {
        await db.ExecuteAsync("""
            insert into dbo.refund_exceptions (id, store, till, trading_day, sold_at, payment, total, refund_of, sold_by, approved_by, receipt, restock, reason)
            values (@Id, @Store, @Till, @TradingDay, @SoldAt, @Payment, @Total, @RefundOf, @SoldBy, @ApprovedBy, @Receipt, @Restock, @problem)
            """, Sql.Row(refund, problem), transaction);
        await db.ExecuteAsync("""
            insert into dbo.refund_exception_lines (id, line_number, barcode, quantity)
            select sale_id, line_number, barcode, quantity from @lines
            """, new { lines = Lines(refund) }, transaction);
    }

    private static SqlMapper.ICustomQueryParameter Lines(Sale refund) =>
        Sql.LineRows([refund]).AsTableValuedParameter("dbo.sale_line_rows");

    private static Task<bool?> IsSameRefundAsync(SqlConnection db, string table, Sale refund, SqlTransaction transaction) =>
        db.ExecuteScalarAsync<bool?>($"""
            select cast(case when store = @Store and till = @Till and trading_day = cast(@TradingDay as date)
                                  and payment = @Payment and total = @Total and refund_of = @RefundOf then 1 else 0 end as bit)
            from {table}
            where id = @Id
            """, Sql.Row(refund), transaction);
}
