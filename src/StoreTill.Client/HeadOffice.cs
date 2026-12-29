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

/// <summary>Uploads waiting sales and talks to the head office API.</summary>
public class HeadOffice(HttpClient http, ILocalSales sales) : IHeadOffice
{
    private const int BatchSize = 200;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    public static readonly string Version = typeof(HeadOffice).Assembly.GetName().Version!.ToString(3);

    public static HttpClient Connect(Uri address, HttpMessageHandler network) =>
        new(network, false) { BaseAddress = address, Timeout = TimeSpan.FromSeconds(10) };

    public void Use(TillKey key) =>
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Till", $"{key.Id}.{key.Key}");

    /// <summary>Swaps a code from support for this till's own key. Null means the code didn't work.</summary>
    public static async Task<TillKey?> EnrolAsync(HttpClient http, string code, TillKey? before)
    {
        using var response = await http.PostAsJsonAsync("tills/enrol", new { code, before?.Store, before?.Till }, Json);
        if (response.StatusCode == HttpStatusCode.BadRequest && IsFromApi(response))
            return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<TillKey>(Json);
    }

    // Only the API answers with a problem document. An error from anything in between says nothing about what was sent.
    private static bool IsFromApi(HttpResponseMessage response) => response.Content.Headers.ContentType?.MediaType == "application/problem+json";

    public async Task SendStatusAsync(DateTimeOffset time)
    {
        using var response = await http.PutAsJsonAsync("tills/status", new TillStatus(Version, sales.Count(SaleState.Waiting), sales.Count(SaleState.Refused), time), Json);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>Only asks whether head office is there.</summary>
    public async Task PingAsync()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "health");
        // Stops the key being added. With it, head office would look the till up in the database every time.
        request.Headers.Authorization = new AuthenticationHeaderValue("None");
        using var response = await http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        // A wifi login page can answer 200 as well, with its own page.
        if (await response.Content.ReadAsStringAsync() != "OK")
            throw new HttpRequestException("That was not head office.");
    }

    // A wifi login page answers with HTML, which can't be read as JSON, sometimes in a charset .NET doesn't know.
    public static bool IsNetworkProblem(Exception e) =>
        e is HttpRequestException or TaskCanceledException or IOException or JsonException or InvalidOperationException;

    /// <summary>
    /// Sends waiting sales, oldest first. If head office can't be reached it throws and the rest stay waiting.
    /// A sale that head office refuses is set aside, so it doesn't hold up the ones behind it.
    /// </summary>
    public async Task UploadAsync()
    {
        while (sales.Waiting(BatchSize) is { Count: > 0 } batch)
        {
            if (await SendAsync(batch) is { } replies)
                sales.Mark(replies);
            else
                // Something in the batch can't be read. Sent one at a time, only that sale is set aside.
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
            throw new HeadOfficeBusyException(response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(10));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<List<SaleReply>>(Json))!;
    }

    public async Task RefreshProductsAsync()
    {
        // An empty list would stop the till selling, so it keeps the one it has.
        if (await http.GetFromJsonAsync<List<Product>>("products", Json) is { Count: > 0 } products)
            sales.ReplaceProducts(products);
    }

    public async Task RefreshStaffAsync() =>
        sales.ReplaceStaff((await http.GetFromJsonAsync<List<StaffMember>>("staff", Json))!);

    public async Task<TillTotals> CountCashAsync(DateOnly day, int till, CashCount count)
    {
        using var response = await http.PutAsJsonAsync(Banking(day), count, Json);
        response.EnsureSuccessStatusCode();
        return (await http.GetFromJsonAsync<List<TillTotals>>(Banking(day), Json))!.Single(t => t.Till == till);
    }

    public async Task<List<CashClue>> CluesAsync(DateOnly day) =>
        (await http.GetFromJsonAsync<List<CashClue>>($"{Banking(day)}/clues", Json))!;

    private static string Banking(DateOnly day) => $"banking/{day:yyyy-MM-dd}";
}
