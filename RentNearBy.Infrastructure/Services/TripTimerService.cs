using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Entities.Buddy;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Repositories;

namespace RentNearBy.Infrastructure.Services;

// Every 5 min (first pass at startup), one scope per pass, one transaction per row:
//   1. Pending offers past ValidUntil -> Expired; the enquiry goes back to Asked (or Expired when its own window is over); push to both sides (offerexp:{offerId}:t|o).
//      A change request or revised price on a booking that runs out tells both sides too (TripLapsePushes, row + push in the same transaction).
//   2. Unconfirmed enquiries past ExpiresAt or whose check-in day has passed -> Expired, silently (the one final push is the morning reminder run);
//      the shortlist row of that listing closes as NoReply so it joins the "No reply" list. A stay ask that ends while the guest's price
//      proposal waits also tells the host.
//   3. IsUrgent refresh for open rows whose check-in is now within 72 h.
//   4. Purges: push logs after 90 days, trip-less enquiries after 180 days, published outbox rows after 3 days,
//      closed shortlist rows after 30 days, reminder runs after 30 days.
//   7. Taxi FareSent leads past ExpiresAt -> Expired, silently.
//   8. Shortlist items past ClosesAt (72 h) -> Closed/NoReply, silently; the morning run sends the one final push.
//   9. Date reminders of exact plans and of events: 3 days before (d3, 48 h window) and the start day (d0, until that day ends), to
//      the owner (unless muted) and the Joined members; claimed once per trip and date (TripPushLog).
// Pass 9 reads keyset pages of only un-done work (key not logged) until exhausted.
//  10. Heads up (TripHeadsUpRunner), 09:00-12:00 IST: 15 days before (owner d15, members d15m) and 7 days before (owner d7, only
//      what is still missing). The 3 day owner body of pass 9 names what is missing too.
//  12. Stay nudges (TripStayNudgeRunner): Quiet and ended pushes to the traveller, host ladder; held 22:00-07:00 IST.
// Order: 1, 2, 12, 7, 8, 9, 10, 3, 4. Skipped while the trip bookings setting is off.
// Outing completion sweep (NOT behind the bookings setting): every 10 min and once after 00:05 IST, active outings whose
// EndsAt passed become Completed in batches of 200 (ix_trips_active_ends), Waiting requests close set-based; it never touches
// a lock (locks are sticky). Under a job-pool advisory lock.
public class TripTimerService(
    IServiceScopeFactory scopeFactory, ITripExecutionFeatureReader reader, ILogger<TripTimerService> logger,
    WorkerHeartbeats? heartbeats = null)
    : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    private const int Batch = 200, ShortlistCloseBatch = 2000;
    private bool _loggedDisabled;
    private DateOnly _lastDailyStamp;
    private DateTime _lastSweepAt = DateTime.MinValue;
    private DateOnly _lastMidnightSweep;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            do
            {
                await TickAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    internal async Task TickAsync(CancellationToken ct)
    {
        try
        {
            await RunOnceAsync(ct);
        }
        catch (Exception ex) when (TripTimerLoop.IsFailure(ex, ct))
        {
            logger.LogError(TripTimerLoop.PassFailed, ex, "Trip timer tick failed");
        }
        heartbeats?.Beat(WorkerNames.TripTimer);
    }

    private async Task RunOnceAsync(CancellationToken ct)
    {
        try
        {
            await CompletionSweepIfDueAsync(ct);
        }
        catch (Exception ex) when (TripTimerLoop.IsFailure(ex, ct))
        {
            logger.LogError(TripTimerLoop.PassFailed, ex, "Trip timer: pass {Pass} failed", "completion");
        }

        if (!await reader.IsEnabledAsync())
        {
            if (!_loggedDisabled) logger.LogInformation("Trip timer: trip execution is disabled, passes skipped");
            _loggedDisabled = true;
            return;
        }
        _loggedDisabled = false;

        var c = await TripTimerLoop.RunPassesAsync(
        [
            ("offers", OfferExpiryPassAsync),
            ("enquiries", EnquiryExpiryPassAsync),
            ("nudges", StayNudgePassAsync),
            ("leads", FareSentExpiryPassAsync),
            ("closed", ShortlistClosePassAsync),
            ("bookedsilence", BookedSilencePassAsync),
            ("dates", DateReminderPassAsync),
            ("heads", HeadsUpPassAsync),
            ("urgent", (sp, _) => UrgentPassAsync(sp)),
            ("purged", DailyStampIfDueAsync),
        ], scopeFactory, logger, ct);
        var (offers, enquiries, nudges, leads, closed) = (c[0], c[1], c[2], c[3], c[4]);
        var (bookedSilence, dates, heads, urgent, purged) = (c[5], c[6], c[7], c[8], c[9]);
        if (c.Sum() > 0)
            logger.LogInformation(
                "Trip timer: offers={Offers} enquiries={Enquiries} nudges={Nudges} urgent={Urgent} purged={Purged} leads={Leads} closed={Closed} bookedsilence={BookedSilence} dates={Dates} heads={Heads}",
                offers, enquiries, nudges, urgent, purged, leads, closed, bookedSilence, dates, heads);
    }

    // Every 10 min, and once on the first tick after 00:05 IST (the midnight cliff of the IST day ends).
    private async Task CompletionSweepIfDueAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var today = IstTime.TodayIst(now);
        var midnight = _lastMidnightSweep != today && IstTime.TimeOfDayIst(now) >= OutingCompletionSweep.MidnightRunAfter;
        if (!midnight && now - _lastSweepAt < OutingCompletionSweep.Every) return;
        using var scope = scopeFactory.CreateScope();
        var completed = await OutingCompletionSweep.RunAsync(scope.ServiceProvider, logger, ct);
        _lastSweepAt = now;
        if (midnight) _lastMidnightSweep = today;
        if (completed > 0) logger.LogInformation("Trip timer: completed={Completed}", completed);
    }

    // Once per IST day; a failed run leaves the stamp so the next tick retries.
    private async Task<int> DailyStampIfDueAsync(IServiceProvider sp, CancellationToken ct)
    {
        var today = TripExecutionRules.TodayIst(DateTime.UtcNow);
        if (_lastDailyStamp == today) return 0;
        var purged = await DailyFinalStampPassAsync(sp, DateTime.UtcNow);
        _lastDailyStamp = today;
        return purged;
    }

    private async Task<int> OfferExpiryPassAsync(IServiceProvider sp, CancellationToken ct)
    {
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var unitOfWork = sp.GetRequiredService<IUnitOfWork>();
        var chat = sp.GetRequiredService<ITripChatService>();
        var notifier = sp.GetRequiredService<ITripNotifier>();
        var outbox = sp.GetService<IOutboxWriter>();
        var now = DateTime.UtcNow;
        var due = await unitOfWork.TripOffers.GetExpiredPendingAsync(now, Batch);
        var done = 0;

        foreach (var row in due)
        {
            if (ct.IsCancellationRequested) break;
            var posts = new List<TripChatPost>();
            TripEnquiry? lapsed = null;
            List<TripPendingPush> pushes = [];
            var told = 0;
            await unitOfWork.BeginTransactionAsync();
            try
            {
                var offer = await db.TripOffers.FirstOrDefaultAsync(o => o.Id == row.Id, ct);
                if (offer == null || offer.Status != TripOfferStatuses.Pending || offer.ValidUntil > now)
                {
                    await unitOfWork.RollbackTransactionAsync();
                    continue;
                }
                offer.Status = TripOfferStatuses.Expired;
                offer.RespondedAt = now;
                if (offer.MessageId is { } messageId && await chat.RewriteStatusAsync(messageId, TripCardStatuses.Expired) is { } post)
                    posts.Add(post);
                await db.SaveChangesAsync(ct);

                var enquiry = await db.TripEnquiries.AsNoTracking().FirstOrDefaultAsync(e => e.Id == offer.TripEnquiryId, ct);
                if (enquiry != null && enquiry.Status == TripEnquiryStatuses.Offered)
                {
                    var next = enquiry.ExpiresAt > now ? TripEnquiryStatuses.Asked : TripEnquiryStatuses.Expired;
                    var moved = await unitOfWork.TripEnquiries.TryTransitionAsync(enquiry.Id, [TripEnquiryStatuses.Offered], next, null, now);
                    await TripEnquiryOps.PostSystemAsync(db, chat, enquiry, offer.SenderUserId, TripSystemLines.OfferExpired, posts);
                    if (moved > 0)
                    {
                        enquiry.Status = next;
                        enquiry.UpdatedAt = now;
                        lapsed = enquiry;
                    }
                }
                // A change request or a revised price sits on a booking: the booking stays, both sides are told it ran out.
                else if (enquiry is { Kind: TripEnquiryKinds.Stay, Status: TripEnquiryStatuses.ConfirmedByBoth }
                         && offer.Kind is TripOfferKinds.ChangeRequest or TripOfferKinds.Revised)
                {
                    told = await TripLapsePushes.WriteBookingAsync(db, unitOfWork.TripEnquiries, enquiry, offer.Kind, offer.Id, now, ct);
                }

                if (lapsed != null)
                {
                    pushes = OfferExpiryPushes(lapsed, row.Id);
                    if (outbox != null && TripQuietHours.IsNight(now))
                    {
                        await TripPushSender.HoldAsync(pushes, db, outbox, unitOfWork.TripEnquiries, TripQuietHours.NextMorningUtc(now));
                        pushes = [];
                    }
                }

                await unitOfWork.CommitTransactionAsync();
                done++;
                if (told > 0) sp.GetService<IOutboxSignal>()?.Wake();
            }
            catch (DbUpdateConcurrencyException)
            {
                await unitOfWork.RollbackTransactionAsync();
                posts.Clear();
                pushes = [];
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await unitOfWork.RollbackTransactionAsync();
                posts.Clear();
                pushes = [];
                logger.LogError(ex, "Trip timer: offer expiry failed for {OfferId}", row.Id);
            }
            finally
            {
                db.ChangeTracker.Clear();
            }
            await chat.AfterCommitAsync(posts);
            if (pushes.Count > 0) await TripPushSender.SendAsync(pushes, unitOfWork.TripEnquiries, notifier, logger);
        }
        return done;
    }

    // A stay ask that ends here gets the single end-of-ask push from the reminder pass.
    private static List<TripPendingPush> OfferExpiryPushes(TripEnquiry lapsed, Guid offerId)
    {
        var pushes = new List<TripPendingPush>();
        if (!(lapsed.Kind == TripEnquiryKinds.Stay && lapsed.Status == TripEnquiryStatuses.Expired))
            pushes.Add(new(lapsed, lapsed.TravellerUserId, TripNotifications.TripOfferExpired, DedupeKey: $"offerexp:{offerId}:t"));
        pushes.Add(new(lapsed, lapsed.OwnerUserId, TripNotifications.TripOfferLapsed, DedupeKey: $"offerexp:{offerId}:o"));
        return pushes;
    }

    private async Task<int> EnquiryExpiryPassAsync(IServiceProvider sp, CancellationToken ct)
    {
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var unitOfWork = sp.GetRequiredService<IUnitOfWork>();
        var chat = sp.GetRequiredService<ITripChatService>();
        var now = DateTime.UtcNow;
        var today = TripExecutionRules.TodayIst(now);
        var due = await unitOfWork.TripEnquiries.GetExpiredUnconfirmedAsync(now, today, Batch);
        var done = 0;

        foreach (var row in due)
        {
            if (ct.IsCancellationRequested) break;
            var posts = new List<TripChatPost>();
            var told = 0;
            await unitOfWork.BeginTransactionAsync();
            try
            {
                var rows = await unitOfWork.TripEnquiries.TryTransitionAsync(
                    row.Id, TripEnquiryStatuses.Unconfirmed, TripEnquiryStatuses.Expired, null, now);
                if (rows == 0)
                {
                    await unitOfWork.RollbackTransactionAsync();
                    continue;
                }
                // Read before the offer is closed: the guest's price proposal the host never answered.
                Guid? counterId = row is { Kind: TripEnquiryKinds.Stay, Status: TripEnquiryStatuses.Countered }
                    ? await db.TripOffers.AsNoTracking()
                        .Where(o => o.TripEnquiryId == row.Id && o.Kind == TripOfferKinds.Counter && o.Status == TripOfferStatuses.Pending)
                        .Select(o => (Guid?)o.Id).FirstOrDefaultAsync(ct)
                    : null;
                await TripEnquiryOps.CloseOpenOfferAsync(db, chat, row, TripOfferStatuses.Expired, TripCardStatuses.Expired, posts, now);
                await TripEnquiryOps.PostSystemAsync(db, chat, row, row.OwnerUserId, TripSystemLines.Expired, posts);
                await db.SaveChangesAsync(ct);
                row.Status = TripEnquiryStatuses.Expired;
                row.UpdatedAt = now;
                await JourneyLegSync.SyncAsync(db, row, now);
                await CloseShortlistOfAsync(db, row, now, ct);
                if (counterId is { } counter)
                    told = await TripLapsePushes.WriteCounterAsync(db, unitOfWork.TripEnquiries, row, counter, now, ct);
                await unitOfWork.CommitTransactionAsync();
                done++;
                if (told > 0) sp.GetService<IOutboxSignal>()?.Wake();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await unitOfWork.RollbackTransactionAsync();
                posts.Clear();
                logger.LogError(ex, "Trip timer: enquiry expiry failed for {EnquiryId}", row.Id);
            }
            finally
            {
                db.ChangeTracker.Clear();
            }

            await chat.AfterCommitAsync(posts);
        }
        return done;
    }

    private async Task<int> FareSentExpiryPassAsync(IServiceProvider sp, CancellationToken ct)
    {
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var unitOfWork = sp.GetRequiredService<IUnitOfWork>();
        var now = DateTime.UtcNow;
        var due = await unitOfWork.TripEnquiries.GetExpiredFareSentAsync(now, Batch);
        var done = 0;

        foreach (var row in due)
        {
            if (ct.IsCancellationRequested) break;
            await unitOfWork.BeginTransactionAsync();
            try
            {
                var rows = await unitOfWork.TripEnquiries.TryTransitionAsync(
                    row.Id, [TripEnquiryStatuses.FareSent], TripEnquiryStatuses.Expired, null, now);
                if (rows == 0)
                {
                    await unitOfWork.RollbackTransactionAsync();
                    continue;
                }
                row.Status = TripEnquiryStatuses.Expired;
                row.UpdatedAt = now;
                await JourneyLegSync.SyncAsync(db, row, now);
                await unitOfWork.CommitTransactionAsync();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await unitOfWork.RollbackTransactionAsync();
                logger.LogError(ex, "Trip timer: lead expiry failed for {EnquiryId}", row.Id);
                continue;
            }

            done++;
        }
        return done;
    }

    // Exact and silent: items whose 72 h clock ended become Closed/NoReply (status only; the morning run sends the one final push).
    // Batched by id with SKIP LOCKED, so any number of instances can run it.
    private async Task<int> ShortlistClosePassAsync(IServiceProvider sp, CancellationToken ct)
    {
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var now = DateTime.UtcNow;
        var done = 0;
        // A step that already has a confirmed or booked enquiry is settled, not unanswered: it ends as Booked, never NoReply.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "TripShortlistItems" s SET "State" = 'Booked', "ClosedReason" = 'Booked', "ClosedAt" = {now}
            WHERE s."State" IN ('Active', 'Sent') AND s."ClosesAt" <= {now}
              AND EXISTS (SELECT 1 FROM "TripEnquiries" c WHERE c."TripId" = s."TripId" AND c."StepKey" = s."StepKey"
                          AND c."Status" IN ('ConfirmedByBoth', 'BookedByTraveller'))
            """, ct);
        while (!ct.IsCancellationRequested)
        {
            var rows = await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "TripShortlistItems" SET "State" = 'Closed', "ClosedReason" = 'NoReply', "ClosedAt" = {now}
                WHERE "Id" IN (SELECT "Id" FROM "TripShortlistItems" WHERE "State" = 'Active' AND "ClosesAt" <= {now}
                               ORDER BY "ClosesAt" LIMIT {ShortlistCloseBatch} FOR UPDATE SKIP LOCKED)
                """, ct);
            done += rows;
            if (rows < ShortlistCloseBatch) break;
        }
        return done;
    }

    // The enquiry that expired closes its shortlist row too (State Sent -> Closed/NoReply), so it leaves the active shortlist.
    private static Task<int> CloseShortlistOfAsync(ApplicationDbContext db, TripEnquiry e, DateTime now, CancellationToken ct)
        => e.TripId is { } tripId && e.StepKey is { } step
            ? db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "TripShortlistItems" SET "State" = 'Closed', "ClosedReason" = 'NoReply', "ClosedAt" = {now}
                WHERE "TripId" = {tripId} AND "StepKey" = {step} AND "ListingId" = {e.ListingId} AND "State" IN ('Active', 'Sent')
                  AND NOT EXISTS (SELECT 1 FROM "TripEnquiries" c WHERE c."TripId" = {tripId} AND c."StepKey" = {step}
                                  AND c."Status" IN ('ConfirmedByBoth', 'BookedByTraveller'))
                """, ct)
            : Task.FromResult(0);

    // Stay Quiet / ended / host nudge pushes (TripStayNudgeRunner), held during IST quiet hours.
    private async Task<int> StayNudgePassAsync(IServiceProvider sp, CancellationToken ct)
    {
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var unitOfWork = sp.GetRequiredService<IUnitOfWork>();
        var notifier = sp.GetRequiredService<ITripNotifier>();
        return await TripStayNudgeRunner.RunAsync(db, unitOfWork.TripEnquiries, unitOfWork.TripPushLogs, notifier, DateTime.UtcNow, Batch, logger, ct);
    }

    private async Task<int> BookedSilencePassAsync(IServiceProvider sp, CancellationToken ct)
    {
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var unitOfWork = sp.GetRequiredService<IUnitOfWork>();
        var notifier = sp.GetRequiredService<ITripNotifier>();
        return await TripLeadSilence.RemindBookedAsync(db, unitOfWork.TripEnquiries, notifier, DateTime.UtcNow, Batch, logger, ct);
    }

    private Task<int> HeadsUpPassAsync(IServiceProvider sp, CancellationToken ct)
    {
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var unitOfWork = sp.GetRequiredService<IUnitOfWork>();
        var notifier = sp.GetRequiredService<ITripNotifier>();
        return TripHeadsUpRunner.RunAsync(db, unitOfWork, notifier, sp.GetService<IOutboxSignal>(), DateTime.UtcNow, Batch, logger, ct);
    }

    private async Task<int> DateReminderPassAsync(IServiceProvider sp, CancellationToken ct)
    {
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var unitOfWork = sp.GetRequiredService<IUnitOfWork>();
        var notifier = sp.GetRequiredService<ITripNotifier>();
        var now = DateTime.UtcNow;
        var today = TripExecutionRules.TodayIst(now);
        var startsIn = TripReminderRules.StartsInOpenDates(now);
        var startsToday = TripReminderRules.TodayOpenDates(now);
        var signal = sp.GetService<IOutboxSignal>();
        var done = 0;
        Guid? after = null;
        do
        {
            if (ct.IsCancellationRequested) break;
            var (trips, next) = await unitOfWork.Trips.GetDateReminderCandidatesAsync(startsIn, startsToday, after, Batch);
            after = next;
            done += await DateReminderPageAsync(trips, today, now, db, unitOfWork, notifier, signal, ct);
        }
        while (after != null);
        return done;
    }

    // The owner (unless he muted the plan) and the Joined members; the push names no title, city or date of the plan (push copy rule).
    private async Task<int> DateReminderPageAsync(
        IReadOnlyList<Trip> trips, DateOnly today, DateTime now, ApplicationDbContext db, IUnitOfWork unitOfWork,
        ITripNotifier notifier, IOutboxSignal? signal, CancellationToken ct)
    {
        if (trips.Count == 0) return 0;
        ILookup<Guid, TripEnquiry> enquiries;
        Dictionary<Guid, TripTaxiRequestSummary> taxis;
        try
        {
            enquiries = (await unitOfWork.TripEnquiries.GetByTripsAsync(trips.Select(t => t.Id).ToList()))
                .Where(e => e.TripId != null).ToLookup(e => e.TripId!.Value);
            taxis = await TripTaxiRequestReads.ReadManyAsync(db, trips, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Trip timer: date reminder page load failed for {Count} trips", trips.Count);
            return 0;
        }
        var done = 0;
        foreach (var trip in trips)
        {
            if (ct.IsCancellationRequested) break;
            if (trip.OwnerUserId is not { } owner || trip.StartDate is not { } start) continue;
            var kind = trip.Kind;
            try
            {
                if (TripReminderRules.StartsInOpen(start, now) && TripReminderRules.DaysLeft(start, today) > 0)
                {
                    var days = TripReminderRules.DaysLeft(start, today);
                    var title = ReminderTitleOf(kind);
                    done += await SendDateReminderAsync(db, unitOfWork, notifier, signal, trip.Id,
                        TripReminderRules.StartsInKey(trip.Id, start), TripReminderRules.StartsInMembersKey(trip.Id, start),
                        () => TripReminderNotifications.StartsIn(
                            owner, trip.Id, title, days, OwnerStartsInBody(kind, owner, enquiries[trip.Id], taxis.GetValueOrDefault(trip.Id))),
                        member => TripReminderNotifications.StartsIn(
                            member, trip.Id, title, days, TripReminderNotifications.MemberStartsInBody(kind)),
                        now, ct);
                }

                if (TripReminderRules.TodayOpen(start, now))
                {
                    var title = TripReminderNotifications.TodayTitleOf(kind);
                    done += await SendDateReminderAsync(db, unitOfWork, notifier, signal, trip.Id,
                        TripReminderRules.TodayKey(trip.Id, start), TripReminderRules.TodayMembersKey(trip.Id, start),
                        () => TripReminderNotifications.StartsToday(
                            owner, trip.Id, TripReminderRules.TodayBody(enquiries[trip.Id].ToList(), start)
                                + (kind == OutingKinds.Event ? string.Empty : TripReminderNotifications.TodayExpensesLine), title),
                        member => TripReminderNotifications.StartsToday(
                            member, trip.Id, TripReminderNotifications.MemberTodayBody(kind), title),
                        now, ct);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Trip timer: date reminder failed for {TripId}", trip.Id);
            }
            finally
            {
                db.ChangeTracker.Clear();
            }
        }
        return done;
    }

    // One transaction per trip and date: two claims (TripPushLog), the owner's (never while muted) and the members' (at most the
    // seat limit), each inbox row with its push. A restart finds the claims and writes nothing. A completed, locked or hidden
    // plan gets none. A muted owner is not claimed, so unmuting inside the window still reminds him, and him only.
    // Nobody to tell: the transaction rolls back, claims included.
    internal static async Task<int> SendDateReminderAsync(
        ApplicationDbContext db, IUnitOfWork unitOfWork, ITripNotifier notifier, IOutboxSignal? signal, Guid tripId,
        string ownerKey, string membersKey,
        Func<NotificationEvent> ownerRow, Func<Guid, NotificationEvent> memberRow, DateTime now, CancellationToken ct)
    {
        var rows = new List<NotificationEvent>();
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            var facts = await db.Trips.AsNoTracking()
                .Where(t => t.Id == tripId && t.State == OutingStates.Active && t.LockedAt == null && t.HiddenByAdminAt == null)
                .Select(t => new { t.MutedAt })
                .FirstOrDefaultAsync(ct);
            if (facts is null) return 0;
            var owner = ownerRow();
            Task<bool> Claim(string key) => unitOfWork.TripPushLogs.TryInsertAsync(new TripPushLog
            {
                Id = Guid.NewGuid(), TripId = tripId, DedupeKey = key, Kind = owner.Type, SentAt = now,
            });

            var members = await db.Set<TripMember>().AsNoTracking()
                .Where(m => m.TripId == tripId && m.Status == TripMemberStatuses.Joined)
                .Select(m => m.UserId)
                .ToListAsync(ct);

            // Mute silences the owner only.
            if (facts.MutedAt == null && await Claim(ownerKey)) rows.Add(owner);
            // An unmuted run also closes the members' key when nobody has joined yet, as the one claim did before.
            if ((facts.MutedAt == null || members.Count > 0) && await Claim(membersKey)) rows.AddRange(members.Select(memberRow));
            if (rows.Count == 0) return 0;
            foreach (var row in rows) InboxPush.Stage(db, row, now);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        signal?.Wake();
        await notifier.PublishLiveAsync(rows);
        return rows.Count;
    }

    private const string ReminderTitle = "Your plan";
    private const string EventReminderTitle = "Your event";
    private const string RideReminderTitle = "Your ride";
    private const string StartsInBody = "Check your taxi and stay.";
    private const string EventStartsInBody = "Check your taxi.";
    private const string RideStartsInBody = "Check your stay.";

    internal static string ReminderTitleOf(string kind) => kind switch
    {
        OutingKinds.Event => EventReminderTitle,
        OutingKinds.Ride => RideReminderTitle,
        _ => ReminderTitle,
    };

    internal static string OwnerStartsInBody(
        bool eventKind, Guid owner, IEnumerable<TripEnquiry> enquiries, TripTaxiRequestSummary? request)
        => OwnerStartsInBody(eventKind ? OutingKinds.Event : OutingKinds.Plan, owner, enquiries, request);

    // The owner's 3 day body: what is still missing (an event: taxi only; a ride: stay only), else the old line.
    internal static string OwnerStartsInBody(
        string kind, Guid owner, IEnumerable<TripEnquiry> enquiries, TripTaxiRequestSummary? request)
    {
        var own = enquiries.Where(e => e.TravellerUserId == owner).ToList();
        var stay = OutingKinds.HasDestination(kind) ? TripArrangeRules.Stay(own) : null;
        var taxi = kind == OutingKinds.Ride ? null : TripArrangeRules.Taxi(own, request);
        return TripReminderNotifications.StillMissingBody(stay, taxi)
               ?? kind switch { OutingKinds.Event => EventStartsInBody, OutingKinds.Ride => RideStartsInBody, _ => StartsInBody };
    }

    private static async Task<int> UrgentPassAsync(IServiceProvider sp)
    {
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var now = DateTime.UtcNow;
        // IsUrgent(d) <=> 00:00 IST of d is less than 72 h away.
        var limit = now.AddHours(TripExecutionRules.UrgentHours);
        var cutoff = TripExecutionRules.TodayIst(limit);
        if (TripExecutionRules.IstMidnightUtc(cutoff) >= limit) cutoff = cutoff.AddDays(-1);
        return await db.TripEnquiries
            .Where(e => !e.IsUrgent && e.CheckIn != null && e.CheckIn <= cutoff && TripEnquiryStatuses.Open.Contains(e.Status))
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.IsUrgent, true).SetProperty(e => e.UpdatedAt, now));
    }

    // Once per IST day: rows that ended more than FinalWindowDays ago and were never announced are stamped, so the morning run
    // (which only looks at the last FinalWindowDays) and its indexes never carry them. Stamping is not a push.
    private static async Task<int> DailyFinalStampPassAsync(IServiceProvider sp, DateTime now)
    {
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var cutoff = now.AddDays(-TripReminderRules.FinalWindowDays);
        var shortlist = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "TripShortlistItems" SET "FinalPushedAt" = {now} WHERE "Id" IN (
              SELECT "Id" FROM "TripShortlistItems"
              WHERE "State" = 'Closed' AND "ClosedReason" = 'NoReply' AND "FinalPushedAt" IS NULL AND "ClosedAt" < {cutoff} LIMIT 20000)
            """);
        var enquiries = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "TripEnquiries" SET "FinalPushedAt" = {now} WHERE "Id" IN (
              SELECT "Id" FROM "TripEnquiries"
              WHERE "Status" = 'Expired' AND "FinalPushedAt" IS NULL AND "UpdatedAt" < {cutoff} LIMIT 20000)
            """);
        return shortlist + enquiries;
    }
}

// Runs the passes in order, each in its own scope; a failing pass is logged (7004, pass name), counts 0, and the rest still run.
// Only cancellation of the host token leaves the loop.
internal static class TripTimerLoop
{
    internal static readonly EventId PassFailed = new(7004, "trip.timer.pass_failed");

    internal static bool IsFailure(Exception ex, CancellationToken ct)
        => !(ex is OperationCanceledException && ct.IsCancellationRequested);

    internal static async Task<int[]> RunPassesAsync(
        IReadOnlyList<(string Name, Func<IServiceProvider, CancellationToken, Task<int>> Run)> passes,
        IServiceScopeFactory scopeFactory, ILogger logger, CancellationToken ct)
    {
        var counts = new int[passes.Count];
        for (var i = 0; i < passes.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (name, run) = passes[i];
            try
            {
                using var scope = scopeFactory.CreateScope();
                counts[i] = await run(scope.ServiceProvider, ct);
            }
            catch (Exception ex) when (IsFailure(ex, ct))
            {
                logger.LogError(PassFailed, ex, "Trip timer: pass {Pass} failed", name);
            }
        }
        return counts;
    }
}

// What ran out on a stay enquiry (change request, revised price, price proposal): the inbox rows and pushes are written in the
// caller's transaction (once per offer and side), held to 07:00 IST when the offer ends at night.
internal static class TripLapsePushes
{
    public static Task<int> WriteBookingAsync(
        ApplicationDbContext db, ITripEnquiryRepository enquiries, TripEnquiry e, string offerKind, Guid offerId, DateTime now,
        CancellationToken ct)
    {
        var change = offerKind == TripOfferKinds.ChangeRequest;
        return WriteAsync(db, enquiries, e, offerId,
            change ? TripNotifications.TripChangeLapsedOwner : TripNotifications.TripRevisedLapsedOwner,
            change ? TripNotifications.TripChangeLapsedTraveller : TripNotifications.TripRevisedLapsedTraveller, now, ct);
    }

    public static Task<int> WriteCounterAsync(
        ApplicationDbContext db, ITripEnquiryRepository enquiries, TripEnquiry e, Guid offerId, DateTime now, CancellationToken ct)
        => WriteAsync(db, enquiries, e, offerId, TripNotifications.TripCounterLapsedOwner, null, now, ct);

    private static async Task<int> WriteAsync(
        ApplicationDbContext db, ITripEnquiryRepository enquiries, TripEnquiry e, Guid offerId,
        Func<TripEnquiry, TripPushContext, NotificationEvent> owner, Func<TripEnquiry, TripPushContext, NotificationEvent>? traveller,
        DateTime now, CancellationToken ct)
    {
        var due = TripQuietHours.IsNight(now) ? TripQuietHours.NextMorningUtc(now) : (DateTime?)null;
        var specs = new List<InboxPushSpec>();
        if (e.OwnerUserId is { } ownerId)
            specs.Add(Spec(owner(e, await enquiries.LoadPushContextAsync(e, ownerId)), ownerId, InboxPushKeys.OfferLapsedOwner(offerId), due));
        if (traveller != null && e.TravellerUserId is { } travellerId)
            specs.Add(Spec(traveller(e, await enquiries.LoadPushContextAsync(e, travellerId)), travellerId,
                InboxPushKeys.OfferLapsedTraveller(offerId), due));
        return await InboxPush.WriteOnceAsync(db, specs, ct);
    }

    private static InboxPushSpec Spec(NotificationEvent n, Guid userId, string key, DateTime? dueAtUtc)
        => new(userId, n.Type, key, n.Title, n.Body, n.ActionRoute, n.ActionArgumentsJson, DueAtUtc: dueAtUtc);
}

// Splits one page's batch rows into what GetByTripAsync (enquiries) and GetByTripAsync(tripId, ownerUserId) (journeys)
// returned per trip: enquiries in input order (CreatedAt desc, Id desc from the query), only the owner's live journeys,
// UpdatedAt desc (stable, so the query order of ties is kept). A trip without rows gets empty lists.
internal static class TripTimerBatch
{
    internal readonly record struct TripRows(IReadOnlyList<TripEnquiry> Enquiries, List<SavedJourney> Journeys);

    internal static Dictionary<Guid, TripRows> Group(
        IEnumerable<TripEnquiry> enquiries, IEnumerable<SavedJourney> journeys, IEnumerable<(Guid TripId, Guid OwnerUserId)> trips)
    {
        var byTrip = enquiries.Where(e => e.TripId != null).ToLookup(e => e.TripId!.Value);
        var journeysByTrip = journeys.Where(j => j.TripId != null && !j.IsDeleted).ToLookup(j => j.TripId!.Value);
        var result = new Dictionary<Guid, TripRows>();
        foreach (var (tripId, ownerUserId) in trips)
        {
            if (result.ContainsKey(tripId)) continue;
            result[tripId] = new TripRows(
                byTrip[tripId].ToList(),
                journeysByTrip[tripId].Where(j => j.UserId == ownerUserId).OrderByDescending(j => j.UpdatedAt).ToList());
        }
        return result;
    }
}

// The completion sweep of plans, events and rides (ix_trips_active_ends). Per batch of 200: ONE statement completes the rows,
// closes their Waiting join requests and removes the owner's join-request notices of those requests; then the two
// set-based completion counters. Constant statements per batch; never calls the lock reconcile (locks are sticky).
// A ride with a booked stay (its night ends on the morning after the ride day) completes RideStayNights days after its EndsAt;
// EndsAt itself stays, so the ride is closed for joining and every list at the end of its day.
public static class OutingCompletionSweep
{
    public const int BatchSize = 200;
    public const int MaxBatchesPerRun = 50;
    public const string LockName = "outing.completion.sweep";
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan MidnightRunAfter = TimeSpan.FromMinutes(5);

    // A ride waits while it holds a booked stay (ux_tripenquiries_open_stay), at most RideStayNights days past its EndsAt.
    public static readonly string NotHeldSql =
        $"(x.\"Kind\" <> '{OutingKinds.Ride}' OR x.\"EndsAt\" <= now() - interval '{OutingLimits.RideStayNights} days'"
        + " OR NOT EXISTS (SELECT 1 FROM \"TripEnquiries\" e WHERE e.\"TripId\" = x.\"Id\""
        + $" AND e.\"Kind\" = '{TripEnquiryKinds.Stay}' AND e.\"Status\" IN ('{TripEnquiryStatuses.ConfirmedByBoth}', '{TripEnquiryStatuses.BookedByTraveller}')))";

    // The rides past their EndsAt that the hold keeps Active: their Waiting join requests close at EndsAt as before.
    public static readonly string HeldRidesSql =
        $"SELECT x.\"Id\" FROM \"Trips\" x WHERE x.\"State\" = '{OutingStates.Active}' AND x.\"Kind\" = '{OutingKinds.Ride}'"
        + $" AND x.\"EndsAt\" <= now() AND x.\"EndsAt\" > now() - interval '{OutingLimits.RideStayNights} days'";

    public static readonly string BatchSql = $"""
        WITH done AS (
          UPDATE "Trips" t SET "State" = '{OutingStates.Completed}', "CompletedAt" = now(), "UpdatedAt" = now()
          WHERE t."Id" IN (
            SELECT x."Id" FROM "Trips" x
            WHERE x."State" = '{OutingStates.Active}' AND x."EndsAt" <= now() AND {NotHeldSql}
            ORDER BY x."EndsAt"
            LIMIT @take
            {OutingSql.RowLock} SKIP LOCKED)
          RETURNING t."Id"),
        closed AS (
          UPDATE "TripJoinRequests" r SET "Status" = '{JoinRequestStatuses.Closed}', "EndedAt" = now()
          WHERE r."TripId" IN (SELECT "Id" FROM done UNION ALL {HeldRidesSql}) AND r."Status" = '{JoinRequestStatuses.Waiting}'
          RETURNING r."Id"),
        gone AS (
          DELETE FROM "UserNotices" n
          WHERE n."Kind" = '{RentNearBy.Core.Models.Buddy.NoticeKinds.JoinRequest}' AND n."TripId" IN (SELECT "Id" FROM closed))
        SELECT "Id" AS "Value" FROM done
        """;

    public static async Task<int> RunAsync(IServiceProvider sp, ILogger logger, CancellationToken ct)
    {
        var jobs = sp.GetService<IJobDb>();
        await using var held = jobs is null ? null : await PgAdvisoryLock.TryAcquireAsync(jobs, LockName, ct);
        if (jobs is not null && held is null) return 0;
        await using var jobDb = jobs?.Create();
        var db = jobDb ?? sp.GetRequiredService<ApplicationDbContext>();
        var total = 0;
        for (var batch = 0; batch < MaxBatchesPerRun && !ct.IsCancellationRequested; batch++)
        {
            // A deadlock with an owner complete or the lock reconcile is retried once.
            var ids = await RunBatchWithRetryAsync(db, logger, ct);
            total += ids.Count;
            if (ids.Count > 0) logger.LogInformation("outing.completed {Count} sweep", ids.Count);
            await HintRoomsAsync(sp, ids, logger);
            if (ids.Count < BatchSize) break;
        }
        return total;
    }

    // The rooms of the completed plans learn of it (DmRoomRefresh); a failure never stops the sweep, the app re-reads on its next open.
    internal static async Task HintRoomsAsync(IServiceProvider sp, IReadOnlyList<Guid> tripIds, ILogger logger)
    {
        if (tripIds.Count == 0) return;
        var chat = sp.GetService<RentNearBy.Core.Interfaces.Social.ITripGroupChat>();
        var after = sp.GetService<RentNearBy.Infrastructure.Services.Social.SocialAfterCommit>();
        if (chat is null || after is null) return;
        try
        {
            after.Clear();
            foreach (var id in tripIds) await chat.OnOutingChangedAsync(id, CancellationToken.None);
            await after.FlushAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "outing.completed chat hint failed");
        }
    }

    public static Task<IReadOnlyList<Guid>> RunBatchWithRetryAsync(ApplicationDbContext db, ILogger logger, CancellationToken ct)
        => TaxiRequests.PgRetry.OnceAsync(db, c => RunBatchAsync(db, c), ct, logger);

    public static async Task<IReadOnlyList<Guid>> RunBatchAsync(ApplicationDbContext db, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var ids = await db.Database.SqlQueryRaw<Guid>(BatchSql,
            new Npgsql.NpgsqlParameter("take", NpgsqlTypes.NpgsqlDbType.Integer) { Value = BatchSize }).ToListAsync(ct);
        if (ids.Count > 0) await TripCompletionCounter.CountCompletedTripsInTxAsync(db, ids, IstTime.TodayIst(DateTime.UtcNow), ct);
        await tx.CommitAsync(ct);
        return ids;
    }
}
