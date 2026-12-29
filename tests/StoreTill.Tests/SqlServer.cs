using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using StoreTill.Api;
using StoreTill.Api.Data;
using StoreTill.Api.Support;
using StoreTill.Core;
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
    private const string Database = "store_till_test";
    private readonly ConcurrentDictionary<(string, int), Lazy<Task<TillKey>>> _keys = new();
    private WebApplicationFactory<DatabaseSetup> _app = null!;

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
        await new DatabaseSetup(Db).CreateAsync();
        _app = new WebApplicationFactory<DatabaseSetup>().WithWebHostBuilder(host =>
        {
            host.UseEnvironment("Testing");
            host.UseSetting("ConnectionStrings:StoreTill", ConnectionString);
            // Many tests send far more at once from one till than a real till does.
            host.UseSetting("UploadsPerTill", "1000");
            // The tests all sign in from one address.
            host.UseSetting("SignInsPerMinute", "1000");
        });
    }

    /// <summary>Another copy of the API, with one setting changed.</summary>
    public WebApplicationFactory<DatabaseSetup> With(string setting, string value) => _app.WithWebHostBuilder(host => host.UseSetting(setting, value));

    /// <summary>Another copy of the API, running as Development or Production.</summary>
    public WebApplicationFactory<DatabaseSetup> In(string environment)
    {
        // appsettings.Development.json names a developer's own database, and this comes before it.
        Environment.SetEnvironmentVariable("ConnectionStrings__StoreTill", ConnectionString);
        return _app.WithWebHostBuilder(host => host.UseEnvironment(environment));
    }

    public WebApplicationFactory<DatabaseSetup> With(Action<IWebHostBuilder> change) => _app.WithWebHostBuilder(change);

    public DatabaseSettings Db { get; } = new(Connection(Database));

    public Tills Tills { get; } = new(new DatabaseSettings(Connection(Database)));

    /// <summary>A client with no key.</summary>
    public HttpClient Client(params DelegatingHandler[] handlers) => _app.CreateDefaultClient(handlers);

    /// <summary>Keeps cookies and doesn't follow redirects, so a test can see them.</summary>
    public HttpClient Browser() => _app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = new Uri("https://localhost") });

    public async Task<string> AddStaffAsync(string name, string role) => (await SupportSetup.AddStaffAsync(_app.Services, name, role)).Password!;

    public Task<StaffChange> RemoveStaffAsync(string name) => SupportSetup.RemoveStaffAsync(_app.Services, name);

    /// <summary>Enrols the till once and uses the same key each time.</summary>
    public Task<TillKey> KeyAsync(string store, int till) => _keys.GetOrAdd((store, till), _ => new Lazy<Task<TillKey>>(async () =>
        (await Tills.EnrolAsync(await Tills.NewCodeAsync(store, till, "test")))!)).Value;

    public async Task<HttpClient> TillClientAsync(string store, int till = 1)
    {
        var client = Client();
        Use(client, await KeyAsync(store, till));
        return client;
    }

    public static void Use(HttpClient client, TillKey key) =>
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Till", $"{key.Id}.{key.Key}");

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();
}

internal static class OneRefund
{
    public static async Task<SaleReply> SaveRefundAsync(this IRefundStore refunds, Sale refund) => (await refunds.SaveRefundsAsync([refund]))[0];
}

internal static class Blocking
{
    /// <summary>Waits until that many others are stuck behind a lock this connection holds.</summary>
    public static async Task UntilBlockingAsync(this SqlConnection db, DbTransaction held, int others = 1)
    {
        var clock = Stopwatch.StartNew();
        while (await db.ExecuteScalarAsync<int>("""
            select count(distinct waiting.request_session_id)
            from sys.dm_tran_locks as mine
            join sys.dm_tran_locks as waiting
              on waiting.resource_database_id = mine.resource_database_id and waiting.resource_type = mine.resource_type
             and waiting.resource_associated_entity_id = mine.resource_associated_entity_id and waiting.resource_description = mine.resource_description
            where mine.request_session_id = @@spid and mine.request_status = 'GRANT' and waiting.request_status <> 'GRANT'
            """, transaction: held) < others)
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), "Nothing came to wait for the lock.");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }
}
