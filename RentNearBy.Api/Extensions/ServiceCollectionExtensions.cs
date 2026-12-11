using RentNearBy.Infrastructure.Services.PhotoSafety;
using RentNearBy.Api.Endpoints;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using RentNearBy.Api.Services;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Repositories;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.FaceWorker;
using RentNearBy.Infrastructure.Services.Owner;
using RentNearBy.Infrastructure.Services.Paging;
using RentNearBy.Infrastructure.Services.Photos;
using RentNearBy.Infrastructure.Services.Retention;
using StackExchange.Redis;

namespace RentNearBy.Api.Extensions;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddApplicationServices(this IServiceCollection services, IConfiguration configuration)
    {
        // Two pools. Requests: the connection string as deployed (pool size and timeouts are set in DATABASE_URL, see
        // SCALE_RUNBOOK.md "Connection budget"). Jobs: the same string as Application Name=rnb-jobs with a cap of 20.
        var connectionString = DbLockConnectionString.Resolve(configuration);
        var jobConnectionString = JobDb.ConnectionStringFor(connectionString);
        // PgAdvisoryLock holds one connection for a whole run: it always comes from the job pool.
        services.AddSingleton(new DbLockConnectionString(jobConnectionString));

        // Pooled instead of AddDbContext: reuses ApplicationDbContext instances across requests
        // instead of allocating/disposing one per request. Safe here — audited the whole
        // Backend for the two pooling pitfalls: ApplicationDbContext itself has no custom
        // fields to leak state between requests, and every consumer resolves it as Scoped, never captured by a Singleton.
        // The owner calendar sync interceptor is a singleton on the pooled options (contract 8.1). The query-filter / required
        // navigation warning stays ignored (written for the HiddenByPlan filter on TaxiRoutes; harmless when no such pair is left).
        services.AddSingleton<OwnerCalendarSyncInterceptor>();
        services.AddSingleton(sp => new TaxiAvailabilityBumpInterceptor(sp.GetService<IConnectionMultiplexer>()));
        services.AddDbContextPool<ApplicationDbContext>((sp, options) => ConfigureDb(sp, options, connectionString));
        services.AddSingleton<IJobDb>(sp =>
        {
            var options = new DbContextOptionsBuilder<ApplicationDbContext>();
            ConfigureDb(sp, options, jobConnectionString);
            return new JobDb(jobConnectionString, options.Options);
        });
        RouteContextByFlow(services);

        services.AddMemoryCache();
        services.AddScoped<IUnitOfWork, UnitOfWork>();
        services.AddScoped<IJwtService, JwtService>();
        services.AddScoped<IUsernameService, UsernameService>();
        services.AddPhotoSafety(configuration);
        services.AddScoped<IPhotoService, PhotoService>();
        services.AddScoped<CloudinaryDeletionQueue>();
        services.AddScoped<UserPhotosService>();
        services.AddScoped<IListingPurgeService, ListingPurgeService>();
        services.AddScoped<IRoleChangeGuardService, RoleChangeGuardService>();
        services.AddScoped<IAccountDeletionService, AccountDeletionService>();
        services.AddScoped<ICityResolutionService, CityResolutionService>();
        services.AddScoped<IPlanCatalogCache, PlanCatalogCache>();
        services.AddScoped<IPaymentFeatureReader, PaymentFeatureReader>();
        services.AddScoped<IPlanEntitlementService, PlanEntitlementService>();
        services.AddScoped<ILiveSlotService, PlanSlotService>();
        services.AddScoped<PlanExpiryOnRead>();
        services.AddScoped<IPlanPurchaseService, PlanPurchaseService>();
        services.AddScoped<IListingCacheInvalidator, ListingCacheInvalidator>();

        // Taxi driving licence encryption. Key from IDENTITY_ENCRYPTION_KEY; missing key fails closed (503 on a licence write).
        services.AddSingleton<IIdentityCipher, AesGcmIdentityCipher>();

        // Google Play Billing. Secrets come from PLAY_SERVICE_ACCOUNT_JSON / PLAY_ACCOUNT_ID_SALT when the
        // PlayBilling section leaves them empty; missing config only turns the Play endpoints into 503s.
        services.Configure<PlayBillingOptions>(configuration.GetSection(PlayBillingOptions.Section));
        services.PostConfigure<PlayBillingOptions>(o =>
        {
            if (string.IsNullOrWhiteSpace(o.ServiceAccountJson)) o.ServiceAccountJson = configuration["PLAY_SERVICE_ACCOUNT_JSON"];
            if (string.IsNullOrWhiteSpace(o.AccountIdSalt)) o.AccountIdSalt = configuration["PLAY_ACCOUNT_ID_SALT"] ?? string.Empty;
            o.RoleChangeAction = NormalizeRoleChangeAction(o.RoleChangeAction) ?? PlayServerActions.Cancel;
        });
        services.AddSingleton<IPlayBillingClient, PlayBillingClient>();
        services.AddSingleton<IPlayRtdnAuthenticator, PlayRtdnAuthenticator>();
        services.AddScoped<IPlaySubscriptionRepository, PlaySubscriptionRepository>();
        services.AddScoped<IPlayEntitlementApplier, PlayEntitlementApplier>();
        services.AddScoped<IPlayBillingSyncService, PlayBillingSyncService>();

        // Trip Planner: Atlas (places), config gate. Missing Atlas config never crashes.
        services.Configure<TripPlannerOptions>(configuration.GetSection(TripPlannerOptions.Section));
        services.PostConfigure<TripPlannerOptions>(o =>
        {
            if (bool.TryParse(configuration["TRIP_PLANNER_ENABLED"], out var enabled)) o.Enabled = enabled;
            o.CityCatalogPageSize = Math.Clamp(o.CityCatalogPageSize, 1, 200);
            o.CityCatalogMaxPages = Math.Clamp(o.CityCatalogMaxPages, 1, 500);
            o.CityCatalogRevalidateSeconds = Math.Clamp(o.CityCatalogRevalidateSeconds, 30, 3600);
            o.CitiesPageSize = Math.Clamp(o.CitiesPageSize, 1, 200);
        });
        services.Configure<AtlasOptions>(configuration.GetSection(AtlasOptions.Section));
        services.PostConfigure<AtlasOptions>(o =>
        {
            if (string.IsNullOrWhiteSpace(o.BaseUrl)) o.BaseUrl = configuration["ATLAS_BASE_URL"];
            if (string.IsNullOrWhiteSpace(o.ApiKey)) o.ApiKey = configuration["ATLAS_API_KEY"];
        });
        services.AddHttpClient<IAtlasClient, AtlasClient>().RedactLoggedHeaders(new[] { "X-Atlas-Api-Key" });
        services.AddSingleton<ITripSpotCache, TripSpotCache>();
        services.AddSingleton<ITripCityCatalog, TripCityCatalog>();
        services.AddSingleton<CityResolveCache>();
        services.AddSingleton<IAreaGeocoder>(sp => (IAreaGeocoder)sp.GetRequiredService<IGeocodingService>());
        services.AddSingleton<ParentCityResolver>();
        services.AddSingleton<ICityResolver, CityResolver>();
        services.AddSingleton<INearbyContext, NearbyContext>();
        services.AddScoped<INearbyFeedQuery, NearbyFeedQuery>();
        // Consumes the atlas.city.changed fanout on queue atlas.city.changed.rentnearby.
        services.AddHostedService<AtlasCityChangedWorkerService>();

        services.AddSingleton<ITripExecutionFeatureReader, TripExecutionFeatureReader>();
        services.AddSingleton<IMapDiscoveryFeatureReader, MapDiscoveryFeatureReader>();
        services.AddSingleton<ITripMapPackService, TripMapPackService>();
        // Paged lists: ranked lists kept in process; the place name index of search and its start-up warm.
        services.AddSingleton<RankedListCache>();
        services.AddSingleton<ITripPlaceIndexService, TripPlaceIndexService>();
        services.AddHostedService<TripPlaceIndexWarmup>();
        services.AddScoped<IConversationFactory, ConversationFactory>();
        services.AddScoped<ITripChatService, TripChatService>();
        services.AddScoped<ITripNotifier, TripNotifier>();
        services.AddScoped<ITripEnquiryClosure, TripEnquiryClosure>();
        services.AddSingleton<WorkerHeartbeats>(_ => new WorkerHeartbeats());
        // Every 5 min: offer and enquiry expiry, urgency refresh, purges.
        services.AddHostedService<TripTimerService>();
        services.AddTaxiWays(configuration);
        services.AddTaxiRequests(configuration);

        // Hourly: plan expiry claims, 7-day reminders, daily rank reconcile.
        services.AddHostedService<PlanLifecycleService>();
        // Every 2 min: settles paid orders, refunds blocked grants, expires stale open orders, and runs the
        // Google Play passes (server actions, due/stale syncs, acknowledgements, daily voided purchases).
        services.AddHostedService<PlanPurchaseReconcilerService>();

        // Purges DeletedAccountRecords past their 180-day retention window (runs at 5:00 AM IST daily)
        services.AddHostedService<DeletedAccountRecordPurgeService>();
        // Every minute: retries the Cloudinary deletions that did not go through inline (CloudinaryDeletions).
        services.AddHostedService<CloudinaryDeletionSweeperService>();

        // Nightly retention (01:00-04:30 IST, one rule at a time); rules are found by assembly scan.
        services.Configure<RetentionOptions>(configuration.GetSection(RetentionOptions.Section));
        services.PostConfigure<RetentionOptions>(o => o.Normalize());
        services.AddRetentionRules(typeof(RetentionRunner).Assembly);
        services.AddHostedService<RetentionRunner>();

        services.AddHttpClient<IRazorpayService, RazorpayService>();

        // Read once here, so a mistyped address stops the start instead of failing the first lookup.
        var nominatimAddress = NominatimGeocodingService.BaseAddress(configuration[NominatimGeocodingService.BaseUrlKey]);
        services.AddHttpClient<IGeocodingService, NominatimGeocodingService>(client =>
        {
            client.BaseAddress = nominatimAddress;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Bakhli/1.0 (support@bakhli.in)");
            client.Timeout = TimeSpan.FromSeconds(10);
        });

        services.AddHttpClient<IOverpassService, OverpassService>(client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Bakhli/1.0 (support@bakhli.in)");
            client.Timeout = TimeSpan.FromSeconds(70); // query timeout=60 + buffer
        });

        // Edge walls: Redis breaker, the per-instance limit fallback, the 60 s session cache.
        services.AddSingleton<EdgeMetrics>();
        services.AddSingleton<LocalRateLimitFallback>();
        services.AddSingleton<RedisGuarded>();
        services.AddScoped<ISessionCache, SessionCache>();
        services.AddScoped<IAdminSessionLiveness, AdminSessionLiveness>();

        var redisUrl = configuration["REDIS_URL"];
        if (!string.IsNullOrWhiteSpace(redisUrl))
        {
            services.AddSingleton<IConnectionMultiplexer>(_ => ConnectRedis(redisUrl));
            services.AddSingleton<IRateLimitService, RedisRateLimitService>();
            services.AddSingleton<IReadLimiter>(sp => (IReadLimiter)sp.GetRequiredService<IRateLimitService>());
            services.AddSingleton<IOtpStore, RedisOtpStore>();
            services.AddSingleton<IPendingUsernameStore, RedisPendingUsernameStore>();
        }
        else
        {
            services.AddSingleton<IRateLimitService, InMemoryRateLimitService>();
            services.AddSingleton<IReadLimiter>(sp => sp.GetRequiredService<LocalRateLimitFallback>());
            services.AddSingleton<IOtpStore, MemoryOtpStore>();
            services.AddSingleton<IPendingUsernameStore, MemoryPendingUsernameStore>();
        }

        services.AddHttpClient<IOtpService, WhatsAppOtpService>();
        services.AddSingleton<IOtpCapAlert, AdminPushOtpCapAlert>();
        services.AddSingleton<OtpNewNumberCap>();
        services.AddHttpClient<IOtpOnceService, WhatsAppOtpService>();

        // FCM — Singleton: FirebaseApp.Create() must be called only once
        services.AddSingleton<IFcmService, FcmService>();

        // RabbitMQ publisher — Singleton: IConnection is long-lived and expensive
        services.AddSingleton<IRabbitMqPublisher, RabbitMqPublisher>();

        // Trip push pipeline: transactional outbox -> confirmed publisher -> rnb.push/push.send -> batched FCM, plus the 3-day morning reminder run.
        // Every push of the user app goes this one way (retries 30 s, 5 min, 1 h). push.dead is logged (7003).
        services.AddScoped<IOutboxWriter, OutboxWriter>();
        services.AddScoped<IInboxPush, InboxPush>();
        services.AddSingleton<OutboxSignal>();
        services.AddSingleton<IOutboxSignal>(sp => sp.GetRequiredService<OutboxSignal>());
        services.AddSingleton<IConfirmedPublisher, ConfirmedRabbitPublisher>();
        services.AddSingleton<IPushDeliveryStore, PushDeliveryStore>();
        services.AddScoped<DeviceTokenRepository>();
        services.AddHostedService<OutboxRelayService>();
        services.AddHostedService<PushDeliveryWorkerService>();
        services.AddHostedService<PushDeadLetterWorkerService>();
        services.AddHostedService<TripReminderService>();
        // Every 5 s: a stay enquiry ring ends on every device once its enquiry leaves Asked (contract stay_ring/CONTRACT.md).
        services.AddHostedService<RentNearBy.Infrastructure.Services.StayRing.StayRingEndWatcherService>();

        // Report-filed worker: consumes report.filed and notifies admins (the owner's notice is written with the report).
        services.AddHostedService<ReportFiledWorkerService>();

        // Go-Live-requested worker — consumes golive.requested queue (a fresh, never-before-approved
        // Go-Live submission) and notifies admins via AdminDeviceTokens + FCM (same pattern as
        // ReportFiledWorkerService) — deliberately not the NotificationEvent/inbox system.
        services.AddHostedService<GoLiveRequestedWorkerService>();

        // Role-requested worker: consumes role.requested and notifies admins via AdminDeviceTokens + FCM.
        services.AddHostedService<RoleRequestedWorkerService>();

        // Stay-job-posted seeker fan-out: consumes stayjob.posted.seekers (no DLQ — queue args must stay null to match RabbitMqPublisher) and writes the push pages for every active Seeker with a token.
        services.AddHostedService<StayJobPostedSeekerWorkerService>();

        // Stay-job-posted admin nudge: consumes stayjob.posted.admin, FCM via AdminDeviceTokens (own queue, not golive.requested).
        services.AddHostedService<StayJobPostedAdminWorkerService>();

        // Plan purchase admin push: consumes plan.purchase.admin (granted Play charge, chargeback review), FCM via AdminDeviceTokens.
        services.AddHostedService<PlanPurchaseAdminWorkerService>();
        services.AddHostedService<FeedbackAdminWorkerService>();

        services.AddBuddyFeature(configuration);
        services.AddSocialFeature(configuration);
        services.AddFaceStore();
        services.AddFaceFeature(configuration);
        services.AddFaceWorker(configuration);
        services.AddStageServices(configuration);
        services.AddFaceAdmin(configuration);
        services.AddOwnerFeature(configuration);
        services.AddEdge(configuration);
        return services;
    }

    // Shared with the face worker host (one place for the connection options).
    public static IConnectionMultiplexer ConnectRedis(string redisUrl)
    {
        var uri = new Uri(redisUrl);
        var options = new ConfigurationOptions
        {
            AbortOnConnectFail = false,
            ConnectTimeout = 3000,
            AsyncTimeout = 1000
        };
        options.EndPoints.Add(uri.Host, uri.Port);
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            var parts = uri.UserInfo.Split(':', 2);
            if (parts.Length == 2)
            {
                options.User = Uri.UnescapeDataString(parts[0]);
                options.Password = Uri.UnescapeDataString(parts[1]);
            }
        }
        return ConnectionMultiplexer.Connect(options);
    }

    private static void ConfigureDb(IServiceProvider sp, DbContextOptionsBuilder options, string connectionString)
    {
        var availability = sp.GetRequiredService<TaxiAvailabilityBumpInterceptor>();
        options.UseNpgsql(connectionString, o => o.UseNetTopologySuite())
            .AddInterceptors(sp.GetRequiredService<OwnerCalendarSyncInterceptor>(), availability, availability.Commits)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.PossibleIncorrectRequiredNavigationWithQueryFilterInteractionWarning));
    }

    // A scope opened inside a request flow gets the pooled request context; any other scope (hosted services, start-up)
    // gets a context on the job pool. No hosted service has to know: the choice is made where the context is resolved.
    private static void RouteContextByFlow(IServiceCollection services)
    {
        var pooled = services.Last(d => d.ServiceType == typeof(ApplicationDbContext));
        var fromRequestPool = pooled.ImplementationFactory
            ?? throw new InvalidOperationException("ApplicationDbContext is expected to be registered by AddDbContextPool");
        services.Remove(pooled);
        services.AddScoped(sp => DbFlow.IsRequest
            ? (ApplicationDbContext)fromRequestPool(sp)
            : sp.GetRequiredService<IJobDb>().Create());
    }

    // Contract D-13: role change / account deletion queue Cancel or RevokeProrated only; anything else is a config error.
    public static string? NormalizeRoleChangeAction(string? value)
    {
        var trimmed = value?.Trim();
        if (string.Equals(trimmed, PlayServerActions.Cancel, StringComparison.OrdinalIgnoreCase)) return PlayServerActions.Cancel;
        if (string.Equals(trimmed, PlayServerActions.RevokeProrated, StringComparison.OrdinalIgnoreCase)) return PlayServerActions.RevokeProrated;
        return null;
    }
}
