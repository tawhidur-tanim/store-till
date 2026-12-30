using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using StoreTill.Api.Data;
using StoreTill.Core;

namespace StoreTill.Api.Endpoints;

public record EnrolRequest(string Code, string? Store = null, int? Till = null);

public static class TillEndpoints
{
    public static void MapTills(this WebApplication app)
    {
        app.MapGet("/health", () => TypedResults.Text("OK"))
            .WithSummary("Answers OK if head office is there.")
            .AllowAnonymous();

        app.MapPost("/tills/enrol", async Task<Results<Ok<TillKey>, ProblemHttpResult>> (EnrolRequest request, TillRepository tills) =>
                await tills.EnrolAsync(request.Code, request.Store, request.Till) is { } key
                    ? TypedResults.Ok(key)
                    : TypedResults.Problem("The code is wrong, used or too old.", statusCode: StatusCodes.Status400BadRequest))
            .WithSummary("Swaps a set-up code from support for a till's own key.")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .AllowAnonymous().RequireRateLimiting("enrol");

        app.MapPut("/tills/status", async Task<Results<NoContent, ProblemHttpResult>> (TillStatus status, TillRepository tills, ClaimsPrincipal user) =>
            {
                if (status.Version.Length > 20 || status.Waiting < 0 || status.Refused < 0)
                    return TypedResults.Problem("The status is wrong.", statusCode: StatusCodes.Status400BadRequest);
                await tills.SeenAsync(user.Store(), user.Till(), status);
                return TypedResults.NoContent();
            })
            .WithSummary("A till says its version, its time and what is waiting.")
            .ProducesProblem(StatusCodes.Status400BadRequest);

        app.MapGet("/staff", async (ShopStaffRepository staff, ClaimsPrincipal user, CancellationToken cancel) =>
            TypedResults.Ok(await staff.ListAsync(user.Store(), cancel)))
            .WithSummary("The store's staff, for signing in at the till.");
    }
}
