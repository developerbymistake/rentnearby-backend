using RentNearBy.Core.Models.Outings;

namespace RentNearBy.Core.Models.Social;

// The two PersonLiteDto facts every list row shows beside the name: the activity line ("active today" | "active this week",
// from UserProfiles.LastActiveDate, never finer than an IST day) and the Plus badge (entitled AND ShowPlusBadge; payment OFF
// = nobody is Plus, decided by the caller from IPaymentFeatureReader).
public static class ActiveLines
{
    public static string? Of(DateOnly? lastActiveDate, DateOnly todayIst) => OutingClock.ActiveLine(lastActiveDate, todayIst);

    public static string? Of(DateOnly? lastActiveDate, DateTime nowUtc) => OutingClock.ActiveLine(lastActiveDate, IstTime.TodayIst(nowUtc));

    // SQL: the person holds an entitled Seeker plan row (Free is never a row). userIdExpression is a column or a parameter name.
    public static string PlusEntitledSql(string userIdExpression)
        => "EXISTS (SELECT 1 FROM \"UserPlans\" pl WHERE pl.\"UserId\" = " + userIdExpression
           + $" AND pl.\"FeatureKey\" = '{PlanFeatures.Seeker}' AND pl.\"Status\" = '{UserPlanStatuses.Active}'"
           + " AND (pl.\"EndsAt\" > now() OR pl.\"PlaySubscriptionId\" IS NOT NULL))";

    // SQL: the badge as the person shows it (profile switch AND entitled).
    public static string PlusBadgeSql(string userIdExpression, string profileAlias)
        => $"(COALESCE({profileAlias}.\"ShowPlusBadge\", FALSE) AND {PlusEntitledSql(userIdExpression)})";

    public static bool Badge(bool paymentOn, bool badgeInSql) => paymentOn && badgeInSql;
}
