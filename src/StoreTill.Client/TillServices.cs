using Microsoft.Extensions.DependencyInjection;

namespace StoreTill.Client;

public record ThisTill(string Store, int Number);

public static class TillServices
{
    public static IServiceCollection AddTill(this IServiceCollection services) => services
        .AddSingleton<StaffCheck>()
        .AddSingleton<Sync>()
        .AddSingleton<SignInViewModel>()
        .AddSingleton<RefundViewModel>()
        .AddSingleton<CashViewModel>()
        .AddSingleton<TillViewModel>();
}
