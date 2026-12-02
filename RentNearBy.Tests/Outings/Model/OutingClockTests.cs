using RentNearBy.Core.Models.Outings;

namespace RentNearBy.Tests.Outings.Model;

public class OutingClockTests
{
    private static DateTime Utc(int y, int m, int d, int h = 0, int min = 0) => Dates.Utc(y, m, d, h, min);

    [Fact]
    public void EndsAtExact_IsTheIstMidnightAfterTheLeavingDay()
        => Assert.Equal(Utc(2026, 12, 14, 18, 30), OutingClock.EndsAtExact(new DateOnly(2026, 12, 14)));

    [Fact]
    public void EndsAtRough_IsTheIstMidnightAfterTheWindowEnd()
        => Assert.Equal(Utc(2027, 2, 2, 18, 30), OutingClock.EndsAtRough(new DateOnly(2027, 2, 2)));

    [Fact]
    public void EndsAt_IsUtcKind()
    {
        Assert.Equal(DateTimeKind.Utc, OutingClock.EndsAtExact(new DateOnly(2026, 12, 14)).Kind);
        Assert.Equal(DateTimeKind.Utc, OutingClock.EndsAtEvent(Utc(2026, 12, 7, 12, 30)).Kind);
    }

    [Fact]
    public void Event_At2330Ist_EndsAtTheNextIstMidnight()
    {
        var at = Utc(2026, 12, 7, 18, 0);
        Assert.Equal(new DateOnly(2026, 12, 7), OutingClock.EventDate(at));
        Assert.Equal(Utc(2026, 12, 7, 18, 30), OutingClock.EndsAtEvent(at));
    }

    [Fact]
    public void Event_JustAfterIstMidnight_BelongsToTheNewIstDay()
    {
        var at = Utc(2026, 12, 7, 18, 45);
        Assert.Equal(new DateOnly(2026, 12, 8), OutingClock.EventDate(at));
        Assert.Equal(Utc(2026, 12, 8, 18, 30), OutingClock.EndsAtEvent(at));
    }

    [Fact]
    public void EventDate_ReadsALocalOffsetTimeAsItsUtcInstant()
    {
        var withOffset = new DateTimeOffset(2026, 12, 7, 23, 30, 0, TimeSpan.FromMinutes(330));
        Assert.Equal(new DateOnly(2026, 12, 7), OutingClock.EventDate(withOffset.UtcDateTime));
    }

    [Theory]
    [InlineData(2026, 1, 31, 1, 2026, 2, 28)]
    [InlineData(2028, 1, 31, 1, 2028, 2, 29)]
    [InlineData(2028, 2, 29, 12, 2029, 2, 28)]
    [InlineData(2026, 8, 31, 6, 2027, 2, 28)]
    [InlineData(2026, 12, 2, 2, 2027, 2, 2)]
    public void WindowUntil_AddsCalendarMonths_ClampedToTheMonthEnd(int y, int m, int d, int months, int ey, int em, int ed)
        => Assert.Equal(new DateOnly(ey, em, ed), OutingClock.WindowUntil(new DateOnly(y, m, d), months));

    [Fact]
    public void WindowUntil_FromNow_UsesTheIstDay()
    {
        Assert.Equal(new DateOnly(2026, 2, 28), OutingClock.WindowUntil(Utc(2026, 1, 30, 18, 29), 1));
        Assert.Equal(new DateOnly(2026, 2, 28), OutingClock.WindowUntil(Utc(2026, 1, 30, 18, 30), 1));
        Assert.Equal(new DateOnly(2026, 3, 1), OutingClock.WindowUntil(Utc(2026, 1, 31, 18, 30), 1));
    }

    [Theory]
    [InlineData(0, 0, true)]
    [InlineData(0, 5, true)]
    [InlineData(0, 6, false)]
    [InlineData(-1, 1, false)]
    [InlineData(365, 2, true)]
    [InlineData(366, 2, false)]
    public void ExactRange_StartsTodayOrLater_Within365Days_AtMost5Nights(int startInDays, int nights, bool ok)
    {
        var today = new DateOnly(2026, 12, 2);
        var start = today.AddDays(startInDays);
        Assert.Equal(ok, OutingClock.IsValidExactRange(start, start.AddDays(nights), today));
    }

    [Fact]
    public void ExactRange_EndBeforeStart_IsRefused()
    {
        var today = new DateOnly(2026, 12, 2);
        Assert.False(OutingClock.IsValidExactRange(today.AddDays(3), today.AddDays(2), today));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(6, true)]
    [InlineData(7, false)]
    public void Window_Is1To6Months(int months, bool ok) => Assert.Equal(ok, OutingClock.IsValidWindow(months));

    [Fact]
    public void EventTime_NeedsALeadOf15Minutes_AndStaysInside180Days()
    {
        var now = Utc(2026, 12, 2, 6, 0);
        Assert.False(OutingClock.IsValidEventTime(now.AddMinutes(14), now));
        Assert.True(OutingClock.IsValidEventTime(now.AddMinutes(15), now));
        Assert.True(OutingClock.IsValidEventTime(now.AddDays(180), now));
        Assert.False(OutingClock.IsValidEventTime(now.AddDays(180).AddMinutes(1), now));
        Assert.False(OutingClock.IsValidEventTime(now.AddHours(-1), now));
    }

    [Fact]
    public void Day_LiesInsideTheExactRange_NeverOnARoughPlanOrAnEvent()
    {
        var start = new DateOnly(2026, 12, 12);
        var end = new DateOnly(2026, 12, 14);
        Assert.False(OutingClock.IsValidDay(0, OutingDateModes.Exact, start, end));
        Assert.True(OutingClock.IsValidDay(1, OutingDateModes.Exact, start, end));
        Assert.True(OutingClock.IsValidDay(3, OutingDateModes.Exact, start, end));
        Assert.False(OutingClock.IsValidDay(4, OutingDateModes.Exact, start, end));
        Assert.False(OutingClock.IsValidDay(1, OutingDateModes.Rough, null, null));
        Assert.False(OutingClock.IsValidDay(1, null, start, start));
    }

    [Fact]
    public void Day_NeverGoesAboveSix()
    {
        var start = new DateOnly(2026, 12, 12);
        Assert.True(OutingClock.IsValidDay(6, OutingDateModes.Exact, start, start.AddDays(5)));
        Assert.False(OutingClock.IsValidDay(7, OutingDateModes.Exact, start, start.AddDays(5)));
    }

    [Fact]
    public void Nights_AreEndMinusStart()
    {
        Assert.Equal(0, OutingClock.Nights(new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 12)));
        Assert.Equal(2, OutingClock.Nights(new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 14)));
    }

    [Fact]
    public void Active_NeedsStateA_AndAnEndInTheFuture()
    {
        var now = Utc(2026, 12, 2);
        Assert.True(OutingClock.IsActive(OutingStates.Active, now.AddSeconds(1), now));
        Assert.False(OutingClock.IsActive(OutingStates.Active, now, now));
        Assert.False(OutingClock.IsActive(OutingStates.Completed, now.AddDays(1), now));
        Assert.False(OutingClock.IsActive(OutingStates.Deleted, now.AddDays(1), now));
    }

    [Fact]
    public void Complete_ExactPlanFromItsStartDay_EventAfterItsTime_RoughPlanNever()
    {
        var now = Utc(2026, 12, 12, 0, 0);
        var today = IstTime.TodayIst(now);
        Assert.True(OutingClock.CanComplete(OutingKinds.Plan, OutingDateModes.Exact, today, null, now));
        Assert.False(OutingClock.CanComplete(OutingKinds.Plan, OutingDateModes.Exact, today.AddDays(1), null, now));
        Assert.False(OutingClock.CanComplete(OutingKinds.Plan, OutingDateModes.Rough, null, null, now));
        Assert.True(OutingClock.CanComplete(OutingKinds.Event, null, today, now.AddMinutes(-1), now));
        Assert.False(OutingClock.CanComplete(OutingKinds.Event, null, today, now.AddMinutes(1), now));
    }

    [Fact]
    public void ChatStaysOpen48HoursAfterCompletion()
        => Assert.Equal(Utc(2026, 12, 17, 18, 30), OutingClock.ChatOpenUntil(Utc(2026, 12, 15, 18, 30)));

    [Fact]
    public void InviteCodeLives7Days()
        => Assert.Equal(Utc(2026, 12, 9, 6, 15), OutingClock.InviteCodeExpiresAt(Utc(2026, 12, 2, 6, 15)));

    [Fact]
    public void AvailableAt_IsTheOldestCountedTimePlus24Hours_OnlyAtTheCap()
    {
        var now = Utc(2026, 12, 2, 6, 0);
        var oldest = now.AddHours(-13);
        Assert.Null(OutingClock.AvailableAt(oldest, 1, 2, now));
        Assert.Equal(oldest.AddHours(24), OutingClock.AvailableAt(oldest, 2, 2, now));
        Assert.Null(OutingClock.AvailableAt(now.AddHours(-25), 2, 2, now));
        Assert.Null(OutingClock.AvailableAt(null, 2, 2, now));
    }

    [Theory]
    [InlineData(0, OutingClock.ActiveToday)]
    [InlineData(1, OutingClock.ActiveThisWeek)]
    [InlineData(6, OutingClock.ActiveThisWeek)]
    [InlineData(7, null)]
    public void ActiveLine_IsNeverFinerThanADay(int daysAgo, string? expected)
    {
        var today = new DateOnly(2026, 12, 2);
        Assert.Equal(expected, OutingClock.ActiveLine(today.AddDays(-daysAgo), today));
    }

    [Fact]
    public void ActiveLine_NullWithoutAStamp() => Assert.Null(OutingClock.ActiveLine(null, new DateOnly(2026, 12, 2)));

    [Theory]
    [InlineData(2001, 5, 25)]
    [InlineData(2001, 12, 25)]
    [InlineData(2002, 1, 24)]
    [InlineData(2008, 12, 18)]
    public void Age_IsWholeYearsFromBirthMonthAndYear(int birthYear, int birthMonth, int expected)
        => Assert.Equal(expected, OutingClock.Age(birthYear, birthMonth, new DateOnly(2026, 12, 2)));
}
