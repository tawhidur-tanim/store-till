namespace StoreTill.Api.Data;

public static class RepositoryRegistration
{
    public static IServiceCollection AddRepositories(this IServiceCollection services, string connectionString)
    {
        Sql.UsePreciseTimes();
        return services
            .AddSingleton(new DatabaseSettings(connectionString))
            .AddSingleton<DatabaseSetup>()
            .AddSingleton<ISaleRepository, SaleRepository>()
            .AddSingleton<IRefundRepository, RefundRepository>()
            .AddSingleton<ICashRepository, CashRepository>()
            .AddSingleton<IStockRepository, StockRepository>()
            .AddSingleton<TillRepository>()
            .AddSingleton<ShopStaffRepository>()
            .AddSingleton<IDailyTotalsRepository, DailyTotalsRepository>();
    }
}
