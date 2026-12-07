namespace RentNearBy.Core.Models.Outings;

// The ONE file of outing numbers. CHECK constraints interpolate from here; the app mirrors the user-facing ones in
// OutingRules (Dart), pinned by contract_samples/outing_rules.json.
public static class OutingLimits
{
    public const int SeatsMin = 1;
    public const int SeatsMax = 11;
    public const int TitleMin = 3;
    public const int TitleMax = 60;
    public const int AboutMax = 500;
    public const int NoteMax = 200;
    public const int MaxNights = 5;
    public const int MaxDayNumber = MaxNights + 1;
    public const int WindowMonthsMin = 1;
    public const int WindowMonthsMax = 6;
    public const int WindowMonthsDefault = 2;
    public const int ExactStartAheadDays = 365;
    public const int EventMinLeadMinutes = 15;
    public const int EventAheadDays = 180;
    public const int MaxPlaces = 60;
    public const int PartyMax = 12;
    public const int AdultsMin = 1;
    public const int ChildrenMax = PartyMax - AdultsMin;
    public const int PendingRequestsMax = 50;
    public const int DeletedKeepDays = 30;
    public const int CreatesPerDay = 6;
    public const int NewAccountHours = 24;
    public const int NewAccountPublicOutings = 1;
    public const int NewAccountFriendRequests = 3;
    public const int ReturningAccountHours = 48;
    public const int PlansNearKm = 150;
    public const int EventsNearKm = 50;
    public const int InviteLinkDays = 7;
    public const int InvitesPerDay = 30;
    public const int ReportsPerDay = 20;
    public const int ChatAfterEndHours = 48;
    public const int EventCityChangeHours = 6;
    public const int ProfileViewKeepDays = 30;
    public const int ConnectionsPerUser = 5;

    public const int GoingPreviewMax = 5;
    public const int LockedListMax = 50;
    public const int PageDefault = 20;
    public const int PageMax = 50;
    public const int PeoplePage = 30;
    public const int CachedFeedPages = 5;
    public const int RequestBodyMaxBytes = 16 * 1024;
    public const int PlaceNameMax = 120;
    public const int PlaceDetailMax = 120;
    // "spot:" + a spot id (also "city:" + a city key).
    public const int PlaceRefMax = 5 + SpotIdMax;
    public const int CityNameMax = 120;
    public const int StateNameMax = 60;
    public const int SpotIdMax = 64;
    public const int PlaceCategoryMax = 24;
    public const int PlaceImageUrlMax = 400;

    // Bike ride meeting point (D4); the box is mainland India and its islands.
    public const int MeetNameMin = 2;
    public const int MeetNameMax = 120;
    public const int MeetDetailMax = 120;
    public const int MeetLandmarkMin = 3;
    public const int MeetLandmarkMax = 120;
    public const double IndiaLatMin = 6.0;
    public const double IndiaLatMax = 37.6;
    public const double IndiaLngMin = 68.0;
    public const double IndiaLngMax = 97.5;
    // A ride has one date: its stay ask is one night (check-in = ride day).
    public const int RideStayNights = 1;

    public const int FeedbackMin = 10;
    public const int FeedbackMax = 2000;
    public const int FeedbackEveryDays = 7;
    public const int FeedbackKeepDays = 180;
    public const int AppVersionMax = 20;

    // Explore, What's Happening and the people lists.
    public const int RailMax = 10;

    // Home "Upcoming" and its see-all; the widest window GET /trips/feed?days accepts.
    public const int UpcomingDays = 20;
    public const int UpcomingDaysMax = 60;

    // "Latest Events" of Explore home.
    public const int LatestEventsMax = 5;
    // Latest event ids that get a card at once; the rest of the page only when blocked ones leave fewer than LatestEventsMax.
    public const int LatestEventsFirstRead = 2 * LatestEventsMax;
    // "Ride Squads Near You" of Explore home (own district, soonest start first).
    public const int RideSquadsMax = LatestEventsMax;
    public const int RideSquadsFirstRead = 2 * RideSquadsMax;
    public const int RecommendedMin = 1;
    public const int RecommendedHomeMax = 5;
    public const int RecommendedPoolMax = 200;
    public const int RecommendedCandidatesMax = 500;
    public const int RecommendedFriendsMax = 50;
    public const int RecommendedFriendsOfFriendMax = 40;
    public const int RecommendedOutingPeopleMax = 50;
    public const int PopularPageMax = 30;
    public const int DestinationsDefault = 30;
    public const int DestinationsMax = 50;
    public const int PeopleFreeVisible = 2;
    public const int ExploreFreeVisible = 5;
    public const int PeopleLockedShowMax = 6;
    public const int PeopleGoingSourceOutings = 40;
    public const int PeopleAgeMin = 18;
    public const int PeopleAgeMax = 99;
    public const int PeopleNearDays = 7;
    public const int PeopleNearLockedMax = 3;
    public const int PeopleNearPageDefault = 20;
    public const int PeopleNearPageMax = 30;
    public const int ProfileOpensPerDay = 300;
    public const int SearchSpanDaysMax = 366;
    public const int SearchPastDays = 1;

    public const int DeletedAccountBlockersMax = 1000;
    public const int AdminMaxFailedLogins = 5;
    public const int AdminLockMinutes = 15;

    public static readonly TimeSpan InviteLinkLife = TimeSpan.FromDays(InviteLinkDays);
    public static readonly TimeSpan ChatAfterEnd = TimeSpan.FromHours(ChatAfterEndHours);
    public static readonly TimeSpan EventCityChangeAfter = TimeSpan.FromHours(EventCityChangeHours);
    public static readonly TimeSpan NewAccountFor = TimeSpan.FromHours(NewAccountHours);
    public static readonly TimeSpan ReturningAccountFor = TimeSpan.FromHours(ReturningAccountHours);
}
