using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using RentNearBy.Api.Extensions;
using RentNearBy.Api.Handlers;
using RentNearBy.Api.Services;
using RentNearBy.Core.Entities.TaxiRequests;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models.TaxiRequests;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Api.Hubs;

// The notification events (NotificationReceived, TaxiRequestChanged, PlanChanged) keep this hub as their sender type;
// they travel on the ChatHub socket (MergedHubContext), which also carries the taxi request subscriptions.
[Authorize]
public class NotificationHub : Hub
{
    public override async Task OnConnectedAsync()
    {
        if (UsersHandlers.TryGetUserId(Context.User!, out var userId))
            await Groups.AddToGroupAsync(Context.ConnectionId, HubGroups.User(userId));

        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        if (UsersHandlers.TryGetUserId(Context.User!, out var userId))
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, HubGroups.User(userId));

        await base.OnDisconnectedAsync(exception);
    }

    // Contract section 9: a seeker caller and ownership are the rules; reads stay open while the master switch is off, so hints keep flowing.
    public async Task SubscribeTaxiRequest(string requestId, ApplicationDbContext db, IRateLimitService limiter)
    {
        if (!Guid.TryParse(requestId, out var id) || !UsersHandlers.TryGetUserId(Context.User!, out var userId)) return;
        if (!SeekerGate.IsSeeker(Context.User!)) return;
        if (!await HubGroups.ReadAllowedAsync(limiter, userId)) return;
        var aborted = Context.ConnectionAborted;
        await TaxiRequestSubscriptions.JoinIfTravellerAsync(Groups, Context.ConnectionId, userId, id,
            () => db.Set<TaxiRequest>().AsNoTracking().Where(r => r.Id == id).Select(r => (Guid?)r.TravellerUserId).FirstOrDefaultAsync(aborted));
    }

    public Task UnsubscribeTaxiRequest(string requestId)
        => Guid.TryParse(requestId, out var id)
            ? Groups.RemoveFromGroupAsync(Context.ConnectionId, TaxiRequestRoutes.HubGroup(id))
            : Task.CompletedTask;
}
