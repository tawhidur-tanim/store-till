using System.Globalization;
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;
using StoreTill.Api;
using StoreTill.Api.Data;
using StoreTill.Api.Support;
using StoreTill.Core;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.GetCultureInfo("en-GB");
var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 5_000_000);
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
    // Without this a sale with no payment method would count as cash.
    o.SerializerOptions.RespectRequiredConstructorParameters = true;
    o.SerializerOptions.RespectNullableAnnotations = true;
});
builder.Services.AddProblemDetails();
var connectionString = builder.Configuration.GetConnectionString("StoreTill")
    ?? throw new InvalidOperationException("Set the StoreTill connection string.");
builder.Services.AddStores(connectionString);

// Everything needs a till's key unless it says otherwise.
builder.Services.AddAuthentication(TillSignIn.Name).AddScheme<AuthenticationSchemeOptions, TillSignIn>(TillSignIn.Name, null);
builder.Services.AddAuthorizationBuilder().SetFallbackPolicy(new AuthorizationPolicyBuilder(TillSignIn.Name).RequireAuthenticatedUser().Build());
builder.AddSupportDesk(connectionString);

// After an outage every till uploads at once. Only so many batches are saved at a time, a few more can queue,
// and the rest are told to come back later instead of piling up.
// A batch takes its place only once it has all arrived, so slow connections don't hold up the others.
var saving = new ConcurrencyLimiter(new ConcurrencyLimiterOptions
{
    PermitLimit = builder.Configuration.GetValue("UploadsAtOnce", 16),
    QueueLimit = 200
});
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status503ServiceUnavailable;
    o.OnRejected = (context, _) =>
    {
        TryLater(context.HttpContext);
        return ValueTask.CompletedTask;
    };
    // Batches still arriving or waiting are held in memory, so there is a limit on those too.
    o.AddConcurrencyLimiter("arriving", limit => limit.PermitLimit = 500);
    // So one till's key can't take all of those. A till only ever sends one or two things at a time.
    var perTill = builder.Configuration.GetValue("UploadsPerTill", 4);
    o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context => context.User.FindFirstValue("store") is { } store
        ? RateLimitPartition.GetConcurrencyLimiter($"{store} {context.User.Till()}", _ => new ConcurrencyLimiterOptions { PermitLimit = perTill })
        : RateLimitPartition.GetNoLimiter(""));
    // Slows down anyone guessing codes or passwords, without holding up anyone else.
    o.AddPolicy("enrol", context => PerAddress(context, 20));
    o.AddPolicy("sign-in", context => PerAddress(context, 60));
});

var app = builder.Build();
var tills = app.Services.GetRequiredService<Tills>();
var shopStaff = app.Services.GetRequiredService<ShopStaff>();
app.UseExceptionHandler(new ExceptionHandlerOptions
{
    StatusCodeSelector = e => e is BadHttpRequestException bad ? bad.StatusCode : StatusCodes.Status500InternalServerError
});
app.UseStatusCodePages();
// The key is checked first, so nobody else can use up the upload slots.
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.UseAntiforgery();

if (app.Environment.IsDevelopment())
    await app.Services.GetRequiredService<DatabaseSetup>().CreateAsync();

// StoreTill.Api update-database    run this before a new version of the API starts
if (args is ["update-database"])
{
    await app.Services.GetRequiredService<DatabaseSetup>().CreateAsync();
    return;
}
// StoreTill.Api code 0116 1    prints a code that enrols till 1 in store 0116
if (args is ["code", { Length: > 0 and <= 10 } codeStore, var codeTill] && int.TryParse(codeTill, out var tillNumber) && tillNumber > 0)
{
    Console.WriteLine(await tills.NewCodeAsync(codeStore, tillNumber, "Command line"));
    return;
}
// StoreTill.Api person 0116 Sam Cashier    adds someone to a store's tills and prints their number and PIN
if (args is ["person", { Length: > 0 and <= 10 } personStore, { Length: > 0 and <= 100 } personName, "Cashier" or "Manager"])
{
    if (!await tills.HasStoreAsync(personStore))
    {
        Answer(false, $"There are no tills in store {personStore}. Make a set-up code for one first.");
        return;
    }
    var added = await shopStaff.AddAsync(personStore, personName, args[3] == "Manager", "Command line", await shopStaff.LastNumberAsync(personStore));
    Answer(added is not null, added is null ? "Someone else was added at the same time. Try again." : $"{personName}, {args[3].ToLowerInvariant()}: number {added?.Number}, PIN {added?.Pin}");
    return;
}
// StoreTill.Api staff sam Admin    adds a head office account and prints its password once
if (args is ["staff", var name, var role])
{
    var (worked, text) = await SupportSetup.AddStaffAsync(app.Services, name, role);
    Answer(worked, text);
    return;
}

if (args is ["remove-staff", var leaver])
{
    var (worked, text) = await SupportSetup.RemoveStaffAsync(app.Services, leaver);
    Answer(worked, text);
    return;
}
if (args is ["code" or "person" or "staff" or "remove-staff" or "update-database", ..])
{
    Answer(false, "The command is wrong. See the README.");
    return;
}

app.MapGet("/health", () => "OK").AllowAnonymous();

app.MapPost("/tills/enrol", async (EnrolRequest request) =>
    await tills.EnrolAsync(request.Code, request.Store, request.Till) is { } key
        ? Results.Ok(key)
        : Results.Problem("The code is wrong, used or too old.", statusCode: StatusCodes.Status400BadRequest))
    .AllowAnonymous().RequireRateLimiting("enrol");

app.MapPut("/tills/status", async (TillStatus status, ClaimsPrincipal user) =>
{
    if (status.Version.Length > 20 || status.Waiting < 0 || status.Refused < 0)
        return Results.Problem("The status is wrong.", statusCode: StatusCodes.Status400BadRequest);
    await tills.SeenAsync(user.Store(), user.Till(), status);
    return Results.NoContent();
});

app.MapGet("/products", (ISaleStore sales) => sales.ProductsAsync());

app.MapGet("/staff", (ShopStaff staff, ClaimsPrincipal user) => staff.ListAsync(user.Store()));

// Up to 500 sales at a time. Each one gets its own answer, so a bad sale doesn't hold up the rest.
app.MapPost("/sales", async (List<Sale> sales, ISaleStore saleStore, IRefundStore refundStore, ClaimsPrincipal user) =>
{
    if (sales.Count is 0 or > 500 || sales.Contains(null!) || sales.DistinctBy(s => s.Id).Count() != sales.Count)
        return Results.Problem("Send 1 to 500 different sales.", statusCode: StatusCodes.Status400BadRequest);

    var checks = sales.ToLookup(s => s.Store == user.Store() && s.Till == user.Till() ? SaleRules.Check(s) : "It is from another till.");
    var replies = checks.Where(g => g.Key is not null)
        .SelectMany(g => g.Select(s => new SaleReply(s.Id, SaleResult.Invalid, g.Key))).ToList();
    var good = checks[null].ToList();

    // Sales first, because a refund can be in the same batch as its sale.
    replies.AddRange(await saleStore.SaveSalesAsync(good.Where(s => s.RefundOf is null).ToList()));
    foreach (var refund in good.Where(s => s.RefundOf is not null))
        replies.Add(await refundStore.SaveRefundAsync(refund));
    var refused = replies.Where(r => !r.IsKept).ToList();
    if (refused.Count > 0)
        await saleStore.KeepRefusedAsync(user.Store(), user.Till(), refused.Select(r => (sales.Single(s => s.Id == r.Id), r.Problem ?? SaleRules.UsedId)));
    return Results.Ok(replies);
}).RequireRateLimiting("arriving").AddEndpointFilter(async (context, next) =>
{
    // The body has been read by now.
    using var place = await saving.AcquireAsync(1, context.HttpContext.RequestAborted);
    if (place.IsAcquired)
    {
        try
        {
            return await next(context);
        }
        catch (StoreBusyException)
        {
            // Answered below, the same as when there is no place.
        }
    }
    TryLater(context.HttpContext);
    return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
});

// A till sees the cash of its own store, and counts only its own.
app.MapGet("/banking/{day}", (DateOnly day, ICashStore cash, ClaimsPrincipal user) => cash.DayAsync(user.Store(), day));

app.MapPut("/banking/{day}", async (DateOnly day, CashCount count, ICashStore cash, ClaimsPrincipal user) =>
{
    if (count.Counted < 0 || !SaleRules.IsMoney(count.Counted) || string.IsNullOrWhiteSpace(count.CountedBy)
        || count.CountedBy.Length > 100 || !Sale.IsSensible(day))
        return Results.Problem("Give the day, cash counted and who counted it.", statusCode: StatusCodes.Status400BadRequest);
    await cash.CountAsync(user.Store(), day, user.Till(), count);
    return Results.NoContent();
});

app.MapGet("/banking/{day}/clues", async (DateOnly day, ICashStore cash, ClaimsPrincipal user) =>
    await cash.ExplainAsync(user.Store(), day, (await cash.DayAsync(user.Store(), day)).SingleOrDefault(t => t.Till == user.Till())));

app.MapSupportDesk();

app.Run();

static void TryLater(HttpContext context) => context.Response.Headers.RetryAfter = "2";

static void Answer(bool worked, string text)
{
    Console.WriteLine(text);
    Environment.ExitCode = worked ? 0 : 1;
}

static RateLimitPartition<string> PerAddress(HttpContext context, int most) =>
    RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = most, Window = TimeSpan.FromMinutes(1) });

public record EnrolRequest(string Code, string? Store = null, int? Till = null);
