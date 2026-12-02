using Microsoft.EntityFrameworkCore;
using RentNearBy.Api.Handlers.Buddy;
using RentNearBy.Api.Handlers.Social;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Api.Filters;

// The write gate of every /trips route group: an outing that is locked by the plan, hidden by the admin or no longer active
// is read-only for everyone. Reads, delete, leave, member removal, uninvite and the money settling pass
// (OutingLockRules.WriteAllowed); any other write that names a trip id is refused. The owner reads why
// (ItemLockedByPlan with his plan facts, OutingHidden, TripCompleted); a member reads OutingReadOnly with no word about a
// plan; a caller who may not see the outing reads the usual 404. One primary-key read per write, none for a read.
// Routes that write to an outing without its id in the path (invite accept, join accept, link redeem) and services outside
// the /trips groups (chat send, taxi create, stay enquiry create) carry OutingWriteGate.Predicate in their own statement.
public class OutingWriteGateFilter : IEndpointFilter
{
    private static readonly string[] TripKeys = ["id", "tripId"];

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var pattern = (http.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
        if (OutingLockRules.WriteAllowed(http.Request.Method, pattern)) return await next(context);

        var tripId = TripIdOf(http.Request.RouteValues);
        if (tripId is not { } id) return await next(context);

        var ct = http.RequestAborted;
        var db = http.RequestServices.GetRequiredService<ApplicationDbContext>();
        var row = await db.Trips.AsNoTracking()
            .Where(t => t.Id == id && (t.LockedAt != null || t.HiddenByAdminAt != null || t.State != OutingStates.Active))
            .Select(t => new { t.OwnerUserId, t.Kind, t.State, t.LockedAt, t.HiddenByAdminAt })
            .FirstOrDefaultAsync(ct);
        if (row is null) return await next(context);
        if (!BuddyHttp.TryCaller(http.User, out var me)) return await next(context);

        var isOwner = row.OwnerUserId == me;
        if (!isOwner && await http.RequestServices.GetRequiredService<IOutingAccess>().RoleAsync(me, id, ct) == OutingRole.None)
            return SocialHttp.Error(SocialErrorTypes.TripNotFound);

        var refusal = OutingWriteGate.Refusal(row.State, row.LockedAt, row.HiddenByAdminAt, isOwner);
        if (refusal is null) return await next(context);
        if (refusal == SocialErrorTypes.TripCompleted && OutingLockRules.FinishedWriteAllowed(pattern)) return await next(context);
        if (refusal != SocialErrorTypes.ItemLockedByPlan) return SocialHttp.Error(refusal);

        var limits = await http.RequestServices.GetRequiredService<ISeekerLimits>().GetAsync(me, ct);
        return SocialHttp.Error(refusal, OutingLockRules.LockedData(row.Kind, limits));
    }

    private static Guid? TripIdOf(RouteValueDictionary values)
    {
        foreach (var key in TripKeys)
            if (values.TryGetValue(key, out var raw) && Guid.TryParse(raw?.ToString(), out var id)) return id;
        return null;
    }
}
