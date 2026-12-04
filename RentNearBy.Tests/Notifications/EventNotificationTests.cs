using RentNearBy.Core.Models.Social;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Tests.TaxiRequests;

namespace RentNearBy.Tests.Notifications;

// Notification pass 2026-12-04, the events that sent nothing before. The words, targets and keys are run for real; where a path needs
// PostgreSQL the source is pinned (the write sits inside the cause's transaction, before its commit). Fixed dates only.
public class EventNotificationTests
{
    private static readonly Guid Host = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid Guest = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly Guid Offer = Guid.Parse("33333333-3333-4333-8333-333333333333");
    private static readonly DateOnly Today = new(2026, 11, 12);
    private static readonly DateTime Now = new(2026, 11, 12, 2, 30, 0, DateTimeKind.Utc);

    private static TripEnquiry Stay(string status) => new()
    {
        Id = Guid.NewGuid(), Kind = TripEnquiryKinds.Stay, Status = status, OwnerUserId = Host, TravellerUserId = Guest,
        TripId = Guid.NewGuid(), CheckIn = new DateOnly(2026, 12, 1), CheckOut = new DateOnly(2026, 12, 3), ListingName = "Hill View",
    };

    private static TripPushContext Ctx(Guid recipient) => new(recipient, "Asha", "Hill View", null, null, "Mohan", null);

    private static string Source(params string[] parts) => TaxiSource.Read(parts);

    private static string Member(string signature, params string[] parts) => TaxiSource.Member(Source(parts), signature);

    private static void Before(string text, string first, string second)
    {
        var a = text.IndexOf(first, StringComparison.Ordinal);
        var b = text.IndexOf(second, StringComparison.Ordinal);
        Assert.True(a >= 0 && b > a, $"'{first}' must come before '{second}'");
    }

    // ---- stay owner A2, A3, C3

    [Fact]
    public void A_waiting_change_or_proposal_reminds_the_host_as_an_ordinary_push()
    {
        var change = TripNotifications.TripChangeWaiting(Stay(TripEnquiryStatuses.ConfirmedByBoth), Ctx(Host));
        var counter = TripNotifications.TripCounterWaiting(Stay(TripEnquiryStatuses.Countered), Ctx(Host));

        Assert.Equal(("Change request waiting", "Reply before it ends."), (change.Title, change.Body));
        Assert.Equal(("Price proposal waiting", "Reply before it ends."), (counter.Title, counter.Body));
        foreach (var n in new[] { change, counter })
        {
            Assert.Equal(Host, n.TargetUserId);
            Assert.Equal(NotificationTypes.TripReminder, n.Type);
            Assert.Equal(UserNotificationRoutes.StayEnquiries, n.ActionRoute);
            // Without actions the app does not draw it as the Reply / Not available nudge.
            Assert.DoesNotContain("actions", n.ActionArgumentsJson);
        }
    }

    [Fact]
    public void A_lapse_tells_the_host_with_an_owner_type_and_the_traveller_with_a_traveller_type()
    {
        var e = Stay(TripEnquiryStatuses.ConfirmedByBoth);
        var owners = new[]
        {
            TripNotifications.TripChangeLapsedOwner(e, Ctx(Host)), TripNotifications.TripRevisedLapsedOwner(e, Ctx(Host)),
            TripNotifications.TripCounterLapsedOwner(e, Ctx(Host)),
        };
        var travellers = new[] { TripNotifications.TripChangeLapsedTraveller(e, Ctx(Guest)), TripNotifications.TripRevisedLapsedTraveller(e, Ctx(Guest)) };

        Assert.All(owners, n => Assert.False(TravellerOnly.IsTravellerPush(n.Type, n.ActionRoute)));
        Assert.All(travellers, n => Assert.True(TravellerOnly.IsTravellerPush(n.Type, n.ActionRoute)));
        Assert.Equal("No answer to your change", travellers[0].Title);
        Assert.Equal("Your booking stays as before.", travellers[0].Body);
        Assert.Equal("Change request ended", owners[0].Title);
    }

    [Fact]
    public void Reminder_queries_page_by_keyset_and_skip_the_claimed_offers()
    {
        Assert.Contains("(o.\"ValidUntil\", o.\"Id\") > (@afterAt, @afterId)", TripStayNudgeRunner.ChangeWaitingSql);
        Assert.Contains("'chgnudge:' || replace(o.\"Id\"::text, '-', '')", TripStayNudgeRunner.ChangeWaitingSql);
        // A price proposal has no ValidUntil: its time is the enquiry's.
        Assert.Contains("o.\"ValidUntil\" IS NULL AND o.\"Id\" > @afterId", TripStayNudgeRunner.CounterWaitingSql);
        Assert.Contains("e.\"ExpiresAt\" <= @soon", TripStayNudgeRunner.CounterWaitingSql);
        Assert.Contains("'cntnudge:' || replace(o.\"Id\"::text, '-', '')", TripStayNudgeRunner.CounterWaitingSql);
        Assert.Equal("chgnudge:" + Offer.ToString("N"), InboxPushKeys.ChangeNudge(Offer));
        Assert.Equal("cntnudge:" + Offer.ToString("N"), InboxPushKeys.CounterNudge(Offer));
        Assert.Equal((4, 1), (TripStayNudgeRunner.OfferWaitingHours, TripStayNudgeRunner.OfferWaitingMinAgeHours));
    }

    [Fact]
    public void Lapse_rows_are_written_before_the_commit_of_the_expiry()
    {
        var timer = Source("RentNearBy.Infrastructure", "Services", "TripTimerService.cs");
        var offers = timer[timer.IndexOf("Task<int> OfferExpiryPassAsync", StringComparison.Ordinal)..timer.IndexOf("List<TripPendingPush> OfferExpiryPushes", StringComparison.Ordinal)];
        Before(offers, "TripLapsePushes.WriteBookingAsync", "CommitTransactionAsync");
        var enquiries = timer[timer.IndexOf("Task<int> EnquiryExpiryPassAsync", StringComparison.Ordinal)..timer.IndexOf("Task<int> FareSentExpiryPassAsync", StringComparison.Ordinal)];
        Before(enquiries, "TripOfferKinds.Counter", "CloseOpenOfferAsync");
        Before(enquiries, "TripLapsePushes.WriteCounterAsync", "CommitTransactionAsync");
    }

    // ---- traveller A1, A2, A3, A4, A5, A6, B2

    [Fact]
    public void Leave_and_hide_tell_the_owner_inside_their_transaction()
    {
        var leave = Member("public async Task<BuddyResult<TripLeftDto>> LeaveAsync(", "RentNearBy.Infrastructure", "Services", "Buddy", "Be2", "TripMemberService.cs");
        Before(leave, "if (changed > 0)", "InboxPushCopy.MemberLeft(");
        Before(leave, "InboxPushCopy.MemberLeft(", "await tx.CommitAsync(c);");

        var hide = Member("private async Task<HideOutcome> ApplyAsync(", "RentNearBy.Infrastructure", "Services", "Outings", "OutingHideService.cs");
        Before(hide, "if (!row.Changed)", "InboxPushCopy.PlanHiddenOwner(");
        Before(hide, "InboxPushCopy.PlanHiddenOwner(", "await tx.CommitAsync(ct);");
        Assert.Contains("(SELECT t.\"Kind\" FROM t) AS \"Kind\"", OutingHideService.HideSql);
        Assert.Contains("AS \"Kind\"", OutingHideService.UnhideSql);
    }

    [Fact]
    public void Places_tell_the_members_only_when_the_list_really_changed()
    {
        Assert.True(OutingPlacesService.SameList([("a", (short?)1), ("b", null)], [("a", (short?)1), ("b", null)]));
        Assert.False(OutingPlacesService.SameList([("a", (short?)1)], [("a", (short?)2)]));
        Assert.False(OutingPlacesService.SameList([("a", null), ("b", null)], [("b", null), ("a", null)]));
        Assert.False(OutingPlacesService.SameList([("a", null)], []));

        var put = Member("public async Task<OutingResult<OutingPlacesDto>> PutAsync(", "RentNearBy.Infrastructure", "Services", "Outings", "OutingPlacesService.cs");
        Before(put, "if (changed) await OutingMemberTell.TellAsync(", "await tx.CommitAsync(ct);");
        Assert.Contains("NotifyPlanUpdates", OutingMemberTell.MembersToTellSql);
    }

    [Fact]
    public void Sharing_contact_details_tells_the_traveller_once_and_never_carries_the_number()
    {
        var share = Member("public static async Task<IResult> ShareDetails(", "RentNearBy.Api", "Handlers", "TripOwnerHandlers.cs");
        Before(share, "BeginTransactionAsync", "TripPushLogs.TryInsertAsync");
        Before(share, "if (first && e.TravellerUserId", "InboxPushCopy.HostShared(");
        Before(share, "InboxPushCopy.HostShared(", "CommitTransactionAsync");
        Assert.Contains("InboxPushCopy.HostShared(travellerId, e.Id, stay.Name, bucket)", share);

        var spec = InboxPushCopy.HostShared(Guest, Offer, "Hill View", TripMyBuckets.Booked);
        Assert.Equal("Hill View shared contact details", spec.Title);
        Assert.Equal("Open your booking to see them.", spec.Body);
    }

    [Fact]
    public void Date_reminders_cover_events_and_members_and_mute_only_the_owner()
    {
        var query = Source("RentNearBy.Infrastructure", "Repositories", "TripRepository.cs");
        Assert.Contains("(t.\"Kind\" = {plan} AND t.\"DateMode\" = {exact}) OR t.\"Kind\" = {eventKind}", query);
        // A muted plan is picked only for its members; the owner's arm of each window needs the plan unmuted.
        Assert.Equal(2, Count(query, "(t.\"MutedAt\" IS NULL AND NOT EXISTS"));
        Assert.Equal(2, Count(query, "OR (EXISTS (SELECT 1 FROM \"TripMembers\" m WHERE m.\"TripId\" = t.\"Id\" AND m.\"Status\" = {joined})"));
        foreach (var prefix in new[] { "'d3:'", "'d3m:'", "'d0:'", "'d0m:'" }) Assert.Equal(1, Count(query, prefix));

        var send = Member("internal static async Task<int> SendDateReminderAsync(", "RentNearBy.Infrastructure", "Services", "TripTimerService.cs");
        Assert.Contains("if (facts.MutedAt == null && await Claim(ownerKey)) rows.Add(owner);", send);
        Assert.Contains("if ((facts.MutedAt == null || members.Count > 0) && await Claim(membersKey)) rows.AddRange(members.Select(memberRow));", send);
        Assert.DoesNotContain("t.MutedAt == null", send);
        Before(send, "TripPushLogs.TryInsertAsync", "InboxPush.Stage(db, row, now)");
        Before(send, "InboxPush.Stage(db, row, now)", "CommitAsync");
        // Nobody to tell: leave before the commit, so the claim rolls back.
        Before(send, "await Claim(membersKey)", "if (rows.Count == 0) return 0;");
        Before(send, "if (rows.Count == 0) return 0;", "CommitAsync");

        Assert.Equal("A plan you joined starts soon.", TripReminderNotifications.MemberStartsInBody(false));
        Assert.Equal("A plan you joined starts today.", TripReminderNotifications.MemberTodayBody(false));
        Assert.Equal("An event you joined starts today.", TripReminderNotifications.MemberTodayBody(true));
        Assert.Equal("Your event tomorrow", TripReminderNotifications.StartsInTitle("Your event", 1));
        Assert.Equal("Your event is today",
            TripReminderNotifications.StartsToday(Guest, Offer, "x", TripReminderNotifications.EventTodayTitle).Title);
    }

    private static int Count(string text, string part) => text.Split(part).Length - 1;

    [Fact]
    public void Member_claim_keys_differ_from_the_owner_keys()
    {
        var start = new DateOnly(2026, 11, 12);
        Assert.Equal($"d3m:{Offer}:20261112", TripReminderRules.StartsInMembersKey(Offer, start));
        Assert.Equal($"d0m:{Offer}:20261112", TripReminderRules.TodayMembersKey(Offer, start));
        Assert.True(TripReminderRules.StartsInMembersKey(Offer, start).Length <= 80);
    }

    [Fact]
    public void An_offer_waiting_reminder_carries_the_offers_end()
    {
        var ends = Now.AddHours(3);
        var n = TripNotifications.TripChangeWaiting(Stay(TripEnquiryStatuses.ConfirmedByBoth), Ctx(Host));
        Assert.Equal(ends, RentNearBy.Api.Services.TripNotifier.PushOf(n, ends).ExpiresAtUtc);
        Assert.Null(RentNearBy.Api.Services.TripNotifier.PushOf(n, null).ExpiresAtUtc);
        Assert.Contains("e.\"ExpiresAt\" AS \"At\"", TripStayNudgeRunner.CounterWaitingSql);
        Assert.Contains("o.\"ValidUntil\" AS \"At\"", TripStayNudgeRunner.ChangeWaitingSql);
        var runner = Source("RentNearBy.Infrastructure", "Services", "TripReminderService.cs");
        Assert.Contains("notifier.SendOnceAsync(n, key, row.TripId, row.Id, ends)", runner);
        Assert.Contains("QueuePush(n, expiresAtUtc);", Source("RentNearBy.Api", "Services", "TripNotifier.cs"));
    }

    [Fact]
    public void A_digest_of_several_plans_opens_the_outing_feed()
    {
        var many = SocialPushCopy.NearbyDigest(Guest, 3, Offer, "Aman", Today);
        Assert.Equal(UserNotificationRoutes.OutingFeed, many.Route);
        Assert.Equal("{}", many.ArgsJson);
        Assert.True(TravellerOnly.IsTravellerPush(many.PushKind, many.Route));
    }

    // ---- delivery B2: the traveller's morning reminder also lands in the inbox, its push keeps the trip_reminder wire value

    [Fact]
    public void Traveller_morning_reminder_gets_an_inbox_row_of_its_own_type()
    {
        var row = new ReminderRow { UserId = Guest, Id = Guid.NewGuid(), TripId = Guid.NewGuid(), StepKey = "stay:1", Name = "Hill View", At = Now.AddDays(-1) };
        var plan = Assert.Single(TripReminderPlanner.PlanTravellers(Today, [], [], [row], []));

        Assert.Equal(NotificationTypes.TripReminder, plan.Push.Kind);
        Assert.Null(plan.Push.NotificationId);
        var inbox = Assert.Single(TripReminderInbox.ForTravellers([plan], Now));
        Assert.Equal(NotificationTypes.TripShortlistReminder, inbox.Type);
        Assert.Equal((plan.Push.Title, plan.Push.Body, plan.Push.Route), (inbox.Title, inbox.Body, inbox.ActionRoute));
        Assert.Equal(TripReminderInbox.RowId(plan.Push.Key), inbox.Id);
        Assert.Empty(TripReminderInbox.ForHosts([plan], Now));

        var host = Assert.Single(TripReminderPlanner.PlanHosts(Today, [new ReminderRow { UserId = Host, Id = Guid.NewGuid(), Name = "Asha", Kind = "Stay" }]));
        Assert.Equal(NotificationTypes.TripReminder, host.Push.Kind);
        Assert.Empty(TripReminderInbox.ForTravellers([host], Now));
    }

    // ---- stay A1, A4, taxi A1, A2

    [Fact]
    public void Admin_removal_of_a_listing_tells_the_owner_inside_the_transaction()
    {
        var removal = Source("RentNearBy.Api", "Handlers", "Owner", "ListingRemoval.cs");
        var stay = removal[removal.IndexOf("SoftDeleteStayAsync(", StringComparison.Ordinal)..removal.IndexOf("SoftDeleteTaxiAsync(", StringComparison.Ordinal)];
        var taxi = removal[removal.IndexOf("SoftDeleteTaxiAsync(", StringComparison.Ordinal)..];
        foreach (var (body, factory) in new[] { (stay, "InboxPushCopy.StayRemoved("), (taxi, "InboxPushCopy.TaxiRemoved(") })
        {
            Assert.Contains("var inbox = byAdmin ? sp.GetRequiredService<IInboxPush>() : null;", body);
            Before(body, factory, "CommitTransactionAsync");
        }
        // The owner's own delete passes no byAdmin.
        Assert.DoesNotContain("byAdmin", Source("RentNearBy.Api", "Handlers", "StayHandlers.cs"));
        Assert.DoesNotContain("byAdmin", Source("RentNearBy.Api", "Handlers", "TaxiHandlers.cs"));
    }

    [Fact]
    public void Admin_close_and_delete_of_a_job_tell_the_owner()
    {
        var close = Member("public static async Task<IResult> CloseJob(", "RentNearBy.Api", "Handlers", "AdminStayJobHandlers.cs");
        Before(close, "job.Status is StayJobStatuses.Active or StayJobStatuses.Inactive", "InboxPushCopy.JobClosed(");
        var delete = Member("public static async Task<IResult> DeleteJob(", "RentNearBy.Api", "Handlers", "AdminStayJobHandlers.cs");
        Assert.Contains("InboxPushCopy.JobRemoved(", delete);
        Assert.Contains("InStayLockAsync(job, unitOfWork, db, entitlements, notifier, RemoveAsync)", delete);
        Before(delete, "await RemoveAsync();", "CommitTransactionAsync");
    }

    [Fact]
    public void Only_the_confirm_timeout_tells_the_selected_driver()
    {
        var service = Source("RentNearBy.Infrastructure", "Services", "TaxiRequests", "TaxiOfferService.cs");
        Assert.Contains("if (endReason == OfferEndReasons.ConfirmTimeout && change is not null)", service);
        Assert.Contains("TaxiNoticeKind.SelectionMissed, offer.DriverUserId", service);
        Assert.False(TravellerOnly.IsTravellerPush(NotificationTypes.TaxiSelectionMissed, UserNotificationRoutes.TaxiRequests));
    }
}
