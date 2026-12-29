using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using StoreTill.Core;

namespace StoreTill.Api.Data;

/// <summary>What more than one store needs.</summary>
internal static class Sql
{
    public const int DuplicateKey = 2627;
    public const int Deadlock = 1205;

    // Dapper sends times as the old datetime type, which can be 2 ms out.
    public static void UsePreciseTimes() => SqlMapper.AddTypeMap(typeof(DateTime), DbType.DateTime2);

    // store is varchar. Sending it as nvarchar would stop SQL Server using the index properly.
    public static DbString Ansi(string? value) => new() { Value = value, IsAnsi = true, Length = 10 };

    /// <summary>
    /// Adds the sales listed in @new to the daily totals, from the rows in @sales and @lines. Refunds have negative quantities.
    /// holdlock, so two tills selling an item for the first time that day can't both insert its row.
    /// </summary>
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

    /// <summary>Held until the transaction ends.</summary>
    public static async Task LockStoreAsync(SqlConnection db, string store, SqlTransaction transaction)
    {
        var result = await db.ExecuteScalarAsync<int>("""
            declare @result int;
            exec @result = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockTimeout = 5000;
            select @result;
            """, new { resource = $"store-{store}" }, transaction);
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
        SoldAt = sale.SoldAt.UtcDateTime, Payment = sale.Payment.ToString(), sale.Total, sale.RefundOf, sale.SoldBy, sale.ApprovedBy, sale.Receipt, problem
    };
}
