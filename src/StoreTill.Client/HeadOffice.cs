using System.Net;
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
public class HeadOffice(HttpClient http, LocalSales sales)
{
    private const int BatchSize = 200;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    public static HttpClient Connect(Uri address, string key, HttpMessageHandler network)
    {
        var http = new HttpClient(network, false) { BaseAddress = address, Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.Add("X-Till-Key", key);
        return http;
    }

    // A wifi login page answers with HTML, which can't be read as JSON.
    public static bool IsNetworkProblem(Exception e) =>
        e is HttpRequestException or TaskCanceledException or IOException or JsonException;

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
        // Only the API answers with a problem document. A 400 from anything in between says nothing about the sales.
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge
            && response.Content.Headers.ContentType?.MediaType == "application/problem+json")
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

    public async Task<TillTotals> CountCashAsync(string store, DateOnly day, int till, CashCount count)
    {
        using var response = await http.PutAsJsonAsync($"{Banking(store, day)}/{till}", count, Json);
        response.EnsureSuccessStatusCode();
        return (await http.GetFromJsonAsync<List<TillTotals>>(Banking(store, day), Json))!.Single(t => t.Till == till);
    }

    public async Task<List<CashClue>> CluesAsync(string store, DateOnly day, int till) =>
        (await http.GetFromJsonAsync<List<CashClue>>($"{Banking(store, day)}/{till}/clues", Json))!;

    private static string Banking(string store, DateOnly day) => $"banking/{Uri.EscapeDataString(store)}/{day:yyyy-MM-dd}";
}
