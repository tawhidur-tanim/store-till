using System.Globalization;
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;
using StoreTill.Api;
using StoreTill.Api.Data;
using StoreTill.Api.Endpoints;
using StoreTill.Api.Services;
using StoreTill.Api.Support;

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
builder.Services.AddOpenApi(o => o.AddDocumentTransformer((document, _, _) =>
{
    document.Info.Description = "Every call needs a till's key, sent as \"Authorization: Till id.key\". "
        + "The two exceptions are /health and /tills/enrol.";
    return Task.CompletedTask;
}));
var connectionString = builder.Configuration.GetConnectionString("StoreTill")
    ?? throw new InvalidOperationException("Set the StoreTill connection string.");
builder.Services.AddStores(connectionString);
builder.Services.AddServices();

// Everything needs a till's key unless it says otherwise.
builder.Services.AddAuthentication(TillSignIn.Name).AddScheme<AuthenticationSchemeOptions, TillSignIn>(TillSignIn.Name, null);
builder.Services.AddAuthorizationBuilder().SetFallbackPolicy(new AuthorizationPolicyBuilder(TillSignIn.Name).RequireAuthenticatedUser().Build());
builder.AddSupportDesk(connectionString);

builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status503ServiceUnavailable;
    o.OnRejected = (context, _) =>
    {
        SaleEndpoints.TryLater(context.HttpContext);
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
    var signIns = builder.Configuration.GetValue("SignInsPerMinute", 60);
    o.AddPolicy("sign-in", context => PerAddress(context, signIns));
});

var app = builder.Build();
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

// Such as "StoreTill.Api code 0116 1". The commands are in Commands.cs.
if (await app.RunCommandAsync(args))
    return;

// What a till can call, at /openapi/v1.json.
if (app.Environment.IsDevelopment())
    app.MapOpenApi().AllowAnonymous();
app.MapTills();
app.MapSales();
app.MapCash();
app.MapSupportDesk();

app.Run();

static RateLimitPartition<string> PerAddress(HttpContext context, int most) =>
    RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = most, Window = TimeSpan.FromMinutes(1) });
