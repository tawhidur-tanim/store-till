using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using StoreTill.Client;
using StoreTill.Core;

namespace StoreTill.Desktop;

public partial class App : Application
{
    private HttpClient _http = null!;
    private KeyFile _keyFile = null!;
    private TillKey? _key;
    private HeadOffice _headOffice = null!;
    private FileStream? _onlyTill;
    private TillLog _log = null!;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // By default, closing the set-up window would end the whole app.
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        var folder = Environment.GetEnvironmentVariable("STORE_TILL_FOLDER")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StoreTill");
        Directory.CreateDirectory(folder);
        _onlyTill = OneTill.Claim(folder);
        if (_onlyTill is null)
        {
            MessageBox.Show("The till is already open.", "Store till");
            Shutdown();
            return;
        }
        var theme = new ThemeViewModel(Path.Combine(folder, "theme.txt"));
        Theme.Apply(this, theme.Dark);
        theme.PropertyChanged += (_, _) => Theme.Apply(this, theme.Dark);
        _log = new TillLog(Path.Combine(folder, "till.log"));
        DispatcherUnhandledException += (_, problem) => _log.Write($"Crashed: {problem.Exception}");
        _keyFile = new KeyFile(Path.Combine(folder, "till.key"));
        var api = new Uri(Environment.GetEnvironmentVariable("STORE_TILL_API") ?? "http://localhost:5230/");
        if (!HeadOffice.IsSafe(api))
        {
            _log.Write($"Head office address {api.Host} needs https.");
            MessageBox.Show("This till needs an https address for head office. Call support.", "Store till");
            Shutdown();
            return;
        }
        _http = HeadOffice.Connect(api, new SocketsHttpHandler { AllowAutoRedirect = false });

        if (!LoadKey() || OpenSales(folder) is not { } sales)
        {
            Shutdown();
            return;
        }
        _headOffice = new HeadOffice(_http, sales);
        _headOffice.Use(_key!);

        var services = new ServiceCollection()
            .AddSingleton(new ThisTill(_key!.Store, _key.Till))
            .AddSingleton<ILocalSales>(sales)
            .AddSingleton<IHeadOffice>(_headOffice)
            .AddSingleton<IReceiptPrinter>(new ReceiptPrinter(Path.Combine(folder, "receipts")))
            .AddSingleton(TimeProvider.System)
            .AddSingleton<ITillLog>(_log)
            .AddTill()
            .AddSingleton(theme)
            .AddSingleton<MainWindow>()
            .BuildServiceProvider();
        var till = services.GetRequiredService<TillViewModel>();
        _log.Write($"Started, version {HeadOffice.Version}, {till.Title}");
        till.Sync.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(Sync.Status))
                _log.Write(till.Sync.Status);
        };
        MainWindow = services.GetRequiredService<MainWindow>();
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        MainWindow.Show();

        await till.Sync.KeepRunningAsync();
    }

    // Reads the till's key, or sets the till up if it has none.
    private bool LoadKey()
    {
        try
        {
            _key = _keyFile.Read();
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or JsonException)
        {
            _log.Write($"Could not read the key file: {problem.Message}");
            MessageBox.Show("This till can't read its key file. Call support.", "Store till");
            return false;
        }
        return _key is not (null or { Key: "" }) || Enrol();
    }

    private LocalSales? OpenSales(string folder)
    {
        try
        {
            return new LocalSales(Path.Combine(folder, $"{_key!.Store}-{_key.Till}.db"));
        }
        catch (SqliteException problem)
        {
            _log.Write($"Could not open the sales file: {problem.Message}");
            MessageBox.Show("This till can't open its sales file. Call support.", $"Store {_key!.Store}, till {_key.Till}");
            return null;
        }
    }

    public bool Enrol()
    {
        var enrol = new EnrolViewModel(_http, _key, _log);
        if (new EnrolWindow(enrol).ShowDialog() != true)
            return false;
        _key = enrol.Key!;
        _headOffice?.Use(_key);
        try
        {
            _keyFile.Save(_key);
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or CryptographicException)
        {
            MessageBox.Show("The till will work until it is closed, but it could not save its key. Call support.", "Store till");
        }
        return true;
    }
}
