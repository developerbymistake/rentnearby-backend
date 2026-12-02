using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RentNearBy.Api.Extensions;
using RentNearBy.Api.Pages;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Tests.SeekerOnly;
using RentNearBy.Tests.Support.Outings;

namespace RentNearBy.Tests.Outings.Edge;

// T19 / 7.7: logs of the feature carry ids only. No name, phone, text, title, place, coordinate, code or token is a log argument.
public partial class OutingLogSourceGuardTests
{
    private static readonly string[][] Folders =
    [
        ["RentNearBy.Infrastructure", "Services", "Outings"], ["RentNearBy.Infrastructure", "Services", "Friends"],
        ["RentNearBy.Infrastructure", "Services", "Requests"], ["RentNearBy.Api", "Handlers", "Trips"],
        ["RentNearBy.Api", "Handlers", "Friends"], ["RentNearBy.Api", "Handlers", "Requests"],
        ["RentNearBy.Api", "Hubs"], ["RentNearBy.Api", "Pages"],
    ];

    private static readonly string[] EdgeFiles =
    [
        "RentNearBy.Infrastructure/Services/RedisGuarded.cs", "RentNearBy.Infrastructure/Services/SessionCache.cs",
        "RentNearBy.Infrastructure/Services/RedisRateLimitService.cs", "RentNearBy.Infrastructure/Services/LocalRateLimitFallback.cs",
        "RentNearBy.Api/Middleware/LockTimeoutMiddleware.cs", "RentNearBy.Api/Services/EdgeStatsService.cs",
        "RentNearBy.Api/Handlers/AdminAuthHandlers.cs", "RentNearBy.Api/Handlers/Social/SocialHttp.cs",
    ];

    // A log call, up to its closing ");" (calls span lines).
    [GeneratedRegex(@"\.Log(Information|Warning|Error|Critical|Debug|Trace)\s*\((?<args>.*?)\)\s*;", RegexOptions.Singleline)]
    private static partial Regex LogCallRx();

    // A message placeholder or an argument that names private data.
    [GeneratedRegex(@"\{(Name|Phone|Email|Title|Text|About|Note|PlaceName|PlaceDetail|PlaceRef|Latitude|Longitude|Lat|Lng|Code|InviteCode|Token|Otp|Password|Body|Username)\}"
                    + @"|\b\w*\.(Name|PhoneNumber|Email|Title|About|Note|Text|PlaceName|Latitude|Longitude|InviteCode|Otp|Password|Username)\b"
                    + @"|\b(token|otp|password|code|placeRef|loginId)\b\s*[,)]", RegexOptions.IgnoreCase)]
    private static partial Regex PrivateArgRx();

    private static IEnumerable<(string Path, string Text)> Guarded()
        => Folders.SelectMany(f => OutingModel.Sources(f))
            .Concat(EdgeFiles.Select(f => (Path: f, Text: EdgeSources.Read(f.Split('/')))));

    [Fact]
    public void No_log_call_of_the_feature_carries_private_data()
    {
        var offenders = new List<string>();
        foreach (var (path, text) in Guarded())
            foreach (Match call in LogCallRx().Matches(text))
                if (PrivateArgRx().IsMatch(call.Groups["args"].Value))
                    offenders.Add($"{Path.GetFileName(path)}: {call.Value.ReplaceLineEndings(" ")[..Math.Min(call.Value.Length, 120)]}");
        Assert.True(offenders.Count == 0, "Log calls with private data: " + string.Join(" | ", offenders));
    }

    [Fact]
    public void The_guard_itself_catches_a_private_argument()
    {
        Assert.Matches(PrivateArgRx(), "\"trip.create {Title}\", trip.Title");
        Assert.Matches(PrivateArgRx(), "\"invite {Code}\", code)");
        Assert.Matches(PrivateArgRx(), "\"x {UserId}\", user.PhoneNumber");
        Assert.DoesNotMatch(PrivateArgRx(), "\"outing.watch.end_failed {UserId} {TripId}\", userId, tripId");
        Assert.DoesNotMatch(PrivateArgRx(), "EdgeLogEvents.LockTimeout, \"outings.lock.timeout {Method} {Route}\", context.Request.Method, pattern");
    }

    [Fact]
    public void The_lock_timeout_log_names_the_route_template_never_the_path()
    {
        var src = EdgeSources.Read("RentNearBy.Api", "Middleware", "LockTimeoutMiddleware.cs");
        Assert.Contains("RoutePattern.RawText", src);
        Assert.DoesNotContain("Request.Path", src[..src.IndexOf("class JsonBodyLimitMiddleware", StringComparison.Ordinal)]);
    }

    [Fact]
    public void The_breaker_logs_the_error_type_only()
    {
        var src = EdgeSources.Read("RentNearBy.Infrastructure", "Services", "RedisGuarded.cs");
        Assert.Contains("ex.GetType().Name", src);
        Assert.DoesNotContain("LogWarning(EdgeLogEvents.BreakerOpen, ex", src);
    }
}

// R-S22: the API has no route that issues a token without a login; load-test tokens are minted offline.
public class NoTestIssuerRouteTests
{
    [Fact]
    public void No_api_route_mints_a_token_outside_the_login_and_role_routes()
    {
        string[] allowed =
        [
            "/api/v1/auth/", "/api/v1/admin-auth/", "/api/v1/users/me/role-choice", "/api/v1/users/me/role-correction",
        ];
        var suspicious = SeekerRouteTable.Routes.Keys
            .Where(k => Regex.IsMatch(k, "token|mint|impersonat|loadtest", RegexOptions.IgnoreCase))
            .Where(k => !k.Contains("register-token", StringComparison.Ordinal) && !k.Contains("play-token", StringComparison.Ordinal))
            .Where(k => !allowed.Any(a => k.Contains(a, StringComparison.Ordinal)))
            .ToList();
        Assert.True(suspicious.Count == 0, "Routes that look like a token issuer: " + string.Join("; ", suspicious));
    }

    [Fact]
    public void Only_the_login_role_and_admin_login_code_generates_a_token()
    {
        string[] allowedFiles = ["AuthHandlers.cs", "AdminAuthHandlers.cs", "RoleHandlers.cs", "JwtService.cs", "IJwtService.cs"];
        var callers = OutingModel.Sources("RentNearBy.Api").Concat(OutingModel.Sources("RentNearBy.Infrastructure"))
            .Where(s => s.Text.Contains("GenerateToken(", StringComparison.Ordinal) || s.Text.Contains("GenerateAdminToken(", StringComparison.Ordinal)
                        || s.Text.Contains("JwtSecurityTokenHandler", StringComparison.Ordinal))
            .Select(s => Path.GetFileName(s.Path))
            .Where(f => !allowedFiles.Contains(f))
            .ToList();
        Assert.True(callers.Count == 0, "Token code outside the login paths: " + string.Join(", ", callers));
    }

    [Fact]
    public void The_minting_tool_is_outside_the_solution_and_reads_its_key_from_the_environment()
    {
        var sln = EdgeSources.Read("RentNearBy.sln");
        Assert.DoesNotContain("MintTokens", sln);
        Assert.DoesNotContain("MintTokens", EdgeSources.Read("RentNearBy.Api", "RentNearBy.Api.csproj"));
        Assert.DoesNotContain("loadtest", EdgeSources.Read("RentNearBy.Api", "RentNearBy.Api.csproj"));

        var tool = EdgeSources.Read("loadtest", "outings", "tools", "MintTokens", "Program.cs");
        Assert.Contains("Environment.GetEnvironmentVariable(\"LOADTEST_JWT_KEY\")", tool);
        Assert.DoesNotContain("Jwt:Key\"]", tool);
        Assert.DoesNotContain("ProjectReference", EdgeSources.Read("loadtest", "outings", "tools", "MintTokens", "MintTokens.csproj"));
    }

    [Fact]
    public void Every_load_script_of_the_plan_exists()
    {
        string[] files =
        [
            "s1_browse.js", "s2_feed_storm.js", "s3_sockets.js", "s4_chat.js", "s5_limit_race.js", "s6_seat_race.js", "s7_friend_spam.js",
            "s8_restart.js", "s9_redis_down.js", "s10_soak.js", "s11_hot_outing.js", "s12_mass_push_redis_down.js", "s13_places_watchers.js",
            "item_limits.js", "taxi_stay_dates.js", "friends_requests_chat.js", "README.md", "seed/seed.sql",
        ];
        foreach (var file in files)
            Assert.True(EdgeSources.Exists(["loadtest", "outings", .. file.Split('/')]), file);
    }
}

// R-M16: hosted services and start-up work use their own pool (Application Name=rnb-jobs, 20 connections); a request
// flow uses the request pool; PgAdvisoryLock always sits on the job pool.
public class JobPoolIsolationTests
{
    private const string Request = "Host=db;Database=app;Username=u;Password=p;Maximum Pool Size=100;Timeout=5";

    private static ServiceProvider Build()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DATABASE_URL"] = Request,
            ["Jwt:Key"] = "unit-test-signing-key-unit-test-signing-key",
        });
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(builder.Configuration);
        services.AddApplicationServices(builder.Configuration);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void The_job_string_is_the_request_string_with_its_own_name_and_cap()
    {
        var job = new Npgsql.NpgsqlConnectionStringBuilder(JobDb.ConnectionStringFor(Request));
        Assert.Equal("rnb-jobs", job.ApplicationName);
        Assert.Equal(20, job.MaxPoolSize);
        Assert.Equal("db", job.Host);
        Assert.Equal("app", job.Database);
        Assert.Equal("p", job.Password);
        Assert.Equal(5, job.Timeout);
        Assert.NotEqual(Request, job.ConnectionString);
    }

    [Fact]
    public async Task A_scope_outside_a_request_gets_the_job_pool_and_a_request_flow_gets_the_request_pool()
    {
        await using var sp = Build();

        string? Pool()
        {
            using var scope = sp.CreateScope();
            var cs = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.GetConnectionString();
            return new Npgsql.NpgsqlConnectionStringBuilder(cs).ApplicationName;
        }

        Assert.Equal(JobDb.ApplicationName, Pool());

        string? inRequest = null;
        await Task.Run(async () =>
        {
            DbFlow.MarkRequest();
            await Task.Yield();
            inRequest = Pool();
        }, TestContext.Current.CancellationToken);
        Assert.NotEqual(JobDb.ApplicationName, inRequest);

        // The mark stays inside the flow that set it.
        Assert.False(DbFlow.IsRequest);
        Assert.Equal(JobDb.ApplicationName, Pool());
    }

    [Fact]
    public async Task The_lock_connection_and_the_job_context_sit_on_the_job_pool()
    {
        await using var sp = Build();
        var jobs = sp.GetRequiredService<IJobDb>();
        Assert.Equal("rnb-jobs", new Npgsql.NpgsqlConnectionStringBuilder(jobs.ConnectionString).ApplicationName);
        Assert.Equal(jobs.ConnectionString, sp.GetRequiredService<DbLockConnectionString>().Value);
        await using var db = jobs.Create();
        Assert.Equal("rnb-jobs", new Npgsql.NpgsqlConnectionStringBuilder(db.Database.GetConnectionString()).ApplicationName);
    }

    [Fact]
    public void The_request_mark_is_the_first_edge_step_and_no_hosted_service_sets_it()
    {
        var edge = EdgeSources.Read("RentNearBy.Api", "Extensions", "EdgeExtensions.cs");
        Assert.Contains("DbFlow.MarkRequest();", edge);
        var marks = OutingModel.Sources("RentNearBy.Infrastructure").Concat(OutingModel.Sources("RentNearBy.Api"))
            .Where(s => s.Text.Contains("DbFlow.MarkRequest(", StringComparison.Ordinal))
            .Select(s => Path.GetFileName(s.Path)).ToList();
        Assert.Equal(["EdgeExtensions.cs"], marks);
    }

    // No hosted service opens its own connection on the request string: a dedicated connection comes from IJobDb or
    // from DbLockConnectionString (which is the job string).
    [Fact]
    public void No_hosted_service_builds_a_connection_from_the_request_string()
    {
        var offenders = OutingModel.Sources("RentNearBy.Infrastructure", "Services")
            .Where(s => s.Text.Contains(": BackgroundService", StringComparison.Ordinal) || s.Text.Contains("IHostedService", StringComparison.Ordinal))
            .Where(s => s.Text.Contains("GetConnectionString(\"DefaultConnection\")", StringComparison.Ordinal)
                        || s.Text.Contains("configuration[\"DATABASE_URL\"]", StringComparison.Ordinal)
                        || s.Text.Contains("DbLockConnectionString.Resolve(", StringComparison.Ordinal))
            .Select(s => Path.GetFileName(s.Path)).ToList();
        Assert.True(offenders.Count == 0, "Hosted services on the request string: " + string.Join(", ", offenders));
    }
}

// R-S8 / R-U41: the invite code lives only in the URL fragment. The page route has no parameter, the page and the
// store link carry no code, and the page is never cached and never sends a referrer.
public class GoInviteLinkTests
{
    private static IConfiguration Config() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["AppLinks:PlayStoreUrl"] = "https://play.google.com/store/apps/details?id=com.rentnearby.rentnearby",
        ["AppLinks:PackageName"] = "com.rentnearby.rentnearby",
    }).Build();

    private static List<RouteEndpoint> GoRoutes()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton<IRateLimitService>(new RecordingLimiter());
        var app = builder.Build();
        app.MapGoPages();
        return ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>().ToList();
    }

    [Fact]
    public void The_invite_page_route_has_no_parameter_and_no_route_holds_a_code_segment()
    {
        var routes = GoRoutes().Select(r => r.RoutePattern.RawText).ToList();
        Assert.Contains("/go/p", routes);
        Assert.Contains("/go/o/{tripId:guid}", routes);
        Assert.Equal(2, routes.Count);
        Assert.Empty(GoRoutes().Single(r => r.RoutePattern.RawText == "/go/p").RoutePattern.Parameters);

        foreach (var key in SeekerRouteTable.Routes.Keys)
            Assert.False(Regex.IsMatch(key, @"\{[^}]*code[^}]*\}", RegexOptions.IgnoreCase), key);
    }

    [Fact]
    public void The_page_and_its_store_link_carry_no_code_and_no_referrer_payload()
    {
        var html = GoInvitePage.Html(Config());

        Assert.Contains("href=\"https://play.google.com/store/apps/details?id=com.rentnearby.rentnearby\"", html);
        Assert.DoesNotContain("referrer=", html);
        Assert.DoesNotContain("invite=", html);
        Assert.Contains("window.location.hash", html);
        Assert.Contains("og:url\" content=\"https://developerbymistake.tech/go/p\"", html);
        // The same bytes for every caller: nothing of the request is rendered.
        Assert.Equal(html, GoInvitePage.Html(Config()));
        Assert.DoesNotContain("Request.Query", EdgeSources.Read("RentNearBy.Api", "Pages", "GoInvitePage.cs"));
    }

    [Fact]
    public void The_script_hands_the_fragment_to_the_app_only_after_checking_its_shape()
    {
        Assert.Contains("/^[A-Za-z0-9_-]{16,64}$/.test(code)", GoInvitePage.Script);
        Assert.Contains("\"intent://\" + host + \"/go/p#\" + code + \"#Intent;scheme=https;package=\"", GoInvitePage.Script);
        Assert.DoesNotContain("fetch(", GoInvitePage.Script);
        Assert.DoesNotContain("XMLHttpRequest", GoInvitePage.Script);
        Assert.DoesNotContain("document.cookie", GoInvitePage.Script);
        Assert.DoesNotContain("localStorage", GoInvitePage.Script);
    }

    [Fact]
    public void Link_pages_are_never_cached_and_send_no_referrer()
    {
        var http = new DefaultHttpContext();
        StoreRedirectPage.LinkPage(http, "<html></html>");

        Assert.Equal("no-referrer", http.Response.Headers["Referrer-Policy"].ToString());
        Assert.Equal("no-store", http.Response.Headers.CacheControl.ToString());
        Assert.Equal("nosniff", http.Response.Headers["X-Content-Type-Options"].ToString());
        Assert.Contains("default-src 'none'", http.Response.Headers["Content-Security-Policy"].ToString());
    }

    [Fact]
    public void The_outing_page_is_the_same_for_every_id_and_reads_no_database()
    {
        var a = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
        var b = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");
        var page = GoOutingPage.Html(Config(), a);

        Assert.Contains("developerbymistake.tech/go/o/aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa", page);
        Assert.Equal(page.Replace(a.ToString(), b.ToString()), GoOutingPage.Html(Config(), b));
        var src = EdgeSources.Read("RentNearBy.Api", "Pages", "GoInvitePage.cs");
        Assert.DoesNotContain("ApplicationDbContext", src);
        Assert.DoesNotContain("IUnitOfWork", src);
    }

    [Fact]
    public void A_package_name_with_other_characters_is_dropped()
    {
        Assert.Equal("com.rentnearby.rentnearby", GoInvitePage.SafePackage("com.rentnearby.rentnearby"));
        Assert.Equal("", GoInvitePage.SafePackage("com.x\";alert(1)//"));
        Assert.Equal("", GoInvitePage.SafePackage(null));
    }

    [Fact]
    public void Store_urls_are_encoded_into_the_page()
    {
        var html = StoreRedirectPage.Render("https://store.example/?a=1&b=\"><script>", "", "https://developerbymistake.tech/app");
        Assert.DoesNotContain("\"><script>", html);
        Assert.Contains("https://developerbymistake.tech/app", html);
    }
}
