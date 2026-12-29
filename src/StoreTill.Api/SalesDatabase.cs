using System.Data;
using System.Data.Common;
using Dapper;
using Microsoft.Data.SqlClient;
using StoreTill.Core;

namespace StoreTill.Api;

/// <summary>Something else held the store's lock for too long. The till is told to try again.</summary>
public class StoreBusyException : Exception;

public class SalesDatabase(string connectionString)
{
    private const int DuplicateKey = 2627;
    private const int Deadlock = 1205;
    private const int TimedOut = -2;

    // Dapper sends times as the old datetime type, which can be 2 ms out.
    static SalesDatabase() => SqlMapper.AddTypeMap(typeof(DateTime), DbType.DateTime2);

    /// <summary>For local use: creates the database if it is missing, then runs the scripts in db/changes it hasn't had yet.</summary>
    public async Task CreateAsync()
    {
        var database = new SqlConnectionStringBuilder(connectionString);
        var name = database.InitialCatalog;
        database.InitialCatalog = "master";
        await using (var master = new SqlConnection(database.ConnectionString))
        {
            await master.ExecuteAsync("""
                if db_id(@name) is null
                begin
                    declare @sql nvarchar(300) = N'create database ' + quotename(@name);
                    exec (@sql);
                end
                """, new { name });
            try
            {
                // Readers don't wait for writers. Without this, reading refunds could deadlock. It is the default in Azure SQL.
                // It can't be changed while the database is in use, so it gives up soon instead of cutting anyone off.
                await master.ExecuteAsync("""
                    if exists (select 1 from sys.databases where name = @name and is_read_committed_snapshot_on = 0)
                    begin
                        declare @sql nvarchar(300) = N'alter database ' + quotename(@name) + N' set read_committed_snapshot on';
                        exec (@sql);
                    end
                    """, new { name }, commandTimeout: 5);
            }
            catch (SqlException e) when (e.Number == TimedOut)
            {
                throw new InvalidOperationException($"Could not turn on read_committed_snapshot for {name}. Stop everything using it and try again.", e);
            }
        }

        await using var db = new SqlConnection(connectionString);
        await db.ExecuteAsync("""
            if object_id('dbo.changes') is null
            create table dbo.changes
            (
                name   varchar(100) not null constraint pk_changes primary key,
                ran_at datetime2(3) not null constraint df_changes_ran_at default sysutcdatetime()
            );
            """);
        var assembly = typeof(SalesDatabase).Assembly;
        var done = await db.QueryAsync<string>("select name from dbo.changes");
        foreach (var change in assembly.GetManifestResourceNames().Where(n => char.IsDigit(n[0])).Except(done).Order())
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(change)!);
            await db.ExecuteAsync("set xact_abort on; begin transaction;\n" + await reader.ReadToEndAsync()
                + "\ninsert into dbo.changes (name) values (@change); commit;", new { change }, commandTimeout: 300);
        }
    }

    public async Task<IEnumerable<Product>> ProductsAsync()
    {
        await using var db = new SqlConnection(connectionString);
        return await db.QueryAsync<Product>("select barcode, name, price from dbo.products order by name");
    }

    /// <summary>
    /// Stores new sales with their items in one transaction, and says what happened to each.
    /// A till that never got our reply sends the batch again, and the sales already here are left alone.
    /// </summary>
    public async Task<List<SaleReply>> SaveSalesAsync(IReadOnlyCollection<Sale> sales)
    {
        if (sales.Count == 0)
            return [];
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var db = new SqlConnection(connectionString);
                return (await db.QueryAsync<(Guid Id, string Result)>("""
                    set xact_abort on;
                    declare @new table (id uniqueidentifier not null primary key);

                    begin transaction;

                    insert into dbo.sales (id, store, till, trading_day, sold_at, payment, total, sold_by, receipt)
                    output inserted.id into @new
                    select id, store, till, trading_day, sold_at, payment, total, sold_by, receipt
                    from @sales as sent
                    where not exists (select 1 from dbo.sales as s where s.id = sent.id);

                    insert into dbo.sale_lines (trading_day, sale_id, line_number, barcode, name, quantity, unit_price)
                    select s.trading_day, l.sale_id, l.line_number, l.barcode, l.name, l.quantity, l.unit_price
                    from @lines as l
                    join @new as n on n.id = l.sale_id
                    join @sales as s on s.id = l.sale_id;

                    commit;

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
                        sales = SaleRows(sales).AsTableValuedParameter("dbo.sale_rows_3"),
                        lines = LineRows(sales).AsTableValuedParameter("dbo.sale_line_rows")
                    })).Select(r => new SaleReply(r.Id, Enum.Parse<SaleResult>(r.Result))).ToList();
            }
            // Another copy of the batch got in first. On the next try its sales are already there.
            catch (SqlException e) when (e.Number is DuplicateKey or Deadlock && attempt < 5)
            {
                await Task.Delay(Random.Shared.Next(20, 100) * attempt);
            }
        }
    }

    /// <summary>Refunds are saved one at a time for each store, because each has to be checked against the ones before it.</summary>
    public async Task<SaleReply> SaveRefundAsync(Sale refund)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var db = new SqlConnection(connectionString);
                await db.OpenAsync();
                await using var transaction = (SqlTransaction)await db.BeginTransactionAsync();
                await LockStoreAsync(db, refund.Store, transaction);
                var reply = await SaveOrKeepRefundAsync(db, refund, transaction);
                await transaction.CommitAsync();
                return reply;
            }
            catch (SqlException e) when (e.Number == Deadlock && attempt < 5)
            {
                await Task.Delay(Random.Shared.Next(20, 100) * attempt);
            }
        }
    }

    /// <summary>Held until the transaction ends.</summary>
    private static async Task LockStoreAsync(SqlConnection db, string store, SqlTransaction transaction)
    {
        var result = await db.ExecuteScalarAsync<int>("""
            declare @result int;
            exec @result = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockTimeout = 5000;
            select @result;
            """, new { resource = $"store-{store}" }, transaction);
        if (result < 0)
            throw new StoreBusyException();
    }

    private static async Task<SaleReply> SaveOrKeepRefundAsync(SqlConnection db, Sale refund, SqlTransaction transaction)
    {
        if (await IsSameRefundAsync(db, "dbo.refund_exceptions", refund, transaction) == false)
            return new SaleReply(refund.Id, SaleResult.DifferentSale, UsedId);

        // So that a refund which can't be accepted can be taken out again.
        await transaction.SaveAsync("refund");
        var problem = await TrySaveRefundAsync(db, refund, transaction);
        if (problem is null)
            return new SaleReply(refund.Id, SaleResult.Stored);
        await transaction.RollbackAsync("refund");
        if (problem == Repeat)
            return new SaleReply(refund.Id, SaleResult.AlreadyStored);
        if (problem == UsedId)
            return new SaleReply(refund.Id, SaleResult.DifferentSale, problem);

        await db.ExecuteAsync("""
            insert into dbo.refund_exceptions (id, store, till, trading_day, sold_at, payment, total, refund_of, sold_by, approved_by, receipt, reason)
            select @Id, @Store, @Till, @TradingDay, @SoldAt, @Payment, @Total, @RefundOf, @SoldBy, @ApprovedBy, @Receipt, @problem
            where not exists (select 1 from dbo.refund_exceptions where id = @Id)
              and not exists (select 1 from dbo.sales where id = @Id)
            """, Row(refund, problem), transaction);
        return new SaleReply(refund.Id, SaleResult.KeptAsException, problem);
    }

    private const string Repeat = "Already stored.";
    public const string UsedId = "A different sale already has this id.";

    /// <summary>Returns why the refund can't be saved, or null if it was.</summary>
    private static async Task<string?> TrySaveRefundAsync(SqlConnection db, Sale refund, SqlTransaction transaction)
    {
        if (await db.ExecuteScalarAsync<int>("""
                select count(*) from dbo.sales
                where id = @RefundOf and store = @Store and refund_of is null
                """, Row(refund), transaction) == 0)
            return "Its sale is not here.";

        try
        {
            await db.ExecuteAsync("""
                insert into dbo.sales (id, store, till, trading_day, sold_at, payment, total, refund_of, sold_by, approved_by, receipt)
                values (@Id, @Store, @Till, @TradingDay, @SoldAt, @Payment, @Total, @RefundOf, @SoldBy, @ApprovedBy, @Receipt)
                """, Row(refund), transaction);
        }
        catch (SqlException e) when (e.Number == DuplicateKey)
        {
            return await IsSameRefundAsync(db, "dbo.sales", refund, transaction) == true ? Repeat : UsedId;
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
        await db.ExecuteAsync("delete from dbo.refund_exceptions where id = @Id", Row(refund), transaction);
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
            """, Row(refund), transaction) > 0;

    /// <summary>Notes why sales were refused, for support. One sent again is only noted once.</summary>
    public async Task KeepRefusedAsync(string store, int till, IEnumerable<(Sale Sale, string Reason)> refused)
    {
        await using var db = new SqlConnection(connectionString);
        await db.ExecuteAsync("""
            insert into dbo.refused_sales (store, till, id, receipt, trading_day, total, reason)
            select @store, @till, @Id, @Receipt, @TradingDay, @Total, @Reason
            where not exists (select 1 from dbo.refused_sales with (updlock, serializable) where store = @store and till = @till and id = @Id)
            """, refused.Select(r => new
        {
            store = Ansi(store), till, r.Sale.Id, r.Sale.Receipt, TradingDay = r.Sale.TradingDay.ToDateTime(default),
            // The total can be what was wrong with it.
            Total = SaleRules.IsMoney(r.Sale.Total) ? r.Sale.Total : (decimal?)null, r.Reason
        }));
        // Only the newest are kept, so a till's key in the wrong hands can't fill the database.
        await db.ExecuteAsync("""
            delete from dbo.refused_sales
            where store = @store and till = @till
              and id not in (select top 100 id from dbo.refused_sales where store = @store and till = @till order by refused_at desc, receipt desc)
            """, new { store = Ansi(store), till });
    }

    public async Task<IEnumerable<TillTotals>> DayAsync(string store, DateOnly day)
    {
        await using var db = new SqlConnection(connectionString);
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
            """, new { store = Ansi(store), day = day.ToString("yyyy-MM-dd") });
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
        await using var db = new SqlConnection(connectionString);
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
            """, new { store = Ansi(store), day = day.ToString("yyyy-MM-dd"), till, difference });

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
        await using var db = new SqlConnection(connectionString);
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
            """, new { store = Ansi(store), day = day.ToString("yyyy-MM-dd"), till, count.Counted, count.CountedBy });
    }

    /// <summary>Compares the refund with the row that has its id. Null means there is no such row.</summary>
    private static Task<bool?> IsSameRefundAsync(SqlConnection db, string table, Sale refund, SqlTransaction transaction) =>
        db.ExecuteScalarAsync<bool?>($"""
            select cast(case when store = @Store and till = @Till and trading_day = cast(@TradingDay as date)
                                  and payment = @Payment and total = @Total and refund_of = @RefundOf then 1 else 0 end as bit)
            from {table}
            where id = @Id
            """, Row(refund), transaction);

    private static DataTable SaleRows(IEnumerable<Sale> sales)
    {
        var table = new DataTable
        {
            Columns =
            {
                { "id", typeof(Guid) }, { "store", typeof(string) }, { "till", typeof(int) }, { "trading_day", typeof(DateTime) },
                { "sold_at", typeof(DateTime) }, { "payment", typeof(string) }, { "total", typeof(decimal) }, { "sold_by", typeof(int) }, { "receipt", typeof(int) }
            }
        };
        foreach (var s in sales)
            table.Rows.Add(s.Id, s.Store, s.Till, s.TradingDay.ToDateTime(default), s.SoldAt.UtcDateTime, s.Payment.ToString(), s.Total, s.SoldBy, s.Receipt);
        return table;
    }

    private static DataTable LineRows(IEnumerable<Sale> sales)
    {
        var table = new DataTable
        {
            Columns =
            {
                { "sale_id", typeof(Guid) }, { "line_number", typeof(int) }, { "barcode", typeof(string) },
                { "name", typeof(string) }, { "quantity", typeof(int) }, { "unit_price", typeof(decimal) }
            }
        };
        foreach (var sale in sales)
            for (var i = 0; i < sale.Lines.Count; i++)
                table.Rows.Add(sale.Id, i + 1, sale.Lines[i].Barcode, sale.Lines[i].Name, sale.Lines[i].Quantity, sale.Lines[i].UnitPrice);
        return table;
    }

    private static object Row(Sale sale, string? problem = null) => new
    {
        sale.Id, Store = Ansi(sale.Store), sale.Till, TradingDay = sale.TradingDay.ToDateTime(default),
        SoldAt = sale.SoldAt.UtcDateTime, Payment = sale.Payment.ToString(), sale.Total, sale.RefundOf, sale.SoldBy, sale.ApprovedBy, sale.Receipt, problem
    };

    // store is varchar. Sending it as nvarchar would stop SQL Server using the index properly.
    private static DbString Ansi(string value) => new() { Value = value, IsAnsi = true, Length = 10 };
}
