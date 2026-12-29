using System.Data.Common;
using Dapper;
using Microsoft.Data.SqlClient;
using StoreTill.Core;

namespace StoreTill.Api.Data;

/// <summary>Something else held the store's lock for too long. The till is told to try again.</summary>
public class StoreBusyException : Exception;

public class RefundStore(DatabaseSettings settings) : IRefundStore
{
    static RefundStore() => Sql.UsePreciseTimes();

    /// <summary>
    /// Refunds are saved one at a time for each store, because each has to be checked against the ones before it.
    /// A part of a batch shares one lock and transaction, so the store isn't held up for each refund in turn.
    /// </summary>
    public async Task<List<SaleReply>> SaveRefundsAsync(IReadOnlyCollection<Sale> refunds)
    {
        var replies = new List<SaleReply>();
        foreach (var part in Sql.Parts(refunds))
            replies.AddRange(await SavePartAsync(part));
        return replies;
    }

    private Task<List<SaleReply>> SavePartAsync(List<Sale> refunds) =>
        Sql.InStoresAsync(settings, refunds.Select(r => r.Store), async (db, transaction) =>
        {
            var replies = new List<SaleReply>();
            foreach (var refund in refunds)
                replies.Add(await SaveOrKeepRefundAsync(db, refund, transaction));
            var stored = refunds.Where((_, i) => replies[i].Result == SaleResult.Stored).ToList();
            if (stored.Count > 0)
                await AddToTotalsAsync(db, stored, transaction);
            return replies;
        });

    // Only what went back on the shelf goes back into stock. All of it comes off the daily totals.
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

    private static async Task<SaleReply> SaveOrKeepRefundAsync(SqlConnection db, Sale refund, SqlTransaction transaction)
    {
        if (await IsSameRefundAsync(db, "dbo.refund_exceptions", refund, transaction) == false)
            return new SaleReply(refund.Id, SaleResult.DifferentSale, SaleRules.UsedId);

        // So that a refund which can't be accepted can be taken out again.
        await transaction.SaveAsync("refund");
        var reply = await TrySaveRefundAsync(db, refund, transaction);
        if (reply.Result == SaleResult.Stored)
            return reply;
        await transaction.RollbackAsync("refund");
        if (reply.Result != SaleResult.KeptAsException)
            return reply;

        // Stock doesn't change, so the items are noted for the shop to count again.
        var kept = await db.ExecuteAsync("""
            insert into dbo.refund_exceptions (id, store, till, trading_day, sold_at, payment, total, refund_of, sold_by, approved_by, receipt, restock, reason)
            select @Id, @Store, @Till, @TradingDay, @SoldAt, @Payment, @Total, @RefundOf, @SoldBy, @ApprovedBy, @Receipt, @Restock, @problem
            where not exists (select 1 from dbo.refund_exceptions where id = @Id)
              and not exists (select 1 from dbo.sales where id = @Id)
            """, Sql.Row(refund, reply.Problem), transaction);
        if (kept > 0)
            await db.ExecuteAsync("""
                insert into dbo.refund_exception_lines (id, line_number, barcode, quantity)
                select sale_id, line_number, barcode, quantity from @lines
                """, new { lines = Lines(refund) }, transaction);
        return reply;
    }

    private static SqlMapper.ICustomQueryParameter Lines(Sale refund) =>
        Sql.LineRows([refund]).AsTableValuedParameter("dbo.sale_line_rows");

    /// <summary>Saves the refund if it can. KeptAsException is for one that can't be accepted, with the reason.</summary>
    private static async Task<SaleReply> TrySaveRefundAsync(SqlConnection db, Sale refund, SqlTransaction transaction)
    {
        if (await db.ExecuteScalarAsync<int>("""
                select count(*) from dbo.sales
                where id = @RefundOf and store = @Store and refund_of is null
                """, Sql.Row(refund), transaction) == 0)
            return new SaleReply(refund.Id, SaleResult.KeptAsException, "Its sale is not here.");

        try
        {
            await db.ExecuteAsync("""
                insert into dbo.sales (id, store, till, trading_day, sold_at, payment, total, refund_of, sold_by, approved_by, receipt, restock, received_at)
                values (@Id, @Store, @Till, @TradingDay, @SoldAt, @Payment, @Total, @RefundOf, @SoldBy, @ApprovedBy, @Receipt, @Restock,
                        -- One accepted after being turned down counts from when it first arrived.
                        coalesce((select received_at from dbo.refund_exceptions where id = @Id), sysutcdatetime()))
                """, Sql.Row(refund), transaction);
        }
        catch (SqlException e) when (e.Number == Sql.DuplicateKey)
        {
            return await IsSameRefundAsync(db, "dbo.sales", refund, transaction) == true
                ? new SaleReply(refund.Id, SaleResult.AlreadyStored)
                : new SaleReply(refund.Id, SaleResult.DifferentSale, SaleRules.UsedId);
        }

        // All in one go, because the store's lock is held. A line at a time, one big refund would hold it for long.
        await db.ExecuteAsync("""
            insert into dbo.sale_lines (trading_day, sale_id, line_number, barcode, name, quantity, unit_price)
            select @day, sale_id, line_number, barcode, name, quantity, unit_price from @lines
            """, new { day = refund.TradingDay.ToDateTime(default), lines = Lines(refund) }, transaction);

        if (await RefundsTooMuchAsync(db, refund, transaction))
            return new SaleReply(refund.Id, SaleResult.KeptAsException, "It is for more than was sold.");

        // It may have been kept as an exception before its sale arrived. Left there, it would count twice.
        await db.ExecuteAsync("delete from dbo.refund_exceptions where id = @Id", Sql.Row(refund), transaction);
        return new SaleReply(refund.Id, SaleResult.Stored);
    }

    /// <summary>Adds up the sale and all its refunds, including this one. No item may end up below zero.</summary>
    private static async Task<bool> RefundsTooMuchAsync(SqlConnection db, Sale refund, DbTransaction transaction) =>
        await db.ExecuteScalarAsync<int>("""
            select count(*)
            from (select l.barcode, l.unit_price
                  from (select id, trading_day from dbo.sales where id = @RefundOf
                        union all
                        select id, trading_day from dbo.sales where refund_of = @RefundOf) as s
                  join dbo.sale_lines as l on l.trading_day = s.trading_day and l.sale_id = s.id
                  group by l.barcode, l.unit_price
                  having sum(l.quantity) < 0) as below_zero
            """, Sql.Row(refund), transaction) > 0;

    /// <summary>Compares the refund with the row that has its id. Null means there is no such row.</summary>
    private static Task<bool?> IsSameRefundAsync(SqlConnection db, string table, Sale refund, SqlTransaction transaction) =>
        db.ExecuteScalarAsync<bool?>($"""
            select cast(case when store = @Store and till = @Till and trading_day = cast(@TradingDay as date)
                                  and payment = @Payment and total = @Total and refund_of = @RefundOf then 1 else 0 end as bit)
            from {table}
            where id = @Id
            """, Sql.Row(refund), transaction);
}
