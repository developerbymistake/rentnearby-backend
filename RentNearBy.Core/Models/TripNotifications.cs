using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using RentNearBy.Core.Entities;

namespace RentNearBy.Core.Models;

// One builder per push row (CONTRACT_PHASE1A 4.6). Uniform shape: (TripEnquiry e, TripPushContext ctx); the context comes from
// ITripEnquiryRepository.LoadPushContextAsync and carries the recipient, names, total and the recipient's full chat argument map.
public static class TripNotifications
{
    private const string UrgentPrefix = "Urgent · ";
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // ── host side ────────────────────────────────────────────────────────────

    public static NotificationEvent TripEnquiryReceived(TripEnquiry e, TripPushContext ctx) =>
        Host(e, ctx, NotificationTypes.TripEnquiryReceived, "New trip enquiry",
            Join(" · ", Name(ctx.TravellerName, "A guest"), Dates(e), People(e)) + ".", ChatOrEnquiries(e, ctx));

    public static NotificationEvent TripOfferAccepted(TripEnquiry e, TripPushContext ctx) =>
        Host(e, ctx, NotificationTypes.TripOfferAccepted, "Offer accepted",
            $"{Name(ctx.TravellerName, "A guest")} accepted {((ctx.Total ?? e.AgreedTotal) is > 0 ? $"Rs {Money(ctx.Total ?? e.AgreedTotal)}" : "your offer")} for {Dates(e)}.", ChatOrEnquiries(e, ctx));

    public static NotificationEvent TripOfferDeclined(TripEnquiry e, TripPushContext ctx) =>
        Host(e, ctx, NotificationTypes.TripOfferDeclined, "Offer declined",
            $"{Name(ctx.TravellerName, "A guest")} declined your offer.", ChatOrEnquiries(e, ctx));

    public static NotificationEvent TripTravellerLeft(TripEnquiry e, TripPushContext ctx) =>
        Host(e, ctx, NotificationTypes.TripTravellerLeft, $"{Name(ctx.TravellerName, "A guest")} cancelled the trip",
            $"{Dates(e)} is no longer needed.", OwnerList(e, ctx));

    public static NotificationEvent TripTravellerCancelled(TripEnquiry e, TripPushContext ctx) =>
        Host(e, ctx, NotificationTypes.TripTravellerCancelled, "Booking cancelled",
            $"{Name(ctx.TravellerName, "A guest")} cancelled {Dates(e)}.", OwnerList(e, ctx));

    // Same type and route; the trip dates moved (a plan date edit or a ride day edit) and this unconfirmed row fell outside them.
    public static NotificationEvent TripEnquiryClosedByDateChange(TripEnquiry e, TripPushContext ctx)
    {
        var n = TripTravellerCancelled(e, ctx);
        n.Title = (e.IsUrgent ? UrgentPrefix : string.Empty) + "Enquiry closed";
        n.Body = $"{Name(ctx.TravellerName, "The guest")} changed the trip dates. {Dates(e)} is no longer needed.";
        return n;
    }

    // ── traveller side ───────────────────────────────────────────────────────

    public static NotificationEvent TripOfferReceived(TripEnquiry e, TripPushContext ctx) =>
        Traveller(e, ctx, NotificationTypes.TripOfferReceived, $"{Listing(e, ctx)} sent an offer",
            $"Rs {Money(ctx.Total)} for {Dates(e, ctx)}. Valid {(e.IsUrgent ? "2 h" : "24 h")}.", Chat(e, ctx));

    public static NotificationEvent TripListingRemoved(TripEnquiry e, TripPushContext ctx) =>
        Traveller(e, ctx, NotificationTypes.TripListingRemoved, $"{Listing(e, ctx)} is no longer on Bakhli",
            $"Pick another {KindWord(e)} for {Date(e)}.", Plan(e, ctx));

    public static NotificationEvent TripEnquiryExpired(TripEnquiry e, TripPushContext ctx) =>
        Traveller(e, ctx, NotificationTypes.TripEnquiryExpired, $"No reply from {Listing(e, ctx)}",
            $"Ask another {AskWord(e)} or call.", Plan(e, ctx));

    public static NotificationEvent TripNotAvailable(TripEnquiry e, TripPushContext ctx) =>
        Traveller(e, ctx, NotificationTypes.TripNotAvailable, $"{Listing(e, ctx)} is not available",
            $"Ask another {AskWord(e)}.", Plan(e, ctx));

    public static NotificationEvent TripOwnerCancelled(TripEnquiry e, TripPushContext ctx) =>
        Traveller(e, ctx, NotificationTypes.TripOwnerCancelled, $"{Listing(e, ctx)} cancelled",
            $"Pick another {KindWord(e)} for {Date(e)}.", Plan(e, ctx));

    // -- phase 1b: taxi --

    public static NotificationEvent TripLeadReceived(TripEnquiry e, TripPushContext ctx) =>
        Host(e, ctx, NotificationTypes.TripLeadReceived, "New trip lead",
            Join(" · ", Name(ctx.TravellerName, "A traveller"), Dates(e), People(e), PickupText(e)) + ".", Leads(e));

    public static NotificationEvent TripDriverFare(TripEnquiry e, TripPushContext ctx) =>
        Traveller(e, ctx, NotificationTypes.TripDriverFare, $"{Listing(e, ctx)} replied Rs {Money(e.DriverFare)}",
            (e.ListedRateSnapshot is null ? string.Empty : $"Listed Rs {Money(TripLeadRules.ListedTotal(e.ListedRateSnapshot, DayCount(e)))}. ")
            + (e.TripId == null ? "Call to settle." : "Call to settle, then tap I booked."), Plan(e, ctx));

    public static NotificationEvent TripDriverFareLapsed(TripEnquiry e, TripPushContext ctx) =>
        Traveller(e, ctx, NotificationTypes.TripEnquiryExpired, $"{Listing(e, ctx)}'s fare has lapsed",
            e.TripId == null ? "Call him if you agreed." : "Call him or tap I booked if you agreed.", Plan(e, ctx));

    public static NotificationEvent TripTaxiBookedByTraveller(TripEnquiry e, TripPushContext ctx) =>
        Host(e, ctx, NotificationTypes.TripTaxiBookedByTraveller, $"{Name(ctx.TravellerName, "A traveller")} booked you",
            $"{Dates(e)}{FareSuffix(e.AgreedFare)}. Confirm in Trip leads.", Leads(e));

    public static NotificationEvent TripBookingChanged(TripEnquiry e, TripPushContext ctx) =>
        Host(e, ctx, NotificationTypes.TripBookingChanged, $"Booking changed by {Name(ctx.TravellerName, "a traveller")}",
            $"{Dates(e)}{FareSuffix(e.AgreedFare)}. Confirm again in Trip leads.", Leads(e));

    public static NotificationEvent TripDriverConfirmed(TripEnquiry e, TripPushContext ctx) =>
        Traveller(e, ctx, NotificationTypes.TripDriverConfirmed, $"{Listing(e, ctx)} confirmed",
            $"Taxi for {Dates(e)} confirmed by both.", Plan(e, ctx));

    public static NotificationEvent TripDriverDenied(TripEnquiry e, TripPushContext ctx) =>
        Traveller(e, ctx, NotificationTypes.TripDriverDenied, $"{Listing(e, ctx)} says not me",
            $"Pick another taxi for {Dates(e)}.", Plan(e, ctx));

    // -- phase 1b: admin close, to the traveller or the owner by recipient --

    public static NotificationEvent TripEnquiryClosedByAdmin(TripEnquiry e, TripPushContext ctx)
    {
        var toTraveller = e.TravellerUserId == ctx.RecipientUserId;
        var note = string.IsNullOrWhiteSpace(e.CancelReason) ? string.Empty : e.CancelReason.Trim();
        var body = Join(" ", $"{Listing(e, ctx)}, {Dates(e)}.", note);
        return Event(ctx.RecipientUserId, NotificationTypes.TripEnquiryClosedByAdmin, e.IsUrgent, "Enquiry closed by Bakhli", body,
            toTraveller ? Plan(e, ctx) : OwnerList(e, ctx));
    }

    // -- phase 2: negotiation, reminders, problem --

    public static NotificationEvent TripCounterReceived(TripEnquiry e, TripPushContext ctx) =>
        Host(e, ctx, NotificationTypes.TripCounterReceived, $"{Name(ctx.TravellerName, "A guest")} proposed a price",
            $"Rs {Money(ctx.Total)} per room per night for {Dates(e, ctx)}.", ChatOrEnquiries(e, ctx));

    public static NotificationEvent TripRevisedOffer(TripEnquiry e, TripPushContext ctx) =>
        Traveller(e, ctx, NotificationTypes.TripRevisedOffer, $"{Listing(e, ctx)} revised the price",
            $"{(e.AgreedTotal is > 0 ? $"Rs {Money(e.AgreedTotal)} to " : "New price ")}Rs {Money(ctx.Total)}{NewDates(e, ctx)}. Your price stays until you accept.", Chat(e, ctx));

    private static string NewDates(TripEnquiry e, TripPushContext ctx) =>
        ctx.CheckIn is { } a && (a != e.CheckIn || (ctx.CheckOut ?? e.CheckOut) != e.CheckOut) ? $" for {Dates(e, ctx)}" : string.Empty;

    public static NotificationEvent TripRevisedKept(TripEnquiry e, TripPushContext ctx) =>
        Host(e, ctx, NotificationTypes.TripRevisedKept, "Revised offer not accepted",
            $"{Name(ctx.TravellerName, "A guest")} keeps Rs {Money(ctx.Total)}.", ChatOrEnquiries(e, ctx));

    public static NotificationEvent TripChangeRequest(TripEnquiry e, TripPushContext ctx) => TripChangeRequest(e, ctx, null, null);

    // ctx dates and the people passed in are the REQUESTED values; ctx.Total is the new total.
    public static NotificationEvent TripChangeRequest(TripEnquiry e, TripPushContext ctx, int? adults, int? kids) =>
        Host(e, ctx, NotificationTypes.TripChangeRequest, "Change request",
            $"{Name(ctx.TravellerName, "A guest")} asks for "
            + Join(" · ", Dates(e, ctx), adults != null ? PeopleText(adults, kids) : People(e),
                ctx.Total is { } total ? $"Rs {Money(total)}" : string.Empty) + ".",
            ChatOrEnquiries(e, ctx));

    // Offer expiry, existing types: the guest's side reuses TripEnquiryExpired, the host's TripOfferDeclined.
    public static NotificationEvent TripOfferExpired(TripEnquiry e, TripPushContext ctx) =>
        Traveller(e, ctx, NotificationTypes.TripEnquiryExpired, $"{Listing(e, ctx)} offer expired", "Ask again or call.", Chat(e, ctx));

    public static NotificationEvent TripOfferLapsed(TripEnquiry e, TripPushContext ctx) =>
        Host(e, ctx, NotificationTypes.TripOfferDeclined, "Offer expired",
            $"{Name(ctx.TravellerName, "The guest")} did not answer."
            + (e.Status == TripEnquiryStatuses.Asked ? " Send a new offer." : string.Empty), ChatOrEnquiries(e, ctx));

    // -- change request, revised price, price proposal: one reminder to the host, then what ran out (stay rows) --

    public static NotificationEvent TripChangeWaiting(TripEnquiry e, TripPushContext ctx) =>
        Host(e, ctx, NotificationTypes.TripReminder, "Change request waiting", "Reply before it ends.", StayHost(e));

    public static NotificationEvent TripCounterWaiting(TripEnquiry e, TripPushContext ctx) =>
        Host(e, ctx, NotificationTypes.TripReminder, "Price proposal waiting", "Reply before it ends.", StayHost(e));

    public static NotificationEvent TripChangeLapsedOwner(TripEnquiry e, TripPushContext ctx) =>
        Host(e, ctx, NotificationTypes.TripOfferDeclined, "Change request ended",
            "You did not reply in time. The booking stays as before.", StayHost(e));

    public static NotificationEvent TripChangeLapsedTraveller(TripEnquiry e, TripPushContext ctx) =>
        Traveller(e, ctx, NotificationTypes.TripEnquiryExpired, "No answer to your change", "Your booking stays as before.", MyEnquiries(e));

    public static NotificationEvent TripRevisedLapsedOwner(TripEnquiry e, TripPushContext ctx) =>
        Host(e, ctx, NotificationTypes.TripOfferDeclined, "Revised price ended",
            "The guest did not answer. The booking stays as before.", StayHost(e));

    public static NotificationEvent TripRevisedLapsedTraveller(TripEnquiry e, TripPushContext ctx) =>
        Traveller(e, ctx, NotificationTypes.TripEnquiryExpired, "Revised price ended", "Your booking stays as before.", MyEnquiries(e));

    // The traveller of an ask that ends gets the one end-of-ask push of the reminder pass, so this is for the host only.
    public static NotificationEvent TripCounterLapsedOwner(TripEnquiry e, TripPushContext ctx) =>
        Host(e, ctx, NotificationTypes.TripOfferDeclined, "Price proposal ended", "You did not reply in time.", StayHost(e));

    // A driver whose lead lost days to another booked taxi; e already holds only the kept days.
    public static NotificationEvent TripLeadDaysTaken(TripEnquiry e, TripPushContext ctx, string removed, bool quoteAgain) =>
        Host(e, ctx, NotificationTypes.TripLeadReceived,
            $"{(string.IsNullOrWhiteSpace(ctx.TravellerName) ? "The traveller" : TripDateText.FirstName(ctx.TravellerName))} booked another taxi for {removed}",
            $"Still asking for {Dates(e)}." + (quoteAgain ? " Send your fare again." : string.Empty), Leads(e));

    // The traveller's side of the same shrink when the driver's fare was cleared.
    public static NotificationEvent TripFareCleared(TripEnquiry e, TripPushContext ctx) =>
        Traveller(e, ctx, NotificationTypes.TripDriverFare, $"{Listing(e, ctx)} needs to quote again",
            $"His fare was for more days. Now asking for {Dates(e)}.", Plan(e, ctx));

    public static NotificationEvent TripChangeAccepted(TripEnquiry e, TripPushContext ctx) =>
        Traveller(e, ctx, NotificationTypes.TripChangeAccepted, $"{Listing(e, ctx)} accepted your change",
            $"New total Rs {Money(ctx.Total)} for {Dates(e)}.", Chat(e, ctx));

    public static NotificationEvent TripNoReply(TripEnquiry e, TripPushContext ctx) =>
        Traveller(e, ctx, NotificationTypes.TripNoReply, $"No reply yet from {Listing(e, ctx)}",
            $"Call or WhatsApp; or ask another {AskWord(e)}.", Plan(e, ctx));

    // One push per travel segment (key NoReplySegmentKey), whichever car's lead is due first.
    public static NotificationEvent TripNoReplySegment(TripEnquiry e, TripPushContext ctx)
    {
        var context = TripEnquiryContexts.Read(e.ContextJson);
        var date = e.CheckIn is { } d ? $" on {d.ToString("dd MMM", Inv)}" : string.Empty;
        var trip = context.Role == TripStepRoles.ComingBack ? "Coming back" : $"Travel to {Name(context.City, "your next city")}";
        return Traveller(e, ctx, NotificationTypes.TripNoReply, "No reply from the drivers yet",
            $"{trip}{date}. Call them or ask the backups.", Plan(e, ctx));
    }

    public static NotificationEvent TripProblemReported(TripEnquiry e, TripPushContext ctx) =>
        Host(e, ctx, NotificationTypes.TripProblemReported, $"Problem on {Name(ctx.TravellerName, IsTaxi(e) ? "a traveller" : "a guest")}'s trip",
            IsTaxi(e) ? "The driver did not come." : "The host could not give the room.", IsTaxi(e) ? Leads(e) : Enquiries(e, ctx));

    // -- stay enquiry simple: Quiet, end of ask, host nudge, paused stay (stay rows only) --

    public static NotificationEvent TripQuiet(TripEnquiry e, TripPushContext ctx, int count)
    {
        var n = TripReminderPush.Short(Listing(e, ctx));
        var body = count <= 1
            ? $"{n} has not replied yet. See similar stays?"
            : $"{n} and {count - 1} more have not replied yet. See similar stays?";
        return Traveller(e, ctx, NotificationTypes.TripNoReply, "No reply yet", body,
            MyEnquiries(e, TripMyBuckets.Waiting, Similar(ActionSimilar, ActionOpenTrip)));
    }

    public static NotificationEvent TripAskEnded(TripEnquiry e, TripPushContext ctx, int count, bool offerLapsed)
    {
        var n = TripReminderPush.Short(Listing(e, ctx));
        var title = offerLapsed ? "Your offer has ended" : count <= 1 ? $"No reply from {n}" : $"No reply from {n} and {count - 1} more";
        var body = offerLapsed ? $"The offer from {n} ended. See similar stays?" : "Ask another stay or call.";
        return Traveller(e, ctx, NotificationTypes.TripEnquiryExpired, title, body,
            MyEnquiries(e, TripMyBuckets.Past, Similar(ActionSimilar, ActionOpenTrip)));
    }

    public static NotificationEvent TripHostNudge(TripEnquiry e, TripPushContext ctx, int waitingHours)
    {
        var who = TripDateText.FirstName(ctx.TravellerName);
        var when = e.CheckIn is { } d ? $" for {d.ToString("d MMM", Inv)}" : string.Empty;
        var hours = Math.Max(1, waitingHours);
        var args = new JsonObject
        {
            ["enquiryId"] = e.Id.ToString(),
            ["bucket"] = TripOwnerBuckets.New,
            ["waitingHours"] = hours,
            ["actions"] = new JsonArray(JsonValue.Create(ActionReply), JsonValue.Create(ActionNotAvailable)),
        };
        return Host(e, ctx, NotificationTypes.TripReminder, "1 traveller waiting",
            $"Please reply to {who}'s enquiry{when}. Waiting {hours} h.", new(UserNotificationRoutes.StayEnquiries, args.ToJsonString()));
    }

    public static NotificationEvent TripStayPaused(TripEnquiry e, TripPushContext ctx) =>
        Traveller(e, ctx, NotificationTypes.TripNotAvailable, $"{TripReminderPush.Short(Listing(e, ctx))} is not taking guests now",
            $"See similar stays for {Dates(e, ctx)}.", MyEnquiries(e, TripMyBuckets.Past, Similar()));

    // Plain action ids in the args map; the app builds the buttons.
    public const string ActionSimilar = "similar", ActionOpenTrip = "openTrip", ActionReply = "reply", ActionNotAvailable = "notAvailable";

    // ── formatting ───────────────────────────────────────────────────────────

    // Stay rows read as nights ("Night of 05 Nov", "2 nights from 05 Nov"); the check-out morning is not a stay day.
    // Taxi rows store CheckOut = last day + 1, so they show the last day; non-consecutive taxi days (DaysJson) read "05, 07 Nov".
    public static string Dates(TripEnquiry e) => Dates(e, null);

    // ctx.CheckIn/CheckOut (an offer's own dates) win over the enquiry's range.
    private static string Dates(TripEnquiry e, TripPushContext? ctx)
    {
        if (!IsTaxi(e))
        {
            var checkIn = ctx?.CheckIn ?? e.CheckIn;
            return checkIn is null ? "your dates" : TripDateText.StayNights(checkIn, ctx?.CheckOut ?? e.CheckOut);
        }
        if (e.CheckIn is not { } a || e.CheckOut is not { } b) return DateRange(e.CheckIn, e.CheckOut);
        if (TaxiDates(e, a) is { } dates) return DayList(dates);
        var last = b.AddDays(-1);
        return last <= a ? a.ToString("dd MMM", Inv) : DateRange(a, last);
    }

    // DaysJson holds trip day numbers; CheckIn is the date of the first one.
    private static List<DateOnly>? TaxiDates(TripEnquiry e, DateOnly checkIn)
    {
        var days = ReadDays(e.DaysJson);
        if (days is not { Length: > 1 }) return null;
        var first = days.Min();
        return days.Distinct().Order().Select(d => checkIn.AddDays(d - first)).ToList();
    }

    private static string DayList(List<DateOnly> dates)
    {
        var runs = new List<(DateOnly From, DateOnly To)>();
        foreach (var d in dates)
        {
            if (runs.Count > 0 && runs[^1].To.AddDays(1) == d) runs[^1] = (runs[^1].From, d);
            else runs.Add((d, d));
        }
        if (runs.Count == 1)
            return runs[0].From == runs[0].To ? runs[0].From.ToString("dd MMM", Inv) : DateRange(runs[0].From, runs[0].To);

        var oneMonth = dates.All(d => d.Month == dates[0].Month && d.Year == dates[0].Year);
        if (oneMonth)
            return string.Join(", ", runs.Select(r => r.From == r.To
                ? r.From.ToString("dd", Inv)
                : $"{r.From.ToString("dd", Inv)}-{r.To.ToString("dd", Inv)}")) + " " + dates[0].ToString("MMM", Inv);
        return string.Join(", ", runs.Select(r => r.From == r.To ? r.From.ToString("dd MMM", Inv) : DateRange(r.From, r.To)));
    }

    public static string DateRange(DateOnly? checkIn, DateOnly? checkOut)
    {
        if (checkIn is null) return "your dates";
        var a = checkIn.Value;
        var b = checkOut ?? a.AddDays(1);
        if (a.Month == b.Month && a.Year == b.Year)
            return $"{a.ToString("dd", Inv)}-{b.ToString("dd MMM", Inv)}";
        return $"{a.ToString("dd MMM", Inv)} - {b.ToString("dd MMM", Inv)}";
    }

    public static string Date(TripEnquiry e) => e.CheckIn?.ToString("dd MMM", Inv) ?? "your dates";

    public static string People(TripEnquiry e)
    {
        var (adults, kids) = ReadPeople(e.ContextJson);
        return PeopleText(adults, kids);
    }

    private static string PeopleText(int? adults, int? kids)
    {
        if (adults is null) return string.Empty;
        var a = adults.Value == 1 ? "1 adult" : $"{adults.Value} adults";
        return kids is > 0 ? $"{a}, {kids.Value} {(kids.Value == 1 ? "kid" : "kids")}" : a;
    }

    private static (int? Adults, int? Kids) ReadPeople(string? contextJson)
    {
        if (string.IsNullOrWhiteSpace(contextJson)) return (null, null);
        try
        {
            var node = JsonNode.Parse(contextJson);
            return (node?["adults"]?.GetValue<int>(), node?["kids"]?.GetValue<int>());
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return (null, null);
        }
    }

    public static string FareSuffix(int? fare) => fare is > 0 ? $", Rs {Money(fare)}" : string.Empty;

    private static string Money(int? amount) => (amount ?? 0).ToString("N0", Inv);
    private static string Name(string? name, string fallback) => string.IsNullOrWhiteSpace(name) ? fallback : name.Trim();
    private static bool IsTaxi(TripEnquiry e) => e.Kind == TripEnquiryKinds.Taxi;
    private static string KindWord(TripEnquiry e) => IsTaxi(e) ? "taxi" : "stay";
    private static string AskWord(TripEnquiry e) => IsTaxi(e) ? "driver" : "stay";

    // Taxi rows name the driver, stay rows the stay; both fall back to the row snapshot.
    private static string Listing(TripEnquiry e, TripPushContext ctx)
    {
        if (IsTaxi(e) && !string.IsNullOrWhiteSpace(ctx.OwnerName)) return ctx.OwnerName.Trim();
        if (!string.IsNullOrWhiteSpace(ctx.ListingName)) return ctx.ListingName;
        if (!string.IsNullOrWhiteSpace(e.ListingName)) return e.ListingName;
        return IsTaxi(e) ? "Your driver" : "Your stay";
    }

    private static string PickupText(TripEnquiry e) =>
        TimeOnly.TryParseExact(e.PickupTime, "HH:mm", Inv, DateTimeStyles.None, out var t)
            ? $"pickup {t.ToString("h:mm tt", Inv).ToLowerInvariant()}"
            : string.Empty;

    private static int DayCount(TripEnquiry e) => Math.Max(1, ReadDays(e.DaysJson)?.Length ?? 1);

    private static int[]? ReadDays(string? daysJson)
    {
        if (string.IsNullOrWhiteSpace(daysJson)) return null;
        try { return JsonSerializer.Deserialize<int[]>(daysJson); }
        catch (JsonException) { return null; }
    }
    private static string Join(string sep, params string[] parts) => string.Join(sep, parts.Where(p => !string.IsNullOrEmpty(p)));

    // ── routes and event assembly ────────────────────────────────────────────

    private readonly record struct Target(string Route, string? ArgsJson);

    // Stay enquiries left chat: stay rows open My enquiries (traveller) or the Enquiries tab (host); taxi rows keep their target.
    private static Target Chat(TripEnquiry e, TripPushContext ctx) => !IsTaxi(e)
        ? MyEnquiries(e)
        : ctx.ChatArgsJson != null ? new(UserNotificationRoutes.ChatConversation, ctx.ChatArgsJson) : Plan(e, ctx);

    private static Target Enquiries(TripEnquiry e, TripPushContext ctx) => StayHost(e);

    // Host side of a stay row: the Enquiries tab, box of the row.
    private static Target StayHost(TripEnquiry e) =>
        new(UserNotificationRoutes.StayEnquiries,
            new JsonObject { ["enquiryId"] = e.Id.ToString(), ["bucket"] = TripOwnerBuckets.Of(e.Status) }.ToJsonString());

    public const string OpenMyEnquiries = "myEnquiries";

    // Traveller side of a stay row: today's plan args (old builds) plus the My enquiries keys new builds read first.
    private static Target MyEnquiries(TripEnquiry e, string? bucket = null, Action<JsonObject>? extra = null)
    {
        var node = new JsonObject();
        var route = UserNotificationRoutes.MyTrips;
        if (e.TripId is { } t)
        {
            route = UserNotificationRoutes.TripPlan;
            node["tripId"] = t.ToString();
            node["row"] = new TripRowKey(TripRowKinds.Stay, TripEnquiryContexts.Read(e.ContextJson).CityIndex ?? 1).Id;
        }
        node["open"] = OpenMyEnquiries;
        node["enquiryId"] = e.Id.ToString();
        node["bucket"] = bucket ?? TripMyBuckets.Of(e.Status, e.CheckOut, IstTime.TodayIst(DateTime.UtcNow));
        if (!string.IsNullOrEmpty(e.StepKey)) node["stepKey"] = e.StepKey;
        extra?.Invoke(node);
        return new(route, node.ToJsonString());
    }

    private static Action<JsonObject> Similar(params string[] actions) => node =>
    {
        node["similar"] = true;
        if (actions.Length > 0) node["actions"] = new JsonArray(actions.Select(a => (JsonNode)JsonValue.Create(a)!).ToArray());
    };

    private static Target Leads(TripEnquiry e) =>
        new(UserNotificationRoutes.TripLeads, JsonSerializer.Serialize(new { enquiryId = e.Id }));

    // Owner-side list: the chat when one exists, else the driver's Trip leads (taxi) or the stay Enquiries list.
    private static Target OwnerList(TripEnquiry e, TripPushContext ctx) =>
        !IsTaxi(e) ? StayHost(e) : ctx.ChatArgsJson != null ? Chat(e, ctx) : Leads(e);

    private static Target ChatOrEnquiries(TripEnquiry e, TripPushContext ctx) =>
        !IsTaxi(e) ? StayHost(e) : ctx.ChatArgsJson != null ? Chat(e, ctx) : Enquiries(e, ctx);

    // Traveller side: a trip's local taxi opens the Local taxi row of the plan, a stay its city's Stay row, a journey row its row
    // (city change: between:k; Getting there / Coming back: that row); a journey lead (no trip) opens its saved journey.
    private static Target Plan(TripEnquiry e, TripPushContext ctx)
    {
        if (!IsTaxi(e) && !TripSegmentRows.IsSegment(e)) return MyEnquiries(e);
        if (e.TripId is { } t)
        {
            if (!TripSegmentRows.IsSegment(e))
            {
                var key = IsTaxi(e) ? new TripRowKey(TripRowKinds.Taxi, null) : new TripRowKey(TripRowKinds.Stay, TripEnquiryContexts.Read(e.ContextJson).CityIndex ?? 1);
                return new(UserNotificationRoutes.TripPlan, JsonSerializer.Serialize(new { tripId = t, row = key.Id }));
            }
            var context = TripEnquiryContexts.Read(e.ContextJson);
            var role = context.Role ?? TripStepRoles.Segment;
            var row = role == TripStepRoles.Segment
                ? new TripRowKey(TripRowKinds.Between, Math.Max(2, context.CityIndex ?? 2))
                : new TripRowKey(role == TripStepRoles.ComingBack ? TripRowKinds.ComingBack : TripRowKinds.GettingThere, null);
            return new(UserNotificationRoutes.TripPlan, JsonSerializer.Serialize(new { tripId = t, row = row.Id }));
        }
        if (IsTaxi(e))
            return new(JourneyNotifications.Route, ctx.JourneyId is { } j ? JsonSerializer.Serialize(new { journeyId = j }) : null);
        return new(UserNotificationRoutes.MyTrips, null);
    }

    private static NotificationEvent Host(TripEnquiry e, TripPushContext ctx, string type, string title, string body, Target t) =>
        Event(ctx.RecipientUserId, type, e.IsUrgent, title, body, t);

    private static NotificationEvent Traveller(TripEnquiry e, TripPushContext ctx, string type, string title, string body, Target t) =>
        Event(ctx.RecipientUserId, type, e.IsUrgent, title, body, t);

    private static NotificationEvent Event(Guid target, string type, bool urgent, string title, string body, Target t) => new()
    {
        Id = Guid.NewGuid(),
        TargetUserId = target,
        Type = type,
        Title = urgent ? UrgentPrefix + title : title,
        Body = body,
        ActionRoute = t.Route,
        ActionArgumentsJson = t.ArgsJson,
        CreatedAt = DateTime.UtcNow,
    };
}

// Trip-level reminders (no enquiry); all open the plan.
public static class TripReminderNotifications
{
    public static NotificationEvent StartsIn3Days(Guid userId, Guid tripId, string city, string summary) =>
        StartsIn(userId, tripId, city, 3, summary);

    // The reminder window is 48 h, so the real days left is 3, 2 or 1 (same type string for all).
    public static NotificationEvent StartsIn(Guid userId, Guid tripId, string city, int daysLeft, string summary) =>
        Build(userId, NotificationTypes.TripStartsIn3Days, StartsInTitle(city, daysLeft), summary, tripId);

    public static string StartsInTitle(string? city, int daysLeft) => daysLeft switch
    {
        <= 1 => $"{City(city)} tomorrow",
        _ => $"{City(city)} in {daysLeft} days",
    };

    public const string TodayTitle = "Your trip starts today", EventTodayTitle = "Your event is today", RideTodayTitle = "Your ride is today";

    public static string TodayTitleOf(string kind) => kind switch
    {
        Outings.OutingKinds.Event => EventTodayTitle,
        Outings.OutingKinds.Ride => RideTodayTitle,
        _ => TodayTitle,
    };

    public static NotificationEvent StartsToday(Guid userId, Guid tripId, string body, string title = TodayTitle) =>
        Build(userId, NotificationTypes.TripStartsToday, title, body, tripId);

    // Joined members of a plan or event: same types and days as the owner, their own line (eventKind = the trip is an event).
    public static string MemberStartsInBody(bool eventKind) => MemberStartsInBody(eventKind ? Outings.OutingKinds.Event : Outings.OutingKinds.Plan);

    public static string MemberTodayBody(bool eventKind) => MemberTodayBody(eventKind ? Outings.OutingKinds.Event : Outings.OutingKinds.Plan);

    public static string MemberStartsInBody(string kind) => $"{Joined(kind)} starts soon.";

    public static string MemberTodayBody(string kind) => $"{Joined(kind)} starts today.";

    private static string Joined(string kind) => kind switch
    {
        Outings.OutingKinds.Event => "An event you joined",
        Outings.OutingKinds.Ride => "A ride you joined",
        _ => "A plan you joined",
    };

    // The 15 and 7 day pushes and the owner's 3 day body (trip reminders contract 3.3). Like every date reminder they name no
    // title, city or date of the plan. stay is null for an event (events have no stay).
    public static NotificationEvent HeadsUp(Guid userId, Guid tripId, string type, string title, string body) =>
        Build(userId, type, title, body, tripId);

    // daysLeft is always the real number of days, so a late run never says a stale "in 15 days".
    public static string FirstTitle(bool eventKind, int daysLeft) => FirstTitle(eventKind ? Outings.OutingKinds.Event : Outings.OutingKinds.Plan, daysLeft);

    public static string FirstTitle(string kind, int daysLeft) => kind switch
    {
        Outings.OutingKinds.Event => $"Your event is in {daysLeft} days",
        Outings.OutingKinds.Ride => $"Your ride is in {daysLeft} days",
        _ => $"Your trip is in {daysLeft} days",
    };

    public static string SecondTitle(int daysLeft) => $"{daysLeft} days to go";

    // A member is told to find his own, whatever anyone else has done.
    public static string MemberFirstBody(bool eventKind) => MemberFirstBody(eventKind ? Outings.OutingKinds.Event : Outings.OutingKinds.Plan);

    // An event has no stay, a ride has no taxi.
    public static string MemberFirstBody(string kind) => kind switch
    {
        Outings.OutingKinds.Event => "Find your taxi.",
        Outings.OutingKinds.Ride => "Find your stay.",
        _ => "Find your stay and taxi.",
    };

    // The owner's 15 day body; null when nothing is missing. stay null = an event, taxi null = a ride.
    public static string? FirstOwnerBody(Outings.ArrangePart? stay, Outings.ArrangePart? taxi) => Missing(stay, taxi, x => $"Find your {x}.");

    // The owner's 7 and 3 day body; null when nothing is missing.
    public static string? StillMissingBody(Outings.ArrangePart? stay, Outings.ArrangePart? taxi)
        => Missing(stay, taxi, x => $"{char.ToUpperInvariant(x[0])}{x[1..]} not picked yet.");

    private static string? Missing(Outings.ArrangePart? stay, Outings.ArrangePart? taxi, Func<string, string> notPicked)
    {
        string? Words(Func<string, bool> state)
        {
            var hasStay = stay is not null && state(stay.State);
            var hasTaxi = taxi is not null && state(taxi.State);
            return hasStay && hasTaxi ? "stay and taxi" : hasStay ? "stay" : hasTaxi ? "taxi" : null;
        }

        var none = Words(s => s == Outings.ArrangeStates.None);
        var waiting = Words(s => s is Outings.ArrangeStates.Asked or Outings.ArrangeStates.Offered);
        var parts = new List<string>(2);
        if (none is not null) parts.Add(notPicked(none));
        if (waiting is not null) parts.Add($"Waiting for your {waiting}.");
        return parts.Count == 0 ? null : string.Join(" ", parts);
    }

    // Added to the plan owner's start day body, after the pickup line.
    public const string TodayExpensesLine = " Add your expenses as you go.";

    public static NotificationEvent MarkComplete(Guid userId, Guid tripId, string city) =>
        Build(userId, NotificationTypes.TripMarkComplete, $"How was {City(city)}?", "Mark the trip complete.", tripId);

    public static NotificationEvent TravelEve(Guid userId, Guid tripId, string title, string body) =>
        Build(userId, NotificationTypes.TripTravelEve, title, body, tripId);

    private static string City(string? city) => string.IsNullOrWhiteSpace(city) ? "Your trip" : city.Trim();

    private static NotificationEvent Build(Guid userId, string type, string title, string body, Guid tripId) => new()
    {
        Id = Guid.NewGuid(),
        TargetUserId = userId,
        Type = type,
        Title = title,
        Body = body,
        ActionRoute = UserNotificationRoutes.TripPlan,
        ActionArgumentsJson = JsonSerializer.Serialize(new { tripId }),
        CreatedAt = DateTime.UtcNow,
    };
}

public sealed record TripReminderCopy(string Title, string Body);

// Morning pushes of the 3-day clock (push-only, one per person per day). Copy per IMPL_PLAN_TRIPFLOW 2.2.
public static class TripReminderPush
{
    public const int NameMax = 40;

    public static TripReminderCopy ShortlistWaiting(string? name, int count)
    {
        var n = Short(name);
        var body = count <= 1
            ? $"Send your enquiry to {n} today. Did you already book {n}? Mark it as booked."
            : $"Send your enquiry to {n} and {count - 1} more today. Did you already book? Mark it as booked.";
        return new("Your shortlist is waiting", body);
    }

    public static TripReminderCopy NoReplyYet(string? name, int count)
    {
        var n = Short(name);
        var body = count <= 1
            ? $"{n} has not replied. Did you already book {n}? Mark it as booked."
            : $"{n} and {count - 1} more have not replied. Did you already book? Mark it as booked.";
        return new("No reply yet", body);
    }

    // The host answered in chat but never sent an offer: the traveller is not told "no reply".
    public static TripReminderCopy HostChatted(string? name, int count)
    {
        var n = Short(name);
        var body = count <= 1
            ? $"{n} has written to you in chat. Open the chat to continue."
            : $"{n} and {count - 1} more have written to you in chat. Open your trip to continue.";
        return new("You have a reply", body);
    }

    // An offer was sent, nobody answered it in time and the enquiry ran out.
    public static TripReminderCopy OfferEnded(string? name) => new("Your offer has ended",
        $"The offer from {Short(name)} ended. Choose again to complete your trip.");

    // An enquiry that ended with no reply and is not tied to a step: opens the trip plan.
    public static TripReminderCopy EnquiryEnded(string? name) => new("Your enquiry has ended",
        $"{Short(name)} did not reply in time. Open your trip to choose again.");

    public static TripReminderCopy ShortlistEnded() => new("Your shortlist has ended",
        "Your shortlist has ended without a reply. Choose new options to complete your trip.");

    public static TripReminderCopy HostWaiting(int count, string? travellerName, DateOnly? on)
    {
        if (count > 1) return new($"{count} travellers waiting", $"{count} travellers are waiting for your reply.");
        var who = string.IsNullOrWhiteSpace(travellerName) ? "a traveller's" : Short(travellerName) + "'s";
        var when = on is { } d ? $" for {d.ToString("d MMM", System.Globalization.CultureInfo.InvariantCulture)}" : string.Empty;
        return new("1 traveller waiting", $"Please reply to {who} enquiry{when}.");
    }

    // Opens the guided flow at step; nudge asks "Did you book {name}?", reopen shows the reopened card.
    public static string TravellerArgs(Guid tripId, string? step, bool nudge, bool reopen, string? name)
    {
        var node = new JsonObject { ["tripId"] = tripId.ToString(), ["nudge"] = nudge, ["reopen"] = reopen };
        if (!string.IsNullOrEmpty(step)) node["step"] = step;
        if (!string.IsNullOrWhiteSpace(name)) node["name"] = Short(name);
        return node.ToJsonString();
    }

    public static string Short(string? name)
    {
        var t = string.IsNullOrWhiteSpace(name) ? "your pick" : name.Trim();
        return t.Length <= NameMax ? t : t[..(NameMax - 1)].TrimEnd() + "…";
    }
}
