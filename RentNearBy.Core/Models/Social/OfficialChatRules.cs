using RentNearBy.Core.Models.Buddy;

namespace RentNearBy.Core.Models.Social;

public static class OfficialChatRules
{
    public const int BodyMax = SocialLimits.ChatTextMax;
    public const int PageDefault = 30;
    public const int PageMax = 50;
    public const int AdminPageDefault = 20;
    public const int AdminPageMax = 50;
    public const int UnreadCap = 100;
    public const int SendsPerHour = 5;

    public const string HubEvent = "OfficialChat";
    public const string HubGroup = "official_chat";

    public const string PushTitle = "Bakhli";
    public const string PushBody = "You have a new message from Bakhli.";
    public const string PushRoute = "/official-chat";

    public const string DefaultWelcome =
        "Welcome to Bakhli!\n\nPlan trips with friends, join events near you and meet fellow travellers.\n\nNews and tips from the team will show up here.";

    public static BuddyRateLimit AdminSend(Guid adminId) => new($"admin:officialchat:{adminId}", SendsPerHour, TimeSpan.FromHours(1));

    public static BuddyRateLimit AdminDelete(Guid adminId) => new($"admin:officialchat:delete:{adminId}", 30, TimeSpan.FromHours(1));

    public static BuddyRateLimit AdminWelcomeEdit(Guid adminId) => new($"admin:officialchat:welcome:{adminId}", 10, TimeSpan.FromHours(1));

    // A control character other than a line break or tab (NUL fails the Postgres insert) refuses the body up front.
    public static string? CleanBody(string? body)
    {
        var t = (body ?? string.Empty).Trim();
        if (t.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'))) return null;
        return t.Length is >= 1 and <= BodyMax ? t : null;
    }

    public static bool TryCleanLink(string? link, out string? clean)
    {
        clean = null;
        var t = (link ?? string.Empty).Trim();
        if (t.Length == 0) return true;
        if (t.Length > SocialLimits.OfficialChatLinkMax || t.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))) return false;
        if (!Uri.TryCreate(t, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(uri.Host)
            || !string.IsNullOrEmpty(uri.UserInfo))
            return false;
        clean = t;
        return true;
    }

    public static int ClampPage(int? limit, int def, int max) => limit is null ? def : Math.Clamp(limit.Value, 1, max);
}
