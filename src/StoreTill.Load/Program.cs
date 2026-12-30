using Dapper;
using Microsoft.Data.SqlClient;
using StoreTill.Api.Data;
using StoreTill.Load;

var connectionString = Environment.GetEnvironmentVariable("STORE_TILL_LOAD_DB")
    ?? "Server=localhost;Database=store_till_load;Integrated Security=True;TrustServerCertificate=True";

// Never run this on a real database.
if (!new SqlConnectionStringBuilder(connectionString).InitialCatalog.EndsWith("_load", StringComparison.Ordinal))
    throw new InvalidOperationException("The load tool only works on a database whose name ends in _load.");

switch (args)
{
    case ["history", var days, var salesPerTill]:
        await CreateDatabaseAsync();
        await new History(connectionString).LoadAsync(new DateOnly(2026, 12, 24), int.Parse(days), int.Parse(salesPerTill));
        break;
    case ["receipts", var searches]:
        return await new Receipts(connectionString).RunAsync(int.Parse(searches)) ? 0 : 1;
    case ["timings"]:
        await new Timings(connectionString).RunAsync(new DateOnly(2026, 12, 24));
        break;
    case ["outage", var tills, var salesPerTill]:
        var api = new Uri(Environment.GetEnvironmentVariable("STORE_TILL_API") ?? "http://localhost:5230/");
        return await new Outage(connectionString, api).RunAsync(int.Parse(tills), int.Parse(salesPerTill)) ? 0 : 2;
    default:
        Console.WriteLine("Use: history <days> <sales per till>, receipts <searches>, outage <tills> <sales per till>, or timings");
        return 1;
}
return 0;

async Task CreateDatabaseAsync()
{
    var target = new SqlConnectionStringBuilder(connectionString);
    var name = target.InitialCatalog;
    if (Environment.GetEnvironmentVariable("STORE_TILL_DATA") is { Length: > 0 } folder)
    {
        target.InitialCatalog = "master";
        await using var master = new SqlConnection(target.ConnectionString);
        await master.ExecuteAsync("""
            if db_id(@name) is null
            begin
                declare @sql nvarchar(max) = concat(
                    N'create database ', quotename(@name),
                    N' on (name = data, size = 1GB, filegrowth = 512MB, filename = ', quotename(@data, ''''), N')',
                    N' log on (name = log, size = 512MB, filegrowth = 512MB, filename = ', quotename(@log, ''''), N');',
                    N' alter database ', quotename(@name), N' set recovery simple, read_committed_snapshot on;');
                exec (@sql);
            end
            """, new { name, data = Path.Combine(folder, name + ".mdf"), log = Path.Combine(folder, name + "_log.ldf") }, commandTimeout: 300);
    }
    await new DatabaseSetup(new DatabaseSettings(connectionString)).CreateAsync();
}
