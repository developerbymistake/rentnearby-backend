using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Retention;
using RentNearBy.Infrastructure.Services.Retention.GroupB;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;

namespace RentNearBy.Tests.TripCompaction;

// Written for PostgreSQL (RENTNEARBY_TEST_DB); skipped without it. Each test archives only its own trips (ArchiveAsync by id),
// so other tests' rows in the shared database are never compacted.
public class TripCompactionIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static readonly DateTime Now = DateTime.UtcNow;
    private static readonly DateTime Old = Now.AddDays(-400);
    private static readonly DateOnly Today = IstTime.TodayIst(Now);
    private static readonly DateTime CountedAt = new(2026, 2, 3, 4, 5, 6, DateTimeKind.Utc);

    private static RetentionContext Ctx(ApplicationDbContext ctx, bool dryRun = false)
        => new RetentionContext(ctx, Now, Now.AddDays(-90), Today, Today.AddDays(-90), 90) { DryRun = dryRun, Log = NullLogger.Instance };

    private async Task<Guid> UserAsync(int completedTrips = 0)
    {
        await using var ctx = CreateContext();
        var id = Guid.NewGuid();
        ctx.Users.Add(new User
        {
            Id = id, PhoneNumber = "9" + Random.Shared.NextInt64(100_000_000, 999_999_999), Name = "Compaction", IsActive = true, IsPhoneVerified = true,
            RoleId = UserRoles.SeekerId, CompletedTripsCount = completedTrips, CreatedAt = Old, UpdatedAt = Old,
        });
        await ctx.SaveChangesAsync();
        return id;
    }



    private async Task<Guid> ChatRoomAsync(Guid trip, Guid member, DateTime? lastMessageAt = null)
    {
        await using var ctx = CreateContext();
        var room = new ChatRoom
        {
            Id = Guid.NewGuid(), Kind = ChatKinds.Trip, TripId = trip, Status = ChatRoomStatuses.Active, CreatedAt = Old, LastMessageAt = lastMessageAt,
        };
        ctx.Set<ChatRoom>().Add(room);
        ctx.Set<ChatRoomMember>().Add(new ChatRoomMember { RoomId = room.Id, UserId = member, ListBucket = ChatBuckets.Trips, SortAt = Old });
        await ctx.SaveChangesAsync();
        return room.Id;
    }

    private async Task<Guid> ShortlistAsync(Guid trip, Guid user)
    {
        await using var ctx = CreateContext();
        var item = new TripShortlistItem
        {
            Id = Guid.NewGuid(), TripId = trip, TravellerUserId = user, StepKey = "stay:1", Kind = TripShortlistKinds.Stay, ListingId = Guid.NewGuid(),
            ListingName = "Lake Inn", AddedAt = Old, ClosesAt = Old.AddDays(2), State = TripShortlistStates.Active,
        };
        ctx.TripShortlistItems.Add(item);
        await ctx.SaveChangesAsync();
        return item.Id;
    }

    private async Task<Guid> MemberAsync(Guid trip, Guid user, Guid owner)
    {
        await using var ctx = CreateContext();
        var m = new TripMember
        {
            Id = Guid.NewGuid(), TripId = trip, UserId = user, Status = TripMemberStatuses.Joined, InvitedByUserId = owner, InvitedAt = Old,
            InviteExpiresAt = Old.AddDays(7), JoinedAt = Old, RespondedAt = Old, CreatedAt = Old, UpdatedAt = Old,
        };
        ctx.Set<TripMember>().Add(m);
        await ctx.SaveChangesAsync();
        return m.Id;
    }

    private async Task<Guid> EnquiryAsync(Guid trip, Guid user, string status, string name = "Lake Inn")
    {
        await using var ctx = CreateContext();
        var e = new TripEnquiry
        {
            Id = Guid.NewGuid(), TripId = trip, TravellerUserId = user, OwnerUserId = user, Kind = TripEnquiryKinds.Stay, ListingId = Guid.NewGuid(),
            ListingName = name, Status = status, StepKey = "stay:" + Random.Shared.Next(1, 999), ContextJson = "{\"city\":\"Nainital\"}",
            ExpiresAt = Old, CreatedAt = Old, UpdatedAt = Old,
        };
        ctx.TripEnquiries.Add(e);
        await ctx.SaveChangesAsync();
        return e.Id;
    }

    private async Task<Trip> ReadTripAsync(Guid id)
    {
        await using var ctx = CreateContext();
        return await ctx.Trips.AsNoTracking().SingleAsync(t => t.Id == id);
    }

    private async Task<TripCompactionOutcome> ArchiveAsync(Guid id)
    {
        await using var ctx = CreateContext();
        return await new TripCompactionStore().ArchiveAsync(Ctx(ctx), id, CancellationToken.None);
    }

}
