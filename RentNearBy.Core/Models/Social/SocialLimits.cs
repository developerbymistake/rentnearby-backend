using RentNearBy.Core.Models.Outings;

namespace RentNearBy.Core.Models.Social;

// Field rules and fixed numbers of the social feature.
public static class SocialLimits
{
    public const int AboutMax = 150;
    // Owner 2026-11-28 (I-10): interests and skills 2..3, places visited 1..3.
    public const int InterestsMin = 2;
    public const int InterestsMax = 3;
    public const int SkillsMin = 2;
    public const int SkillsMax = 3;
    public const int PlacesMin = 1;
    public const int PlacesMax = 3;
    public const int PlaceMinLength = 2;
    public const int PlaceMaxLength = 40;
    public const int HomeCityMax = 80;
    public const int HomeStateMax = 60;
    public const int AdultMonths = 216;
    public const int BirthYearMin = 1900;
    public const int BirthYearMax = 2100;
    public const int JoinNoteMax = OutingLimits.NoteMax;
    public const int JoinRequestsPageMax = 100;
    public const int ChatTextMax = 500;
    // A Free member (no SeekerGroupChat switch) may send this many messages in each plan / event group room.
    public const int FreeMessagesPerRoom = 1;
    // Owner 2026-12-02: a Free traveller sends this many Direct texts per IST calendar day, over all Direct rooms.
    public const int FreeDirectTextsPerDay = 1;
    public const int ChatPreviewMax = 80;
    public const int MessagesPageDefault = 50;
    public const int MessagesPageMax = 100;
    public const int PageDefault = 20;
    public const int PageMax = 50;
    public const int RailMax = 10;
    public const int NearMeKm = OutingLimits.PlansNearKm;
    public const int MutualsSample = 3;
    public const int MutualsCountCap = 99;
    public const int ReportNoteMax = 300;
    public const int SnapshotMax = 50;
    public const int SnapshotAround = 15;
    public const int SnapshotNewest = 20;
    public const int OwnerInterestsShown = 2;
    public const int JoinNoticePreviewMax = 80;
    public const int ChatPurgeBatch = 5000;
    public const int ChatPurgeBatches = 10;
    public const int IdentityReasonMax = 200;
    public const int NameMax = 100;
    // Spec 23.9: a user may change his name once every 14 days (like Instagram).
    public const int NameChangeDays = 14;
    public const int RoomFacesMax = 3;
    // Spec 25: bump to show the community guidelines sheet to everyone again.
    public const int GuidelinesVersion = 1;
    // Pending join requests per outing and the reach of the nearby digest.
    public const int PendingRequestsMax = OutingLimits.PendingRequestsMax;
    public const int NearbyPerPostMax = 50;
    public const int NearbyStartWithinDays = 60;

    public static readonly TimeSpan MessageLife = TimeSpan.FromHours(24);
    public static readonly TimeSpan RequestFirstMessageLife = TimeSpan.FromDays(7);
    public static readonly TimeSpan AskAgainAfter = TimeSpan.FromDays(30);
    public static readonly TimeSpan DeclinedRoomBlocksFor = TimeSpan.FromDays(30);
    public static readonly TimeSpan SnapshotKeep = TimeSpan.FromDays(90);
    public static readonly TimeSpan JoinRequestsKeep = TimeSpan.FromDays(90);
    public static readonly TimeSpan DirectRoomIdleKeep = TimeSpan.FromDays(90);
    public static readonly TimeSpan DeclinedRoomKeep = TimeSpan.FromDays(30);
}
