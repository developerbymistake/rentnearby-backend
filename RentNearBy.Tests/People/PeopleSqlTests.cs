using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using RentNearBy.Core.DTOs.People;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Core.Utils;
using RentNearBy.Infrastructure.Services.Friends;
using RentNearBy.Infrastructure.Services.Paging;
using RentNearBy.Infrastructure.Services.People;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.People;

// The ONE discoverable-person rule as text: composed from the existing helpers (never a copy), present in every per-viewer
// statement, and the shared part in every pool. No trip id is selected by the Going statement.
public class PeopleSqlTests
{
    private static readonly string[] PerViewer =
    [
        PeopleSql.RecommendedSql, PeopleSql.ExploreSql, PeopleSql.ExploreFirstSql, PeopleSql.ExploreAfterSql, PeopleSql.NearOverlaySql,
        PeopleSql.GoingSql, PeopleSql.GoingRankSql, PeopleSql.GoingCardSql,
    ];

    private static readonly string[] Pools = [PeopleSql.StatePoolSql, PeopleSql.AllPoolSql, PeopleSql.DistrictRankSql];

    [Fact]
    public void The_rule_is_built_from_the_existing_helpers()
    {
        var rule = PeopleSql.Discoverable("u", "p");
        Assert.Contains(SocialSql.ActiveSeeker("u"), rule);
        Assert.Contains(SocialSql.BlockedEitherWay("@me", "u.\"Id\""), rule);
        Assert.Contains("NOT " + SocialSql.BlockedEitherWay("@me", "u.\"Id\""), rule);
        Assert.Contains("""u."Id" <> @me""", rule);
        Assert.Contains("""NOT p."IsPrivate" AND p."GenderReviewAt" IS NULL""", rule);
        Assert.Contains("""u."FriendRequestsHeldUntil" <= now()""", rule);
        Assert.Contains("""btrim(COALESCE(u."Name", '')) <> ''""", rule);
        Assert.Contains($"{PeopleSql.Age("p")} >= {OutingLimits.PeopleAgeMin}", rule);
    }

    [Fact]
    public void Every_per_viewer_statement_holds_the_whole_rule_on_an_inner_profile_join()
    {
        foreach (var sql in PerViewer)
        {
            Assert.Contains(PeopleSql.Discoverable("u", "p"), sql);
            Assert.Contains("""JOIN "UserProfiles" p ON p."UserId" = u."Id" """.TrimEnd(), sql);
            Assert.DoesNotContain("""LEFT JOIN "UserProfiles" p""", sql);
        }
    }

    [Fact]
    public void The_locked_near_count_reads_ids_only_leaves_the_viewer_out_and_stops_at_the_cap()
    {
        var sql = PeopleSql.NearLockedSql;
        Assert.StartsWith("""SELECT p."UserId" AS "Value" """.TrimEnd(), sql);
        Assert.Contains(PeopleSql.Shared("u", "p"), sql);
        Assert.Contains("""p."LastDistrictId" = @district""", sql);
        Assert.Contains("""p."UserId" <> @me""", sql);
        Assert.EndsWith("LIMIT @take", sql.TrimEnd());
        Assert.DoesNotContain("ORDER BY", sql);
    }

    [Fact]
    public void Every_pool_holds_the_viewer_independent_part_and_no_viewer_parameter()
    {
        foreach (var sql in Pools)
        {
            Assert.Contains(PeopleSql.Shared("u", "p"), sql);
            Assert.DoesNotContain("@me", sql);
            Assert.Contains("LIMIT", sql);
        }
        Assert.Contains($"LIMIT {OutingLimits.RecommendedPoolMax}", PeopleSql.StatePoolSql);
        Assert.Contains($"LIMIT {OutingLimits.RecommendedPoolMax}", PeopleSql.AllPoolSql);
        Assert.Contains($"LIMIT {RankedListCache.MaxRows}", PeopleSql.DistrictRankSql);
    }

    [Fact]
    public void Pools_of_active_people_follow_the_index_order_and_repeat_its_filter()
    {
        foreach (var sql in new[] { PeopleSql.StatePoolSql, PeopleSql.AllPoolSql })
        {
            Assert.Contains("""p."LastActiveDate" IS NOT NULL""", sql);
            Assert.Contains("""ORDER BY p."LastActiveDate" DESC, p."UserId" """.TrimEnd(), sql);
            Assert.DoesNotContain("NULLS LAST", sql);
            Assert.Contains(PeopleSql.OpenProfile("p"), sql);
        }
    }

    [Fact]
    public void Near_means_the_same_district_inside_the_freshness_window()
    {
        var fresh = $"""p."LastDistrictId" = @district AND p."LastDistrictAt" > now() - interval '{OutingLimits.PeopleNearDays} days'""";
        Assert.Contains(fresh, PeopleSql.DistrictRankSql);
        Assert.Contains(fresh, PeopleSql.NearOverlaySql);
        Assert.Contains("""ORDER BY p."LastActiveDate" DESC NULLS LAST, p."LastDistrictAt" DESC, p."UserId" """.TrimEnd(), PeopleSql.DistrictRankSql);
        Assert.Equal(7, OutingLimits.PeopleNearDays);
    }

    // X1-33: a page continues from the position the cursor carries (applied to the ranked list in memory); neither statement
    // reads the last person of the page before.
    [Fact]
    public void The_near_statements_never_read_the_anchor_row_again()
    {
        foreach (var sql in new[] { PeopleSql.DistrictRankSql, PeopleSql.NearOverlaySql })
        {
            Assert.DoesNotContain("@after", sql);
            Assert.DoesNotContain("\"UserProfiles\" a", sql);
        }
        Assert.Contains("FROM unnest(@ids) AS i(id)", PeopleSql.NearOverlaySql);
        Assert.DoesNotContain("@plusOn", PeopleSql.DistrictRankSql);
    }

    [Fact]
    public void The_explore_keyset_follows_the_index_order_in_two_ranges()
    {
        foreach (var sql in new[] { PeopleSql.ExploreFirstSql, PeopleSql.ExploreAfterSql })
        {
            Assert.Contains("""p."LastActiveDate" IS NOT NULL""", sql);
            Assert.Contains("""ORDER BY p."LastActiveDate" DESC, p."UserId" """.TrimEnd(), sql);
            Assert.DoesNotContain("NULLS LAST", sql);
            Assert.DoesNotContain("OFFSET", sql);
            Assert.DoesNotContain("@pool", sql);
            Assert.Contains(PeopleSql.OpenProfile("p"), sql);
            Assert.Contains("NOT " + PeopleSql.Connected("u"), sql);
        }
        Assert.DoesNotContain("@day", PeopleSql.ExploreFirstSql);
        Assert.Contains("""p."LastActiveDate" = @day AND p."UserId" > @id""", PeopleSql.ExploreAfterSql);
        Assert.Contains("""p."LastActiveDate" < @day""", PeopleSql.ExploreAfterSql);
        Assert.Contains("UNION ALL", PeopleSql.ExploreAfterSql);
        Assert.Contains("""ORDER BY x."LastActiveDate" DESC, x."UserId" """.TrimEnd(), PeopleSql.ExploreAfterSql);
    }

    // The open viewer's list reads every plan of the one city under the same viewer rules, bounded only by the ranked ceiling.
    [Fact]
    public void The_going_rank_has_no_plan_cap_and_keeps_every_viewer_rule()
    {
        var sql = PeopleSql.GoingRankSql;
        Assert.DoesNotContain($"LIMIT {OutingLimits.PeopleGoingSourceOutings}", sql);
        Assert.EndsWith($"LIMIT {RankedListCache.MaxRows}", sql.TrimEnd());
        Assert.Contains($"""t."Kind" = '{OutingKinds.Plan}' AND {OutingSql.LivePublic("t")}""", sql);
        Assert.Contains(OutingSql.NotBlocked("t", "@me"), sql);
        Assert.Contains(OutingSql.NoBlockWithMembers("t", "@me"), sql);
        Assert.Contains(PeopleSql.SourceFor("t"), sql);
        Assert.Contains("""ORDER BY p."LastActiveDate" DESC NULLS LAST, u."Id" """.TrimEnd(), sql);
        var final = sql[sql.LastIndexOf("SELECT u.\"Id\"", StringComparison.Ordinal)..];
        Assert.DoesNotContain("g.\"Id\"", final);
        Assert.DoesNotContain("s.\"Id\"", final);
        Assert.DoesNotContain("TripId", final);
    }

    [Fact]
    public void Going_reads_only_live_public_plans_the_viewers_feed_shows()
    {
        var sql = PeopleSql.GoingSql;
        Assert.Contains($"""t."Kind" = '{OutingKinds.Plan}' AND {OutingSql.LivePublic("t")}""", sql);
        Assert.Contains(OutingSql.NotBlocked("t", "@me"), sql);
        Assert.Contains(OutingSql.NoBlockWithMembers("t", "@me"), sql);
        Assert.Contains(PeopleSql.SourceFor("t"), sql);
        Assert.Contains($"LIMIT {OutingLimits.PeopleGoingSourceOutings}", sql);
        Assert.Contains($"""JOIN "Users" o ON o."Id" = t."OwnerUserId" AND {SocialSql.ActiveSeeker("o")}""", sql);
        Assert.Contains("DISTINCT ON (x.uid)", sql);
        Assert.Contains("""ORDER BY x.uid, s."FeedAt", s."Id" """.TrimEnd(), sql);
    }

    // The ranked list is cached, so the card statement re-checks the whole source rule per id, live, in both the owner and
    // the member branch, and dates the person from the plan it found.
    [Fact]
    public void The_going_cards_require_a_plan_that_still_qualifies_and_date_from_it()
    {
        var sql = PeopleSql.GoingCardSql;
        foreach (var rule in new[]
                 {
                     $"""t."CityKey" = @city AND t."Kind" = '{OutingKinds.Plan}' AND {OutingSql.LivePublic("t")}""",
                     OutingSql.NotBlocked("t", "@me"), OutingSql.NoBlockWithMembers("t", "@me"), PeopleSql.SourceFor("t"),
                     SocialSql.ActiveSeeker("o"), """t."EndDate" >= @from::date""", """t."WindowUntil" >= @from::date""",
                 })
            Assert.Equal(2, sql.Split(rule).Length - 1);
        Assert.Contains("""t."OwnerUserId" = u."Id" """.TrimEnd(), sql);
        Assert.Contains("""gm."UserId" = u."Id" AND gm."Status" = 'Joined'""", sql);
        Assert.Contains("CROSS JOIN LATERAL", sql);
        Assert.Contains("""ORDER BY x."FeedAt", x."Id" """.TrimEnd(), sql);
        Assert.DoesNotContain("StartDate", PeopleSql.GoingRankSql[PeopleSql.GoingRankSql.LastIndexOf("SELECT u.\"Id\"", StringComparison.Ordinal)..]);
        var final = sql[..sql.IndexOf("FROM unnest", StringComparison.Ordinal)];
        Assert.DoesNotContain("TripId", final);
        Assert.DoesNotContain("x.\"Id\"", final);
    }

    [Fact]
    public void Going_never_selects_a_trip_id_into_its_answer()
    {
        var final = PeopleSql.GoingSql[PeopleSql.GoingSql.LastIndexOf("SELECT COALESCE(u.\"Id\"", StringComparison.Ordinal)..];
        Assert.DoesNotContain("TripId", final);
        Assert.DoesNotContain("g.\"Id\"", final);
        Assert.DoesNotContain("s.\"Id\"", final);
    }

    [Fact]
    public void A_gender_limited_outing_is_a_source_only_through_the_viewer_switches()
    {
        var rule = PeopleSql.SourceFor("t");
        Assert.Contains($"""t."JoinGender" = '{JoinGenders.Anyone}'""", rule);
        Assert.Contains($"""(t."JoinGender" = '{JoinGenders.Women}' AND @women)""", rule);
        Assert.Contains($"""(t."JoinGender" = '{JoinGenders.Men}' AND @men)""", rule);
    }

    [Fact]
    public void Recommended_bounds_its_candidates_before_any_profile_or_block_join()
    {
        var sql = PeopleSql.RecommendedSql;
        var cand = sql[..sql.IndexOf("SELECT COALESCE(u.\"Id\"", StringComparison.Ordinal)];
        Assert.Contains($"LIMIT {OutingLimits.RecommendedFriendsMax}", cand);
        Assert.Contains($"LIMIT {OutingLimits.RecommendedFriendsOfFriendMax}", cand);
        Assert.Contains($"LIMIT {OutingLimits.RecommendedOutingPeopleMax}", cand);
        Assert.Contains($"LIMIT {OutingLimits.RecommendedCandidatesMax}", cand);
        Assert.DoesNotContain("\"UserProfiles\"", cand);
        Assert.DoesNotContain("\"UserBlocks\"", cand);
        Assert.DoesNotContain("\"Users\"", cand);
        Assert.Contains($"LIMIT {OutingLimits.RecommendedHomeMax}", sql[cand.Length..]);
    }

    [Fact]
    public void Recommended_leaves_out_friends_and_waiting_requests_either_way()
    {
        var sql = PeopleSql.RecommendedSql;
        Assert.Contains("NOT " + PeopleSql.Connected("u"), sql);
        var connected = PeopleSql.Connected("u");
        Assert.Contains(FriendSql.AreFriends("@me", "u.\"Id\""), connected);
        Assert.Contains(FriendDb.WaitingFilter("fr."), connected);
        Assert.Contains("""fr."PairLowId" = LEAST(@me, u."Id") AND fr."PairHighId" = GREATEST(@me, u."Id")""", connected);
        Assert.Contains("""fr."ExpiresAt" > now()""", connected);
    }

    [Fact]
    public void Explore_leaves_out_what_recommended_does_and_orders_latest_active_first()
    {
        var sql = PeopleSql.ExploreSql;
        Assert.Contains($"WHERE {PeopleSql.Discoverable("u", "p")} AND NOT {PeopleSql.Connected("u")}", sql);
        Assert.Contains("FROM unnest(@pool) AS i(id)", sql);
        Assert.Contains("""ORDER BY p."LastActiveDate" DESC NULLS LAST, u."Id" """.TrimEnd(), sql);
        Assert.Contains($"LIMIT {OutingLimits.RailMax}", sql);
    }

    [Fact]
    public void Recommended_ranks_by_tier_then_activity_then_photo_then_a_stable_per_viewer_hash()
    {
        var sql = PeopleSql.RecommendedSql;
        var order = sql[sql.LastIndexOf("ORDER BY CASE", StringComparison.Ordinal)..];
        Assert.Contains("WHEN c.mutual > 0 THEN 0 WHEN c.outing THEN 1", order);
        Assert.Contains("""p."LastActiveDate" DESC NULLS LAST, (u."ProfilePhotoUrl" IS NULL), md5(@me::text || u."Id"::text)""", order);
    }

    [Fact]
    public void No_statement_has_a_format_hole_or_a_quoted_parameter()
    {
        foreach (var sql in PerViewer.Concat(Pools))
        {
            Assert.DoesNotContain("{", sql);
            Assert.DoesNotContain("'@", sql);
            Assert.DoesNotContain("LIKE", sql, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void The_reader_source_builds_no_sql_text_from_values()
    {
        var src = File.ReadAllText(Path.Combine(OutingModel.Root, "RentNearBy.Infrastructure", "Services", "People", "PeopleReader.cs"));
        Assert.DoesNotContain("$\"", src);
        Assert.DoesNotContain("string.Format", src);
        Assert.DoesNotContain(".Replace(", src);
        Assert.DoesNotContain("IsPlus", src);
        Assert.DoesNotContain("LastDistrictId", src);
        var handler = File.ReadAllText(Path.Combine(OutingModel.Root, "RentNearBy.Api", "Handlers", "Trips", "TripPeopleHandlers.cs"));
        Assert.DoesNotContain(".IsPlus", handler);
        Assert.DoesNotContain("LastDistrictId", handler);
    }

    [Fact]
    public void The_age_expression_matches_the_clock_helper()
    {
        var today = new DateOnly(2026, 12, 2);
        var ym = today.Year * 12 + today.Month;
        foreach (var (year, month) in new[] { (2008, 12), (2009, 1), (2008, 11), (1995, 5), (2000, 12) })
            Assert.Equal(OutingClock.Age(year, month, today), (ym - (year * 12 + month)) / 12);
        Assert.Equal("""((@ym - (p."BirthYear" * 12 + p."BirthMonth")) / 12)""", PeopleSql.Age("p"));
    }
}

// The card of a people list and the wire shape of the answers.
public class PersonCardTests
{
    private sealed class Row : IPersonColumns
    {
        public Guid UserId { get; set; } = Guid.NewGuid();
        public string Name { get; set; } = "Isha Rawat";
        public string? PhotoUrl { get; set; }
        public int CompletedTrips { get; set; }
        public short? BirthYear { get; set; } = 1998;
        public short? BirthMonth { get; set; } = 3;
        public string? HomeCity { get; set; } = "Dehradun";
        public DateOnly? LastActiveDate { get; set; }
        public bool Plus { get; set; }
    }

    private static readonly DateOnly Today = new(2026, 12, 2);
    private const string Photo = "https://res.cloudinary.com/demo/image/upload/v1/people/isha.jpg";

    [Fact]
    public void The_card_carries_the_portrait_thumb_beside_the_face_thumb()
    {
        var card = FriendDb.PersonCard(new Row { PhotoUrl = Photo, LastActiveDate = Today, Plus = true }, Today);
        Assert.Equal(CloudinaryThumb.Apply(Photo, CloudinaryThumb.PersonCard), card.CardPhotoUrl);
        Assert.Contains("c_fill,g_face,w_360,h_504,q_auto,f_auto", card.CardPhotoUrl);
        Assert.Equal(CloudinaryThumb.Apply(Photo, CloudinaryThumb.PersonFace), card.PhotoUrl);
        Assert.Equal("I", card.Initial);
        Assert.Equal(28, card.Age);
        Assert.True(card.Plus);
        Assert.Equal(OutingClock.ActiveLine(Today, Today), card.ActiveLine);
    }

    [Fact]
    public void A_person_without_a_photo_has_no_card_photo()
    {
        var card = FriendDb.PersonCard(new Row(), Today);
        Assert.Null(card.CardPhotoUrl);
        Assert.Null(card.PhotoUrl);
    }

    [Fact]
    public void The_username_is_never_set_and_never_written_in_a_list()
    {
        var card = FriendDb.PersonCard<PersonGoingDto>(new Row { PhotoUrl = Photo }, Today);
        Assert.Null(card.Username);
        var json = JsonSerializer.Serialize(card, OutingModel.Wire);
        Assert.DoesNotContain("username", json);
    }

    [Fact]
    public void A_going_card_has_no_trip_id_property()
    {
        var names = typeof(PersonGoingDto).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name).ToArray();
        Assert.DoesNotContain(names, n => n.Contains("Trip", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, n => n.Contains("District", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, n => n.Contains("Km", StringComparison.OrdinalIgnoreCase) || n.Contains("Distance", StringComparison.OrdinalIgnoreCase));
        var json = JsonSerializer.Serialize(FriendDb.PersonCard<PersonGoingDto>(new Row(), Today), OutingModel.Wire);
        Assert.DoesNotContain("tripId", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_locked_near_answer_has_no_person_field()
    {
        var node = JsonNode.Parse(JsonSerializer.Serialize(
            new NearPeopleDto { State = NearPeopleStates.Locked, LockedCount = 3 }, OutingModel.Wire))!.AsObject();
        Assert.Equal(["state", "items", "lockedCount", "more"], node.Select(p => p.Key).ToArray());
        Assert.Empty(node["items"]!.AsArray());
        Assert.Equal(3, (int)node["lockedCount"]!);
    }
}
