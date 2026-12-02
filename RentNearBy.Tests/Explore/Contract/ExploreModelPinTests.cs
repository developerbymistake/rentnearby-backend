using System.Text.Json;
using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.DTOs.Social;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.People;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Owner;
using RentNearBy.Core.Models.Social;
using RentNearBy.Core.Utils;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Explore.Contract;

// The model side of the Explore contract (EXPLORE_ARCH 4.8): the people-search switch in every subscription state, the new
// tab key, the card thumb, and the pure rules the reader lanes build on (event scope, destinations of one viewer, outcomes).
public class ExploreModelPinTests
{
    // -------------------------------------------------------------------------------------- SeekerLimits.PeopleSearch

    private static CatalogPlan Plan(Guid id, bool isDefault, Func<string, int> value, bool enabled = true)
    {
        var features = SeekerPlanKeys.All.ToDictionary(k => k, value);
        return new CatalogPlan(id, PlanFeatures.Seeker, isDefault ? SeekerPlanSeed.FreeCode : SeekerPlanSeed.PlusCode,
            isDefault ? "Free" : SeekerPlanSeed.PlusName, null, isDefault, enabled, 0, isDefault ? 0 : 1, features, PlanFeatureValues.From(features),
            Array.Empty<CatalogPrice>(), isDefault ? null : SeekerPlanSeed.PlayProductId);
    }

    private static readonly IReadOnlyList<CatalogPlan> Catalog =
    [
        Plan(SeekerPlanSeed.FreePlanId, true, SeekerPlanKeys.FreeDefault),
        Plan(SeekerPlanSeed.PlusPlanId, false, SeekerPlanKeys.PlusDefault),
    ];

    private static readonly SeekerEntitlement NoPlan = new(null, null, null, false, false, null, false, null);

    private static readonly SeekerEntitlement PlusPlan =
        new(SeekerPlanSeed.PlusPlanId, UserPlanSources.Subscription, PlayStates.Active, true, false, new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc), false, null);

    // Branch 1 of SeekerLimitsService.Compute: a held account gets the Free value, also when it holds Plus.
    [Fact]
    public void Held_account_has_no_people_search_even_with_plus()
    {
        var l = SeekerLimitsService.Compute(Catalog, PlusPlan, paymentOn: true, held: true, forLock: false);
        Assert.False(l.PeopleSearch);
        Assert.False(l.NearMe);
    }

    // Branch 2: payment OFF = the max of the enabled plans; nobody is Plus and nobody can upgrade, yet the switch is on.
    [Fact]
    public void Payment_off_opens_people_search_for_everybody_and_nobody_is_plus()
    {
        var l = SeekerLimitsService.Compute(Catalog, NoPlan, paymentOn: false, held: false, forLock: false);
        Assert.True(l.PeopleSearch);
        Assert.False(l.IsPlus);
        Assert.False(l.CanUpgrade);
    }

    // Branch 3: the entitled plan's value.
    [Fact]
    public void Active_plus_has_people_search()
    {
        var l = SeekerLimitsService.Compute(Catalog, PlusPlan, paymentOn: true, held: false, forLock: false);
        Assert.True(l.PeopleSearch);
        Assert.True(l.IsPlus);
    }

    // Branch 4: no entitlement (never subscribed, or ended) = the Free plan's value.
    [Fact]
    public void Free_or_ended_has_no_people_search()
    {
        var never = SeekerLimitsService.Compute(Catalog, NoPlan, paymentOn: true, held: false, forLock: false);
        Assert.False(never.PeopleSearch);
        Assert.True(never.CanUpgrade);
        var ended = SeekerLimitsService.Compute(Catalog, NoPlan with { EndedRecently = true }, paymentOn: true, held: false, forLock: false);
        Assert.False(ended.PeopleSearch);
        var onHold = SeekerLimitsService.Compute(Catalog, NoPlan with { PlayState = PlayStates.OnHold, HeldPlanId = SeekerPlanSeed.PlusPlanId },
            paymentOn: true, held: false, forLock: false);
        Assert.False(onHold.PeopleSearch);
    }

    // The gate is the SWITCH of the catalog, never IsPlus: a Free plan whose key is 1 opens it for a Free member.
    [Fact]
    public void The_switch_follows_the_catalog_value_not_IsPlus()
    {
        IReadOnlyList<CatalogPlan> open =
        [
            Plan(SeekerPlanSeed.FreePlanId, true, k => k == SeekerPlanKeys.PeopleSearch ? 1 : SeekerPlanKeys.FreeDefault(k)),
            Plan(SeekerPlanSeed.PlusPlanId, false, SeekerPlanKeys.PlusDefault),
        ];
        var l = SeekerLimitsService.Compute(open, NoPlan, paymentOn: true, held: false, forLock: false);
        Assert.True(l.PeopleSearch);
        Assert.False(l.IsPlus);
        Assert.False(l.NearMe);
    }

    // A catalog saved before the key existed reads the seeded Free default (0).
    [Fact]
    public void A_plan_without_the_key_reads_the_free_default()
    {
        var features = SeekerPlanKeys.All.Where(k => k != SeekerPlanKeys.PeopleSearch).ToDictionary(k => k, SeekerPlanKeys.PlusDefault);
        var old = new CatalogPlan(SeekerPlanSeed.PlusPlanId, PlanFeatures.Seeker, SeekerPlanSeed.PlusCode, SeekerPlanSeed.PlusName, null, false, true, 0, 1,
            features, PlanFeatureValues.From(features), Array.Empty<CatalogPrice>(), SeekerPlanSeed.PlayProductId);
        var l = SeekerLimitsService.Compute([Catalog[0], old], PlusPlan, paymentOn: true, held: false, forLock: false);
        Assert.False(l.PeopleSearch);
        Assert.True(l.NearMe);
    }

    [Fact]
    public void Social_me_limits_carry_the_switch()
    {
        var on = SeekerLimitsService.Compute(Catalog, PlusPlan, paymentOn: true, held: false, forLock: false);
        var off = SeekerLimitsService.Compute(Catalog, NoPlan, paymentOn: true, held: false, forLock: false);
        Assert.True(SocialProfileService.LimitsOf(on, OwnerCounts.Zero).PeopleSearch);
        Assert.False(SocialProfileService.LimitsOf(off, OwnerCounts.Zero).PeopleSearch);
        var json = JsonSerializer.Serialize(SocialProfileService.LimitsOf(on, OwnerCounts.Zero), OutingModel.Wire);
        Assert.Contains("\"peopleSearch\":true", json);
        Assert.Equal(typeof(bool), typeof(SocialLimitsDto).GetProperty("PeopleSearch")!.PropertyType);
    }

    [Fact]
    public void Plan_key_seed_label_range_and_wire_feature()
    {
        Assert.Equal("SeekerPeopleSearch", SeekerPlanKeys.PeopleSearch);
        Assert.Contains(SeekerPlanKeys.PeopleSearch, SeekerPlanKeys.All);
        Assert.Equal(0, SeekerPlanKeys.FreeDefault(SeekerPlanKeys.PeopleSearch));
        Assert.Equal(1, SeekerPlanKeys.PlusDefault(SeekerPlanKeys.PeopleSearch));
        Assert.Contains(SeekerPlanKeys.PeopleSearch, SeekerPlanValueRules.Switches);
        Assert.Equal("People search and filters", SeekerPlanValueRules.Label(SeekerPlanKeys.PeopleSearch));
        Assert.Equal((0, 1), SeekerPlanValueRules.Range(SeekerPlanKeys.PeopleSearch));
        Assert.Null(SeekerPlanValueRules.KeyError(SeekerPlanKeys.PeopleSearch, 1));
        Assert.NotNull(SeekerPlanValueRules.KeyError(SeekerPlanKeys.PeopleSearch, 2));
        Assert.Equal("peopleSearch", PlusFeatures.PeopleSearch);
        Assert.Contains(PlusFeatures.PeopleSearch, PlusFeatures.All);
    }

    // ---------------------------------------------------------------------------------------------- tab key and seed row

    [Fact]
    public void Happening_is_a_tab_key_that_is_never_api_gated()
    {
        Assert.Equal("HAPPENING", AppTabKeys.Happening);
        Assert.Contains(AppTabKeys.Happening, AppTabKeys.All);
        Assert.Equal(new[] { "HOME", "STAYS", "JOBS", "TAXI", "PROFILE", "HAPPENING" }, AppTabKeys.All);
        Assert.DoesNotContain(AppTabKeys.Happening, AppTabKeys.ApiGated);
        Assert.True(AppTabKeys.ApiGated.SetEquals([AppTabKeys.Stays, AppTabKeys.Jobs, AppTabKeys.Taxi]));
        Assert.DoesNotContain(AppTabKeys.Happening, AppTabKeys.NonDeactivatable);
        Assert.Null(AppTabKeys.LinkedRoleKey(AppTabKeys.Happening));
    }

    // The existing rows keep their SortOrder (0..4); the new row is the sixth and reaches an old database by the missing-key insert.
    [Fact]
    public void Seeder_adds_the_happening_row_last()
    {
        var seeder = File.ReadAllText(Path.Combine(OutingModel.Root, "RentNearBy.Infrastructure", "Data", "DataSeeder.cs"));
        Assert.Contains("(AppTabKeys.Happening, \"Explore\", 5),", seeder);
        Assert.Contains("(AppTabKeys.Profile, \"Profile\", 4),", seeder);
        Assert.True(seeder.IndexOf("(AppTabKeys.Profile, \"Profile\", 4),", StringComparison.Ordinal)
                    < seeder.IndexOf("(AppTabKeys.Happening, \"Explore\", 5),", StringComparison.Ordinal));
        Assert.Contains("foreach (var key in SeekerPlanKeys.All)", seeder);
    }

    // ------------------------------------------------------------------------------------------------------- card thumb

    [Fact]
    public void Person_card_thumb_is_a_face_centred_portrait()
    {
        Assert.Equal("c_fill,g_face,w_360,h_504,q_auto,f_auto", CloudinaryThumb.PersonCard);
        Assert.Equal("c_fill,g_face,w_160,h_160,q_auto,f_auto", CloudinaryThumb.PersonFace);
        Assert.Equal("https://res.cloudinary.com/demo/image/upload/c_fill,g_face,w_360,h_504,q_auto,f_auto/u/aman.jpg",
            CloudinaryThumb.Apply("https://res.cloudinary.com/demo/image/upload/u/aman.jpg", CloudinaryThumb.PersonCard));
        Assert.Null(CloudinaryThumb.Apply(null, CloudinaryThumb.PersonCard));
        Assert.Equal("https://example.com/a.jpg", CloudinaryThumb.Apply("https://example.com/a.jpg", CloudinaryThumb.PersonCard));
    }

    // ------------------------------------------------------------------------------------ traveller profile: home city

    [Fact]
    public void Traveller_profile_sends_home_city_only_when_set()
    {
        var open = JsonSerializer.Serialize(new TravellerProfileDto { Name = "Kabir", HomeCity = "Nainital" }, OutingModel.Wire);
        Assert.Contains("\"homeCity\":\"Nainital\"", open);
        var locked = JsonSerializer.Serialize(new TravellerProfileDto { Name = "Kabir", PrivateProfile = true }, OutingModel.Wire);
        Assert.DoesNotContain("homeCity", locked);
    }

    [Fact]
    public void Traveller_sql_reads_the_home_city_name()
    {
        Assert.Contains("p.\"HomeCityName\" AS \"HomeCity\"", SocialProfileService.TravellerSql);
        var source = File.ReadAllText(Path.Combine(OutingModel.Root, "RentNearBy.Infrastructure", "Services", "Social", "SocialProfileService.cs"));
        Assert.Contains("HomeCity = locked ? null : r.HomeCity,", source);
    }

    // ------------------------------------------------------------------------------------------------------ event scope

    [Fact]
    public void Event_scope_is_none_own_city_or_all()
    {
        Assert.Equal(EventScope.None, EventScope.Of(null, travelMode: false));
        Assert.Equal(EventScope.City(210000001), EventScope.Of(210000001, travelMode: false));
        Assert.Equal(EventScope.All, EventScope.Of(210000001, travelMode: true));
        Assert.Equal(EventScope.All, EventScope.Of(null, travelMode: true));
        Assert.Equal("e0", EventScope.None.KeyPart);
        Assert.Equal("ec210000001", EventScope.City(210000001).KeyPart);
        Assert.Equal("ea", EventScope.All.KeyPart);
        Assert.False(EventScope.None.AllEvents);
        Assert.Null(EventScope.None.EventCity);
    }

    // A list of ONE city: events on for the viewer's own event city or with Travel mode, else plans only.
    [Fact]
    public void Event_scope_of_a_city_list()
    {
        Assert.Equal(EventScope.All, EventScope.City(210000001).ForCity(210000001));
        Assert.Equal(EventScope.None, EventScope.City(210000001).ForCity(210000042));
        Assert.Equal(EventScope.None, EventScope.None.ForCity(210000001));
        Assert.Equal(EventScope.All, EventScope.All.ForCity(210000042));
    }

    // ----------------------------------------------------------------------------------------- destinations of a viewer

    private static DestinationDto City(long key, string name, int plans) => new() { CityKey = key, Name = name, State = "S", ActivePlans = plans };

    [Fact]
    public void Destinations_minus_the_viewers_own_plans()
    {
        IReadOnlyList<DestinationDto> top = [City(1, "Nainital", 3), City(2, "Manali", 3), City(3, "Almora", 1), City(4, "Shimla", 1)];
        var own = new Dictionary<long, int> { [1] = 1, [3] = 1, [9] = 5 };
        var mine = DestinationRules.ForViewer(top, own, 10);
        Assert.Equal(new long[] { 2, 1, 4 }, mine.Select(d => d.CityKey).ToArray());
        Assert.Equal(new[] { 3, 2, 1 }, mine.Select(d => d.ActivePlans).ToArray());
        Assert.All(mine, d => Assert.True(d.ActivePlans >= 1));
        // The shared list is a cached value: it is never changed.
        Assert.Equal(new[] { 3, 3, 1, 1 }, top.Select(d => d.ActivePlans).ToArray());
    }

    [Fact]
    public void Destinations_order_limit_and_no_own_plans()
    {
        IReadOnlyList<DestinationDto> top = [City(1, "Nainital", 2), City(2, "Almora", 2), City(3, "Manali", 5)];
        var none = new Dictionary<long, int>();
        Assert.Equal(new long[] { 3, 2, 1 }, DestinationRules.ForViewer(top, none, 10).Select(d => d.CityKey).ToArray());
        Assert.Equal(new long[] { 3, 2 }, DestinationRules.ForViewer(top, none, 2).Select(d => d.CityKey).ToArray());
        Assert.Empty(DestinationRules.ForViewer(top, none, 0));
        Assert.Empty(DestinationRules.ForViewer([], none, 10));
        Assert.Same(top[2], DestinationRules.ForViewer(top, none, 10)[0]);
        Assert.Empty(DestinationRules.ForViewer([City(1, "Nainital", 2)], new Dictionary<long, int> { [1] = 2 }, 10));
    }

    // --------------------------------------------------------------------------------------------------------- outcomes

    private static SeekerLimits Limits(bool canUpgrade, string state)
        => SeekerLimitsService.Compute(Catalog, NoPlan, paymentOn: true, held: false, forLock: false) with { CanUpgrade = canUpgrade, PlanState = state };

    // The Plus refusal of every new route has the payload of the existing PlusRequired answers: {feature, canUpgrade, planState}.
    [Fact]
    public void Plus_outcome_has_the_PlusRequired_payload()
    {
        var o = ExploreOutcome<PeopleGoingDtoStub>.Plus(PlusFeatures.PeopleSearch, Limits(true, OwnerPlanCardStates.Free));
        Assert.False(o.Ok);
        Assert.Null(o.Value);
        Assert.Equal(SocialErrorTypes.PlusRequired, o.ErrorType);
        Assert.Equal("{\"feature\":\"peopleSearch\",\"canUpgrade\":true,\"planState\":\"Free\"}", JsonSerializer.Serialize(o.ErrorData, OutingModel.Wire));
        var held = ExploreOutcome<PeopleGoingDtoStub>.Plus(PlusFeatures.NearMe, Limits(false, OwnerPlanCardStates.OnHold));
        Assert.Equal("{\"feature\":\"nearMe\",\"canUpgrade\":false,\"planState\":\"OnHold\"}", JsonSerializer.Serialize(held.ErrorData, OutingModel.Wire));
    }

    [Fact]
    public void Field_and_success_outcomes()
    {
        var bad = ExploreOutcome<PeopleGoingDtoStub>.Field("sort");
        Assert.Equal(SocialErrorTypes.InvalidPlan, bad.ErrorType);
        Assert.Equal("{\"field\":\"sort\"}", JsonSerializer.Serialize(bad.ErrorData, OutingModel.Wire));
        var fail = ExploreOutcome<PeopleGoingDtoStub>.Fail(SocialErrorTypes.LocationRequired);
        Assert.False(fail.Ok);
        Assert.Null(fail.ErrorData);
        var value = new PeopleGoingDtoStub();
        var ok = ExploreOutcome<PeopleGoingDtoStub>.Success(value);
        Assert.True(ok.Ok);
        Assert.Same(value, ok.Value);
        Assert.Null(ok.ErrorType);
    }

    public sealed class PeopleGoingDtoStub;

    // ------------------------------------------------------------------------------------------------ people query, viewer

    [Fact]
    public void An_advanced_people_query_is_any_sort_or_filter_beyond_the_default()
    {
        var plain = new PeopleGoingQuery(210000001, new DateOnly(2026, 12, 18), new DateOnly(2026, 12, 21), PeopleSorts.Active, null, null, null, null);
        Assert.False(plain.NeedsPeopleSearch);
        Assert.True((plain with { Sort = PeopleSorts.Distance }).NeedsPeopleSearch);
        Assert.True((plain with { Active = PeopleActiveFilters.Week }).NeedsPeopleSearch);
        Assert.True((plain with { Gender = PeopleGenders.Female }).NeedsPeopleSearch);
        Assert.True((plain with { AgeMin = 21 }).NeedsPeopleSearch);
        Assert.True((plain with { AgeMax = 40 }).NeedsPeopleSearch);
        Assert.False((plain with { From = null, To = null }).NeedsPeopleSearch);
    }

    [Fact]
    public void The_viewer_comes_from_the_head_row()
    {
        var limits = Limits(true, OwnerPlanCardStates.Free);
        var id = Guid.NewGuid();
        var profile = new UserProfile
        {
            UserId = id, Gender = SocialGenders.Female, EventCityKey = 210000001, HomeStateName = "Uttarakhand", HomeCityName = "Dehradun",
            GenderReviewAt = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
        };
        var now = new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc);
        var head = new MeHead(id, "Isha", null, null, now, 0, null, null, null, null, false, false, null, false, null, profile, now);
        var viewer = PeopleViewer.Of(head, limits);
        Assert.Equal((id, SocialGenders.Female, true, (long?)210000001, "Uttarakhand", "Dehradun"),
            (viewer.UserId, viewer.Gender, viewer.UnderGenderReview, viewer.EventCityKey, viewer.HomeStateName, viewer.HomeCityName));
        Assert.Same(limits, viewer.Limits);

        var bare = PeopleViewer.Of(head with { Profile = null }, limits);
        Assert.Equal((id, (string?)null, false, (long?)null, (string?)null, (string?)null),
            (bare.UserId, bare.Gender, bare.UnderGenderReview, bare.EventCityKey, bare.HomeStateName, bare.HomeCityName));
    }

    [Fact]
    public void District_answers_compare_by_district_id()
    {
        var a = new DistrictRefDto { Id = Guid.NewGuid(), Name = "Nainital" };
        var own = new DistrictAnswer(DistrictLookup.Found, a, 210000001);
        Assert.True(own.Found);
        Assert.True(own.SameDistrictAs(new DistrictAnswer(DistrictLookup.Found, new DistrictRefDto { Id = a.Id, Name = "Nainital" }, 210000077)));
        Assert.False(own.SameDistrictAs(new DistrictAnswer(DistrictLookup.Found, new DistrictRefDto { Id = Guid.NewGuid(), Name = "Kullu" }, 210000042)));
        Assert.False(own.SameDistrictAs(new DistrictAnswer(DistrictLookup.NoDistrict, null, 210000042)));
        Assert.False(new DistrictAnswer(DistrictLookup.NoOwnDistrict, null, null).SameDistrictAs(own));
        Assert.False(new DistrictAnswer(DistrictLookup.NoDistrict, null, 1).SameDistrictAs(new DistrictAnswer(DistrictLookup.NoDistrict, null, 1)));
    }
}
