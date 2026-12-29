using Microsoft.Extensions.DependencyInjection;

namespace StoreTill.Client;

/// <summary>Which till this is.</summary>
public record ThisTill(string Store, int Number);

public static class TillServices
{
    /// <summary>
    /// The view models and what they share. Before these, register ThisTill, ILocalSales, IHeadOffice,
    /// IReceiptPrinter, ITillLog and TimeProvider.
    /// </summary>
    public static IServiceCollection AddTill(this IServiceCollection services) => services
        .AddSingleton<StaffCheck>()
        .AddSingleton<Sync>()
        .AddSingleton<SignInViewModel>()
        .AddSingleton<RefundViewModel>()
        .AddSingleton<CashViewModel>()
        .AddSingleton<TillViewModel>();
}
