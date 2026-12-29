using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Data.Sqlite;

namespace StoreTill.Client;

/// <summary>The colour of the status light. The words beside it say what is going on.</summary>
public enum Health { Good, Warning, Bad }

/// <summary>Sends waiting sales to head office and shows whether the till is online.</summary>
public partial class Sync(ILocalSales sales, IHeadOffice headOffice, TimeProvider clock, ITillLog log) : ObservableObject
{
    private static readonly TimeSpan CheckInEvery = TimeSpan.FromMinutes(5);

    [ObservableProperty] private string _status = "Connecting";
    [ObservableProperty] private Health _health = Health.Warning;
    [ObservableProperty] private bool _keyRefused;
    private Task _running = Task.CompletedTask;
    // Timestamps, because waits timed by the date would stretch when someone corrects a fast clock.
    private long? _busyFrom, _checkedInAt, _warnedAt;
    private TimeSpan _busyFor;
    // So a fault that comes back every ten seconds is written once.
    private string? _fault;

    public bool AllSent => sales.Count(SaleState.Waiting) == 0;

    /// <summary>How long to leave it before trying again.</summary>
    public TimeSpan Wait { get; private set; } = TimeSpan.FromSeconds(10);

    public async Task KeepRunningAsync()
    {
        while (true)
        {
            await RunAsync();
            await Task.Delay(Wait, clock);
        }
    }

    /// <summary>If it is already running, this waits for that run instead of starting another.</summary>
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
        // The random part stops every till coming back at the same moment.
        var random = TimeSpan.FromSeconds(Random.Shared.NextDouble() * 5);
        try
        {
            var checkInDue = Passed(CheckInEvery, _checkedInAt);
            // Sent first as well, so support sees how much is waiting even when uploads fail.
            if (!AllSent && checkInDue && Passed(CheckInEvery, _warnedAt))
            {
                _warnedAt = clock.GetTimestamp();
                await TrySendStatusAsync();
            }
            // With nothing to send, this is how the till finds out the network has gone.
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
        // Something wrong in the till itself. It is written down and tried again, and the sales stay waiting.
        catch (Exception e) when (e is not SqliteException)
        {
            Wait = TimeSpan.FromSeconds(10) + random;
            if (_fault != e.Message)
                log.Write($"Could not sync: {e}");
            _fault = e.Message;
            Show("Till problem, call support", Health.Bad);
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
            // The upload that follows shows what is wrong.
        }
    }

    private void Show(string state, Health health = Health.Warning)
    {
        var waiting = sales.Count(SaleState.Waiting);
        var refused = sales.Count(SaleState.Refused);
        // Green only when nothing is left behind.
        Health = waiting + refused > 0 && health == Health.Good ? Health.Warning : health;
        Status = state
            + (waiting > 0 ? $", {waiting} waiting to upload" : "")
            + (refused > 0 ? $", {refused} refused by head office" : "");
    }
}
