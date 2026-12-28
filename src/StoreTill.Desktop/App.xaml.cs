using System.IO;
using System.Net.Http;
using System.Windows;
using Microsoft.Data.Sqlite;
using StoreTill.Client;

namespace StoreTill.Desktop;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var store = Setting("STORE_TILL_STORE", "0116");
        var till = int.Parse(Setting("STORE_TILL_NUMBER", "1"));
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StoreTill");
        Directory.CreateDirectory(folder);

        var http = HeadOffice.Connect(new Uri(Setting("STORE_TILL_API", "http://localhost:5230/")),
            Setting("STORE_TILL_KEY", "local-development-only"), new SocketsHttpHandler { AllowAutoRedirect = false });
        LocalSales sales;
        try
        {
            sales = new LocalSales(Path.Combine(folder, $"{store}-{till}.db"));
        }
        catch (SqliteException)
        {
            MessageBox.Show("This till can't open its sales file. Call support.", $"Store {store}, till {till}");
            Shutdown();
            return;
        }
        var viewModel = new TillViewModel(store, till, sales, new HeadOffice(http, sales), TimeProvider.System);
        new MainWindow { DataContext = viewModel }.Show();

        await viewModel.Sync.KeepRunningAsync();
    }

    private static string Setting(string name, string otherwise) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : otherwise;
}
