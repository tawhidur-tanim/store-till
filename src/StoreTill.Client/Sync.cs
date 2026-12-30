using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Data.Sqlite;

namespace StoreTill.Client;

public enum Health { Good, Warning, Bad }

public partial class Sync(ILocalSales sales, IHeadOffice headOffice, TimeProvider clock, ITillLog log) : ObservableObject
{
    private static readonly TimeSpan CheckInEvery = TimeSpan.FromMinutes(5);

    [ObservableProperty] private string _status = "Connecting";
    [ObservableProperty] private Health _health = Health.Warning;
    [ObservableProperty] private bool _keyRefused;
    private Task _running = Task.CompletedTask;
    // Timestamps, so correcting the clock doesn't stretch a wait.
    private long? _busyFrom, _checkedInAt, _warnedAt;
    private TimeSpan _busyFor;
    // So a repeating fault is logged once.
    private string? _fault;

    public bool AllSent => sales.Count(SaleState.Waiting) == 0;

    public TimeSpan Wait { get; private set; } = TimeSpan.FromSeconds(10);

    public async Task KeepRunningAsync()
    {
        while (true)
        {
            await RunAsync();
            await Task.Delay(Wait, clock);
        }
    }

    public Task RunAsync() => _running.IsCompleted ? _running = SendAsync() : _running;

    private async Task SendAsync()
    {
        try
        {
            await TrySendAsync();
        }
        catch (SqliteException)
        {
            Wait = TimeSpan.FromSeconds(10);
            Health = Health.Bad;
            Status = "This till can't use its disk. Call support.";
        }
    }

    private async Task TrySendAsync()
    {
        if (!Passed(_busyFor, _busyFrom))
        {
            Show("Head office busy");
            return;
        }
        // So tills don't all come back at once.
        var random = TimeSpan.FromSeconds(Random.Shared.NextDouble() * 5);
        try
        {
            await TalkToHeadOfficeAsync();
            Wait = TimeSpan.FromSeconds(10);
            KeyRefused = false;
            _fault = null;
            Show("Online", Health.Good);
        }
        catch (HeadOfficeBusyException e)
        {
            Wait = e.Wait + random;
            (_busyFrom, _busyFor) = (clock.GetTimestamp(), Wait);
            Show("Head office busy");
        }
        catch (Exception e) when (HeadOffice.IsNetworkProblem(e))
        {
            Wait = TimeSpan.FromSeconds(10) + random;
            KeyRefused = e is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized };
            Show((e as HttpRequestException)?.StatusCode switch
            {
                null or < HttpStatusCode.BadRequest => "Offline",
                HttpStatusCode.Unauthorized => "Head office has blocked this till or changed its key",
                _ => "Head office has a problem"
            }, KeyRefused ? Health.Bad : Health.Warning);
        }
        catch (Exception e) when (e is not SqliteException)
        {
            Wait = TimeSpan.FromSeconds(10) + random;
            if (_fault != e.Message)
                log.Write($"Could not sync: {e}");
            _fault = e.Message;
            Show("Till problem, call support", Health.Bad);
        }
    }

    private async Task TalkToHeadOfficeAsync()
    {
        var checkInDue = Passed(CheckInEvery, _checkedInAt);
        // First, so support sees what is waiting even if uploads fail.
        if (!AllSent && checkInDue && Passed(CheckInEvery, _warnedAt))
        {
            _warnedAt = clock.GetTimestamp();
            await TrySendStatusAsync();
        }
        // How the till notices the network has gone.
        if (AllSent && !checkInDue)
            await headOffice.PingAsync();
        await headOffice.UploadAsync();
        if (checkInDue)
        {
            await headOffice.RefreshProductsAsync();
            await headOffice.RefreshStaffAsync();
            await headOffice.SendStatusAsync(clock.GetUtcNow());
            _checkedInAt = clock.GetTimestamp();
        }
    }

    private bool Passed(TimeSpan time, long? since) => since is not { } from || clock.GetElapsedTime(from) >= time;

    private async Task TrySendStatusAsync()
    {
        try
        {
            await headOffice.SendStatusAsync(clock.GetUtcNow());
        }
        catch (Exception e) when (HeadOffice.IsNetworkProblem(e))
        {
            // The upload will show the problem.
        }
    }

    private void Show(string state, Health health = Health.Warning)
    {
        var waiting = sales.Count(SaleState.Waiting);
        var refused = sales.Count(SaleState.Refused);
        Health = waiting + refused > 0 && health == Health.Good ? Health.Warning : health;
        Status = state
            + (waiting > 0 ? $", {waiting} waiting to upload" : "")
            + (refused > 0 ? $", {refused} refused by head office" : "");
    }
}
