using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using StoreTill.Api.Data;

namespace StoreTill.Api;

/// <summary>Reads "Authorization: Till id.key" and finds out which till is calling.</summary>
public class TillSignIn(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, Tills tills)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string Name = "Till";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Till ", StringComparison.Ordinal))
            return AuthenticateResult.NoResult();
        if (header[5..].Split('.') is not [var id, var key] || !int.TryParse(id, out var number)
            || await tills.CheckAsync(number, key) is not var (store, till))
            return AuthenticateResult.Fail("Wrong key, or the till is blocked.");

        var claims = new[] { new Claim("store", store), new Claim("till", till.ToString(CultureInfo.InvariantCulture)) };
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name));
    }
}

public static class TillClaims
{
    public static string Store(this ClaimsPrincipal user) => user.FindFirstValue("store")!;
    public static int Till(this ClaimsPrincipal user) => int.Parse(user.FindFirstValue("till")!, CultureInfo.InvariantCulture);
}
