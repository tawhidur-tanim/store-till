using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace StoreTill.Api.Support;

public record AccountChange(string? Password = null, string? Problem = null);

public static class SupportSetup
{
    public const string Policy = "Support";

    public static void AddSupportDesk(this WebApplicationBuilder builder, string connectionString)
    {
        builder.Services.AddDbContext<SupportAccounts>(o => o.UseSqlServer(connectionString));
        builder.Services.AddIdentityCore<IdentityUser>(o =>
            {
                // Passwords are only ever generated, long and random enough without these.
                o.Password.RequireDigit = o.Password.RequireLowercase = o.Password.RequireUppercase = false;
                o.Password.RequireNonAlphanumeric = false;
                o.Password.RequiredLength = 12;
                o.Lockout.MaxFailedAccessAttempts = 5;
                o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
            })
            .AddRoles<IdentityRole>()
            .AddEntityFrameworkStores<SupportAccounts>()
            .AddSignInManager();
        builder.Services.AddAuthentication().AddIdentityCookies();
        var secure = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
        builder.Services.AddAntiforgery(o => o.Cookie.SecurePolicy = secure);
        builder.Services.ConfigureApplicationCookie(o =>
        {
            o.LoginPath = "/support/login";
            o.AccessDeniedPath = "/support/admin-only";
            o.ExpireTimeSpan = TimeSpan.FromHours(8);
            o.SlidingExpiration = false;
            o.Cookie.SecurePolicy = secure;
        });
        builder.Services.Configure<SecurityStampValidatorOptions>(o => o.ValidationInterval = TimeSpan.FromMinutes(1));
        builder.Services.AddAuthorizationBuilder().AddPolicy(Policy, p =>
            p.AddAuthenticationSchemes(IdentityConstants.ApplicationScheme).RequireRole("Support", "Admin"));

        builder.Services.AddSingleton<TillReport>();
        builder.Services.AddSingleton<SalesReport>();
        builder.Services.AddSingleton<StockReport>();
        builder.Services.AddSingleton<StockHistory>();
        builder.Services.AddCascadingAuthenticationState();
        builder.Services.AddRazorComponents();
    }

    public static void MapSupportDesk(this WebApplication app)
    {
        app.MapStaticAssets().AllowAnonymous();
        app.MapRazorComponents<Page>().RequireAuthorization(Policy);
    }

    public static async Task<AccountChange> AddAccountAsync(IServiceProvider services, string name, string role)
    {
        if (role is not ("Support" or "Admin"))
            return new(Problem: "The role must be Support or Admin.");
        using var scope = services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var password = RandomNumberGenerator.GetString("ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789", 16);
        var user = new IdentityUser(name);
        var result = await users.CreateAsync(user, password);
        if (result.Succeeded)
            result = await users.AddToRoleAsync(user, role);
        return result.Succeeded ? new(password) : new(Problem: Problems(result));
    }

    public static async Task<AccountChange> RemoveAccountAsync(IServiceProvider services, string name)
    {
        using var scope = services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        if (await users.FindByNameAsync(name) is not { } user)
            return new(Problem: $"There is no account called {name}.");
        var result = await users.DeleteAsync(user);
        return result.Succeeded ? new() : new(Problem: Problems(result));
    }

    private static string Problems(IdentityResult result) => string.Join(" ", result.Errors.Select(e => e.Description));
}
