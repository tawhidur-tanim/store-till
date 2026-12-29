using System.Net;
using Microsoft.Data.Sqlite;
using StoreTill.Client;
using StoreTill.Core;

namespace StoreTill.UnitTests;

public class SyncTests
{
    private readonly FakeTill _fake = new();
    private Sync Sync => _fake.Till.Sync;

    [Fact]
    public async Task Sales_wait_while_the_network_is_down_and_go_when_it_is_back()
    {
        _fake.HeadOffice.Problem = new HttpRequestException();
        await _fake.SellAsync();
        Assert.Equal("Offline, 1 waiting to upload", Sync.Status);
        Assert.Equal(Health.Warning, Sync.Health);

        _fake.HeadOffice.Problem = null;
        await Sync.RunAsync();

        Assert.Equal("Online", Sync.Status);
        Assert.Equal(Health.Good, Sync.Health);
    }

    [Fact]
    public async Task A_busy_head_office_is_left_alone_for_as_long_as_it_asks()
    {
        _fake.HeadOffice.Problem = new HeadOfficeBusyException(TimeSpan.FromSeconds(30));
        await Sync.RunAsync();
        var calls = _fake.HeadOffice.Calls;
        Assert.True(Sync.Wait >= TimeSpan.FromSeconds(30));

        _fake.Clock.Pass(TimeSpan.FromSeconds(29));
        await Sync.RunAsync();
        Assert.Equal(calls, _fake.HeadOffice.Calls);
        Assert.Equal("Head office busy", Sync.Status);

        _fake.HeadOffice.Problem = null;
        _fake.Clock.Pass(TimeSpan.FromSeconds(10));
        await Sync.RunAsync();
        Assert.Equal("Online", Sync.Status);
    }

    [Fact]
    public async Task A_refused_sale_is_shown_and_the_rest_go_up()
    {
        _fake.HeadOffice.RefuseFrom = 2;
        _fake.HeadOffice.Problem = new HttpRequestException();
        await _fake.SellAsync();
        _fake.Scan();
        await _fake.SellAsync();

        _fake.HeadOffice.Problem = null;
        await Sync.RunAsync();

        Assert.Equal("Online, 1 refused by head office", Sync.Status);
        Assert.Equal(Health.Warning, Sync.Health);
    }

    [Fact]
    public async Task A_blocked_key_turns_the_light_red()
    {
        _fake.HeadOffice.Problem = new HttpRequestException("no", null, HttpStatusCode.Unauthorized);

        await Sync.RunAsync();

        Assert.True(Sync.KeyRefused);
        Assert.Equal(Health.Bad, Sync.Health);
        Assert.Equal("Head office has blocked this till or changed its key", Sync.Status);
    }

    [Fact]
    public async Task A_fault_in_the_till_is_not_shown_as_offline_and_syncing_goes_on()
    {
        _fake.HeadOffice.Problem = new InvalidOperationException("a bug");
        await _fake.SellAsync();
        await Sync.RunAsync();

        Assert.Equal("Till problem, call support, 1 waiting to upload", Sync.Status);
        Assert.Equal(Health.Bad, Sync.Health);
        Assert.Contains("a bug", Assert.Single(_fake.Log.Lines));

        _fake.HeadOffice.Problem = null;
        await Sync.RunAsync();

        Assert.Equal("Online", Sync.Status);
    }

    [Fact]
    public async Task A_disk_that_cannot_be_used_is_said_and_syncing_goes_on()
    {
        _fake.HeadOffice.Problem = new SqliteException("disk full", 13);
        await Sync.RunAsync();
        Assert.Equal("This till can't use its disk. Call support.", Sync.Status);
        Assert.Equal(Health.Bad, Sync.Health);

        _fake.HeadOffice.Problem = null;
        await Sync.RunAsync();

        Assert.Equal("Online", Sync.Status);
        Assert.Equal(Health.Good, Sync.Health);
    }

    [Fact]
    public async Task A_fault_that_comes_back_after_a_good_sync_is_written_again()
    {
        var fault = new InvalidOperationException("a bug");
        foreach (var problem in new[] { fault, fault, null, fault })
        {
            _fake.HeadOffice.Problem = problem;
            _fake.Clock.Pass(TimeSpan.FromMinutes(6));
            await Sync.RunAsync();
        }

        Assert.Equal(2, _fake.Log.Lines.Count);
    }
}
