using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Core.Interfaces.Buddy;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services.Buddy.Be4;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Infrastructure.Services.Social;
using RentNearBy.Tests.Support.Buddy;

namespace RentNearBy.Tests.Outings.AdminOps;

// Hand-built services of the admin and report paths for integration tests.
public static class AdminKit
{
    public sealed class RecordingGroupChat : ITripGroupChat
    {
        public List<(Guid TripId, bool Hidden)> Hidden { get; } = [];

        public Task<Guid> OnOutingCreatedAsync(Guid tripId, Guid ownerId, CancellationToken ct = default) => Task.FromResult(Guid.NewGuid());

        public Task<Guid> OnMemberJoinedAsync(Guid tripId, Guid userId, CancellationToken ct = default) => Task.FromResult(Guid.NewGuid());

        public Task OnMemberGoneAsync(Guid tripId, Guid userId, CancellationToken ct = default) => Task.CompletedTask;

        public Task OnMemberGoneFromAsync(Guid userId, IReadOnlyCollection<Guid> tripIds, CancellationToken ct = default) => Task.CompletedTask;

        public Task OnOutingChangedAsync(Guid tripId, CancellationToken ct = default) => Task.CompletedTask;

        public Task OnOutingDeletedAsync(Guid tripId, CancellationToken ct = default) => Task.CompletedTask;

        public Task OnOutingsDeletedAsync(IReadOnlyCollection<Guid> tripIds, CancellationToken ct = default) => Task.CompletedTask;

        public Task OnOutingHiddenAsync(Guid tripId, bool hidden, CancellationToken ct = default)
        {
            Hidden.Add((tripId, hidden));
            return Task.CompletedTask;
        }

        public Task SendModeChangedAsync(Guid roomId, Guid ownerId, bool onlyOwner, CancellationToken ct = default) => Task.CompletedTask;
    }

    public sealed class RecordingBlocks : IUserBlockService
    {
        public List<(Guid Blocker, Guid Blocked)> Blocked { get; } = [];

        public Task<BlockOutcome> BlockAsync(Guid blockerId, Guid blockedId, CancellationToken ct = default)
        {
            Blocked.Add((blockerId, blockedId));
            return Task.FromResult(new BlockOutcome(BlockResult.Done, []));
        }

        public Task<BlockOutcome> UnblockAsync(Guid blockerId, Guid blockedId, CancellationToken ct = default)
            => Task.FromResult(new BlockOutcome(BlockResult.Done, []));
    }

    public static OutingHideService Hides(ApplicationDbContext ctx, RecordingGroupChat? chat = null, RecordingLiveHints? hints = null)
        => new(ctx, chat ?? new RecordingGroupChat(), new OutingNotices(ctx), new NoticeWriter(ctx), hints ?? new RecordingLiveHints(),
            new OutingMetrics(), NullLogger<OutingHideService>.Instance);

    public static SocialReportService Reports(ApplicationDbContext ctx, IUserBlockService? blocks = null)
        => new(ctx, new OutingAccessGate(ctx), blocks ?? new RecordingBlocks(), NullLogger<SocialReportService>.Instance);

    // The audit step the admin handlers pass: the one writer, on the same context, inside the hide transaction.
    public static Func<CancellationToken, Task> Audit(ApplicationDbContext ctx, string action, Guid tripId, string reason)
        => ct => RentNearBy.Api.Handlers.AdminActionLog.AuditAsync(ctx, null, action, RentNearBy.Core.Models.Outings.AdminAuditActions.TargetTrip,
            tripId, reason, ct);
}
