using System.Security.Claims;
using StoreTill.Api.Data;
using StoreTill.Core;

namespace StoreTill.Api.Endpoints;

public record EnrolRequest(string Code, string? Store = null, int? Till = null);

public static class TillEndpoints
{
    public static void MapTills(this WebApplication app)
    {
        app.MapGet("/health", () => "OK").AllowAnonymous();

        app.MapPost("/tills/enrol", async (EnrolRequest request, Tills tills) =>
            await tills.EnrolAsync(request.Code, request.Store, request.Till) is { } key
                ? Results.Ok(key)
                : Results.Problem("The code is wrong, used or too old.", statusCode: StatusCodes.Status400BadRequest))
            .AllowAnonymous().RequireRateLimiting("enrol");

        app.MapPut("/tills/status", async (TillStatus status, Tills tills, ClaimsPrincipal user) =>
        {
            if (status.Version.Length > 20 || status.Waiting < 0 || status.Refused < 0)
                return Results.Problem("The status is wrong.", statusCode: StatusCodes.Status400BadRequest);
            await tills.SeenAsync(user.Store(), user.Till(), status);
            return Results.NoContent();
        });

        app.MapGet("/staff", (ShopStaff staff, ClaimsPrincipal user) => staff.ListAsync(user.Store()));
    }
}
