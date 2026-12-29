namespace StoreTill.Api.Services;

public static class ServiceRegistration
{
    public static IServiceCollection AddServices(this IServiceCollection services) => services
        .AddSingleton<SaleService>()
        .AddSingleton<CashService>()
        .AddSingleton(TimeProvider.System)
        .AddHostedService<NightlyCheck>();
}
