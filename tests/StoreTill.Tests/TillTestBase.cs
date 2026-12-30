using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Data.Sqlite;
using StoreTill.Client;
using StoreTill.Core;

namespace StoreTill.Tests;

// A till on its own folder, talking to head office over a network the test can break.
public abstract class TillTestBase(SqlServer sql) : IDisposable
{
    protected SqlServer Sql { get; } = sql;
    protected const string TShirt = "5000000000017";
    protected string TillFile { get; } = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
    protected NetworkState State { get; set; } = NetworkState.Up;
    protected string Receipts => TillFile + ".receipts";

    protected async Task<(TillViewModel Till, LocalSales Sales)> OpenAsync(string store, TimeProvider? clock = null, DelegatingHandler? between = null)
    {
        var sales = new LocalSales(TillFile);
        var network = new Network(() => State);
        var headOffice = new HeadOffice(between is null ? Sql.Client(network) : Sql.Client(between, network), sales);
        headOffice.Use(await Sql.KeyAsync(store, 1));
        return (SignedIn(TestTill.Build(store, sales, headOffice, new ReceiptPrinter(Receipts), clock ?? TimeProvider.System), sales), sales);
    }

    protected static readonly StaffMember Sam = new(101, "Sam", false, Pin.Hash("111111")), Alex = new(102, "Alex", true, Pin.Hash("222222"));

    protected static TillViewModel SignedIn(TillViewModel till, LocalSales sales)
    {
        sales.ReplaceStaff([Sam, Alex]);
        till.SignIn.Number = "102";
        till.SignIn.SignInCommand.Execute("222222");
        return till;
    }

    protected static DateOnly Today => DateOnly.FromDateTime(DateTime.Now);

    protected static DateTimeOffset Noon => new DateTimeOffset(Today.ToDateTime(new TimeOnly(12, 0))).ToUniversalTime();

    protected static async Task SellAsync(TillViewModel till, PaymentMethod payment = PaymentMethod.Cash)
    {
        till.Barcode = TShirt;
        till.ScanCommand.Execute(null);
        await till.PayCommand.ExecuteAsync(payment);
    }

    protected async Task<TillTotals> HeadOfficeTotalsAsync(string store) =>
        Assert.Single((await (await Sql.TillClientAsync(store)).GetFromJsonAsync<List<TillTotals>>(
            $"cash/{Today:yyyy-MM-dd}", TestContext.Current.CancellationToken))!);

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        SqliteConnection.ClearAllPools();
        File.Delete(TillFile);
        if (Directory.Exists(Receipts))
            Directory.Delete(Receipts, true);
    }

    public enum NetworkState { Up, Down, LosesReplies, LoginPage, Busy, Slow, Proxy, Broken, Unreadable, NoProducts, SalesFail, OddLoginPage }

    protected sealed class Network(Func<NetworkState> state) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (state() == NetworkState.Down)
                throw new HttpRequestException("No network.");
            if (state() == NetworkState.LoginPage)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>Log in to the wifi</html>", null, "application/json") };
            if (state() == NetworkState.OddLoginPage)
            {
                var page = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>Log in to the wifi</html>") };
                page.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("text/html; charset=utf8");
                return page;
            }
            if (state() == NetworkState.Busy)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            if (state() == NetworkState.Proxy)
                return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("Bad request") };
            if (state() == NetworkState.Broken)
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            if (state() == NetworkState.SalesFail && request.RequestUri!.AbsolutePath == "/sales")
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            if (state() == NetworkState.Unreadable && request.Content is not null
                && (await request.Content.ReadAsStringAsync(cancellationToken)).Contains("unreadable"))
                return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{}", null, "application/problem+json") };
            if (state() == NetworkState.NoProducts)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", null, "application/json") };
            if (state() == NetworkState.Slow)
                await Task.Delay(300, cancellationToken);
            var response = await base.SendAsync(request, cancellationToken);
            return state() == NetworkState.LosesReplies ? throw new HttpRequestException("The reply was lost.") : response;
        }
    }
}
