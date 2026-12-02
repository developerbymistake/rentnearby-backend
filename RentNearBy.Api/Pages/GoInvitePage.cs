using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using RentNearBy.Api.Handlers.Social;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models.Outings;

namespace RentNearBy.Api.Pages;

// GET /go/p: the ONE page behind every invite link https://<host>/go/p#<code>. The code lives only in the URL
// fragment, which a browser never sends: this route has no parameter, reads no query, and its answer is the same
// bytes for every caller. The script reads location.hash on the device and hands the full link to the installed app;
// the store link carries no code (after an install the person taps the invite link again).
public static class GoInvitePage
{
    public const string Route = "/go/p";
    public const string Hint = "After installing the app, tap your invite link again.";

    public const string Script = """
        (function () {
          var ua = navigator.userAgent || navigator.vendor || "";
          var playStoreUrl = __PLAY_STORE_URL_JS__;
          var appStoreUrl = __APP_STORE_URL_JS__;
          var host = __HOST_JS__;
          var pkg = __PACKAGE_JS__;
          var code = (window.location.hash || "").slice(1);
          var valid = /^[A-Za-z0-9_-]{16,64}$/.test(code);
          if (/android/i.test(ua)) {
            if (valid && pkg) {
              var fallback = playStoreUrl ? ";S.browser_fallback_url=" + encodeURIComponent(playStoreUrl) : "";
              window.location.replace("intent://" + host + "/go/p#" + code + "#Intent;scheme=https;package=" + pkg + fallback + ";end");
            } else if (playStoreUrl) {
              window.location.replace(playStoreUrl);
            }
          } else if (/iPad|iPhone|iPod/.test(ua) && appStoreUrl) {
            window.location.replace(appStoreUrl);
          }
        })();
        """;

    public static string Html(IConfiguration configuration)
    {
        var playStoreUrl = configuration["AppLinks:PlayStoreUrl"] ?? "";
        var appStoreUrl = configuration["AppLinks:AppStoreUrl"] ?? "";
        var script = Script
            .Replace("__HOST_JS__", JsonSerializer.Serialize(StoreRedirectPage.PublicHost))
            .Replace("__PACKAGE_JS__", JsonSerializer.Serialize(SafePackage(configuration["AppLinks:PackageName"])));
        return StoreRedirectPage.Render(playStoreUrl, appStoreUrl, $"https://{StoreRedirectPage.PublicHost}{Route}", script, Hint);
    }

    public static async Task<IResult> Get(HttpContext http, IConfiguration configuration, [FromServices] IRateLimitService limiter)
    {
        if (await SocialHttp.IpLimitAsync(limiter, http, OutingRateLimits.LinkPageIp) is { } denied) return denied;
        return StoreRedirectPage.LinkPage(http, Html(configuration));
    }

    // An Android package name is letters, digits, dots and underscores; anything else is dropped (no app hand-off).
    public static string SafePackage(string? packageName)
        => !string.IsNullOrEmpty(packageName) && packageName.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_') ? packageName : "";
}

// GET /go/o/{tripId}: the share link of an outing. The page is the same for every id (no database read, so it is no
// oracle for "does this outing exist"); whether the caller may see the outing is decided inside the app by the
// outing page route (IOutingAccess), which answers 404 for a private, friends-only, blocked, hidden or deleted one.
public static class GoOutingPage
{
    public const string Route = "/go/o/{tripId:guid}";

    public const string Script = """
        (function () {
          var ua = navigator.userAgent || navigator.vendor || "";
          var playStoreUrl = __PLAY_STORE_URL_JS__;
          var appStoreUrl = __APP_STORE_URL_JS__;
          var pkg = __PACKAGE_JS__;
          var link = __LINK_JS__;
          if (/android/i.test(ua)) {
            if (pkg) {
              var fallback = playStoreUrl ? ";S.browser_fallback_url=" + encodeURIComponent(playStoreUrl) : "";
              window.location.replace("intent://" + link + "#Intent;scheme=https;package=" + pkg + fallback + ";end");
            } else if (playStoreUrl) {
              window.location.replace(playStoreUrl);
            }
          } else if (/iPad|iPhone|iPod/.test(ua) && appStoreUrl) {
            window.location.replace(appStoreUrl);
          }
        })();
        """;

    public static string Path(Guid tripId) => $"/go/o/{tripId:D}";

    public static string Html(IConfiguration configuration, Guid tripId)
    {
        var playStoreUrl = configuration["AppLinks:PlayStoreUrl"] ?? "";
        var appStoreUrl = configuration["AppLinks:AppStoreUrl"] ?? "";
        // Deferred deep link: the first launch after an install can land on the same outing (same shape as the listing links).
        var referrer = $"type=o&slug={tripId:D}";
        var playWithReferrer = string.IsNullOrEmpty(playStoreUrl)
            ? playStoreUrl
            : $"{playStoreUrl}{(playStoreUrl.Contains('?') ? "&" : "?")}referrer={Uri.EscapeDataString(referrer)}";
        var link = StoreRedirectPage.PublicHost + Path(tripId);
        var script = Script
            .Replace("__PACKAGE_JS__", JsonSerializer.Serialize(GoInvitePage.SafePackage(configuration["AppLinks:PackageName"])))
            .Replace("__LINK_JS__", JsonSerializer.Serialize(link));
        return StoreRedirectPage.Render(playWithReferrer, appStoreUrl, "https://" + link, script);
    }

    public static async Task<IResult> Get(Guid tripId, HttpContext http, IConfiguration configuration, [FromServices] IRateLimitService limiter)
    {
        if (await SocialHttp.IpLimitAsync(limiter, http, OutingRateLimits.LinkPageIp) is { } denied) return denied;
        return StoreRedirectPage.LinkPage(http, Html(configuration, tripId));
    }
}

public static class GoPages
{
    public static IEndpointRouteBuilder MapGoPages(this IEndpointRouteBuilder app)
    {
        app.MapGet(GoInvitePage.Route, GoInvitePage.Get).AllowAnonymous().ExcludeFromDescription();
        app.MapGet(GoOutingPage.Route, GoOutingPage.Get).AllowAnonymous().ExcludeFromDescription();
        return app;
    }
}
