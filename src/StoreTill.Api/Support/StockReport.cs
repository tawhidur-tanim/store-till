using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using StoreTill.Api.Data;

namespace StoreTill.Api.Support;

public record StockRow(string Barcode, string Name, long? OnHand, DateTime? CountedAt, string? CountedBy);

public record BookedDelivery(Guid FormId, DateTime SavedAt, string Who);

public record LowStock(string Barcode, string Name, long OnHand, long Sold)
{
    public decimal SoldADay => (decimal)Sold / StockReport.SalesDays;
    public decimal DaysLeft => (decimal)Math.Max(OnHand, 0) * StockReport.SalesDays / Sold;
    public long Order => (long)Math.Ceiling((decimal)Sold * StockReport.CoverDays / StockReport.SalesDays - Math.Max(OnHand, 0));
}

public class StockReport(DatabaseSettings settings, IStockRepository stock)
{
    public const int PageSize = 50;
    public const int SalesDays = 28;
    public const int CoverDays = 14;

    private const string Items = """
        select p.barcode as Barcode, p.name as Name, s.quantity as OnHand, s.counted_at as CountedAt, s.counted_by as CountedBy
        from dbo.products as p
        left join dbo.stock as s on s.store = @store and s.barcode = p.barcode
        """;

    private const string Matches = " (@search is null or p.name like @like escape '\\' or p.barcode = @code) ";

    public async Task<(List<(StockRow Item, string? Recount)> Rows, int Total)> PageAsync(string store, string? search, int page,
        CancellationToken cancel = default)
    {
        var recount = (await stock.ToRecountAsync(store, cancel)).GroupBy(r => r.Barcode)
            .ToDictionary(g => g.Key, g => string.Join(". ", g.Select(r => r.Why)));
        // One value, as there could be too many parameters.
        var values = Values(store, search, new { first = JsonSerializer.Serialize(recount.Keys), skip = (page - 1) * PageSize, PageSize });
        await using var db = new SqlConnection(settings.ConnectionString);
        var total = (await db.ReadAsync<int>($"select count(*) from dbo.products as p where {Matches}", values, cancel)).Single();
        var rows = await db.ReadAsync<StockRow>($"""
            {Items}
            where {Matches}
            order by case when p.barcode in (select barcode from openjson(@first) with (barcode varchar(20) '$')) then 0 else 1 end, p.name, p.barcode
            offset @skip rows fetch next @PageSize rows only
            """, values, cancel);
        return (rows.Select(r => (r, recount.GetValueOrDefault(r.Barcode))).ToList(), total);
    }

    public async Task<(List<StockRow> Rows, int Total)> FindAsync(string store, string? search, int most, CancellationToken cancel = default)
    {
        var values = Values(store, search, new { most });
        await using var db = new SqlConnection(settings.ConnectionString);
        var total = (await db.ReadAsync<int>($"select count(*) from dbo.products as p where {Matches}", values, cancel)).Single();
        var rows = await db.ReadAsync<StockRow>($"{Items} where {Matches} order by p.name, p.barcode offset 0 rows fetch next @most rows only", values, cancel);
        return (rows.ToList(), total);
    }

    public async Task<List<StockRow>> ItemsAsync(string store, IEnumerable<string> barcodes, CancellationToken cancel = default)
    {
        await using var db = new SqlConnection(settings.ConnectionString);
        // varchar, or the index isn't used.
        return await db.ReadAsync<StockRow>($"""
            {Items}
            where p.barcode in (select barcode from openjson(@barcodes) with (barcode varchar(20) '$'))
            order by p.name, p.barcode
            """, new { store = Sql.Ansi(store), barcodes = JsonSerializer.Serialize(barcodes) }, cancel);
    }

    public async Task<List<LowStock>> LowAsync(string store, DateOnly today, CancellationToken cancel = default)
    {
        await using var db = new SqlConnection(settings.ConnectionString);
        var sold = await db.ReadAsync<LowStock>("""
            select p.barcode as Barcode, p.name as Name, s.quantity as OnHand, sum(d.quantity) as Sold
            from dbo.stock as s
            join dbo.products as p on p.barcode = s.barcode
            join dbo.daily_items as d on d.store = s.store and d.barcode = s.barcode
            where s.store = @store and d.trading_day between cast(@from as date) and cast(@to as date)
            group by p.barcode, p.name, s.quantity
            having sum(d.quantity) > 0
            """, new { store = Sql.Ansi(store), from = Sql.Date(today.AddDays(1 - SalesDays)), to = Sql.Date(today) }, cancel);
        return sold.Where(i => i.Order > 0).OrderBy(i => i.DaysLeft).ThenBy(i => i.Name).ToList();
    }

    public async Task<BookedDelivery?> DeliveryAsync(string store, string note, CancellationToken cancel = default)
    {
        await using var db = new SqlConnection(settings.ConnectionString);
        return (await db.ReadAsync<BookedDelivery>(
            "select form_id as FormId, saved_at as SavedAt, who as Who from dbo.deliveries where store = @store and note = @note",
                new { store = Sql.Ansi(store), note }, cancel)).SingleOrDefault();
    }

    private static DynamicParameters Values(string store, string? search, object more)
    {
        var values = new DynamicParameters(more);
        values.Add("store", Sql.Ansi(store));
        values.Add("search", search);
        values.Add("code", new DbString { Value = search is { Length: <= 20 } ? search : null, IsAnsi = true, Length = 20 });
        // No wildcards from the user.
        values.Add("like", search is null ? null : $"%{search.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_").Replace("[", @"\[")}%");
        return values;
    }
}
