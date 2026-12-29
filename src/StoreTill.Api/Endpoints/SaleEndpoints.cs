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

        // After an outage every till uploads at once. Only so many batches are saved at a time, a few more can queue,
        // and the rest are told to come back later instead of piling up.
        // A batch takes its place only once it has all arrived, so slow connections don't hold up the others.
        var saving = new ConcurrencyLimiter(new ConcurrencyLimiterOptions
        {
            PermitLimit = app.Configuration.GetValue("UploadsAtOnce", 16),
            QueueLimit = 200
        });

        // Up to 500 sales at a time.
        app.MapPost("/sales", async Task<Results<Ok<List<SaleReply>>, ProblemHttpResult>> (List<Sale> sales, SaleService service, ClaimsPrincipal user) =>
        {
            if (sales.Count is 0 or > 500 || sales.Contains(null!) || sales.DistinctBy(s => s.Id).Count() != sales.Count)
                return TypedResults.Problem("Send 1 to 500 different sales.", statusCode: StatusCodes.Status400BadRequest);

            return TypedResults.Ok(await service.UploadAsync(user.Store(), user.Till(), sales));
        }).WithSummary("Uploads sales and refunds, and answers for each one. Sending one again is safe.")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .RequireRateLimiting("arriving").AddEndpointFilter(async (context, next) =>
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
            return TypedResults.StatusCode(StatusCodes.Status503ServiceUnavailable);
        });
    }

    public static void TryLater(HttpContext context) => context.Response.Headers.RetryAfter = "2";
}
