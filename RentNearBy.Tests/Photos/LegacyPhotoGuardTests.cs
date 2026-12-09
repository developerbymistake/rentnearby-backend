using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using RentNearBy.Api.Filters;
using RentNearBy.Core.Models;

namespace RentNearBy.Tests.Photos;

// A stay owner or driver with leftover UserPhotos rows keeps the single-photo routes: the guard never asks the photo service
// (the empty provider would throw if it did).
public class LegacyPhotoGuardTests
{
    [Theory]
    [InlineData(UserRoles.StayOwner)]
    [InlineData(UserRoles.TaxiDriver)]
    public async Task Owner_with_leftover_rows_is_not_refused_and_no_lookup_happens(string role)
    {
        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().BuildServiceProvider() };
        http.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()), new Claim(ClaimTypes.Role, role)], "test"));
        Assert.Null(await LegacyPhotoGuard.Refusal(http, "x"));
    }

    [Fact]
    public async Task Traveller_reaches_the_photo_lookup()
    {
        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().BuildServiceProvider() };
        http.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()), new Claim(ClaimTypes.Role, UserRoles.Seeker)], "test"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => LegacyPhotoGuard.Refusal(http, "x"));
    }
}

public class AdminReasonCutTests
{
    [Fact]
    public void Cut_never_splits_a_surrogate_pair()
    {
        var text = new string('a', 199) + "\U0001F600" + "tail";
        var cut = RentNearBy.Api.Handlers.AdminActionLog.CleanReason(text);
        Assert.Equal(199, cut.Length);
        Assert.False(char.IsHighSurrogate(cut[^1]));
        Assert.Equal(200, RentNearBy.Api.Handlers.AdminActionLog.CleanReason(new string('b', 300)).Length);
    }
}
