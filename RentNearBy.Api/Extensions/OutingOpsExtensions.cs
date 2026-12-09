using System.Security.Cryptography;
using System.Text;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.People;
using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Infrastructure.Services.People;
using RentNearBy.Infrastructure.Services.Social;

namespace RentNearBy.Api.Extensions;

// Lane BE-2 services: feed reader + shared id-page cache + warm-up, admin hide, reports, metrics, seat audit. Called once by
// the DI composition (BE-7). Routes: TripFeedEndpoints.MapTripFeedEndpoints on the /trips group, SocialAdminEndpoints on
// the /admin group.
public static class OutingOpsExtensions
{
    public const string CursorKeyConfig = "Outings:CursorKey";
    private const string CursorKeyLabel = "rentnearby.keyset-cursor.v2";

    public static IServiceCollection AddOutingOpsServices(this IServiceCollection services, IConfiguration configuration)
    {
        KeysetCursor.UseKey(CursorKey(configuration));

        services.AddSingleton<OutingMetrics>();
        services.AddSingleton<IFeedPageStore, RedisFeedPageStore>();
        services.AddSingleton<OutingFeedCache>();
        services.AddScoped<OutingFeedReader>();
        services.AddScoped<IExploreFeed>(sp => sp.GetRequiredService<OutingFeedReader>());
        services.AddScoped<IDestinationCounts, DestinationCounts>();
        services.AddScoped<IOwnDistrict, OwnDistrictResolver>();
        services.AddScoped<IPeopleReader, PeopleReader>();
        services.AddScoped<ExploreReader>();
        services.AddScoped<NextUpReader>();
        services.AddScoped<OutingHideService>();
        services.AddScoped<SocialReportService>();
        services.AddScoped<OfficialChatService>();
        services.AddHostedService<OutingFeedWarmup>();
        services.AddHostedService<OutingStatsLogService>();
        services.AddHostedService<OutingSeatAuditJob>();
        return services;
    }

    // Outings:CursorKey (base64, at least 32 bytes) when set; else derived from Jwt:Key, so every instance signs alike and a
    // restart keeps cursors valid. The derived key is never the JWT key itself.
    public static byte[] CursorKey(IConfiguration configuration)
    {
        if (configuration[CursorKeyConfig] is { Length: > 0 } configured)
        {
            var bytes = Convert.FromBase64String(configured);
            if (bytes.Length < KeysetCursor.MinKeyBytes)
                throw new InvalidOperationException($"{CursorKeyConfig} must be at least {KeysetCursor.MinKeyBytes} bytes.");
            return bytes;
        }
        var jwt = configuration["Jwt:Key"] ?? throw new InvalidOperationException("JWT Key not configured");
        return HMACSHA256.HashData(Encoding.UTF8.GetBytes(jwt), Encoding.UTF8.GetBytes(CursorKeyLabel));
    }
}
