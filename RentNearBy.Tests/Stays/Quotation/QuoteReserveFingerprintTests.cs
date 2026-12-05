using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Models.Owner.Quote;
using RentNearBy.Core.Models.Social;
using RentNearBy.Tests.Data;
using RentNearBy.Tests.Integration;

namespace RentNearBy.Tests.Stays.Quotation;

// Owner issue 8 with a fixed server clock: the same content (fingerprint) of a document downloads free with the same number,
// changed content counts again with the same number, an old app build (no fingerprint) counts every time, and the IST month
// restarts the count on the 1st with no job.
public class QuoteReserveFingerprintTests(TestDatabase db) : IntegrationTestBase(db)
{
    private static readonly DateTime Start = new(2026, 11, 20, 6, 0, 0, DateTimeKind.Utc);
    private static readonly string A = new('a', 64);
    private static readonly string B = new('b', 64);

    private async Task<RentNearBy.Infrastructure.Services.Owner.Quote.QuoteResult<RentNearBy.Core.DTOs.Owner.Quote.QuoteReserveDto>> At(
        QuoteClock clock, Guid user, Guid doc, string? fingerprint = null, short kind = QuoteKinds.QuotationCode)
    {
        await using var c = CreateContext();
        return await QuoteKit.Reserve(c, clock).ReserveAsync(user, doc, kind, default, fingerprint);
    }

    [IntegrationFact]
    public async Task Same_content_is_free_for_good_and_changed_content_counts_with_the_same_number()
    {
        var user = await QuoteKit.ReadyOwnerAsync(CreateContext);
        var clock = new QuoteClock(Start);
        var doc = Guid.NewGuid();
        var first = (await At(clock, user, doc, A)).Value!;
        Assert.Equal((true, 1), (first.Counted, first.Usage.Used));
        Assert.Null(first.FreeUntil);
        Assert.Null(first.FreeLeft);

        for (var i = 0; i < 8; i++)
        {
            clock.Advance(TimeSpan.FromDays(1));
            var free = (await At(clock, user, doc, A)).Value!;
            Assert.Equal((first.Number, false), (free.Number, free.Counted));
            Assert.Equal(first.IssuedAt, free.IssuedAt);
        }

        var changed = (await At(clock, user, doc, B)).Value!;
        Assert.Equal((first.Number, true), (changed.Number, changed.Counted));
        // Only the last downloaded content is free: going back to the earlier one counts again.
        var back = (await At(clock, user, doc, A)).Value!;
        Assert.Equal((first.Number, true), (back.Number, back.Counted));

        await using var c = CreateContext();
        var issue = await c.StayQuoteIssues.SingleAsync(i => i.UserId == user && i.DocumentId == doc);
        Assert.Equal((3, 0, A), ((int)issue.Downloads, (int)issue.FreeUses, issue.Fingerprint));
    }

    [IntegrationFact]
    public async Task Old_app_counts_every_download_and_stores_no_fingerprint()
    {
        var user = await QuoteKit.ReadyOwnerAsync(CreateContext);
        var clock = new QuoteClock(Start);
        var doc = Guid.NewGuid();
        for (var i = 1; i <= 5; i++)
        {
            var r = (await At(clock, user, doc)).Value!;
            Assert.Equal((true, 1, i), (r.Counted, r.Number, r.Usage.Used));
        }
        Assert.Equal(QuoteErrors.MonthLimit, (await At(clock, user, doc)).ErrorType);
        await using var c = CreateContext();
        Assert.Null((await c.StayQuoteIssues.SingleAsync(i => i.UserId == user && i.DocumentId == doc)).Fingerprint);
    }

    // The server cannot know what an old build printed, so its download clears the stored content.
    [IntegrationFact]
    public async Task An_old_app_download_between_two_new_ones_makes_the_next_one_count()
    {
        var user = await QuoteKit.ReadyOwnerAsync(CreateContext);
        var clock = new QuoteClock(Start);
        var doc = Guid.NewGuid();
        Assert.True((await At(clock, user, doc, A)).Value!.Counted);
        Assert.True((await At(clock, user, doc)).Value!.Counted);
        Assert.True((await At(clock, user, doc, A)).Value!.Counted);
        Assert.False((await At(clock, user, doc, A)).Value!.Counted);
    }

    [IntegrationFact]
    public async Task Unchanged_re_download_works_at_the_limit_and_a_change_is_refused_with_nothing_written()
    {
        var user = await QuoteKit.ReadyOwnerAsync(CreateContext);
        var clock = new QuoteClock(Start);
        var doc = Guid.NewGuid();
        await At(clock, user, doc, A);
        for (var i = 0; i < 4; i++) Assert.True((await At(clock, user, Guid.NewGuid(), A)).Ok);
        Assert.Equal(QuoteErrors.MonthLimit, (await At(clock, user, Guid.NewGuid(), A)).ErrorType);

        var free = (await At(clock, user, doc, A)).Value!;
        Assert.Equal((false, 5), (free.Counted, free.Usage.Used));
        Assert.Equal(QuoteErrors.MonthLimit, (await At(clock, user, doc, B)).ErrorType);
        Assert.Equal(QuoteErrors.MonthLimit, (await At(clock, user, doc)).ErrorType);
        await using var c = CreateContext();
        var issue = await c.StayQuoteIssues.SingleAsync(i => i.UserId == user && i.DocumentId == doc);
        Assert.Equal((1, A), ((int)issue.Downloads, issue.Fingerprint));
        Assert.Equal(5, (await c.StayQuoteCounters.SingleAsync(x => x.UserId == user)).Used);
    }

    // IST month: 30 Nov 23:59 IST and 1 Dec 00:00 IST are different months; the count restarts inside the UPDATE.
    [IntegrationFact]
    public async Task Month_rolls_over_at_ist_midnight_on_the_first()
    {
        var user = await QuoteKit.ReadyOwnerAsync(CreateContext);
        var lastMinute = IstTime.IstMidnightUtc(new DateOnly(2026, 12, 1)).AddMinutes(-1);
        var clock = new QuoteClock(lastMinute);
        for (var i = 0; i < 5; i++) await At(clock, user, Guid.NewGuid());
        Assert.Equal(QuoteErrors.MonthLimit, (await At(clock, user, Guid.NewGuid())).ErrorType);

        clock.Set(lastMinute.AddMinutes(1));
        var december = (await At(clock, user, Guid.NewGuid())).Value!;
        Assert.Equal((true, 1), (december.Counted, december.Usage.Used));
        Assert.Equal(SocialMonth.ResetsAtUtc(clock.UtcNow), december.Usage.ResetsAt);
        Assert.Equal(6, december.Number);
        await using var c = CreateContext();
        Assert.Equal(SocialMonth.Key(new DateOnly(2026, 12, 1)), (await c.StayQuoteCounters.SingleAsync(x => x.UserId == user)).MonthKey);
    }

    // M-1: a request that read the clock in the old month and waited on the lock behind a request of the new month counts in the
    // stored (newer) month; the month key never moves backwards and no count is lost at the edge.
    [IntegrationFact]
    public async Task Month_key_never_moves_backwards_at_the_ist_edge()
    {
        var user = await QuoteKit.ReadyOwnerAsync(CreateContext);
        var midnight = IstTime.IstMidnightUtc(new DateOnly(2026, 12, 1));
        var clock = new QuoteClock(midnight.AddSeconds(30));
        Assert.Equal(1, (await At(clock, user, Guid.NewGuid())).Value!.Usage.Used);

        clock.Set(midnight.AddSeconds(-1));
        var late = (await At(clock, user, Guid.NewGuid())).Value!;
        Assert.Equal((true, 2), (late.Counted, late.Usage.Used));

        await using (var c = CreateContext())
        {
            var counter = await c.StayQuoteCounters.AsNoTracking().SingleAsync(x => x.UserId == user);
            Assert.Equal((SocialMonth.Key(new DateOnly(2026, 12, 1)), 2), (counter.MonthKey, (int)counter.Used));
        }
        for (var i = 0; i < 3; i++) Assert.True((await At(clock, user, Guid.NewGuid())).Ok);

        clock.Set(midnight.AddMinutes(1));
        var refused = await At(clock, user, Guid.NewGuid());
        Assert.Equal(QuoteErrors.MonthLimit, refused.ErrorType);
    }
}
