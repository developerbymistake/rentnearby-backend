using Microsoft.AspNetCore.SignalR;
using RentNearBy.Api.Extensions;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Models.Social;

namespace RentNearBy.Api.Hubs;

// Contract 3.1: every ChatHub method whose name starts with "Dm", and the outing watch methods, are for seekers only.
// A non-seeker gets {ok:false, type:"SeekerOnly"} from DmSend, false from WatchOuting and no work from the others.
// The live role is also re-checked inside every statement behind DmSend / DmRead.
public sealed class SocialHubFilter : IHubFilter
{
    public const string Prefix = "Dm";

    public static bool IsSocialMethod(string name) => name.StartsWith(Prefix, StringComparison.Ordinal);

    public static bool IsSeekerMethod(string name)
        => IsSocialMethod(name) || name is nameof(ChatHub.WatchOuting) or nameof(ChatHub.UnwatchOuting);

    public async ValueTask<object?> InvokeMethodAsync(HubInvocationContext invocationContext, Func<HubInvocationContext, ValueTask<object?>> next)
    {
        if (invocationContext.Hub is ChatHub && IsSeekerMethod(invocationContext.HubMethodName)
            && !SeekerGate.IsSeeker(invocationContext.Context.User!))
        {
            return invocationContext.HubMethodName switch
            {
                nameof(ChatHub.DmSend) => (object?)new DmSendResultDto { Ok = false, Type = SocialErrorTypes.SeekerOnly, Message = SocialErrorTypes.MessageOf(SocialErrorTypes.SeekerOnly) },
                nameof(ChatHub.WatchOuting) => false,
                _ => null,
            };
        }
        return await next(invocationContext);
    }
}
