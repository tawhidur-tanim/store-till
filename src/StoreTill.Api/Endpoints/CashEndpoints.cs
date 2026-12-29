using System.Security.Claims;
using StoreTill.Api.Services;
using StoreTill.Core;

namespace StoreTill.Api.Endpoints;

public static class CashEndpoints
{
    public static void MapCash(this WebApplication app)
    {
        // A till sees the cash of its own store, and counts only its own.
        app.MapGet("/banking/{day}", (DateOnly day, CashService cash, ClaimsPrincipal user) => cash.DayAsync(user.Store(), day));

        app.MapPut("/banking/{day}", async (DateOnly day, CashCount count, CashService cash, ClaimsPrincipal user) =>
            await cash.CountAsync(user.Store(), day, user.Till(), count)
                ? Results.NoContent()
                : Results.Problem("Give the day, cash counted and who counted it.", statusCode: StatusCodes.Status400BadRequest));

        app.MapGet("/banking/{day}/clues", (DateOnly day, CashService cash, ClaimsPrincipal user) => cash.ExplainTillAsync(user.Store(), day, user.Till()));
    }
}
