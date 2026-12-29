using System.Data.Common;
using Dapper;
using Microsoft.Data.SqlClient;

namespace StoreTill.Api.Data;

public class DailyTotals(DatabaseSettings settings) : IDailyTotals
{
    /// <summary>What saving a batch adds to the sales, for the load tool to time.</summary>
    public const string Added = Sql.AddToDailyItems;

    /// <summary>Every shop and day that had sales arrive in the last week, however old the day is.</summary>
    public async Task CheckAsync(Action<TotalFix> fixedOne, CancellationToken stop = default)
    {
        await using var db = new SqlConnection(settings.ConnectionString);
        await db.OpenAsync(stop);
        // Reads every sale's arrival time, which is fine once a night and saves an index on every upload.
        var arrived = await db.QueryAsync<(string Store, DateTime Day)>(new CommandDefinition(
            "select distinct store, trading_day from dbo.sales where received_at >= dateadd(day, -7, sysutcdatetime())",
            commandTimeout: 600, cancellationToken: stop));

        foreach (var (store, day) in arrived)
        {
            stop.ThrowIfCancellationRequested();
            var shopDay = new { store = Sql.Ansi(store), day };
            await using var transaction = await db.BeginTransactionAsync(stop);
            // Holds the shop's rows for that day, so no sale can be added to them until this one is checked.
            // The sales are read by the next statement, so it sees every sale that got in before.
            await db.ExecuteAsync("select count(*) from dbo.daily_items with (updlock, holdlock) where store = @store and trading_day = cast(@day as date)",
                shopDay, transaction);
            var rows = await db.ExecuteAsync("""
                with stored as
                (
                    select * from dbo.daily_items where store = @store and trading_day = cast(@day as date)
                ),
                sold as
                (
                    select s.store, s.trading_day, l.barcode, sum(cast(l.quantity as bigint)) as quantity, sum(l.quantity * l.unit_price) as amount
                    from dbo.sales as s
                    join dbo.sale_lines as l on l.trading_day = s.trading_day and l.sale_id = s.id
                    where s.store = @store and s.trading_day = cast(@day as date)
                    group by s.store, s.trading_day, l.barcode
                )
                merge stored as d
                using sold on d.barcode = sold.barcode
                when matched and (d.quantity <> sold.quantity or d.amount <> sold.amount) then
                    update set quantity = sold.quantity, amount = sold.amount
                when not matched by target then
                    insert (store, trading_day, barcode, quantity, amount)
                    values (sold.store, sold.trading_day, sold.barcode, sold.quantity, sold.amount)
                when not matched by source then
                    delete;
                """, shopDay, transaction);
            await transaction.CommitAsync(stop);
            if (rows > 0)
                fixedOne(new TotalFix(store, day, rows));
        }
    }

    /// <summary>
    /// Adds up the sales that were there before the daily totals. Each day is replaced in one transaction,
    /// so it can be stopped and run again.
    /// </summary>
    public async Task<int> FillAsync(Action<DateTime>? filled = null)
    {
        await using var db = new SqlConnection(settings.ConnectionString);
        await db.OpenAsync();
        var days = (await db.QueryAsync<DateTime>("select distinct trading_day from dbo.sales order by trading_day", commandTimeout: 600)).ToList();
        foreach (var day in days)
        {
            await using var transaction = await db.BeginTransactionAsync();
            await FillDayAsync(db, transaction, day);
            await transaction.CommitAsync();
            filled?.Invoke(day);
        }
        return days.Count;
    }

    /// <summary>
    /// Sales can arrive meanwhile: the whole table is locked first, so they wait until the transaction ends
    /// and are then added on top.
    /// </summary>
    public static Task FillDayAsync(SqlConnection db, DbTransaction transaction, DateTime day) => db.ExecuteAsync("""
        -- On its own, so the lock is held before the next statement looks at which shops sold that day.
        select top (1) store from dbo.daily_items with (tablockx, holdlock);

        delete d
        from dbo.daily_items as d
        where d.trading_day = cast(@day as date)
          and d.store in (select store from dbo.sales where trading_day = cast(@day as date));

        insert into dbo.daily_items (store, trading_day, barcode, quantity, amount)
        select s.store, s.trading_day, l.barcode, sum(cast(l.quantity as bigint)), sum(l.quantity * l.unit_price)
        from dbo.sales as s
        join dbo.sale_lines as l on l.trading_day = s.trading_day and l.sale_id = s.id
        where s.trading_day = cast(@day as date)
        group by s.store, s.trading_day, l.barcode;
        """, new { day }, transaction, commandTimeout: 600);
}
