using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using RentNearBy.Api.Handlers.Friends;
using RentNearBy.Core.DTOs.Buddy;
using RentNearBy.Core.DTOs.People;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.People;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services.Friends;
using RentNearBy.Infrastructure.Services.People;
using RentNearBy.Tests.Outings.Edge;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.People;

public class FriendExploreTests
{
    private static readonly Guid Me = Guid.Parse("55555555-5555-4555-8555-555555555555");
    private static readonly DateOnly Today = new(2026, 12, 3);

    private sealed class Row : IPersonColumns
    {
        public Guid UserId { get; set; } = Guid.NewGuid();
        public string Name { get; set; } = "Isha Rawat";
        public string? PhotoUrl { get; set; }
        public int CompletedTrips { get; set; }
        public short? BirthYear { get; set; } = 1998;
        public short? BirthMonth { get; set; } = 3;
        public string? HomeCity { get; set; }
        public DateOnly? LastActiveDate { get; set; } = Today;
        public bool Plus { get; set; }
    }

    private static List<Row> Rows(int n) => Enumerable.Range(0, n).Select(i => new Row { Name = "Person" + i }).ToList();

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(3, 3, 0)]
    [InlineData(5, 5, 0)]
    [InlineData(6, 5, 1)]
    [InlineData(10, 5, 5)]
    public void A_locked_viewer_gets_at_most_five_cards_and_a_count(int people, int shown, int locked)
    {
        var rows = Rows(people);
        var answer = PeopleReader.ExploreAnswer(rows, false, Today);
        Assert.Equal(rows.Take(shown).Select(r => r.UserId), answer.Items.Select(i => i.UserId));
        Assert.Equal(locked, answer.LockedCount);
    }

    [Fact]
    public void An_open_viewer_gets_everybody_in_the_given_order()
    {
        var rows = Rows(10);
        var answer = PeopleReader.ExploreAnswer(rows, true, Today);
        Assert.Equal(rows.Select(r => r.UserId), answer.Items.Select(i => i.UserId));
        Assert.Equal(0, answer.LockedCount);
    }

    [Fact]
    public void A_locked_person_is_nowhere_in_the_wire_answer()
    {
        var rows = Rows(8);
        var json = JsonSerializer.Serialize(PeopleReader.ExploreAnswer(rows, false, Today), OutingModel.Wire);
        Assert.Equal(["items", "lockedCount"], JsonNode.Parse(json)!.AsObject().Select(p => p.Key).ToArray());
        foreach (var locked in rows.Skip(OutingLimits.ExploreFreeVisible))
        {
            Assert.DoesNotContain(locked.UserId.ToString(), json);
            Assert.DoesNotContain(locked.Name, json);
        }
    }

    private static ClaimsPrincipal User(Guid id) => new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id.ToString())], "test"));

    private sealed class Facts(bool noUser = false) : IOutingLimitFacts
    {
        public int Heads;

        public Task<MeHead?> HeadAsync(Guid userId, CancellationToken ct = default)
        {
            Heads++;
            if (noUser) return Task.FromResult<MeHead?>(null);
            var profile = new UserProfile { UserId = userId, Gender = SocialGenders.Male, HomeStateName = "Uttarakhand" };
            var now = DateTime.UtcNow;
            return Task.FromResult<MeHead?>(new MeHead(userId, "Me", null, null, now, 0, null, null, null, null, false, false, null, false, null, profile, now));
        }

        public Task<OwnerCounts> CountsAsync(Guid userId, CancellationToken ct = default) => Task.FromResult(OwnerCounts.Zero);
    }

    private sealed class Limits(SeekerLimits limits) : ISeekerLimits
    {
        public Task<SeekerLimits> GetAsync(Guid userId, CancellationToken ct = default) => Task.FromResult(limits);

        public Task<SeekerLimits> GetLockLimitsAsync(Guid userId, CancellationToken ct = default) => Task.FromResult(limits);

        public SeekerLimits ComputeFrom(MeHead head) => limits;
    }

    private sealed class Reader : IPeopleReader
    {
        public List<PeopleViewer> Viewers { get; } = [];

        public Task<FriendExploreDto> ExploreAsync(PeopleViewer viewer, CancellationToken ct = default)
        {
            Viewers.Add(viewer);
            return Task.FromResult(new FriendExploreDto { LockedCount = 3 });
        }

        public Task<IReadOnlyList<PersonCardDto>> RecommendedAsync(PeopleViewer viewer, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<NearPeopleDto> NearBlockAsync(PeopleViewer viewer, Guid districtId, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<ExploreOutcome<PageDto<PersonCardDto>>> NearPageAsync(
            PeopleViewer viewer, Guid districtId, string? cursor, int limit, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<ExploreOutcome<PeopleGoingDto>> GoingAsync(PeopleViewer viewer, PeopleGoingQuery query, CancellationToken ct = default)
            => throw new NotSupportedException();
    }

    private static Task<IResult> Call(ClaimsPrincipal user, Facts facts, Reader reader, RecordingLimiter limiter, SeekerLimits? limits = null)
        => FriendHandlers.Explore(user, facts, new Limits(limits ?? PeopleLimits.Free), reader, limiter, EdgeHttp.Context(limiter), default);

    [Fact]
    public async Task The_handler_takes_the_friend_read_permit_and_passes_the_viewer_of_the_head()
    {
        var reader = new Reader();
        var limiter = new RecordingLimiter();
        var result = await Call(User(Me), new Facts(), reader, limiter, PeopleLimits.AllOn);
        Assert.Equal(200, EdgeHttp.Status(result));
        Assert.Equal([FriendRateLimitKeys.Read(Me).Key], limiter.Taken);
        var viewer = Assert.Single(reader.Viewers);
        Assert.Equal((Me, "Uttarakhand", true), (viewer.UserId, viewer.HomeStateName, viewer.Limits.PeopleSearch));
        var body = JsonNode.Parse(JsonSerializer.Serialize(((IValueHttpResult)result).Value, OutingModel.Wire))!;
        Assert.Equal(3, (int)body["data"]!["lockedCount"]!);
    }

    // The default ExplorePageAsync of a reader that only knows the first page refuses a cursor as 400 "cursor".
    [Fact]
    public async Task The_handler_passes_the_cursor_to_the_reader()
    {
        var reader = new Reader();
        var limiter = new RecordingLimiter();
        var result = await FriendHandlers.Explore(User(Me), new Facts(), new Limits(PeopleLimits.AllOn), reader, limiter,
            EdgeHttp.Context(limiter), default, cursor: "next");
        Assert.Equal(400, EdgeHttp.Status(result));
        Assert.Empty(reader.Viewers);
    }

    [Fact]
    public async Task Over_the_read_limit_is_429_and_reads_nothing()
    {
        var reader = new Reader();
        var facts = new Facts();
        var limiter = new RecordingLimiter();
        limiter.Deny.Add("friend:read:");
        Assert.Equal(429, EdgeHttp.Status(await Call(User(Me), facts, reader, limiter)));
        Assert.Equal(0, facts.Heads);
        Assert.Empty(reader.Viewers);
    }

    [Fact]
    public async Task No_caller_and_a_missing_user_row_are_401()
    {
        var reader = new Reader();
        var anonymous = new ClaimsPrincipal(new ClaimsIdentity());
        Assert.Equal(401, EdgeHttp.Status(await Call(anonymous, new Facts(), reader, new RecordingLimiter())));
        Assert.Equal(401, EdgeHttp.Status(await Call(User(Me), new Facts(noUser: true), reader, new RecordingLimiter())));
        Assert.Empty(reader.Viewers);
    }
}
