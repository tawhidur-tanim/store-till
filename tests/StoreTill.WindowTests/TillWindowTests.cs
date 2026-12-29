using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.SqlClient;

namespace StoreTill.WindowTests;

/// <summary>
/// Starts the real API and the real till and works the till the way a screen reader would, without the mouse or keyboard.
/// It opens a window, so it only runs when asked for.
/// </summary>
public sealed partial class TillWindowTests : IDisposable
{
    private const string Database = "store_till_window";
    private const string TShirt = "5000000000017";

    private readonly string _folder = Directory.CreateTempSubdirectory("store-till-window-").FullName;
    private readonly string _address = $"http://localhost:{FreePort()}/";
    private Process? _api;
    private TillWindow? _till;

    [Fact(Explicit = true)]
    public void A_day_on_the_till()
    {
        DropDatabase();
        Command("update-database");
        var code = Command("code", "0116", "1");
        var cashier = Person("Sam", "Cashier");
        var manager = Person("Alex", "Manager");
        StartApi();

        var till = _till = TillWindow.Start(Built("StoreTill.Desktop", "net10.0-windows", "StoreTill.Desktop.exe"), _folder, _address);
        till.Open("Set up this till");
        till.Type("CodeBox", code);
        till.Picture("1-set-up");
        till.Press("Set up");

        till.Open("Store 0116, till 1");
        till.Shows("Online");
        till.Type("NumberBox", cashier.Number);
        till.Type("PinBox", cashier.Pin);
        till.Press("Sign in");
        till.Shows("Sam");
        till.Picture("2-signed-in");

        // Two T-shirts for cash.
        till.Type("BarcodeBox", TShirt);
        till.Press("Add");
        till.Until(() => till.Value("BarcodeBox") == "", "the first T-shirt to be added");
        till.Type("BarcodeBox", TShirt);
        till.Press("Add");
        till.Shows("£16.00");
        till.Picture("3-basket");
        till.Press("Pay by cash");
        till.Shows("Paid £16.00 by cash.");
        till.Until(() => Count("select count(*) from dbo.sales where store = '0116'") == 1, "the sale to reach head office");
        till.Picture("4-sold");

        // One comes back.
        till.Choose("Refund");
        till.PickFirst("Sales on this till");
        till.PickFirst("Items left to refund");
        till.Choose("Back on shelf");
        till.Type("ManagerBox", manager.Number);
        till.Type("ManagerPinBox", manager.Pin);
        till.Press("Refund one in cash");
        till.Shows("Refunded White T-shirt, £8.00 by cash.");
        till.Until(() => Count("select count(*) from dbo.sales where store = '0116' and refund_of is not null") == 1, "the refund to reach head office");
        till.Picture("5-refunded");
        Assert.Equal(1, Count($"""
            select count(*) from dbo.sales
            where store = '0116' and total = -8 and payment = 'Cash' and sold_by = {cashier.Number} and approved_by = {manager.Number} and restock = 1
            """));

        till.Choose("Cash check");
        till.Type("CountedBox", "8.00");
        till.Press("Check cash");
        till.Shows("The cash matches the sales.");
        till.Picture("6-cash");
        Assert.Equal(1, Count("select count(*) from dbo.cash_counts where store = '0116' and till = 1 and counted = 8"));

        // Head office goes away, and the till carries on.
        StopApi();
        till.Choose("Sell");
        till.Type("BarcodeBox", TShirt);
        till.Press("Add");
        till.Press("Pay by card");
        till.Shows("Offline, 1 waiting to upload");
        till.Picture("7-offline");

        StartApi();
        till.Shows("Online", seconds: 60);
        till.Picture("8-back-online");
        Assert.Equal(1, Count("select count(*) from dbo.sales where store = '0116' and payment = 'Card' and total = 8"));
        Assert.Equal(3, Count("select count(*) from dbo.sales where store = '0116'"));
        // Two sold, one back and one more sold.
        Assert.Equal(2, Count($"select sum(quantity) from dbo.daily_items where store = '0116' and barcode = '{TShirt}'"));

        till.Close();
    }

    public void Dispose()
    {
        _till?.Dispose();
        StopApi();
        Directory.Delete(_folder, true);
        DropDatabase();
    }

    private static string Connection(string database) => new SqlConnectionStringBuilder
    {
        DataSource = Environment.GetEnvironmentVariable("STORE_TILL_TEST_SERVER") ?? "localhost",
        InitialCatalog = database,
        IntegratedSecurity = true,
        TrustServerCertificate = true,
        Pooling = false
    }.ConnectionString;

    private static int Count(string sql)
    {
        using var db = new SqlConnection(Connection(Database));
        return db.ExecuteScalar<int>(sql);
    }

    private static void DropDatabase()
    {
        using var master = new SqlConnection(Connection("master"));
        master.Execute($"""
            if db_id('{Database}') is not null
            begin
                alter database {Database} set single_user with rollback immediate;
                drop database {Database};
            end
            """);
    }

    // The same configuration as the tests were built in.
    private static string Built(string project, string framework, string file)
    {
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var root = output.Parent!.Parent!.Parent!.Parent!.Parent!.FullName;
        return Path.Combine(root, "src", project, "bin", output.Parent.Name, framework, file);
    }

    private ProcessStartInfo Api(params string[] args)
    {
        var dll = Built("StoreTill.Api", "net10.0", "StoreTill.Api.dll");
        var start = new ProcessStartInfo("dotnet", [dll, .. args])
        {
            WorkingDirectory = Path.GetDirectoryName(dll),
            CreateNoWindow = true,
            RedirectStandardOutput = true
        };
        start.Environment["ConnectionStrings__StoreTill"] = Connection(Database);
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Testing";
        start.Environment["ASPNETCORE_URLS"] = _address;
        return start;
    }

    /// <summary>Runs one of the API's commands and gives what it printed last.</summary>
    private string Command(params string[] args)
    {
        using var run = Process.Start(Api(args))!;
        var printed = run.StandardOutput.ReadToEnd();
        run.WaitForExit();
        Assert.True(run.ExitCode == 0, $"The command {args[0]} did not work.");
        return printed.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
    }

    private (string Number, string Pin) Person(string name, string role)
    {
        var answer = NumberAndPin().Match(Command("person", "0116", name, role));
        Assert.True(answer.Success, $"{name} was not added.");
        return (answer.Groups[1].Value, answer.Groups[2].Value);
    }

    private void StartApi()
    {
        _api = Process.Start(Api())!;
        // Read and thrown away, or the API would stop when nobody takes what it writes.
        _api.BeginOutputReadLine();

        using var http = new HttpClient { BaseAddress = new Uri(_address) };
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                if (http.GetAsync("health", TestContext.Current.CancellationToken).GetAwaiter().GetResult().IsSuccessStatusCode)
                    return;
            }
            catch (HttpRequestException)
            {
                // Not listening yet.
            }
            Assert.True(!_api.HasExited && clock.Elapsed < TimeSpan.FromSeconds(60), "The API did not start.");
            Thread.Sleep(100);
        }
    }

    private void StopApi()
    {
        if (_api is null)
            return;
        _api.Kill();
        _api.WaitForExit();
        _api.Dispose();
        _api = null;
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [GeneratedRegex(@"number (\d+), PIN (\d+)")]
    private static partial Regex NumberAndPin();
}
