using EliaNomination.Application.Abstractions;
using EliaNomination.Application.Contracts;
using Microsoft.AspNetCore.SignalR;

namespace EliaNomination.Web.Realtime;

public sealed class NominationAlertHub : Hub;

/// <summary>
/// Pushes live alerts and schedule state changes both over SignalR WebSockets (/hubs/alerts)
/// and directly via C# events to connected Blazor Interactive Server circuits.
/// </summary>
public sealed class RealtimeAlertBroadcaster(IHubContext<NominationAlertHub> hubContext) : IAlertBroadcaster
{
    public event Action<LiveAlertNotification>? OnAlertPublished;
    public event Action<Guid, DateOnly>? OnScheduleChanged;

    public async Task BroadcastAlertAsync(LiveAlertNotification alert, CancellationToken ct = default)
    {
        OnAlertPublished?.Invoke(alert);
        await hubContext.Clients.All.SendAsync("AlertPublished", alert, ct);
    }

    public async Task BroadcastScheduleStateChangedAsync(Guid scheduleId, DateOnly deliveryDate, CancellationToken ct = default)
    {
        OnScheduleChanged?.Invoke(scheduleId, deliveryDate);
        await hubContext.Clients.All.SendAsync("ScheduleStateChanged", new { scheduleId, deliveryDate }, ct);
    }
}
