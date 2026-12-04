using RentNearBy.Api.Extensions;
using RentNearBy.Api.Handlers.Buddy.Be4;
using RentNearBy.Api.Handlers.Paged;

namespace RentNearBy.Api.Endpoints;

// E9, E10, E12, E18, E19 and the older payments page under /api/v1/trips (the group carries TripPlannerGateFilter). No UPI route.
public static class TripPaymentEndpoints
{
    public static RouteGroupBuilder MapTripPaymentEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/{tripId:guid}/payments/earlier", ListPageHandlers.PaymentsEarlier).SeekerOnly();
        group.MapPost("/{tripId:guid}/payments/said-paid", TripPaymentHandlers.SaidPaid).SeekerOnly();
        group.MapPost("/{tripId:guid}/payments/remind", TripPaymentHandlers.Remind).SeekerOnly();
        group.MapPost("/{tripId:guid}/payments/{paymentId:guid}/received", TripPaymentHandlers.Received).SeekerOnly();
        group.MapPost("/{tripId:guid}/payments/{paymentId:guid}/withdraw", TripPaymentHandlers.Withdraw).SeekerOnly();
        group.MapPost("/{tripId:guid}/payments/{paymentId:guid}/not-received", TripPaymentHandlers.NotReceived).SeekerOnly();
        return group;
    }
}
