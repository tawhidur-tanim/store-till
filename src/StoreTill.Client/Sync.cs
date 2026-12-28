using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Data.Sqlite;

namespace StoreTill.Client;

/// <summary>Sends waiting sales to head office and shows whether the till is online.</summary>
public partial class Sync(LocalSales sales, HeadOffice headOffice, TimeProvider clock) : ObservableObject
{
    private static readonly TimeSpan CheckInEvery = TimeSpan.FromMinutes(5);

    [ObservableProperty] private string _status = "Connecting";
    [ObservableProperty] private bool _keyRefused;
    private Task _running = Task.CompletedTask;
    private DateTimeOffset _busyUntil, _checkInDue, _warningDue;

    public bool AllSent => sales.Count("Waiting") == 0;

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
            Status = "This till can't use its disk. Call support.";
        }
    }

    private async Task TrySendAsync()
    {
        if (clock.GetUtcNow() < _busyUntil)
        {
            Show("Head office busy");
            return;
        }
        // The random part stops every till coming back at the same moment.
        var random = TimeSpan.FromSeconds(Random.Shared.NextDouble() * 5);
        try
        {
            // Sent first as well, so support sees how much is waiting even when uploads fail.
            if (!AllSent && clock.GetUtcNow() >= _checkInDue && clock.GetUtcNow() >= _warningDue)
            {
                _warningDue = clock.GetUtcNow() + CheckInEvery;
                await TrySendStatusAsync();
            }
            await headOffice.UploadAsync();
            if (clock.GetUtcNow() >= _checkInDue)
            {
                await headOffice.RefreshProductsAsync();
                await headOffice.RefreshStaffAsync();
                await headOffice.SendStatusAsync();
                _checkInDue = clock.GetUtcNow() + CheckInEvery;
            }
            Wait = TimeSpan.FromSeconds(10);
            KeyRefused = false;
            Show("Online");
        }
        catch (HeadOfficeBusyException e)
        {
            Wait = e.Wait + random;
            _busyUntil = clock.GetUtcNow() + Wait;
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
            });
        }
    }

    private async Task TrySendStatusAsync()
    {
        try
        {
            await headOffice.SendStatusAsync();
        }
        catch (Exception e) when (HeadOffice.IsNetworkProblem(e))
        {
            // The upload that follows shows what is wrong.
        }
    }

    private void Show(string state)
    {
        var waiting = sales.Count("Waiting");
        var refused = sales.Count("Refused");
        Status = state
            + (waiting > 0 ? $", {waiting} waiting to upload" : "")
            + (refused > 0 ? $", {refused} refused by head office" : "");
    }
}
