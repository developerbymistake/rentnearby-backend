using RentNearBy.Core.DTOs.Social;

namespace RentNearBy.Core.Interfaces.Social;

// GET /social/chat/sync: the heads of the caller's rooms that changed since an opaque cursor. The hub is a hint, this is the durable truth.
public interface ISocialChatSync
{
    Task<ChatSyncDto> SyncAsync(Guid me, string? since, CancellationToken ct = default);
}
