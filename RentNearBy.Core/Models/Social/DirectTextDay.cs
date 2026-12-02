namespace RentNearBy.Core.Models.Social;

// The free direct text of a Free traveller: SocialLimits.FreeDirectTextsPerDay per IST calendar day, over all Direct rooms.
public static class DirectTextDay
{
    public const string KeyPrefix = "dmfree:";

    public static DateOnly Of(DateTime nowUtc) => IstTime.TodayIst(nowUtc);

    public static DateTime StartUtc(DateOnly day) => IstTime.IstMidnightUtc(day);

    public static DateTime ResetsAtUtc(DateOnly day) => IstTime.IstMidnightUtc(day.AddDays(1));

    public static string Key(Guid userId, DateOnly day) => $"{KeyPrefix}{userId:N}:{day:yyyyMMdd}";
}
