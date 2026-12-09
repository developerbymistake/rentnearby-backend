using RentNearBy.Core.Models;

namespace RentNearBy.Infrastructure.Services.Retention.Photos;

// A finished Cloudinary deletion (DoneAt set) is only a receipt; it goes after 30 days. Rows still to do are never touched here; a row out of
// attempts is closed by the sweeper (DoneAt, LastError) and leaves with the receipts. Rolling like the other housekeeping rows, so the guard does not apply.
public sealed class PhotoRetentionRules : IRetentionRuleSource
{
    public static readonly RetentionRuleDefinition CloudinaryDeletionsDone = new(
        "CloudinaryDeletionsDone", RetentionGroups.TripHousekeeping, "CloudinaryDeletions", "Id",
        "t.\"DoneAt\" IS NOT NULL AND t.\"DoneAt\" < @cutoff", "t.\"DoneAt\"", 30, GuardExempt: true);

    public static IReadOnlyList<RetentionRuleDefinition> Definitions { get; } = [CloudinaryDeletionsDone];

    public IEnumerable<IRetentionRule> Create() => Definitions.Select(d => new DeclarativeRetentionRule(d));
}
