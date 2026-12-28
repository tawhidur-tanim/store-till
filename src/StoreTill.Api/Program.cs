using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.RateLimiting;
using StoreTill.Api;
using StoreTill.Core;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 5_000_000);
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
    // Without this a sale with no payment method would count as cash.
    o.SerializerOptions.RespectRequiredConstructorParameters = true;
});
builder.Services.AddProblemDetails();
builder.Services.AddSingleton(new SalesDatabase(builder.Configuration.GetConnectionString("StoreTill")
    ?? throw new InvalidOperationException("Set the StoreTill connection string.")));
var tillKey = builder.Configuration["TillKey"];
if (string.IsNullOrEmpty(tillKey) || tillKey == "local-development-only" && !builder.Environment.IsDevelopment())
    throw new InvalidOperationException("Set TillKey to a key of your own.");
var key = SHA256.HashData(Encoding.UTF8.GetBytes(tillKey));

// After an outage every till uploads at once. Only so many batches are saved at a time, a few more can queue,
// and the rest are told to come back later instead of piling up.
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status503ServiceUnavailable;
    o.OnRejected = (context, _) =>
    {
        context.HttpContext.Response.Headers.RetryAfter = "2";
        return ValueTask.CompletedTask;
    };
    o.AddConcurrencyLimiter("uploads", limit =>
    {
        limit.PermitLimit = builder.Configuration.GetValue("UploadsAtOnce", 16);
        limit.QueueLimit = 200;
    });
});

var app = builder.Build();
app.UseExceptionHandler(new ExceptionHandlerOptions
{
    StatusCodeSelector = e => e is BadHttpRequestException bad ? bad.StatusCode : StatusCodes.Status500InternalServerError
});
// The key comes first, so nobody else can use up the upload slots.
app.Use(async (context, next) =>
{
    var sent = SHA256.HashData(Encoding.UTF8.GetBytes(context.Request.Headers["X-Till-Key"].ToString()));
    if (context.Request.Path == "/health" || CryptographicOperations.FixedTimeEquals(sent, key))
        await next(context);
    else
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
});
app.UseStatusCodePages();
app.UseRateLimiter();

if (app.Environment.IsDevelopment())
    await app.Services.GetRequiredService<SalesDatabase>().CreateAsync();

app.MapGet("/health", () => "OK");

app.MapGet("/products", (SalesDatabase db) => db.ProductsAsync());

// Up to 500 sales at a time. Each one gets its own answer, so a bad sale doesn't hold up the rest.
app.MapPost("/sales", async (List<Sale> sales, SalesDatabase db) =>
{
    if (sales.Count is 0 or > 500 || sales.Contains(null!) || sales.DistinctBy(s => s.Id).Count() != sales.Count)
        return Results.Problem("Send 1 to 500 different sales.", statusCode: StatusCodes.Status400BadRequest);

    var checks = sales.ToLookup(SaleRules.Check);
    var replies = checks.Where(g => g.Key is not null)
        .SelectMany(g => g.Select(s => new SaleReply(s.Id, SaleResult.Invalid, g.Key))).ToList();
    var good = checks[null].ToList();

    // Sales first, because a refund can be in the same batch as its sale.
    replies.AddRange(await db.SaveSalesAsync(good.Where(s => s.RefundOf is null).ToList()));
    foreach (var refund in good.Where(s => s.RefundOf is not null))
        replies.Add(await db.SaveRefundAsync(refund));
    return Results.Ok(replies);
}).RequireRateLimiting("uploads");

app.MapGet("/banking/{store}/{day}", (string store, DateOnly day, SalesDatabase db) => db.DayAsync(store, day));

app.MapPut("/banking/{store}/{day}/{till:int}", async (string store, DateOnly day, int till, CashCount count, SalesDatabase db) =>
{
    if (count.Counted < 0 || !SaleRules.IsMoney(count.Counted) || string.IsNullOrWhiteSpace(count.CountedBy)
        || count.CountedBy.Length > 100 || store.Length > 10 || till <= 0 || !SaleRules.IsSensible(day))
        return Results.Problem("Give the store, day, till, cash counted and who counted it.", statusCode: StatusCodes.Status400BadRequest);
    await db.CountAsync(store, day, till, count);
    return Results.NoContent();
});

app.MapGet("/banking/{store}/{day}/{till:int}/clues", async (string store, DateOnly day, int till, SalesDatabase db) =>
{
    var totals = (await db.DayAsync(store, day)).SingleOrDefault(t => t.Till == till);
    if (totals?.Difference is not { } difference || difference == 0)
        return [];
    var clues = await db.CluesAsync(store, day, till, difference);
    return clues.Concat(CountMistakes.Find(totals.Cash, totals.Counted!.Value));
});

app.Run();
