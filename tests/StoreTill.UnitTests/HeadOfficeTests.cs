using System.Net;
using System.Net.Http.Headers;
using StoreTill.Client;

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

    private sealed class Answer(string body, string type) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
            response.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(type);
            return Task.FromResult(response);
        }
    }
}
