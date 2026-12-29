using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using StoreTill.Api.Services;
using StoreTill.Core;

namespace StoreTill.Api.Endpoints;

public static class CashEndpoints
{
    public static void MapCash(this WebApplication app)
    {
        // A till sees the cash of its own store, and counts only its own.
        app.MapGet("/banking/{day}", async (DateOnly day, CashService cash, ClaimsPrincipal user, CancellationToken cancel) =>
                TypedResults.Ok(await cash.DayAsync(user.Store(), day, cancel)))
            .WithSummary("The store's cash for a day, till by till.");

        app.MapPut("/banking/{day}", async Task<Results<NoContent, ProblemHttpResult>> (DateOnly day, CashCount count, CashService cash, ClaimsPrincipal user) =>
                await cash.CountAsync(user.Store(), day, user.Till(), count)
                    ? TypedResults.NoContent()
                    : TypedResults.Problem("Give the day, cash counted and who counted it.", statusCode: StatusCodes.Status400BadRequest))
            .WithSummary("Saves the cash counted in this till.")
            .ProducesProblem(StatusCodes.Status400BadRequest);

        app.MapGet("/banking/{day}/clues", async (DateOnly day, CashService cash, ClaimsPrincipal user, CancellationToken cancel) =>
                TypedResults.Ok(await cash.ExplainTillAsync(user.Store(), day, user.Till(), cancel)))
            .WithSummary("Sales and refunds that would explain a difference in this till's cash.");
    }
}
