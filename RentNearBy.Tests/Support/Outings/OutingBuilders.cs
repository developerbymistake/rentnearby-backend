using RentNearBy.Core.Entities.Friends;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;

namespace RentNearBy.Tests.Support.Outings;

// In-memory rows that satisfy every CHECK of the model (never attached to a DbContext by unit tests).
public sealed class TripBuilder
{
    public const long Nainital = 210000001;

    private readonly Trip _row;

    private TripBuilder(Trip row) => _row = row;

    // An exact-date plan: start in 10 days, 2 nights.
    public static TripBuilder Plan(Guid? owner = null, DateTime? nowUtc = null)
    {
        var now = nowUtc ?? Dates.Now;
        var start = IstTime.TodayIst(now).AddDays(10);
        var end = start.AddDays(2);
        return new TripBuilder(Base(owner, now, OutingKinds.Plan)).With(t =>
        {
            t.DateMode = OutingDateModes.Exact;
            t.StartDate = start;
            t.EndDate = end;
            t.EndsAt = OutingClock.EndsAtExact(end);
        });
    }

    // A rough plan: within N months of the create day.
    public static TripBuilder RoughPlan(Guid? owner = null, int months = OutingLimits.WindowMonthsDefault, DateTime? nowUtc = null)
    {
        var now = nowUtc ?? Dates.Now;
        var until = OutingClock.WindowUntil(now, months);
        return new TripBuilder(Base(owner, now, OutingKinds.Plan)).With(t =>
        {
            t.DateMode = OutingDateModes.Rough;
            t.WindowMonths = (short)months;
            t.WindowUntil = until;
            t.EndsAt = OutingClock.EndsAtRough(until);
        });
    }

    // An event 3 days ahead at a verified venue.
    public static TripBuilder Event(Guid? owner = null, DateTime? nowUtc = null)
    {
        var now = nowUtc ?? Dates.Now;
        var at = now.AddDays(3);
        var day = OutingClock.EventDate(at);
        return new TripBuilder(Base(owner, now, OutingKinds.Event)).With(t =>
        {
            t.Title = "Sunset at the boat club";
            t.EventAt = at;
            t.StartDate = day;
            t.EndDate = day;
            t.PlaceName = "Tallital Boat Club";
            t.PlaceDetail = "Mall Road, Nainital";
            t.PlaceRef = "spot:boat-club";
            t.PlaceLatitude = 29.3803;
            t.PlaceLongitude = 79.4636;
            t.MeetName = "Boat Club gate";
            t.MeetLandmark = "Near the temple";
            t.MeetLatitude = 29.3803;
            t.MeetLongitude = 79.4636;
            t.EndsAt = OutingClock.EndsAtEvent(at);
        });
    }

    public TripBuilder With(Action<Trip> change) { change(_row); return this; }
    public TripBuilder WithId(Guid id) { _row.Id = id; return this; }
    public TripBuilder Titled(string title) { _row.Title = title; return this; }
    public TripBuilder Visible(string visibility) { _row.Visibility = visibility; return this; }
    public TripBuilder For(string joinGender) { _row.JoinGender = joinGender; return this; }
    public TripBuilder WithSeats(short seats, short members = 0) { _row.Seats = seats; _row.MemberCount = members; return this; }
    public TripBuilder Locked(DateTime at) { _row.LockedAt = at; return this; }
    public TripBuilder Hidden(DateTime at) { _row.HiddenByAdminAt = at; return this; }
    public TripBuilder Completed(DateTime at) { _row.State = OutingStates.Completed; _row.CompletedAt = at; return this; }
    public TripBuilder Tombstone(DateTime at)
    {
        _row.State = OutingStates.Deleted;
        _row.DeletedAt = at;
        _row.MemberCount = 0;
        _row.OwnerUserId = null;
        return this;
    }
    public TripBuilder CreatedAt(DateTime at) { _row.CreatedAt = at; _row.UpdatedAt = at; return this; }

    public Trip Build() => _row;

    private static Trip Base(Guid? owner, DateTime now, string kind) => new()
    {
        Id = Guid.NewGuid(),
        OwnerUserId = owner ?? TestIds.User1,
        Kind = kind,
        State = OutingStates.Active,
        Visibility = OutingVisibilities.Public,
        JoinGender = JoinGenders.Anyone,
        Title = "Nainital with friends",
        About = "Lake walk and a slow weekend.",
        CityKey = Nainital,
        CityName = "Nainital",
        StateName = "Uttarakhand",
        CityLatitude = 29.38,
        CityLongitude = 79.45,
        Seats = 6,
        MemberCount = 0,
        InviteCode = Guid.NewGuid(),
        InviteCodeExpiresAt = OutingClock.InviteCodeExpiresAt(now),
        InviteLinkUses = 0,
        EditVersion = 1,
        PlacesVersion = 0,
        CreatedAt = now,
        UpdatedAt = now,
    };
}

public static class OutingRows
{
    public static TripPlace Place(Guid tripId, int position, string? spotId = null, short? day = null) => new()
    {
        Id = Guid.NewGuid(),
        TripId = tripId,
        SpotId = spotId ?? $"spot-{position}",
        Name = $"Place {position}",
        Category = "Viewpoint",
        Latitude = 29.38 + position * 0.001,
        Longitude = 79.45 + position * 0.001,
        Position = (short)position,
        DayNumber = day,
        CreatedAt = Dates.Now,
    };

    public static TripJoinRequest JoinRequest(Guid tripId, Guid owner, Guid requester, string status = JoinRequestStatuses.Waiting, bool viaLink = false) => new()
    {
        Id = Guid.NewGuid(),
        TripId = tripId,
        OwnerUserId = owner,
        RequesterId = requester,
        ClientRequestId = Guid.NewGuid(),
        ViaLink = viaLink,
        Status = status,
        CreatedAt = Dates.Now,
        EndedAt = status == JoinRequestStatuses.Waiting ? null : Dates.Now,
    };

    public static FriendRequest FriendRequest(Guid from, Guid to, string status = FriendRequestStatuses.Pending, DateTime? createdAt = null)
    {
        var created = createdAt ?? Dates.Now;
        var low = string.CompareOrdinal(from.ToString("D"), to.ToString("D")) <= 0 ? from : to;
        var high = low == from ? to : from;
        return new FriendRequest
        {
            Id = Guid.NewGuid(),
            FromUserId = from,
            ToUserId = to,
            PairLowId = low,
            PairHighId = high,
            Status = status,
            Source = FriendRequestSources.Profile,
            ClientRequestId = Guid.NewGuid(),
            CreatedAt = created,
            ExpiresAt = created + FriendLimits.RequestExpiry,
            EndedAt = status is FriendRequestStatuses.Pending or FriendRequestStatuses.Accepted ? null : created,
        };
    }

    // Both rows of one pair.
    public static Friendship[] Friends(Guid a, Guid b, DateTime? since = null) =>
    [
        new Friendship { UserId = a, FriendUserId = b, CreatedAt = since ?? Dates.Now, SeenAt = since ?? Dates.Now },
        new Friendship { UserId = b, FriendUserId = a, CreatedAt = since ?? Dates.Now, SeenAt = since ?? Dates.Now },
    ];

    public static ProfileView View(Guid viewed, Guid viewer, DateTime atUtc) => new()
    {
        ViewedUserId = viewed,
        ViewerUserId = viewer,
        ViewDate = IstTime.TodayIst(atUtc),
        CreatedAt = atUtc,
    };

    public static UserFeedback Feedback(Guid userId, string text = "The plan page is clear and easy to use.") => new()
    {
        Id = Guid.NewGuid(),
        UserId = userId,
        Text = text,
        AppVersion = "1.11.0",
        CreatedAt = Dates.Now,
    };

    public static AdminAuditLog Audit(string action, string targetType, Guid? targetId, string reason, Guid? adminId = null) => new()
    {
        AdminId = adminId,
        Action = action,
        TargetType = targetType,
        TargetId = targetId,
        Reason = reason,
        CreatedAt = Dates.Now,
    };
}
