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
