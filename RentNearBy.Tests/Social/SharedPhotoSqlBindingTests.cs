using System.Text.RegularExpressions;
using RentNearBy.Infrastructure.Services.Photos;
using RentNearBy.Tests.Trips;
using Xunit;

namespace RentNearBy.Tests.Social;

public class SharedPhotoSqlBindingTests
{
    // The photo statements are shared with other services; their placeholder is @user, so every caller must bind "user".
    [Fact]
    public void Callers_outside_the_photo_service_bind_the_name_the_statement_asks_for()
    {
        Assert.Contains("@user", UserPhotosService.LockUserSql);
        Assert.Contains("@user", UserPhotosService.CountSql);
        var root = CompletionCounterGuardTests.Root();
        var calls = new[] { "RentNearBy.Api", "RentNearBy.Infrastructure" }
            .SelectMany(d => Directory.EnumerateFiles(Path.Combine(root, d), "*.cs", SearchOption.AllDirectories))
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"UserPhotosService\.(?:LockUserSql|CountSql|ProfileExistsSql),\s*(?:new NpgsqlParameter|Uuid)\(""(\w+)""").Select(m => m.Groups[1].Value))
            .ToList();
        Assert.NotEmpty(calls);
        Assert.All(calls, name => Assert.Equal("user", name));
    }
}
