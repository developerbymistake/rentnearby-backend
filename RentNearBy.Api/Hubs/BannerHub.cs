using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace RentNearBy.Api.Hubs;

// The banner events (BannerCreated and the others) keep this hub as their sender type; they travel on the ChatHub
// socket (MergedHubContext). A client joins its district with JoinDistrict, never with a query string.
[Authorize]
public class BannerHub : Hub
{
    public Task JoinDistrict(string districtId) => HubGroups.JoinDistrictAsync(Context, Groups, districtId);
}
