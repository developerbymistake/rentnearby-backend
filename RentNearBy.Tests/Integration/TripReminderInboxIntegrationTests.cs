using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Tests.Data;

namespace RentNearBy.Tests.Integration;

// Written for PostgreSQL (RENTNEARBY_TEST_DB); skipped without it. A host with no device token still gets the reminder in the inbox.
public class TripReminderInboxIntegrationTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static readonly DateTime RunAt = TripReminderRules.MorningDueUtc(IstTime.TodayIst(DateTime.UtcNow)).AddHours(2);
    private static readonly DateOnly Today = IstTime.TodayIst(RunAt);

    private static async Task<Guid> UserAsync(ApplicationDbContext ctx, string name)
    {
        var id = Guid.NewGuid();
        ctx.Users.Add(new User
        {
            Id = id, PhoneNumber = "9" + Random.Shared.NextInt64(100_000_000, 999_999_999), Name = name, IsActive = true, IsPhoneVerified = true,
            RoleId = UserRoles.SeekerId, CreatedAt = DateTime.UtcNow.AddDays(-30), UpdatedAt = DateTime.UtcNow.AddDays(-30),
        });
        await ctx.SaveChangesAsync();
        return id;
    }

}
