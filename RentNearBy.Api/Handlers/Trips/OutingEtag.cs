using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Net.Http.Headers;

namespace RentNearBy.Api.Handlers.Trips;

// Weak ETags of the feed first page, My Trips and the outing page: W/"<16 hex of SHA-256 over the parts>". A part is any
// value; null and the culture never change the tag. The response stays private and must be revalidated (no-cache).
public static class OutingEtag
{
    private const char Separator = '\u001f';

    public static string For(params object?[] parts)
    {
        var text = new StringBuilder();
        foreach (var part in parts)
        {
            text.Append(part switch
            {
                null => "~",
                DateTime d => d.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture),
                IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                _ => part.ToString(),
            });
            text.Append(Separator);
        }
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()));
        return "W/\"" + Convert.ToHexString(hash, 0, 8).ToLowerInvariant() + "\"";
    }

    // True = the client already holds this version (If-None-Match lists it, weak comparison, or "*").
    public static bool Matches(HttpRequest request, string etag)
    {
        var header = request.Headers.IfNoneMatch;
        if (header.Count == 0) return false;
        if (!EntityTagHeaderValue.TryParseList(header, out var tags)) return false;
        var mine = EntityTagHeaderValue.Parse(etag);
        return tags.Any(t => t.Equals(EntityTagHeaderValue.Any) || t.Compare(mine, useStrongComparison: false));
    }

    // Sets ETag + Cache-Control; true = answer 304 with no body.
    public static bool Apply(HttpContext http, string etag)
    {
        http.Response.Headers.ETag = etag;
        http.Response.Headers.CacheControl = "private, no-cache";
        return Matches(http.Request, etag);
    }
}
