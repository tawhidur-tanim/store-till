using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using StoreTill.Core;

namespace StoreTill.Client;

public class HeadOfficeBusyException(TimeSpan wait) : Exception("Head office is busy.")
{
    public TimeSpan Wait => wait;
}

public class HeadOffice(HttpClient http, ILocalSales sales) : IHeadOffice
{
    private const int BatchSize = 200;
    private static readonly TimeSpan LongestWait = TimeSpan.FromMinutes(10);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        // Without this, a {} from the wrong server would be read as a key.
        RespectRequiredConstructorParameters = true
    };

    public static readonly string Version = typeof(HeadOffice).Assembly.GetName().Version!.ToString(3);

    // Plain http would send the till's key in the open.
    public static bool IsSafe(Uri address) => address.Scheme == Uri.UriSchemeHttps || address.IsLoopback;

    public static HttpClient Connect(Uri address, HttpMessageHandler network) =>
        new(network, false) { BaseAddress = address, Timeout = TimeSpan.FromSeconds(10) };

    public void Use(TillKey key) =>
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Till", $"{key.Id}.{key.Key}");

    public static async Task<TillKey?> EnrolAsync(HttpClient http, string code, TillKey? before)
    {
        using var response = await http.PostAsJsonAsync("tills/enrol", new { code, before?.Store, before?.Till }, Json);
        if (response.StatusCode == HttpStatusCode.BadRequest && IsFromApi(response))
            return null;
        response.EnsureSuccessStatusCode();
        return await ReadAsync<TillKey>(response);
    }

    // Only the API sends problem documents.
    private static bool IsFromApi(HttpResponseMessage response) => response.Content.Headers.ContentType?.MediaType == "application/problem+json";

    public async Task SendStatusAsync(DateTimeOffset time)
    {
        using var response = await http.PutAsJsonAsync("tills/status",
            new TillStatus(Version, sales.Count(SaleState.Waiting), sales.Count(SaleState.Refused), time), Json);
        response.EnsureSuccessStatusCode();
    }

    public async Task PingAsync()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "health");
        // No key, so head office doesn't have to look it up.
        request.Headers.Authorization = new AuthenticationHeaderValue("None");
        using var response = await http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        // A wifi login page can answer 200.
        if (await ReadOrRefuseAsync(response.Content.ReadAsStringAsync) != "OK")
            throw NotHeadOffice();
    }

    public static bool IsNetworkProblem(Exception e) => e is HttpRequestException or TaskCanceledException or IOException;

    private static HttpRequestException NotHeadOffice(Exception? why = null) => new("That was not head office.", why);

    // A wifi login page isn't JSON. Any other error is a fault, not "offline".
    private static async Task<T> ReadOrRefuseAsync<T>(Func<Task<T>> read)
    {
        try
        {
            return await read() ?? throw NotHeadOffice();
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException { InnerException: ArgumentException })
        {
            throw NotHeadOffice(e);
        }
    }

    private static Task<T> ReadAsync<T>(HttpResponseMessage response) =>
        ReadOrRefuseAsync(async () => (await response.Content.ReadFromJsonAsync<T>(Json))!);

    private async Task<T> GetAsync<T>(string address)
    {
        using var response = await http.GetAsync(address);
        response.EnsureSuccessStatusCode();
        return await ReadAsync<T>(response);
    }

    public async Task UploadAsync()
    {
        while (sales.Waiting(BatchSize) is { Count: > 0 } batch)
        {
            if (await SendAsync(batch) is { } replies)
                sales.Mark(replies);
            else
                foreach (var sale in batch)
                    sales.Mark(await SendAsync([sale]) ?? [new SaleReply(sale.Id, SaleResult.Invalid, "Head office could not read it.")]);
        }
    }

    private async Task<List<SaleReply>?> SendAsync(List<Sale> batch)
    {
        using var response = await http.PostAsJsonAsync("sales", batch, Json);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge && IsFromApi(response))
            return null;
        if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
        {
            var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(10);
            throw new HeadOfficeBusyException(wait < LongestWait ? wait : LongestWait);
        }
        response.EnsureSuccessStatusCode();
        var replies = await ReadAsync<List<SaleReply>>(response);
        // A sale with no answer would be resent for ever.
        var answered = replies.Select(r => r.Id).ToHashSet();
        return batch.All(s => answered.Contains(s.Id)) ? replies : throw NotHeadOffice();
    }

    public async Task RefreshProductsAsync()
    {
        // An empty list would stop the till selling.
        if (await GetAsync<List<Product>>("products") is { Count: > 0 } products)
            sales.ReplaceProducts(products);
    }

    public async Task RefreshStaffAsync() =>
        sales.ReplaceStaff(await GetAsync<List<StaffMember>>("staff"));

    public async Task<TillTotals> CountCashAsync(DateOnly day, int till, CashCount count)
    {
        using var response = await http.PutAsJsonAsync(CashRoute(day), count, Json);
        response.EnsureSuccessStatusCode();
        return (await GetAsync<List<TillTotals>>(CashRoute(day))).Single(t => t.Till == till);
    }

    public Task<List<CashClue>> CluesAsync(DateOnly day) => GetAsync<List<CashClue>>($"{CashRoute(day)}/clues");

    // A Thai calendar would ask for the year 2569.
    private static string CashRoute(DateOnly day) => $"cash/{day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
}
