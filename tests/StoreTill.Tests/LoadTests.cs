using Dapper;
using Microsoft.Data.SqlClient;
using StoreTill.Load;

namespace StoreTill.Tests;

/// <summary>The load tool drops keys while it works, so these run by themselves.</summary>
[Collection(typeof(Alone))]
public class LoadTests(SqlServer sql)
{
    [Fact]
    public async Task A_history_load_that_was_stopped_can_be_run_again()
    {
        var history = new History(sql.ConnectionString);
        await history.LoadAsync(new DateOnly(2021, 3, 1), 1, 1);

        await history.LoadAsync(new DateOnly(2021, 3, 2), 2, 1);

        await using var db = new SqlConnection(sql.ConnectionString);
        var days = await db.QueryAsync<int>("select count(*) from dbo.sales where trading_day in ('2021-03-01', '2021-03-02') group by trading_day");
        Assert.Equal([Shop.Stores * Shop.TillsPerStore, Shop.Stores * Shop.TillsPerStore], days);
    }
}
