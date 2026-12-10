using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.DTOs.Outings;

namespace RentNearBy.Core.Models.Outings;

public static class NextUpPhases
{
    public const string Running = "running", Upcoming = "upcoming", Ended = "ended";
}

public static class NextUpRoles
{
    public const string Owner = "owner", Member = "member";
}

// The pure part of the Home card read: days, order and which fields a row carries.
public static class NextUpRules
{
    public const int MaxItems = 2;
    public const int GoingFaces = 3;
    // An ended plan stays on Home this many days while money is open.
    public const int EndedDays = 7;
    // Ended candidates read before the money check drops the ones that are settled for the caller.
    public const int EndedCandidates = 10;

    // running (start first), then upcoming (start, event time), then ended (newest end first); ties by trip id.
    public static IReadOnlyList<NextUpItemDto> Order(IEnumerable<NextUpItemDto> items)
        => items
            .OrderBy(i => i.Phase == NextUpPhases.Running ? 0 : i.Phase == NextUpPhases.Upcoming ? 1 : 2)
            .ThenBy(i => i.Phase == NextUpPhases.Ended ? -(i.EndDate?.DayNumber ?? 0) : i.StartDate?.DayNumber ?? 0)
            .ThenBy(i => i.EventAt ?? DateTime.MinValue)
            .ThenBy(i => i.TripId.ToString("D"), StringComparer.Ordinal)
            .Take(MaxItems)
            .ToList();

    // Sets the day fields of the row's phase.
    public static void Days(NextUpItemDto item, DateOnly todayIst)
    {
        if (item.StartDate is not { } start) return;
        if (item.Phase == NextUpPhases.Upcoming) item.DaysLeft = start.DayNumber - todayIst.DayNumber;
        if (item.Phase != NextUpPhases.Running) return;
        item.DayNumber = todayIst.DayNumber - start.DayNumber + 1;
        // A held ride runs one morning past its own date.
        item.TotalDays = Math.Max((item.EndDate ?? start).DayNumber - start.DayNumber + 1, item.DayNumber.Value);
    }

    // travellers come owner first, then join order; former members are left out.
    public static IReadOnlyList<NextUpPersonDto> Faces(IReadOnlyList<TripTraveller> travellers, IReadOnlySet<Guid> blocked)
        => travellers
            .Where(t => (t.IsOwner || t.Status == TripMemberStatuses.Joined) && !blocked.Contains(t.UserId))
            .Take(GoingFaces)
            .Select(t => new NextUpPersonDto { UserId = t.UserId, Initial = MoneyPeople.Initial(t.Name), PhotoUrl = t.PhotoUrl })
            .ToList();

    public static NextUpPartDto Part(ArrangePart part) => new()
    {
        State = part.State, Source = part.Source, EnquiryId = part.EnquiryId, RequestId = part.RequestId, Name = part.Name,
    };
}
