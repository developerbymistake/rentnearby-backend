using RentNearBy.Core.DTOs.Social;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services.Social;

// The unread counts a DmUnread event carries. Behind an interface so the after-commit flush runs without a database in unit tests.
public interface ISocialUnreadSource
{
    Task<IReadOnlyDictionary<Guid, ChatUnreadDto>> CountsAsync(IReadOnlyCollection<Guid> users, CancellationToken ct = default);
}

public sealed class DbSocialUnreadSource(ApplicationDbContext db) : ISocialUnreadSource
{
    public async Task<IReadOnlyDictionary<Guid, ChatUnreadDto>> CountsAsync(IReadOnlyCollection<Guid> users, CancellationToken ct = default)
        => await SocialChatService.UnreadManyAsync(db, users, ct);
}
