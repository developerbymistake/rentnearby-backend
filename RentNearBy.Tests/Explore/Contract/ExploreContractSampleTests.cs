using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.DTOs.People;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Explore.Contract;

// The frozen wire contract of Explore and What's Happening (EXPLORE_ARCH section 4). One JSON sample per answer in
// Samples/ (the same files as build/contract_samples/explore that the app lanes parse). A sample must equal what its DTO
// serialises, member for member; a locked answer carries a count and no person.
public class ExploreContractSampleTests
{
    private static readonly string SamplesDir = Path.Combine(OutingModel.Root, "RentNearBy.Tests", "Explore", "Contract", "Samples");

    private static readonly Dictionary<string, Type> Types = new()
    {
        ["PersonCardDto"] = typeof(PersonCardDto),
        ["ExploreHomeDto"] = typeof(ExploreHomeDto),
        ["DestinationsDto"] = typeof(DestinationsDto),
        ["PageDto<OutingCardDto>"] = typeof(PageDto<OutingCardDto>),
        ["PeopleGoingDto"] = typeof(PeopleGoingDto),
        ["HappeningDto"] = typeof(HappeningDto),
        ["PageDto<PersonCardDto>"] = typeof(PageDto<PersonCardDto>),
        ["NextUpDto"] = typeof(NextUpDto),
    };

    private static readonly string[] PersonMembers = ["userId", "name", "photoUrl", "cardPhotoUrl", "initial", "homeCity", "age"];

    private static string Text(string file) => File.ReadAllText(Path.Combine(SamplesDir, file));

    private static JsonNode Sample(string file) => JsonNode.Parse(Text(file))!;

    private static string[] Keys(JsonNode? node) => node!.AsObject().Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray();

    private static string[] Names(Type t) => t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
        .Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();

    private static string[] Sorted(params string[] names) => names.OrderBy(n => n, StringComparer.Ordinal).ToArray();

    public static TheoryData<string, string> Typed()
    {
        var data = new TheoryData<string, string>();
        foreach (var (file, entry) in Sample("_index.json")["typed"]!.AsObject())
            data.Add(file, (string)entry!["type"]!);
        return data;
    }

    // ------------------------------------------------------------------------------------------------------ the index

    [Fact]
    public void Index_ListsEveryFile_AndEveryTypeHasASample()
    {
        var index = Sample("_index.json");
        var listed = index["typed"]!.AsObject().Select(p => p.Key)
            .Concat(index["errors"]!.AsArray().Select(n => (string)n!))
            .Append("_index.json")
            .OrderBy(n => n, StringComparer.Ordinal).ToArray();
        var onDisk = Directory.EnumerateFiles(SamplesDir, "*.json").Select(Path.GetFileName).Select(n => n!)
            .OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal(listed, onDisk);

        var used = index["typed"]!.AsObject().Select(p => (string)p.Value!["type"]!).ToHashSet();
        foreach (var type in used) Assert.True(Types.ContainsKey(type), type);
        foreach (var type in Types.Keys) Assert.Contains(type, used);
    }

    // The seven answers of 4.2 to 4.7 each have a sample, and every route names files that exist.
    [Fact]
    public void EveryRoute_HasItsSamples()
    {
        var routes = Sample("_index.json")["routes"]!.AsObject();
        Assert.Equal(
            Sorted("GET /api/v1/trips/explore", "GET /api/v1/trips/destinations", "GET /api/v1/trips/feed?kind=all", "GET /api/v1/trips/people",
                "GET /api/v1/trips/happening", "GET /api/v1/trips/people/near", "GET /api/v1/trips/next-up"),
            routes.Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray());
        foreach (var (_, files) in routes)
            foreach (var file in files!.AsArray())
                Assert.True(File.Exists(Path.Combine(SamplesDir, (string)file!)), (string)file!);
        foreach (var needed in new[]
                 {
                     "explore_home.json", "destinations.json", "feed_all_page.json", "people_going_free.json", "people_going_open.json",
                     "happening_open.json", "happening_locked.json", "people_near_page.json",
                 })
            Assert.Contains(routes.SelectMany(p => p.Value!.AsArray().Select(n => (string)n!)), f => f == needed);
    }

    // ------------------------------------------------------------------------------------------- sample = serialised DTO

    [Theory]
    [MemberData(nameof(Typed))]
    public void Sample_BindsToItsDto_WithNoUnknownMember(string file, string type)
        => Assert.NotNull(JsonSerializer.Deserialize(Text(file), Types[type], OutingModel.Strict));

    [Theory]
    [MemberData(nameof(Typed))]
    public void Sample_EqualsTheSerialisedDto(string file, string type)
    {
        var sample = Sample(file);
        var dto = JsonSerializer.Deserialize(Text(file), Types[type], OutingModel.Strict);
        var written = JsonNode.Parse(JsonSerializer.Serialize(dto, Types[type], OutingModel.Wire))!;
        Assert.True(JsonNode.DeepEquals(sample, written), $"{file}\nsample:  {sample.ToJsonString()}\nwritten: {written.ToJsonString()}");
    }

    [Fact]
    public void Members_AreCamelCase_WithTheContractNames()
    {
        Assert.Equal(Sorted("travellers", "trending", "latestEvents", "rideSquads", "upcoming", "destinations"), Keys(Sample("explore_home.json")));
        Assert.Equal(Sorted("cityKey", "name", "state", "imageUrl", "coverUrl", "activePlans"), Keys(Sample("destinations.json")["items"]![0]));
        Assert.Equal(Sorted("items", "lockedCount", "nextCursor"), Keys(Sample("people_going_free.json")));
        Assert.Equal(Sorted("district", "own", "people", "events"), Keys(Sample("happening_open.json")));
        Assert.Equal(Sorted("id", "name"), Keys(Sample("happening_open.json")["district"]));
        Assert.Equal(Sorted("state", "items", "lockedCount", "more"), Keys(Sample("happening_open.json")["people"]));
        Assert.Equal(Sorted("items", "nextCursor"), Keys(Sample("happening_open.json")["events"]));
        Assert.Equal(Sorted("items", "nextCursor"), Keys(Sample("people_near_page.json")));
        Assert.Equal(Sorted("items", "nextCursor"), Keys(Sample("feed_all_page.json")));
    }

    // A person card: the PersonLite members + cardPhotoUrl; username is never sent in a list.
    [Fact]
    public void PersonCard_IsPersonLitePlusTheCardPhoto_WithoutUsername()
    {
        var expected = Sorted("userId", "name", "photoUrl", "initial", "age", "homeCity", "level", "plus", "activeLine", "cardPhotoUrl");
        Assert.Equal(expected, Keys(Sample("person_card.json")));
        Assert.Equal(expected, Keys(Sample("person_card_no_photo.json")));
        Assert.Null(Sample("person_card_no_photo.json")["cardPhotoUrl"]);
        Assert.Contains("/" + RentNearBy.Core.Utils.CloudinaryThumb.PersonCard + "/", (string)Sample("person_card.json")["cardPhotoUrl"]!);
        foreach (var file in Directory.EnumerateFiles(SamplesDir, "*.json"))
            Assert.DoesNotContain("\"username\"", File.ReadAllText(file));

        Assert.Equal(typeof(PersonLiteDto), typeof(PersonCardDto).BaseType);
        Assert.Equal(Sorted("CardPhotoUrl"), Names(typeof(PersonCardDto)));
        var json = JsonSerializer.Serialize(new PersonCardDto { Name = "Kabir" }, OutingModel.Wire);
        Assert.DoesNotContain("username", json);
        Assert.Contains("\"cardPhotoUrl\":null", json);
    }

    // ---------------------------------------------------------------------------------------- people going, no trip link

    // Z27: the card opens the profile; nothing links a person to a trip.
    [Fact]
    public void PersonGoing_IsTheCardAndWhen_NeverATripId()
    {
        Assert.Equal(typeof(PersonCardDto), typeof(PersonGoingDto).BaseType);
        Assert.Equal(Sorted("When"), Names(typeof(PersonGoingDto)));
        var all = typeof(PersonGoingDto).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal(
            Sorted("UserId", "Name", "PhotoUrl", "Initial", "Age", "HomeCity", "Level", "Plus", "ActiveLine", "Username", "CardPhotoUrl", "When"),
            all);
        Assert.DoesNotContain(all, n => n.Contains("Trip", StringComparison.OrdinalIgnoreCase) || n.Contains("Outing", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(typeof(OutingWhenDto), typeof(PersonGoingDto).GetProperty("When")!.PropertyType);

        foreach (var file in new[] { "people_going_free.json", "people_going_open.json" })
        {
            var text = Text(file);
            Assert.DoesNotContain("tripId", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("\"title\"", text);
            foreach (var item in Sample(file)["items"]!.AsArray())
                Assert.Contains((string)item!["when"]!["mode"]!, new[] { "exact", "rough" });
        }
    }

    [Fact]
    public void PeopleGoing_FreeIsTwoPeopleAndACount_OpenHasNoCount()
    {
        var free = Sample("people_going_free.json");
        Assert.Equal(OutingLimits.PeopleFreeVisible, free["items"]!.AsArray().Count);
        Assert.InRange((int)free["lockedCount"]!, 1, OutingLimits.PeopleLockedShowMax);
        Assert.Null(free["nextCursor"]);
        var open = Sample("people_going_open.json");
        Assert.Equal(0, (int)open["lockedCount"]!);
        Assert.InRange(open["items"]!.AsArray().Count, 1, RentNearBy.Core.Models.Paging.ListPaging.PageSize);
        Assert.Null(open["nextCursor"]);
    }

    // ------------------------------------------------------------------------------------------------ locked = count only

    [Fact]
    public void LockedAnswers_CarryACount_AndNoPerson()
    {
        var people = Sample("happening_locked.json")["people"]!;
        Assert.Equal(NearPeopleStates.Locked, (string)people["state"]!);
        Assert.Empty(people["items"]!.AsArray());
        Assert.InRange((int)people["lockedCount"]!, 1, OutingLimits.PeopleNearLockedMax);
        Assert.False((bool)people["more"]!);
        var text = people.ToJsonString();
        foreach (var member in PersonMembers) Assert.DoesNotContain($"\"{member}\"", text);

        // What the server writes for a locked block and for a free people list: counts only.
        var locked = JsonSerializer.Serialize(new NearPeopleDto { State = NearPeopleStates.Locked, LockedCount = 3 }, OutingModel.Wire);
        Assert.Equal("{\"state\":\"locked\",\"items\":[],\"lockedCount\":3,\"more\":false}", locked);
        var none = JsonSerializer.Serialize(new PeopleGoingDto { LockedCount = 6 }, OutingModel.Wire);
        Assert.Equal("{\"items\":[],\"lockedCount\":6,\"nextCursor\":null}", none);
        foreach (var member in PersonMembers)
        {
            Assert.DoesNotContain($"\"{member}\"", locked);
            Assert.DoesNotContain($"\"{member}\"", none);
        }
    }

    // No DTO has a second member that could carry a person: a locked person can only be a number.
    [Fact]
    public void ListDtos_HaveOnlyItemsForPeople()
    {
        Assert.Equal(Sorted("Items", "LockedCount", "NextCursor"), Names(typeof(PeopleGoingDto)));
        Assert.Equal(Sorted("State", "Items", "LockedCount", "More"), Names(typeof(NearPeopleDto)));
        Assert.Equal(Sorted("Items", "LockedCount", "NextCursor"), Names(typeof(FriendExploreDto)));
        Assert.Equal(Sorted("District", "Own", "People", "Events"), Names(typeof(HappeningDto)));
        Assert.Equal(Sorted("Travellers", "Trending", "LatestEvents", "RideSquads", "Upcoming", "Destinations"), Names(typeof(ExploreHomeDto)));
        Assert.Equal(Sorted("Items", "NextCursor"), Names(typeof(DestinationsDto)));
        Assert.Equal(Sorted("CityKey", "Name", "State", "ImageUrl", "CoverUrl", "ActivePlans", "Popular"), Names(typeof(DestinationDto)));
        Assert.Equal(Sorted("Id", "Name"), Names(typeof(DistrictRefDto)));
        Assert.Equal(typeof(int), typeof(PeopleGoingDto).GetProperty("LockedCount")!.PropertyType);
        Assert.Equal(typeof(int), typeof(NearPeopleDto).GetProperty("LockedCount")!.PropertyType);
    }

    [Fact]
    public void NoPeopleOrExploreDto_CarriesPrivateData()
    {
        string[] banned =
        [
            "Phone", "PhoneNumber", "Mobile", "Email", "BirthMonth", "BirthYear", "DateOfBirth", "DistrictId", "LastDistrictId", "LastDistrictAt",
            "Latitude", "Longitude", "Distance", "DistanceKm", "Km", "TripId", "EventCityKey", "Gender", "LastActiveDate",
        ];
        Type[] types =
        [
            typeof(PersonCardDto), typeof(PersonGoingDto), typeof(PeopleGoingDto), typeof(NearPeopleDto), typeof(DestinationDto),
            typeof(DistrictRefDto), typeof(ExploreHomeDto), typeof(DestinationsDto), typeof(HappeningDto), typeof(FriendExploreDto),
        ];
        foreach (var type in types)
            foreach (var name in type.GetProperties().Select(p => p.Name))
                Assert.False(banned.Contains(name), $"{type.Name}.{name}");
        var inNamespace = typeof(PersonCardDto).Assembly.GetTypes().Where(t => t.Namespace == typeof(PersonCardDto).Namespace && t.IsPublic).ToArray();
        Assert.Equal(Sorted("FriendExploreDto", "NearPeopleDto", "PeopleGoingDto", "PersonCardDto", "PersonGoingDto"), inNamespace.Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
    }

    // next_up.json is a shape sample, not a real feed: one row of each kind and phase (so it holds more than
    // NextUpRules.MaxItems), but every visibility must be a value the server really sends.
    [Fact]
    public void NextUpSample_UsesOnlyRealVisibilityValues()
    {
        var items = JsonNode.Parse(Text("next_up.json"))!["items"]!.AsArray();
        var wire = new[] { OutingVisibilities.Public, OutingVisibilities.Friends, OutingVisibilities.InviteOnly }
            .Select(OutingVisibilities.ToWire).ToArray();
        Assert.All(items, i => Assert.Contains((string)i!["visibility"]!, wire));
    }

    // No sample of a person carries a contact, a birth field, a coordinate, a distance or a district of that person.
    [Fact]
    public void NoSample_CarriesContactBirthPlaceOrDistance()
    {
        var files = Directory.EnumerateFiles(SamplesDir, "*.json").ToArray();
        Assert.Contains(files, f => Path.GetFileName(f) == "error_InvalidArea.json");
        Assert.Contains(files, f => Path.GetFileName(f) == "person_card.json");
        foreach (var file in files)
        {
            var hits = BannedMembers(JsonNode.Parse(File.ReadAllText(file))).ToArray();
            // The Home card carries the CITY centre of each trip (to open the stay and taxi lists there), never a person's place.
            if (Path.GetFileName(file) == "next_up.json") hits = hits.Where(h => h is not ("latitude" or "longitude")).ToArray();
            Assert.True(hits.Length == 0, $"{Path.GetFileName(file)}: {string.Join(", ", hits)}");
        }
    }

    // The ban is on member NAMES at any depth; a value that names a field (error data.field) is not a member.
    [Fact]
    public void BannedMembers_FindsNamesAtAnyDepth_NeverValues()
    {
        Assert.Empty(BannedMembers(JsonNode.Parse("{\"type\":\"InvalidArea\",\"data\":{\"field\":\"districtId\",\"note\":\"distance email phone\"}}")));
        Assert.Empty(BannedMembers(JsonNode.Parse("{\"items\":[{\"joinGender\":\"A\",\"district\":{\"id\":\"x\",\"name\":\"Nainital\"}}]}")));
        foreach (var name in new[]
                 {
                     "districtId", "DistrictId", "latitude", "longitude", "distance", "distanceKm", "km", "phone", "phoneNumber", "mobile", "email",
                     "birthYear", "dateOfBirth", "gender", "isPublic",
                 })
        {
            var nested = JsonNode.Parse("{\"people\":{\"items\":[{\"name\":\"Kabir\",\"" + name + "\":1}]}}");
            Assert.Equal(new[] { name }, BannedMembers(nested).ToArray());
        }
    }

    private static readonly string[] BannedExact = ["mobile", "email", "latitude", "longitude", "km", "districtId", "gender"];
    private static readonly string[] BannedPart = ["birth", "distance", "isPublic"];

    private static bool IsBanned(string name)
        => name.StartsWith("phone", StringComparison.OrdinalIgnoreCase)
           || BannedExact.Contains(name, StringComparer.OrdinalIgnoreCase)
           || BannedPart.Any(p => name.Contains(p, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<string> BannedMembers(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            foreach (var (name, value) in obj)
            {
                if (IsBanned(name)) yield return name;
                foreach (var hit in BannedMembers(value)) yield return hit;
            }
        }
        else if (node is JsonArray array)
        {
            foreach (var item in array)
                foreach (var hit in BannedMembers(item)) yield return hit;
        }
    }

    // --------------------------------------------------------------------------------------------- happening and explore

    [Fact]
    public void Happening_OpenLockedTeleportAndNoDistrict()
    {
        var open = Sample("happening_open.json");
        Assert.True((bool)open["own"]!);
        Assert.Equal(NearPeopleStates.Open, (string)open["people"]!["state"]!);
        Assert.InRange(open["people"]!["items"]!.AsArray().Count, 1, OutingLimits.RailMax);
        Assert.Equal(0, (int)open["people"]!["lockedCount"]!);
        Assert.All(open["events"]!["items"]!.AsArray(), e => Assert.Equal("event", (string)e!["kind"]!));

        Assert.False((bool)Sample("happening_teleport.json")["own"]!);

        var none = Sample("happening_no_district.json");
        Assert.Null(none["district"]);
        Assert.Empty(none["people"]!["items"]!.AsArray());
        Assert.Equal(0, (int)none["people"]!["lockedCount"]!);
        Assert.Empty(none["events"]!["items"]!.AsArray());
        Assert.Contains("\"district\":null", JsonSerializer.Serialize(new HappeningDto(), OutingModel.Wire));
    }

    [Fact]
    public void ExploreHome_TravellersAreNoneOrFourToTen_DestinationsHaveAPlan_EmptyIsEmptyLists()
    {
        var home = Sample("explore_home.json");
        Assert.InRange(home["travellers"]!.AsArray().Count, OutingLimits.RecommendedMin, OutingLimits.RecommendedHomeMax);
        Assert.InRange(home["trending"]!.AsArray().Count, 0, OutingLimits.RailMax);
        Assert.InRange(home["upcoming"]!.AsArray().Count, 0, OutingLimits.RailMax);
        Assert.All(home["trending"]!.AsArray().Concat(home["upcoming"]!.AsArray()), p => Assert.Equal("plan", (string)p!["kind"]!));
        var latest = home["latestEvents"]!.AsArray();
        Assert.InRange(latest.Count, 1, OutingLimits.LatestEventsMax);
        Assert.All(latest, e => Assert.Equal("event", (string)e!["kind"]!));
        var created = latest.Select(e => (DateTime)e!["createdAt"]!.GetValue<DateTime>()).ToArray();
        Assert.Equal(created.OrderByDescending(c => c).ToArray(), created);
        foreach (var file in new[] { "explore_home.json", "destinations.json" })
        {
            var items = file == "destinations.json" ? Sample(file)["items"]!.AsArray() : Sample(file)["destinations"]!.AsArray();
            Assert.All(items, d => Assert.True((int)d!["activePlans"]! >= 1));
            var counts = items.Select(d => (int)d!["activePlans"]!).ToArray();
            Assert.Equal(counts.OrderByDescending(c => c).ToArray(), counts);
        }
        Assert.Equal("{\"travellers\":[],\"trending\":[],\"latestEvents\":[],\"rideSquads\":[],\"upcoming\":[],\"destinations\":[]}",
            JsonSerializer.Serialize(new ExploreHomeDto(), OutingModel.Wire));
        Assert.True(JsonNode.DeepEquals(Sample("explore_home_empty.json"), JsonNode.Parse(JsonSerializer.Serialize(new ExploreHomeDto(), OutingModel.Wire))));
    }

    // A city list (kind=all with a cityKey) carries plans and events; without a city (Trending, Upcoming see-all) the server
    // sends plans only, and the app drops an event card there. Every card is a public card of another person (no lock fields).
    [Fact]
    public void CityMixedPage_HoldsPlansAndEvents_AsVisitorCards()
    {
        var items = Sample("feed_all_page.json")["items"]!.AsArray();
        Assert.Contains(items, i => (string)i!["kind"]! == "plan");
        Assert.Contains(items, i => (string)i!["kind"]! == "event");
        foreach (var card in items)
        {
            Assert.Equal("public", (string)card!["visibility"]!);
            Assert.False(card.AsObject().ContainsKey("locked"));
            Assert.True(card.AsObject().ContainsKey("readOnly"));
            Assert.Equal((int)card["seats"]! - (int)card["seatsLeft"]! + 1, (int)card["goingCount"]!);
        }
    }

    // ------------------------------------------------------------------------------------------------------- error bodies

    [Theory]
    [InlineData("error_LocationRequired.json", "LocationRequired", 409)]
    [InlineData("error_PlusRequired_nearMe.json", "PlusRequired", 403)]
    [InlineData("error_PlusRequired_travelMode.json", "PlusRequired", 403)]
    [InlineData("error_PlusRequired_peopleSearch.json", "PlusRequired", 403)]
    [InlineData("error_InvalidPlan_field.json", "InvalidPlan", 400)]
    [InlineData("error_InvalidArea.json", "InvalidArea", 400)]
    [InlineData("error_TooManyRequests.json", "TooManyRequests", 429)]
    public void ErrorSample_HasTheTypeAndItsStatus(string file, string type, int status)
    {
        var sample = Sample(file);
        Assert.Equal(Sorted("type", "status", "data"), Keys(sample));
        Assert.Equal(type, (string)sample["type"]!);
        Assert.Equal(status, (int)sample["status"]!);
        Assert.Equal(status, SocialErrorTypes.StatusOf(type));
    }

    [Theory]
    [InlineData("error_PlusRequired_nearMe.json", "nearMe")]
    [InlineData("error_PlusRequired_travelMode.json", "travelMode")]
    [InlineData("error_PlusRequired_peopleSearch.json", "peopleSearch")]
    public void PlusRequired_CarriesFeatureCanUpgradeAndPlanState(string file, string feature)
    {
        var data = Sample(file)["data"]!;
        Assert.Equal(Sorted("feature", "canUpgrade", "planState"), Keys(data));
        Assert.Equal(feature, (string)data["feature"]!);
        Assert.Contains(feature, PlusFeatures.All);
    }

    [Fact]
    public void FieldErrors_NameTheirField()
    {
        Assert.Equal("cityKey", (string)Sample("error_InvalidPlan_field.json")["data"]!["field"]!);
        Assert.Equal("districtId", (string)Sample("error_InvalidArea.json")["data"]!["field"]!);
        Assert.Null(Sample("error_LocationRequired.json")["data"]);
        Assert.Null(Sample("error_TooManyRequests.json")["data"]);
    }
}
