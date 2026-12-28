using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using StoreTill.Api;
using StoreTill.Tests;

[assembly: AssemblyFixture(typeof(SqlServer))]

namespace StoreTill.Tests;

/// <summary>
/// The real API on a real SQL Server, shared by all the tests. It uses its own database, store_till_test,
/// and makes it again each time. Set STORE_TILL_TEST_SERVER to use a server other than localhost.
/// </summary>
public sealed class SqlServer : IAsyncLifetime
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    public const string Key = "test-key";
    private const string Database = "store_till_test";
    private WebApplicationFactory<SalesDatabase> _app = null!;

    public string ConnectionString { get; } = Connection(Database);

    private static string Connection(string database) => new SqlConnectionStringBuilder
    {
        DataSource = Environment.GetEnvironmentVariable("STORE_TILL_TEST_SERVER") ?? "localhost",
        InitialCatalog = database,
        IntegratedSecurity = true,
        TrustServerCertificate = true
    }.ConnectionString;

    public async ValueTask InitializeAsync()
    {
        await using (var master = new SqlConnection(Connection("master")))
            await master.ExecuteAsync($"""
                if db_id('{Database}') is not null
                begin
                    alter database {Database} set single_user with rollback immediate;
                    drop database {Database};
                end
                """);
        await new SalesDatabase(ConnectionString).CreateAsync();
        _app = new WebApplicationFactory<SalesDatabase>().WithWebHostBuilder(host =>
        {
            host.UseEnvironment("Testing");
            host.UseSetting("ConnectionStrings:StoreTill", ConnectionString);
            host.UseSetting("TillKey", Key);
        });
    }

    public HttpClient Client(string key = Key, params DelegatingHandler[] handlers)
    {
        var client = _app.CreateDefaultClient(handlers);
        client.DefaultRequestHeaders.Add("X-Till-Key", key);
        return client;
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();
}
