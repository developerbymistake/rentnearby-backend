using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using RentNearBy.Api.Handlers;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.DTOs.TaxiRequests;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Models;

namespace RentNearBy.Tests.TaxiRequests;

public class TripInviteGuidTests
{



    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not a url")]
    [InlineData("/relative")]
    [InlineData("javascript:alert(1)")]
    [InlineData("ftp://files.test")]
    public void Unset_or_invalid_setting_uses_the_app_share_host(string? configured)
    {
        Assert.Equal(TripInvites.DefaultPublicBaseUrl, TripInvites.PublicBaseUrl(configured));
        var code = Guid.NewGuid();
        Assert.Equal($"https://developerbymistake.tech/app?invite={code}", TripInvites.Link(TripInvites.PublicBaseUrl(configured), code));
    }

    [Fact]
    public void Configured_setting_wins()
    {
        Assert.Equal("https://staging.test/", TripInvites.PublicBaseUrl(" https://staging.test/ "));
        var code = Guid.NewGuid();
        Assert.Equal($"https://staging.test/app?invite={code}", TripInvites.Link(TripInvites.PublicBaseUrl("https://staging.test/"), code));
    }

    [Fact]
    public void Default_host_matches_the_app_share_page()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "RentNearBy.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var program = File.ReadAllText(Path.Combine(dir.FullName, "RentNearBy.Api", "Program.cs"));
        Assert.Contains($"\"{TripInvites.DefaultPublicBaseUrl}/app\"", program);
    }
}
