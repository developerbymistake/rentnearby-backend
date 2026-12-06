using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection.Extensions;
using RentNearBy.Api.Endpoints;
using RentNearBy.Api.Hubs;
using RentNearBy.Api.Middleware;
using RentNearBy.Api.Pages;
using RentNearBy.Api.Services;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Infrastructure.Services;
using StackExchange.Redis;

namespace RentNearBy.Api.Extensions;

// The edge walls of the API: ONE socket per user, the session cache hook, proxy trust, body and lock-timeout answers.
public static class EdgeExtensions
{
    public const int MaxUpgradedConnections = 40_000;
    public const int HubReceiveBytes = 8 * 1024;
    public static readonly TimeSpan HubKeepAlive = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan HubClientTimeout = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan HubHandshakeTimeout = TimeSpan.FromSeconds(10);
    public const long HubStatefulReconnectBytes = 64 * 1024;
    public const string BackplaneConnectionKey = "Chat:Backplane:RedisConnection";
    public const string BackplanePrefixKey = "Chat:Backplane:ChannelPrefix";
    public const string DefaultBackplanePrefix = "rnb-chat";

    public static IServiceCollection AddEdge(this IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<HubConnectionRegistry>();

        // Configured once, here. A chat message is at most 500 characters, so 8 KB per message is enough.
        var signalR = services.AddSignalR(ConfigureHub);
        AddBackplane(services, signalR, configuration);

        // Banner and notification senders reach the one ChatHub socket through their own hub context type.
        services.AddSingleton<IHubContext<BannerHub>, MergedHubContext<BannerHub>>();
        services.AddSingleton<IHubContext<NotificationHub>, MergedHubContext<NotificationHub>>();
        services.TryAddSingleton<LocalWatchEnder>();
        services.AddSingleton<IOutingWatch, OutingWatch>();

        WrapSessionRevoker(services);
        services.AddHostedService<EdgeStatsService>();
        return services;
    }

    // Off by default (empty connection = the in-memory hub, one instance). With a Redis connection every instance shares
    // the hub groups and the revoke bus, so the API can run as N replicas. The app uses WebSockets only (skipNegotiation),
    // so no sticky session is needed.
    private static void AddBackplane(IServiceCollection services, ISignalRServerBuilder signalR, IConfiguration configuration)
    {
        services.TryAddSingleton<LocalSessionEnder>();
        services.AddHostedService<HubSessionSweeper>(); // both branches: without a backplane the DB-side revoke has no other path
        var connection = configuration[BackplaneConnectionKey]?.Trim();
        if (string.IsNullOrEmpty(connection))
        {
            services.TryAddSingleton<IHubRevokeBus, LocalHubRevokeBus>();
            return;
        }

        var prefix = configuration[BackplanePrefixKey]?.Trim();
        if (string.IsNullOrEmpty(prefix)) prefix = DefaultBackplanePrefix;
        signalR.AddStackExchangeRedis(connection, o => o.Configuration.ChannelPrefix = RedisChannel.Literal(prefix));
        services.AddSingleton(sp => new RedisHubRevokeBus(connection, prefix,
            sp.GetRequiredService<LocalSessionEnder>(), sp.GetRequiredService<ILogger<RedisHubRevokeBus>>(), sp.GetRequiredService<LocalWatchEnder>()));
        services.AddSingleton<IWatchEndAnnouncer>(sp => sp.GetRequiredService<RedisHubRevokeBus>());
        services.AddSingleton<IHubRevokeBus>(sp => sp.GetRequiredService<RedisHubRevokeBus>());
        services.AddHostedService(sp => sp.GetRequiredService<RedisHubRevokeBus>());
        services.AddSingleton(sp => new RentNearBy.Infrastructure.Services.Social.RedisUnreadInvalidationSignal(connection, prefix,
            sp.GetRequiredService<ILogger<RentNearBy.Infrastructure.Services.Social.RedisUnreadInvalidationSignal>>()));
        services.AddHostedService(sp => sp.GetRequiredService<RentNearBy.Infrastructure.Services.Social.RedisUnreadInvalidationSignal>());
    }

    // Applied where the hub is mapped (ApiRouteMap): a socket ends with its token.
    public static void ConfigureHubEndpoint(Microsoft.AspNetCore.Http.Connections.HttpConnectionDispatcherOptions options)
    {
        options.CloseOnAuthenticationExpiration = true;
    }

    public static void ConfigureHub(HubOptions options)
    {
        options.MaximumReceiveMessageSize = HubReceiveBytes;
        options.KeepAliveInterval = HubKeepAlive;
        options.ClientTimeoutInterval = HubClientTimeout;
        options.HandshakeTimeout = HubHandshakeTimeout;
        options.StreamBufferCapacity = 5;
        options.MaximumParallelInvocationsPerClient = 1;
        options.StatefulReconnectBufferSize = HubStatefulReconnectBytes;
    }

    // IHubSessionRevoker is what logout, role change, admin pause and account deletion call after commit: the wrapper
    // makes each of them drop the cached sessions too, without one more call in any of those paths.
    private static void WrapSessionRevoker(IServiceCollection services)
    {
        var registered = services.LastOrDefault(d => d.ServiceType == typeof(IHubSessionRevoker));
        if (registered is not null) services.Remove(registered);
        services.AddSingleton<IHubSessionRevoker>(sp => new SessionEndingRevoker(
            registered is null ? null : Resolve(sp, registered),
            sp.GetRequiredService<RedisGuarded>(),
            sp.GetRequiredService<ILogger<SessionEndingRevoker>>()));
    }

    private static IHubSessionRevoker Resolve(IServiceProvider sp, ServiceDescriptor descriptor)
        => (IHubSessionRevoker)(descriptor.ImplementationInstance
            ?? descriptor.ImplementationFactory?.Invoke(sp)
            ?? ActivatorUtilities.CreateInstance(sp, descriptor.ImplementationType!));

    // First in the pipeline after the forwarded headers: marks the request flow (request pool), caps JSON bodies and
    // turns a lock timeout into 429.
    public static IApplicationBuilder UseEdge(this IApplicationBuilder app)
    {
        app.Use(async (context, next) =>
        {
            DbFlow.MarkRequest();
            await next(context);
        });
        app.UseMiddleware<JsonBodyLimitMiddleware>();
        app.UseMiddleware<LockTimeoutMiddleware>();
        return app;
    }

    public const string AdminAuthGroup = "/api/v1/admin-auth";

    // Edge routes that are not part of a feature group: the admin login OTP step and the link pages. A route that the
    // route map already holds is left alone, so this can be called from Program.cs and from ApiRouteMap without a clash.
    public static IEndpointRouteBuilder MapEdge(this IEndpointRouteBuilder app)
    {
        if (!IsMapped(app, AdminAuthGroup + EdgeEndpoints.AdminLoginOtpRoute))
            app.MapGroup(AdminAuthGroup).WithTags("AdminAuth").MapEdgeEndpoints();
        if (!IsMapped(app, GoInvitePage.Route))
            app.MapGoPages();
        return app;
    }

    private static bool IsMapped(IEndpointRouteBuilder app, string template)
        => app.DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .Any(e => string.Equals("/" + e.RoutePattern.RawText?.Trim('/'), template, StringComparison.OrdinalIgnoreCase));
}

// Edge:Ports = the ports Kestrel listens on ("5000,5001"); empty keeps the default (ASPNETCORE_URLS).
public static class EdgePorts
{
    public const string ConfigKey = "Edge:Ports";

    public static IReadOnlyList<int> Read(IConfiguration configuration)
        => (configuration[ConfigKey] ?? string.Empty)
            .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(v => int.TryParse(v, out var port) && port is > 0 and < 65536
                ? port
                : throw new InvalidOperationException($"{ConfigKey} holds a value that is not a port."))
            .Distinct()
            .ToList();
}
