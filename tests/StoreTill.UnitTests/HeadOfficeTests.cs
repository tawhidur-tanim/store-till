using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using StoreTill.Client;
using StoreTill.Core;

namespace StoreTill.UnitTests;

public class HeadOfficeTests
{
    private static HttpClient Answering(string body, string type = "application/json") =>
        new(new Answer(body, type)) { BaseAddress = new Uri("http://head-office/") };

    [Theory]
    [InlineData("<html>Log in to the wifi</html>", "text/html")]
    [InlineData("<html>Log in to the wifi</html>", "text/html; charset=utf8")]
    [InlineData("null", "application/json")]
    public async Task An_answer_that_cannot_be_read_counts_as_a_network_problem(string body, string type)
    {
        var headOffice = new HeadOffice(Answering(body, type), new FakeSales());

        await Assert.ThrowsAsync<HttpRequestException>(headOffice.RefreshProductsAsync);
        await Assert.ThrowsAsync<HttpRequestException>(headOffice.PingAsync);
    }

    [Theory]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(System.Text.Json.JsonException))]
    public void A_fault_in_the_till_is_not_a_network_problem(Type fault) =>
        Assert.False(HeadOffice.IsNetworkProblem((Exception)Activator.CreateInstance(fault)!));

    [Fact]
    public async Task A_fault_while_setting_up_is_not_blamed_on_the_network()
    {
        var log = new TestLog();
        // With no address to send to, HttpClient throws InvalidOperationException.
        var enrol = new EnrolViewModel(new HttpClient(), null, log) { Code = "ANYTHING22" };

        await enrol.EnrolCommand.ExecuteAsync(null);

        Assert.Equal("This till has a problem. Call support.", enrol.Message);
        Assert.Single(log.Lines);
    }

    [Fact]
    public async Task A_till_on_the_Thai_calendar_asks_for_the_right_day_and_names_its_receipts_by_it()
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("th-TH");
        var network = new Answer("[]", "application/json");
        var headOffice = new HeadOffice(new HttpClient(network) { BaseAddress = new Uri("http://head-office/") }, new FakeSales());
        var folder = Directory.CreateTempSubdirectory().FullName;
        var day = new DateOnly(2026, 12, 29);

        await headOffice.CluesAsync(day);
        new ReceiptPrinter(folder).Print(Sale with { TradingDay = day }, "Sam", TimeZoneInfo.Utc);

        Assert.Equal("/banking/2026-12-29/clues", network.Asked);
        Assert.StartsWith("20261229-", Path.GetFileName(Assert.Single(Directory.GetFiles(folder))));
        Directory.Delete(folder, true);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""[{"id":"11111111-1111-1111-1111-111111111111","result":"Stored"}]""")]
    public async Task A_reply_that_leaves_a_sale_out_is_not_from_head_office(string replies)
    {
        var sales = new FakeSales();
        sales.Save(Sale);
        // Gives up after a few, or a till that kept sending would never finish the test.
        var network = new Answer(replies, "application/json") { Most = 3 };
        var headOffice = new HeadOffice(new HttpClient(network) { BaseAddress = new Uri("http://head-office/") }, sales);

        await Assert.ThrowsAsync<HttpRequestException>(headOffice.UploadAsync);

        Assert.Equal(1, network.Times);
        Assert.Single(sales.Waiting(10));
    }

    [Fact]
    public async Task A_till_never_waits_more_than_ten_minutes_to_try_again()
    {
        var sales = new FakeSales();
        sales.Save(Sale);
        var network = new Answer("", "text/plain") { Status = HttpStatusCode.ServiceUnavailable, RetryAfter = TimeSpan.FromDays(1) };
        var headOffice = new HeadOffice(new HttpClient(network) { BaseAddress = new Uri("http://head-office/") }, sales);

        var busy = await Assert.ThrowsAsync<HeadOfficeBusyException>(headOffice.UploadAsync);

        Assert.Equal(TimeSpan.FromMinutes(10), busy.Wait);
    }

    [Fact]
    public async Task An_empty_answer_is_not_taken_for_a_key() =>
        await Assert.ThrowsAsync<HttpRequestException>(() => HeadOffice.EnrolAsync(Answering("{}"), "ANYTHING22", null));

    private static Sale Sale => new(Guid.NewGuid(), "0116", 1, new DateOnly(2026, 12, 29), DateTimeOffset.UtcNow, PaymentMethod.Cash, 8m,
        [new SaleLine("5000000000017", "White T-shirt", 1, 8m)]);

    private sealed class Answer(string body, string type) : HttpMessageHandler
    {
        public HttpStatusCode Status { get; init; } = HttpStatusCode.OK;
        public TimeSpan? RetryAfter { get; init; }
        public int Most { get; init; } = int.MaxValue;
        public int Times { get; private set; }
        public string? Asked { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            Asked = request.RequestUri!.AbsolutePath;
            if (++Times > Most)
                throw new InvalidOperationException("Asked too often.");
            var response = new HttpResponseMessage(Status) { Content = new StringContent(body) };
            response.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(type);
            if (RetryAfter is { } wait)
                response.Headers.RetryAfter = new RetryConditionHeaderValue(wait);
            return Task.FromResult(response);
        }
    }
}
