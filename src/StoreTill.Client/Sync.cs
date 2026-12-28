using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Data.Sqlite;

namespace StoreTill.Client;

/// <summary>Sends waiting sales to head office and shows whether the till is online.</summary>
public partial class Sync(LocalSales sales, HeadOffice headOffice, TimeProvider clock) : ObservableObject
{
    private static readonly TimeSpan ProductsEvery = TimeSpan.FromMinutes(5);

    [ObservableProperty] private string _status = "Connecting";
    private Task _running = Task.CompletedTask;
    private DateTimeOffset _busyUntil, _productsDue;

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
            await headOffice.UploadAsync();
            if (clock.GetUtcNow() >= _productsDue)
            {
                await headOffice.RefreshProductsAsync();
                _productsDue = clock.GetUtcNow() + ProductsEvery;
            }
            Wait = TimeSpan.FromSeconds(10);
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
            Show((e as HttpRequestException)?.StatusCode switch
            {
                null or < HttpStatusCode.BadRequest => "Offline",
                HttpStatusCode.Unauthorized => "Head office does not accept this till's key",
                _ => "Head office has a problem"
            });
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
