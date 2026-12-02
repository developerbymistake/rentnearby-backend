using System.Text.Encodings.Web;
using System.Text.Json;

namespace RentNearBy.Api.Pages;

// The shared Play / App Store hand-off page of /app, /go/{type}/{slug}, /go/p and /go/o/{tripId}. It only ever loads
// when the app is not installed or the App Link is not verified yet; the device check is client-side because
// server-side UA sniffing is unreliable in in-app browsers. Callers differ by og:url and, for the link pages, by script.
public static class StoreRedirectPage
{
    public const string PublicHost = "developerbymistake.tech";

    public const string DefaultScript = """
        (function () {
          var ua = navigator.userAgent || navigator.vendor || "";
          var playStoreUrl = __PLAY_STORE_URL_JS__;
          var appStoreUrl = __APP_STORE_URL_JS__;
          if (/android/i.test(ua) && playStoreUrl) {
            window.location.replace(playStoreUrl);
          } else if (/iPad|iPhone|iPod/.test(ua) && appStoreUrl) {
            window.location.replace(appStoreUrl);
          }
        })();
        """;

    public const string DefaultHint = "If nothing happens automatically, tap the button above.";

    public static string Render(string playStoreUrl, string appStoreUrl, string ogUrl, string? script = null, string? hint = null)
    {
        var appStoreButton = string.IsNullOrEmpty(appStoreUrl)
            ? ""
            : $"""<a class="btn store" href="{HtmlEncoder.Default.Encode(appStoreUrl)}">Download on the App Store</a>""";

        return """
<!DOCTYPE html>
<html lang="en">
<head><meta charset="UTF-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>Bakhli — Plan your trip</title>
<meta name="description" content="Plan trips. Find stays and taxis.">
<meta property="og:title" content="Bakhli — Plan your trip">
<meta property="og:description" content="Plan trips. Find stays and taxis.">
<meta property="og:url" content="__OG_URL__">
<meta property="og:type" content="website">
<meta name="twitter:card" content="summary">
<style>body{font-family:sans-serif;max-width:520px;margin:64px auto;padding:0 24px;color:#1e293b;text-align:center}h1{color:#1e3a8a;margin-bottom:8px}p.tagline{color:#475569;margin-top:0}.card{background:#f1f5f9;border-radius:12px;padding:32px 24px;margin:24px 0}.btn{display:block;background:#1e3a8a;color:white;text-decoration:none;padding:14px 20px;border-radius:8px;font-weight:bold;margin:12px auto;max-width:280px}.btn.store{background:#000}.hint{font-size:13px;color:#64748b;margin-top:16px}</style>
</head>
<body>
<h1>Bakhli</h1>
<p class="tagline">Plan trips. Find stays and taxis.</p>
<div class="card">
<p>Taking you to the app…</p>
<a class="btn" href="__PLAY_STORE_URL__">Get it on Google Play</a>
__APP_STORE_BUTTON__
<p class="hint">__HINT__</p>
</div>
<script>
__SCRIPT__
</script>
</body></html>
"""
            .Replace("__OG_URL__", HtmlEncoder.Default.Encode(ogUrl))
            .Replace("__SCRIPT__", script ?? DefaultScript)
            .Replace("__HINT__", HtmlEncoder.Default.Encode(hint ?? DefaultHint))
            .Replace("__PLAY_STORE_URL_JS__", JsonSerializer.Serialize(playStoreUrl))
            .Replace("__APP_STORE_URL_JS__", JsonSerializer.Serialize(appStoreUrl))
            .Replace("__PLAY_STORE_URL__", HtmlEncoder.Default.Encode(playStoreUrl))
            .Replace("__APP_STORE_BUTTON__", appStoreButton);
    }

    // The link pages are never cached, never send a referrer and run only their own inline script and style.
    public static IResult LinkPage(HttpContext http, string html)
    {
        var headers = http.Response.Headers;
        headers["Referrer-Policy"] = "no-referrer";
        headers.CacheControl = "no-store";
        headers["X-Content-Type-Options"] = "nosniff";
        headers["Content-Security-Policy"] =
            "default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
        return Results.Content(html, "text/html");
    }
}
