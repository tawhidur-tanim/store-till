namespace StoreTill.Api.Data;

public static class StoreRegistration
{
    /// <summary>Everything that talks to the database. They keep nothing between calls, so one of each is enough.</summary>
    public static IServiceCollection AddStores(this IServiceCollection services, string connectionString)
    {
        Sql.UsePreciseTimes();
        return services
            .AddSingleton(new DatabaseSettings(connectionString))
            .AddSingleton<DatabaseSetup>()
            .AddSingleton<ISaleStore, SaleStore>()
            .AddSingleton<IRefundStore, RefundStore>()
            .AddSingleton<ICashStore, CashStore>()
            .AddSingleton<IStockStore, StockStore>()
            .AddSingleton<Tills>()
            .AddSingleton<ShopStaff>()
            .AddSingleton<DailyTotals>()
            .AddSingleton<IDailyTotals>(s => s.GetRequiredService<DailyTotals>());
    }
}
