using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using StoreTill.Core;

namespace StoreTill.Api.Data;

internal static class Sql
{
    public const int DuplicateKey = 2627;
    public const int Deadlock = 1205;

    // Dapper sends the old datetime type, which can be 2 ms out.
    public static void UsePreciseTimes() => SqlMapper.AddTypeMap(typeof(DateTime), DbType.DateTime2);

    public static async Task<List<T>> ReadAsync<T>(this SqlConnection db, string sql, object? values, CancellationToken cancel) =>
        (await OrCancelled(db.QueryAsync<T>(new CommandDefinition(sql, values, cancellationToken: cancel)), cancel)).AsList();

    // A cancelled read can throw either of these.
    public static async Task<T> OrCancelled<T>(Task<T> read, CancellationToken cancel)
    {
        try
        {
            return await read;
        }
        catch (Exception e) when (e is SqlException or InvalidOperationException && cancel.IsCancellationRequested)
        {
            throw new OperationCanceledException("The read was cancelled.", e, cancel);
        }
    }

    // store is varchar. As nvarchar the index isn't used.
    public static DbString Ansi(string? value) => new() { Value = value, IsAnsi = true, Length = 10 };

    // holdlock, so two tills can't both insert an item's first row.
    public const string AddToDailyItems = """
        merge dbo.daily_items with (holdlock) as d
        using (select s.store, s.trading_day, l.barcode, sum(cast(l.quantity as bigint)) as quantity, sum(l.quantity * l.unit_price) as amount
               from @new as n
               join @sales as s on s.id = n.id
               join @lines as l on l.sale_id = n.id
               group by s.store, s.trading_day, l.barcode) as sold
        on d.store = sold.store and d.trading_day = sold.trading_day and d.barcode = sold.barcode
        when matched then
            update set quantity += sold.quantity, amount += sold.amount
        when not matched then
            insert (store, trading_day, barcode, quantity, amount)
            values (sold.store, sold.trading_day, sold.barcode, sold.quantity, sold.amount);
        """;

    // Only counted items, and only what happened after the count. Needs the shop's lock.
    public const string TakeFromStock = """
        update t
        set quantity -= sold.quantity
        from dbo.stock as t
        join (select s.store, l.barcode, sum(cast(l.quantity as bigint)) as quantity
              from @new as n
              join @sales as s on s.id = n.id
              join @lines as l on l.sale_id = n.id
              join dbo.stock as c on c.store = s.store and c.barcode = l.barcode
              where s.sold_at > c.counted_at and n.received_at > c.counted_at
              group by s.store, l.barcode) as sold
          on sold.store = t.store and sold.barcode = t.barcode;
        """;

    public static IEnumerable<List<Sale>> Parts(IEnumerable<Sale> sales)
    {
        var part = new List<Sale>();
        var lines = 0;
        foreach (var sale in sales)
        {
            if (part.Count == 200 || lines + sale.Lines.Count > 2_000)
            {
                yield return part;
                (part, lines) = ([], 0);
            }
            part.Add(sale);
            lines += sale.Lines.Count;
        }
        if (part.Count > 0)
            yield return part;
    }

    // Lock order is in docs/spec.md. Retried after a deadlock.
    public static async Task<T> InStoresAsync<T>(DatabaseSettings settings, IEnumerable<string> stores, Func<SqlConnection, SqlTransaction, Task<T>> work)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var db = new SqlConnection(settings.ConnectionString);
                await db.OpenAsync();
                await using var transaction = (SqlTransaction)await db.BeginTransactionAsync();
                foreach (var store in stores.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
                    await LockStoreAsync(db, store, transaction);
                var result = await work(db, transaction);
                await transaction.CommitAsync();
                return result;
            }
            catch (SqlException e) when (e.Number is DuplicateKey or Deadlock && attempt < 5)
            {
                await Task.Delay(Random.Shared.Next(20, 100) * attempt);
            }
        }
    }

    private static async Task LockStoreAsync(SqlConnection db, string store, SqlTransaction transaction)
    {
        var result = await db.ExecuteScalarAsync<int>("""
            declare @result int;
            exec @result = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockTimeout = 5000;
            select @result;
            """, new { resource = $"store-{store.TrimEnd().ToUpperInvariant()}" }, transaction);
        if (result < 0)
            throw new StoreBusyException();
    }

    public static DataTable SaleRows(IEnumerable<Sale> sales)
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

    public static DataTable LineRows(IEnumerable<Sale> sales)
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

    public static object Row(Sale sale, string? problem = null) => new
    {
        sale.Id, Store = Ansi(sale.Store), sale.Till, TradingDay = sale.TradingDay.ToDateTime(default),
        SoldAt = sale.SoldAt.UtcDateTime, Payment = sale.Payment.ToString(), sale.Total, sale.RefundOf, sale.SoldBy, sale.ApprovedBy, sale.Receipt, sale.Restock, problem
    };
}
