using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http.HttpResults;
using StoreTill.Api.Data;
using StoreTill.Api.Services;
using StoreTill.Core;

namespace StoreTill.Api.Endpoints;

public static class SaleEndpoints
{
    public static void MapSales(this WebApplication app)
    {
        app.MapGet("/products", async (ISaleStore sales, CancellationToken cancel) => TypedResults.Ok(await sales.ProductsAsync(cancel)))
            .WithSummary("Every product and its price.");

        // After an outage every till uploads at once, so most are told to come back.
        var saving = new ConcurrencyLimiter(new ConcurrencyLimiterOptions
        {
            PermitLimit = app.Configuration.GetValue("UploadsAtOnce", 16),
            QueueLimit = 200
        });

        app.MapPost("/sales", async Task<Results<Ok<List<SaleReply>>, ProblemHttpResult>> (List<Sale> sales, SaleService service, ClaimsPrincipal user) =>
        {
            if (sales.Count is 0 or > 200 || sales.Contains(null!) || sales.DistinctBy(s => s.Id).Count() != sales.Count)
                return TypedResults.Problem("Send 1 to 200 different sales.", statusCode: StatusCodes.Status400BadRequest);

            return TypedResults.Ok(await service.UploadAsync(user.Store(), user.Till(), sales));
        }).WithSummary("Uploads sales and refunds, and answers for each one. Sending one again is safe.")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .RequireRateLimiting("arriving").AddEndpointFilter(async (context, next) =>
        {
            using var place = await saving.AcquireAsync(1, context.HttpContext.RequestAborted);
            if (place.IsAcquired)
            {
                try
                {
                    return await next(context);
                }
                catch (StoreBusyException)
                {
                    // The till is told to try again, below.
                }
            }
            TryLater(context.HttpContext);
            return TypedResults.StatusCode(StatusCodes.Status503ServiceUnavailable);
        });
    }

    public static void TryLater(HttpContext context) => context.Response.Headers.RetryAfter = "2";
}
