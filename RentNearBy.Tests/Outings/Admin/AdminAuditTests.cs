using Microsoft.EntityFrameworkCore;
using RentNearBy.Api.Handlers;
using RentNearBy.Api.Handlers.Social;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;

namespace RentNearBy.Tests.Outings.AdminOps;

// The one audit writer: a hide or hold needs a reason (handler 3..200 characters, and the database refuses a blank one); the
// row carries ids, the action and the reason only.
public class AdminAuditTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("  a ", false)]
    [InlineData("abc", true)]
    [InlineData("Spam plan with phone numbers", true)]
    public void Hide_reason_is_required(string? reason, bool ok) => Assert.Equal(ok, SocialAdminHandlers.IsValidReason(reason));

    [Fact]
    public void A_reason_longer_than_the_column_is_refused_by_the_handler_and_cut_by_the_writer()
    {
        var longReason = new string('x', AdminAuditActions.ReasonMax + 1);
        Assert.False(SocialAdminHandlers.IsValidReason(longReason));
        Assert.Equal(AdminAuditActions.ReasonMax, AdminActionLog.CleanReason(longReason).Length);
    }

    [Fact]
    public void The_insert_names_only_the_audit_columns()
    {
        Assert.Contains("\"AdminAuditLog\"", AdminActionLog.InsertAuditSql);
        foreach (var column in new[] { "\"AdminId\"", "\"Action\"", "\"TargetType\"", "\"TargetId\"", "\"Reason\"", "\"CreatedAt\"" })
            Assert.Contains(column, AdminActionLog.InsertAuditSql);
    }

    public class Database(TestDatabase db) : IntegrationTestBase(db)
    {
        [IntegrationFact]
        public async Task A_hide_row_without_a_reason_is_refused_by_the_database()
        {
            await using var ctx = CreateContext();
            var ex = await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
                AdminActionLog.AuditAsync(ctx, null, AdminAuditActions.OutingHide, AdminAuditActions.TargetTrip, Guid.NewGuid(), " ", default));
            Assert.Equal("23514", ex.SqlState);
        }

        [IntegrationFact]
        public async Task A_snapshot_read_row_needs_no_reason()
        {
            await using var ctx = CreateContext();
            var target = Guid.NewGuid();
            await AdminActionLog.AuditAsync(ctx, null, AdminAuditActions.ReportSnapshotRead, AdminAuditActions.TargetReport, target, null, default);
            var row = await ctx.Set<AdminAuditLog>().SingleAsync(a => a.TargetId == target);
            Assert.Equal(string.Empty, row.Reason);
            Assert.Null(row.AdminId);
        }
    }
}
