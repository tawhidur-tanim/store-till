using Microsoft.Data.Sqlite;
using StoreTill.Client;
using StoreTill.Core;

namespace StoreTill.UnitTests;

public sealed class StaffCheckTests : IDisposable
{
    private readonly string _file = Path.GetTempFileName();

    [Fact]
    public void PIN_locks_last_over_a_restart()
    {
        new LocalSales(_file).ReplaceStaff([FakeSales.Sam, FakeSales.Alex]);
        var clock = new Clock { Now = DateTimeOffset.UtcNow };
        StaffMember? Try(string number, string pin) => new StaffCheck(new LocalSales(_file), clock).Check(number, pin).Person;

        for (var i = 0; i < 5; i++)
            Assert.Null(Try("101", "000000"));
        Assert.Null(Try("101", "111111"));
        Assert.Equal(FakeSales.Alex, Try("102", "222222"));

        clock.Now += TimeSpan.FromMinutes(6);
        Assert.Equal(FakeSales.Sam, Try("101", "111111"));
    }

    [Fact]
    public void A_PIN_lock_from_a_fast_clock_is_cleared()
    {
        var sales = new LocalSales(_file);
        sales.ReplaceStaff([FakeSales.Sam]);
        var clock = new Clock { Now = DateTimeOffset.UtcNow };
        var check = new StaffCheck(sales, clock);
        var right = clock.Now;
        clock.Now = right.AddDays(1);
        for (var i = 0; i < 5; i++)
            check.Check("101", "000000");

        clock.Now = right;

        Assert.Equal(FakeSales.Sam, check.Check("101", "111111").Person);
    }

    [Fact]
    public void A_small_clock_change_gives_no_more_tries()
    {
        var sales = new LocalSales(_file);
        sales.ReplaceStaff([FakeSales.Sam]);
        var clock = new Clock { Now = DateTimeOffset.UtcNow };
        var check = new StaffCheck(sales, clock);
        for (var i = 0; i < 5; i++)
            check.Check("101", "000000");

        clock.Now -= TimeSpan.FromMinutes(2);

        Assert.Null(check.Check("101", "111111").Person);
    }

    [Fact]
    public void Someone_taken_off_the_list_cannot_sign_in()
    {
        var sales = new LocalSales(_file);
        var check = new StaffCheck(sales, TimeProvider.System);
        Assert.StartsWith("This till has no staff list.", check.Check("101", "111111").Problem);
        sales.ReplaceStaff([FakeSales.Sam, FakeSales.Alex]);
        sales.ReplaceStaff([FakeSales.Alex]);
        Assert.Null(check.Check("101", "111111").Person);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_file);
    }
}
