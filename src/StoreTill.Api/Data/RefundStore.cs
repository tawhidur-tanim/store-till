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
    /// A batch shares one lock and transaction, so the store isn't held up for each refund in turn.
    /// </summary>
    public async Task<List<SaleReply>> SaveRefundsAsync(IReadOnlyCollection<Sale> refunds)
    {
        if (refunds.Count == 0)
            return [];
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var db = new SqlConnection(settings.ConnectionString);
                await db.OpenAsync();
                await using var transaction = (SqlTransaction)await db.BeginTransactionAsync();
                foreach (var store in refunds.Select(r => r.Store).Distinct().Order())
                    await Sql.LockStoreAsync(db, store, transaction);
                var replies = new List<SaleReply>();
                foreach (var refund in refunds)
                    replies.Add(await SaveOrKeepRefundAsync(db, refund, transaction));
                var stored = refunds.Where((_, i) => replies[i].Result == SaleResult.Stored).ToList();
                if (stored.Count > 0)
                    await AddToTotalsAsync(db, stored, transaction);
                await transaction.CommitAsync();
                return replies;
            }
            catch (SqlException e) when (e.Number == Sql.Deadlock && attempt < 5)
            {
                await Task.Delay(Random.Shared.Next(20, 100) * attempt);
            }
        }
    }

    private static Task AddToTotalsAsync(SqlConnection db, List<Sale> refunds, SqlTransaction transaction) => db.ExecuteAsync($"""
        declare @new table (id uniqueidentifier not null primary key);
        insert into @new (id) select id from @sales;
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
        var problem = await TrySaveRefundAsync(db, refund, transaction);
        if (problem is null)
            return new SaleReply(refund.Id, SaleResult.Stored);
        await transaction.RollbackAsync("refund");
        if (problem == Repeat)
            return new SaleReply(refund.Id, SaleResult.AlreadyStored);
        if (problem == SaleRules.UsedId)
            return new SaleReply(refund.Id, SaleResult.DifferentSale, problem);

        await db.ExecuteAsync("""
            insert into dbo.refund_exceptions (id, store, till, trading_day, sold_at, payment, total, refund_of, sold_by, approved_by, receipt, reason)
            select @Id, @Store, @Till, @TradingDay, @SoldAt, @Payment, @Total, @RefundOf, @SoldBy, @ApprovedBy, @Receipt, @problem
            where not exists (select 1 from dbo.refund_exceptions where id = @Id)
              and not exists (select 1 from dbo.sales where id = @Id)
            """, Sql.Row(refund, problem), transaction);
        return new SaleReply(refund.Id, SaleResult.KeptAsException, problem);
    }

    private const string Repeat = "Already stored.";

    /// <summary>Returns why the refund can't be saved, or null if it was.</summary>
    private static async Task<string?> TrySaveRefundAsync(SqlConnection db, Sale refund, SqlTransaction transaction)
    {
        if (await db.ExecuteScalarAsync<int>("""
                select count(*) from dbo.sales
                where id = @RefundOf and store = @Store and refund_of is null
                """, Sql.Row(refund), transaction) == 0)
            return "Its sale is not here.";

        try
        {
            await db.ExecuteAsync("""
                insert into dbo.sales (id, store, till, trading_day, sold_at, payment, total, refund_of, sold_by, approved_by, receipt)
                values (@Id, @Store, @Till, @TradingDay, @SoldAt, @Payment, @Total, @RefundOf, @SoldBy, @ApprovedBy, @Receipt)
                """, Sql.Row(refund), transaction);
        }
        catch (SqlException e) when (e.Number == Sql.DuplicateKey)
        {
            return await IsSameRefundAsync(db, "dbo.sales", refund, transaction) == true ? Repeat : SaleRules.UsedId;
        }

        await db.ExecuteAsync("""
            insert into dbo.sale_lines (trading_day, sale_id, line_number, barcode, name, quantity, unit_price)
            values (@TradingDay, @SaleId, @LineNumber, @Barcode, @Name, @Quantity, @UnitPrice)
            """,
            refund.Lines.Select((line, i) => new
            {
                TradingDay = refund.TradingDay.ToDateTime(default), SaleId = refund.Id, LineNumber = i + 1, line.Barcode, line.Name, line.Quantity, line.UnitPrice
            }), transaction);

        if (await RefundsTooMuchAsync(db, refund, transaction))
            return "It is for more than was sold.";

        // It may have been kept as an exception before its sale arrived. Left there, it would count twice.
        await db.ExecuteAsync("delete from dbo.refund_exceptions where id = @Id", Sql.Row(refund), transaction);
        return null;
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
