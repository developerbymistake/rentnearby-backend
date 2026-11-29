namespace RentNearBy.Core.Models.Buddy;

public static class TripAccessRules
{
    // Owner 2026-11-29: a request-joined viewer sees money always, stay and taxi each once that one is confirmed.
    public static bool JoinedByRequest(TripAccessLevel level, string? joinedVia)
        => level == TripAccessLevel.Viewer && joinedVia == RentNearBy.Core.Models.Social.TripJoinedVia.Request;

    public static bool DetailsLocked(bool joinedByRequest, bool stayShown, bool taxiShown)
        => joinedByRequest && !(stayShown && taxiShown);

    // Owner, Joined = Viewer, Left/Removed = Former; Invited, Declined, Cancelled, Expired or no row = no access (null).
    public static TripAccessLevel? Level(Guid ownerUserId, Guid callerId, string? memberStatus)
    {
        if (ownerUserId == callerId) return TripAccessLevel.Owner;
        return memberStatus switch
        {
            TripMemberStatuses.Joined => TripAccessLevel.Viewer,
            TripMemberStatuses.Left or TripMemberStatuses.Removed => TripAccessLevel.Former,
            _ => null,
        };
    }
}
