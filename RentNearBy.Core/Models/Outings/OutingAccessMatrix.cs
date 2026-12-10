namespace RentNearBy.Core.Models.Outings;

public enum OutingRouteClass
{
    // GET /trips/{id}
    ReadPage,
    // Edit, delete, complete, travel, places write, invites, link, banned, remove member, requests list / accept / decline, taxi,
    // stay, shortlist and steps, problems, mute.
    OwnerOnly,
    // Places read, members read, chat room, expenses and payments: the owner and Joined members.
    MemberRead,
    // POST join-requests, DELETE join-requests/mine.
    JoinRequest,
    // invites/{memberId} read / accept / decline: the invitee's own row only.
    InviteRow,
    // invite-links/preview and redeem (with a valid code).
    LinkRedeem,
    Leave,
    Report,
}

// The caller before block and non-seeker rules: a blocked caller is 404 everywhere, a non-seeker 403 SeekerOnly everywhere.
public enum OutingCaller
{
    Owner,
    Joined,
    Invitee,
    // A friend of the owner who is not a member.
    Friend,
    Stranger,
}

public enum OutingAnswer
{
    Allowed,
    // 404 TripNotFound: one shape for private, friends-only, blocked, hidden and deleted.
    NotFound,
    // 409 AlreadyMember.
    AlreadyMember,
}

// Route class x caller x visibility -> answer (ARCHITECTURE 5.17 with the friends row of Review 2). IOutingAccess enforces it;
// the data-driven matrix test walks Routes and fails for a /trips route with a trip id that has no row.
public static class OutingAccessMatrix
{
    public static OutingAnswer Answer(OutingRouteClass route, OutingCaller caller, string visibility) => route switch
    {
        OutingRouteClass.ReadPage or OutingRouteClass.Report => CanSeePage(caller, visibility) ? OutingAnswer.Allowed : OutingAnswer.NotFound,
        OutingRouteClass.OwnerOnly => caller == OutingCaller.Owner ? OutingAnswer.Allowed : OutingAnswer.NotFound,
        OutingRouteClass.MemberRead => caller is OutingCaller.Owner or OutingCaller.Joined ? OutingAnswer.Allowed : OutingAnswer.NotFound,
        OutingRouteClass.JoinRequest => caller switch
        {
            OutingCaller.Owner or OutingCaller.Joined or OutingCaller.Invitee => OutingAnswer.AlreadyMember,
            _ => CanSeePage(caller, visibility) ? OutingAnswer.Allowed : OutingAnswer.NotFound,
        },
        OutingRouteClass.InviteRow => caller == OutingCaller.Invitee ? OutingAnswer.Allowed : OutingAnswer.NotFound,
        OutingRouteClass.LinkRedeem => caller is OutingCaller.Owner or OutingCaller.Joined ? OutingAnswer.AlreadyMember : OutingAnswer.Allowed,
        OutingRouteClass.Leave => caller == OutingCaller.Joined ? OutingAnswer.Allowed : OutingAnswer.NotFound,
        _ => OutingAnswer.NotFound,
    };

    // Public: everyone. Friends: the owner's friends. Invite-only: nobody outside the outing.
    public static bool CanSeePage(OutingCaller caller, string visibility) => caller switch
    {
        OutingCaller.Owner or OutingCaller.Joined or OutingCaller.Invitee => true,
        OutingCaller.Friend => visibility is OutingVisibilities.Public or OutingVisibilities.Friends,
        _ => visibility == OutingVisibilities.Public,
    };

    public static OutingRole RoleOf(OutingCaller caller, string visibility) => caller switch
    {
        OutingCaller.Owner => OutingRole.Owner,
        OutingCaller.Joined => OutingRole.Joined,
        OutingCaller.Invitee => OutingRole.Invitee,
        _ => CanSeePage(caller, visibility) ? OutingRole.Visitor : OutingRole.None,
    };

    // A public outing takes a request; a friends outing lets a friend of the owner join with one tap; a private one neither.
    public static bool VisitorCanRequest(string visibility) => visibility == OutingVisibilities.Public;

    public static bool VisitorCanJoin(string visibility, bool friendOfOwner) => visibility == OutingVisibilities.Friends && friendOfOwner;

    // A hidden outing: the owner and Joined members still read it; every write is 409 OutingHidden; everyone else 404.
    public static bool HiddenReadable(OutingRole role) => role is OutingRole.Owner or OutingRole.Joined;

    // "METHOD pattern" under /api/v1, exactly as the route map spells it (parameter names and constraints included).
    public static readonly IReadOnlyDictionary<string, OutingRouteClass> Routes = new Dictionary<string, OutingRouteClass>
    {
        ["GET /trips/{id:guid}"] = OutingRouteClass.ReadPage,
        ["PUT /trips/{id:guid}"] = OutingRouteClass.OwnerOnly,
        ["DELETE /trips/{id:guid}"] = OutingRouteClass.OwnerOnly,
        ["POST /trips/{tripId:guid}/complete"] = OutingRouteClass.OwnerOnly,
        ["PUT /trips/{tripId:guid}/travel"] = OutingRouteClass.OwnerOnly,
        ["GET /trips/{id:guid}/places"] = OutingRouteClass.MemberRead,
        ["PUT /trips/{id:guid}/places"] = OutingRouteClass.OwnerOnly,
        ["POST /trips/{id:guid}/join-requests"] = OutingRouteClass.JoinRequest,
        ["DELETE /trips/{id:guid}/join-requests/mine"] = OutingRouteClass.JoinRequest,
        ["GET /trips/{id:guid}/join-requests"] = OutingRouteClass.OwnerOnly,
        ["POST /trips/join-requests/{requestId:guid}/accept"] = OutingRouteClass.OwnerOnly,
        ["POST /trips/join-requests/{requestId:guid}/decline"] = OutingRouteClass.OwnerOnly,
        ["GET /trips/{id:guid}/invite-candidates"] = OutingRouteClass.OwnerOnly,
        ["POST /trips/{id:guid}/invites"] = OutingRouteClass.OwnerOnly,
        ["DELETE /trips/{id:guid}/invites/{userId:guid}"] = OutingRouteClass.OwnerOnly,
        ["GET /trips/invites/{memberId:guid}"] = OutingRouteClass.InviteRow,
        ["POST /trips/invites/{memberId:guid}/accept"] = OutingRouteClass.InviteRow,
        ["POST /trips/invites/{memberId:guid}/decline"] = OutingRouteClass.InviteRow,
        ["GET /trips/{id:guid}/invite-link"] = OutingRouteClass.OwnerOnly,
        ["POST /trips/{id:guid}/invite-link/rotate"] = OutingRouteClass.OwnerOnly,
        ["POST /trips/invite-links/preview"] = OutingRouteClass.LinkRedeem,
        ["POST /trips/invite-links/redeem"] = OutingRouteClass.LinkRedeem,
        ["GET /trips/{id:guid}/members"] = OutingRouteClass.MemberRead,
        ["DELETE /trips/{id:guid}/members/{userId:guid}"] = OutingRouteClass.OwnerOnly,
        ["GET /trips/{id:guid}/members/{userId:guid}/expense-count"] = OutingRouteClass.OwnerOnly,
        ["GET /trips/{id:guid}/banned"] = OutingRouteClass.OwnerOnly,
        ["DELETE /trips/{id:guid}/banned/{userId:guid}"] = OutingRouteClass.OwnerOnly,
        ["POST /trips/{id:guid}/leave"] = OutingRouteClass.Leave,
        ["GET /trips/{tripId:guid}/taxi-request"] = OutingRouteClass.OwnerOnly,
        ["GET /trips/{tripId:guid}/taxi-request/pickup-places"] = OutingRouteClass.OwnerOnly,
        ["POST /trips/{tripId:guid}/taxi-request"] = OutingRouteClass.OwnerOnly,
        ["POST /trips/{tripId:guid}/enquiries"] = OutingRouteClass.OwnerOnly,
        ["GET /trips/{tripId:guid}/steps/{stepKey}/similar-stays"] = OutingRouteClass.OwnerOnly,
        ["GET /trips/{tripId:guid}/shortlist"] = OutingRouteClass.OwnerOnly,
        ["PUT /trips/{tripId:guid}/steps/{stepKey}/shortlist/{listingId:guid}"] = OutingRouteClass.OwnerOnly,
        ["DELETE /trips/{tripId:guid}/steps/{stepKey}/shortlist/{listingId:guid}"] = OutingRouteClass.OwnerOnly,
        ["POST /trips/{tripId:guid}/steps/{stepKey}/shortlist/close"] = OutingRouteClass.OwnerOnly,
        ["POST /trips/{tripId:guid}/steps/{stepKey}/mark-booked"] = OutingRouteClass.OwnerOnly,
        ["POST /trips/{tripId:guid}/problems"] = OutingRouteClass.OwnerOnly,
        ["PUT /trips/{tripId:guid}/mute"] = OutingRouteClass.OwnerOnly,
        ["GET /trips/{tripId:guid}/expenses"] = OutingRouteClass.MemberRead,
        ["GET /trips/{tripId:guid}/expenses/summary"] = OutingRouteClass.MemberRead,
        ["GET /trips/{tripId:guid}/expenses/{expenseId:guid}"] = OutingRouteClass.MemberRead,
        ["GET /trips/{tripId:guid}/expenses/{expenseId:guid}/history"] = OutingRouteClass.MemberRead,
        ["PUT /trips/{tripId:guid}/expenses/{expenseId:guid}"] = OutingRouteClass.MemberRead,
        ["DELETE /trips/{tripId:guid}/expenses/{expenseId:guid}"] = OutingRouteClass.MemberRead,
        ["POST /trips/{tripId:guid}/expenses/suggestions/skip"] = OutingRouteClass.MemberRead,
        ["POST /trips/{tripId:guid}/expenses/late-join/{userId:guid}/keep"] = OutingRouteClass.MemberRead,
        ["POST /trips/{tripId:guid}/expenses/share-with"] = OutingRouteClass.MemberRead,
        ["GET /trips/{tripId:guid}/expense-requests"] = OutingRouteClass.MemberRead,
        ["PUT /trips/{tripId:guid}/expense-requests/{requestId:guid}"] = OutingRouteClass.MemberRead,
        ["POST /trips/{tripId:guid}/expense-requests/{requestId:guid}/accept"] = OutingRouteClass.OwnerOnly,
        ["POST /trips/{tripId:guid}/expense-requests/{requestId:guid}/reject"] = OutingRouteClass.OwnerOnly,
        ["DELETE /trips/{tripId:guid}/expense-requests/{requestId:guid}"] = OutingRouteClass.MemberRead,
        ["GET /trips/{tripId:guid}/balances"] = OutingRouteClass.MemberRead,
        ["GET /trips/{tripId:guid}/payments/earlier"] = OutingRouteClass.MemberRead,
        ["POST /trips/{tripId:guid}/payments/said-paid"] = OutingRouteClass.MemberRead,
        ["POST /trips/{tripId:guid}/payments/remind"] = OutingRouteClass.MemberRead,
        ["POST /trips/{tripId:guid}/payments/{paymentId:guid}/received"] = OutingRouteClass.MemberRead,
        ["POST /trips/{tripId:guid}/payments/{paymentId:guid}/withdraw"] = OutingRouteClass.MemberRead,
        ["POST /trips/{tripId:guid}/payments/{paymentId:guid}/not-received"] = OutingRouteClass.MemberRead,
    };
}
