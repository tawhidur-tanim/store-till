using Microsoft.Extensions.DependencyInjection;
using StoreTill.Client;

namespace StoreTill;

/// <summary>Puts the view models together the way the till does.</summary>
public static class TestTill
{
    public static TillViewModel Build(string store, ILocalSales sales, IHeadOffice headOffice, IReceiptPrinter printer, TimeProvider clock, TestLog? log = null) =>
        new ServiceCollection()
            .AddSingleton(new ThisTill(store, 1))
            .AddSingleton(sales)
            .AddSingleton(headOffice)
            .AddSingleton(printer)
            .AddSingleton(clock)
            .AddSingleton<ITillLog>(log ?? new TestLog())
            .AddTill()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true })
            .GetRequiredService<TillViewModel>();
}

public class TestLog : ITillLog
{
    public List<string> Lines { get; } = [];

    public void Write(string text) => Lines.Add(text);
}
