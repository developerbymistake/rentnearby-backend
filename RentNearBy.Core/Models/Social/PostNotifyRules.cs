using RentNearBy.Core.Models.Outings;

namespace RentNearBy.Core.Models.Social;

// Owner orders 2026-11-27 (Buddy_resume/post_notify/SPEC.md + DECISIONS.md): the ONE morning push about new public plans and
// events near a traveller, and the area sync it reads. Pure rules; the SQL lives in NearbyDigestJob.
public static class PostNotifyRules
{
    // Pending (Waiting) join requests one outing accepts; the next one is refused with TripRequestsFull.
    public const int PendingRequestsMax = OutingLimits.PendingRequestsMax;

    public const int NearbyKm = OutingLimits.PlansNearKm;
    public const int NearbyPerPostMax = SocialLimits.NearbyPerPostMax;
    public const int NearbyStartWithinDays = SocialLimits.NearbyStartWithinDays;
    public const int NearbyPostsPerRun = 5000;
    // The digest works in chunks of outings (one short statement each) and reads at most this many fresh travellers per district.
    public const int NearbyPostsPerChunk = 200;
    public const int NearbyPoolPerDistrict = 2000;
    public const int PushBatch = 1000;

    public static readonly TimeSpan AreaStaleAfter = TimeSpan.FromDays(30);
    public static readonly TimeSpan AreaRefreshAfter = TimeSpan.FromHours(6);
    // A public outing the digest could not send within 7 days of its creation is closed without a send (no stale "new plan").
    public static readonly TimeSpan NearbyPendingMaxAge = TimeSpan.FromDays(7);
    public static readonly TimeSpan DigestChunkTimeout = TimeSpan.FromSeconds(60);
    public static readonly TimeOnly DigestAtIst = new(7, 0);
    public static readonly TimeOnly DigestLastIst = new(21, 0);

    // A nearby notice only for outings that start within 60 days (a rough plan has no start: always soon).
    public static bool StartsSoonEnough(DateOnly? startDate, DateOnly todayIst)
        => startDate is not { } d || d <= todayIst.AddDays(NearbyStartWithinDays);

    // Safety (review 2026-11-27): a Men only / Women only outing reaches nearby strangers only when its owner is of that gender
    // himself, so a man can never use a "Women only" plan to push his name to the women around him.
    public static bool PosterFitsAudience(string joinGender, string? posterGender) => OutingGenderRule.CanJoin(joinGender, posterGender, false);

    // The last area sync is recent enough for the nearby digest.
    public static bool AreaFresh(DateTime? lastDistrictAt, DateTime nowUtc) => lastDistrictAt is { } at && nowUtc - at <= AreaStaleAfter;

    // PUT /social/me/area writes only when the district changed or the stored one is older than 6 hours.
    public static bool AreaNeedsWrite(Guid? storedDistrictId, DateTime? storedAt, Guid districtId, DateTime nowUtc)
        => storedDistrictId != districtId || storedAt is not { } at || nowUtc - at >= AreaRefreshAfter;

    // Outings created before today's 07:00 IST go in today's digest; later ones wait for tomorrow.
    public static DateTime DigestCutoffUtc(DateOnly todayIst) => IstTime.AtUtc(todayIst, DigestAtIst.Hour, DigestAtIst.Minute);

    // The digest sends from 07:00 IST; a missed run catches up until 21:00 IST, later it waits for the next morning.
    public static bool DigestMaySend(DateTime nowUtc)
    {
        var t = IstTime.TimeOfDayIst(nowUtc);
        return t >= DigestAtIst.ToTimeSpan() && t < DigestLastIst.ToTimeSpan();
    }
}
