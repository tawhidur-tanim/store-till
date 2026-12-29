using System.Data;
using System.Diagnostics;
using Dapper;
using Microsoft.Data.SqlClient;
using StoreTill.Api;
using StoreTill.Api.Data;
using StoreTill.Core;

namespace StoreTill.Load;

/// <summary>Fills the database with past sales, and plants cash mistakes whose cause is known.</summary>
public class History(string connectionString)
{
    private static readonly string[] SaleColumns = ["id", "store", "till", "trading_day", "sold_at", "payment", "total", "refund_of", "receipt"];
    private static readonly string[] LineColumns = ["trading_day", "sale_id", "line_number", "barcode", "name", "quantity", "unit_price"];
    private static readonly string[] CountColumns = ["store", "trading_day", "till", "counted", "counted_by"];
    private static readonly string[] MistakeColumns = ["store", "trading_day", "till", "kind", "sale_id"];

    // Sales are made up in parallel but written by one day at a time. Big parallel writes deadlock on table locks.
    private readonly SemaphoreSlim _writer = new(1);

    public async Task LoadAsync(DateOnly lastDay, int days, int salesPerTill)
    {
        await PrepareAsync();
        // Puts back any keys missing after a load that was stopped halfway.
        await RunAsync(CreateIdIndex);
        // A day is saved all at once or not at all, so the days already there can be skipped.
        var dates = new List<DateOnly>();
        await using (var db = new SqlConnection(connectionString))
            foreach (var day in Enumerable.Range(0, days).Select(d => lastDay.AddDays(d - days + 1)))
                if (!await db.ExecuteScalarAsync<bool>("select cast(case when exists (select 1 from dbo.sales where trading_day = cast(@day as date)) then 1 else 0 end as bit)",
                        new { day = day.ToString("yyyy-MM-dd") }))
                    dates.Add(day);
        if (dates.Count < days)
            Console.WriteLine($"Skipping {days - dates.Count} days that already have sales.");
        if (dates.Count == 0)
            return;
        var watch = Stopwatch.StartNew();
        long loaded = 0;

        await RunAsync(DropIdIndex);
        try
        {
            await Parallel.ForEachAsync(dates, new ParallelOptions { MaxDegreeOfParallelism = 3 }, async (day, _) =>
            {
                var total = Interlocked.Add(ref loaded, await LoadDayAsync(day, salesPerTill));
                Console.WriteLine($"{day:dd MMM}: {total:N0} sales in {watch.Elapsed.TotalSeconds:N0} s");
            });
        }
        finally
        {
            Console.WriteLine($"Building the id index at {watch.Elapsed.TotalSeconds:N0} s");
            await RunAsync(CreateIdIndex);
        }
        Console.WriteLine($"Loaded {loaded:N0} sales in {watch.Elapsed.TotalSeconds:N0} s.");
    }

    // Ids are random, so adding them to their index one by one gets slower as it grows. It is quicker to build it at the end.
    private const string DropIdIndex = """
        alter table dbo.sale_lines drop constraint if exists fk_sale_lines_sales;
        alter table dbo.sales drop constraint if exists fk_sales_refund_of;
        alter table dbo.sales drop constraint if exists pk_sales;
        """;

    private const string CreateIdIndex = """
        if object_id('dbo.pk_sales') is null
            alter table dbo.sales add constraint pk_sales primary key nonclustered (id);
        if object_id('dbo.fk_sales_refund_of') is null
            alter table dbo.sales with check add constraint fk_sales_refund_of foreign key (refund_of) references dbo.sales (id);
        if object_id('dbo.fk_sale_lines_sales') is null
            alter table dbo.sale_lines with check add constraint fk_sale_lines_sales foreign key (sale_id) references dbo.sales (id);
        """;

    private async Task RunAsync(string sql)
    {
        await using var db = new SqlConnection(connectionString);
        await db.ExecuteAsync(sql, commandTimeout: 3600);
    }

    private async Task PrepareAsync()
    {
        await using var db = new SqlConnection(connectionString);
        await db.ExecuteAsync("""
            if object_id('dbo.planted_mistakes') is null
            create table dbo.planted_mistakes
            (
                store       varchar(10)      not null,
                trading_day date             not null,
                till        int              not null,
                kind        varchar(20)      not null,
                sale_id     uniqueidentifier not null,
                primary key (trading_day, store, till)
            );
            """);
        await db.ExecuteAsync("""
            if not exists (select 1 from dbo.products where barcode = @Barcode)
                insert into dbo.products (barcode, name, price) values (@Barcode, @Name, @Price)
            """, Shop.Products);

        // Support can only open a till that is listed. These have no key, so nothing can send sales as them.
        var tills =
            from store in Enumerable.Range(1, Shop.Stores)
            from till in Enumerable.Range(1, Shop.TillsPerStore)
            select new { store = new DbString { Value = Shop.StoreCode(store), IsAnsi = true, Length = 10 }, till };
        await db.ExecuteAsync("""
            insert into dbo.tills (store, till)
            select @store, @till
            where not exists (select 1 from dbo.tills where store = @store and till = @till)
            """, tills);
    }

    /// <summary>One day for every store, saved in one transaction.</summary>
    private async Task<int> LoadDayAsync(DateOnly day, int salesPerTill)
    {
        var date = day.ToDateTime(default);
        var shop = new Shop(day.DayNumber);
        var random = new Random(day.DayNumber);
        var sales = Table(SaleColumns, typeof(Guid), typeof(string), typeof(int), typeof(DateTime), typeof(DateTime), typeof(string), typeof(decimal), typeof(Guid), typeof(int));
        var lines = Table(LineColumns, typeof(DateTime), typeof(Guid), typeof(int), typeof(string), typeof(string), typeof(int), typeof(decimal));
        var counts = Table(CountColumns, typeof(string), typeof(DateTime), typeof(int), typeof(decimal), typeof(string));
        var mistakes = Table(MistakeColumns, typeof(string), typeof(DateTime), typeof(int), typeof(string), typeof(Guid));

        for (var number = 1; number <= Shop.Stores; number++)
            for (var till = 1; till <= Shop.TillsPerStore; till++)
            {
                var store = Shop.StoreCode(number);
                var made = shop.Day(store, till, day, salesPerTill);
                var cash = made.Where(s => s.Payment == PaymentMethod.Cash).Sum(s => s.Total);

                // 1 till in 20 has a mistake each day. The sale keeps what was entered, and the cash shows what happened.
                if (random.Next(20) == 0)
                {
                    var wrong = made[random.Next(made.Count)];
                    var enteredAsCash = wrong.Payment == PaymentMethod.Cash;
                    var counted = enteredAsCash ? cash - wrong.Total : cash + wrong.Total;
                    if (counted >= 0)
                    {
                        cash = counted;
                        mistakes.Rows.Add(store, date, till, enteredAsCash ? ClueKind.CashShouldBeCard : ClueKind.CardShouldBeCash, wrong.Id);
                    }
                }
                if (cash >= 0)
                    counts.Rows.Add(store, date, till, cash, "Load tool");

                foreach (var (receipt, sale) in made.Index())
                {
                    sales.Rows.Add(sale.Id, store, till, date, sale.SoldAt.UtcDateTime, sale.Payment, sale.Total, (object?)sale.RefundOf ?? DBNull.Value, receipt + 1);
                    for (var i = 0; i < sale.Lines.Count; i++)
                        lines.Rows.Add(date, sale.Id, i + 1, sale.Lines[i].Barcode, sale.Lines[i].Name, sale.Lines[i].Quantity, sale.Lines[i].UnitPrice);
                }
            }

        await _writer.WaitAsync();
        try
        {
            await using var db = new SqlConnection(connectionString);
            await db.OpenAsync();
            await using var transaction = (SqlTransaction)await db.BeginTransactionAsync();
            await CopyAsync(transaction, "dbo.sales", sales);
            await CopyAsync(transaction, "dbo.sale_lines", lines);
            await CopyAsync(transaction, "dbo.cash_counts", counts);
            await CopyAsync(transaction, "dbo.planted_mistakes", mistakes);
            await DailyTotals.FillDayAsync(db, transaction, date);
            await transaction.CommitAsync();
        }
        finally
        {
            _writer.Release();
        }
        return sales.Rows.Count;

        static async Task CopyAsync(SqlTransaction transaction, string name, DataTable table)
        {
            using var copy = new SqlBulkCopy(transaction.Connection!, SqlBulkCopyOptions.TableLock | SqlBulkCopyOptions.CheckConstraints, transaction) { DestinationTableName = name, BulkCopyTimeout = 600 };
            foreach (DataColumn column in table.Columns)
                copy.ColumnMappings.Add(column.ColumnName, column.ColumnName);
            await copy.WriteToServerAsync(table);
        }
    }

    private static DataTable Table(string[] names, params Type[] types)
    {
        var table = new DataTable();
        foreach (var (name, type) in names.Zip(types))
            table.Columns.Add(name, type);
        return table;
    }
}
