using System.Security.Claims;
using System.Text.Json;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Npgsql;
using RentNearBy.Api.Extensions;
using RentNearBy.Api.Filters;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Interfaces.Outings;
using RentNearBy.Core.Interfaces.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Owner;
using RentNearBy.Core.Models.Social;
using RentNearBy.Core.Models.TaxiRequests;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Owner.Be2;
using RentNearBy.Infrastructure.Services.StayRing;
using RentNearBy.Infrastructure.Services.TaxiRequests;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers;

// Side checks for every enquiry endpoint: the caller must be the traveller or the owner the action is for.
public static class TripEnquiryAuth
{
    public const string Traveller = "traveller";
    public const string Owner = "owner";

    public static IResult NotFound() => ErrorResponse(404, "Enquiry not found", TripEnquiryErrorTypes.TripEnquiryNotFound);

    public static IResult? RequireTraveller(TripEnquiry? e, Guid callerId)
    {
        if (e == null) return NotFound();
        if (e.TravellerUserId != callerId)
            return ForbiddenResponse("Only the guest can do this.", TripEnquiryErrorTypes.NotEnquiryTraveller);
        return null;
    }

    // The caller must be the enquiry's owner AND still own the live listing.
    public static async Task<IResult?> RequireOwnerAsync(TripEnquiry? e, Guid callerId, ApplicationDbContext db)
    {
        if (e == null) return NotFound();
        var forbidden = ForbiddenResponse(
            e.Kind == TripEnquiryKinds.Taxi ? "Only the driver can do this." : "Only the host can do this.",
            TripEnquiryErrorTypes.NotEnquiryOwner);
        if (e.OwnerUserId != callerId) return forbidden;
        var owns = e.Kind == TripEnquiryKinds.Taxi
            ? await db.TaxiListings.AsNoTracking().AnyAsync(t => t.Id == e.ListingId && t.UserId == callerId && !t.IsDeleted)
            : await db.StayListings.AsNoTracking().AnyAsync(s => s.Id == e.ListingId && s.UserId == callerId && !s.IsDeleted);
        return owns ? null : forbidden;
    }

    // A traveller side caller whose account is no longer a seeker is refused (SeekerOnly 403, only about his own role).
    public static IResult? RequireParty(TripEnquiry? e, Guid callerId, ClaimsPrincipal principal, out string side)
    {
        side = string.Empty;
        if (e == null) return NotFound();
        if (e.TravellerUserId == callerId)
        {
            side = Traveller;
            return SeekerGate.IsSeeker(principal) ? null : SeekerGate.Forbidden();
        }
        if (e.OwnerUserId == callerId) { side = Owner; return null; }
        return ForbiddenResponse("Forbidden");
    }

    // Chat list: the guest's own enquiry card is shown only while his account is a seeker; the host side always sees it.
    public static bool VisibleTo(TripEnquiry e, Guid callerId, ClaimsPrincipal principal)
        => e.TravellerUserId != callerId || SeekerGate.IsSeeker(principal);
}

public static class TripEnquiryHandlers
{
    internal const string OpenUniqueIndex = TripEnquiryIndexes.OpenStay;
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private static readonly TimeSpan Day24 = TimeSpan.FromHours(24);

    private static IResult Concurrent()
        => ConflictResponse("This enquiry just changed.", TripEnquiryErrorTypes.ConcurrentUpdate);

    private static IResult Closed(string message)
        => ConflictResponse(message, TripEnquiryErrorTypes.TripEnquiryClosed);

    private static IResult TripNotFound() => ErrorResponse(404, "Trip not found", SocialErrorTypes.TripNotFound);

    private static IResult Invalid(FluentValidation.Results.ValidationResult v) => BadRequestResponse(v.Errors[0].ErrorMessage);

    // ---------- POST /trips/{tripId}/enquiries ----------

    public static async Task<IResult> Create(
        Guid tripId, CreateTripEnquiryRequest request, IValidator<CreateTripEnquiryRequest> validator, ClaimsPrincipal principal,
        IUnitOfWork unitOfWork, ApplicationDbContext db, IConversationFactory conversations, ITripChatService chat,
        ITripNotifier notifier, IRateLimitService rateLimiter, IMemoryCache cache, ILoggerFactory loggers, HttpContext http,
        IOutboxWriter outbox, ISeekerLimits seekerLimits, IOutingPlacesReader outingPlaces)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var callerId)) return UnauthorizedResponse();

        var validation = await validator.ValidateAsync(request);
        if (!validation.IsValid)
            return validation.Errors[0].ErrorMessage == TripExecutionRules.PickMessage
                ? BadRequestResponse(TripExecutionRules.PickMessage, TripEnquiryErrorTypes.TooManyRecipients)
                : Invalid(validation);

        // Only the owner asks stays for his plan (07 D16): one query, owner in the predicate.
        var trip = await db.Trips.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == tripId && t.OwnerUserId == callerId && t.State != OutingStates.Deleted);
        if (trip == null) return TripNotFound();
        if (await TaxiOutingGate.RefusalAsync(trip, callerId, seekerLimits, http.RequestAborted) is { } gated)
            return ErrorResponse(gated.Status, gated.Message, gated.Type, gated.Data);

        request.ClientRequestId = TripBulk.RequestId(request.ClientRequestId, http);
        return await CreateCoreAsync(trip, request, callerId, [], unitOfWork, db, conversations, chat, notifier, rateLimiter, cache, loggers, http,
            outbox, outingPlaces);
    }

    // The whole send path of Create after the trip is loaded; Ask again reuses it. preSkipped rows lead the Skipped list.
    private static async Task<IResult> CreateCoreAsync(
        Trip trip, CreateTripEnquiryRequest request, Guid callerId, IReadOnlyList<TripSkippedDto> preSkipped,
        IUnitOfWork unitOfWork, ApplicationDbContext db, IConversationFactory conversations, ITripChatService chat,
        ITripNotifier notifier, IRateLimitService rateLimiter, IMemoryCache cache, ILoggerFactory loggers, HttpContext http,
        IOutboxWriter outbox, IOutingPlacesReader outingPlaces)
    {
        if (request.Kind != TripEnquiryKinds.Stay)
            return ErrorResponse(400, "Ask taxis with a taxi request.", SocialErrorTypes.InvalidPlan, new { field = "kind" });

        var now = DateTime.UtcNow;
        var checkIn = request.CheckIn!.Value;
        var checkOut = request.CheckOut!.Value;
        if (TripStayDates.Check(StayFacts(trip), checkIn, checkOut, TripExecutionRules.TodayIst(now)) is { } dateError)
            return StayDateRefusal(dateError, trip);
        if (request.StepKey is { } sendStep && !TripStayDates.IsStepKey(sendStep))
            return ErrorResponse(400, "Invalid step", SocialErrorTypes.InvalidPlan, new { field = "stepKey" });

        var tabs = await ConfigHandlers.GetAppTabsCachedAsync(unitOfWork, cache);
        if (!TabState.IsKindActive(tabs, ListingKinds.Stay))
            return ForbiddenResponse("Stays are not available right now.", TabGateFilter.ErrorType);

        var travellerName = TripTextSafety.Clean(
            await db.Users.AsNoTracking().Where(u => u.Id == callerId).Select(u => u.Name).FirstOrDefaultAsync());

        var tripOpen = (await unitOfWork.TripEnquiries.GetOpenByTripAsync(trip.Id, TripEnquiryKinds.Stay)).ToList();
        // One city per plan: a host moved to another district or state since the shortlist is not asked.
        var legDistrict = trip.DistrictId;
        var items = new List<TripEnquiry>();
        var skipped = new List<TripSkippedDto>(preSkipped);
        var candidates = new List<StaySnapshot>();
        var stayMerges = new List<TripEnquiry>();
        var created = new HashSet<Guid>();
        var live = new List<NotificationEvent>();

        // Duplicates dropped; a retry of the same clientRequestId never sends again (its rows come back as Replayed).
        var requested = request.ListingIds.Distinct().ToList();
        var toProcess = requested;
        var staleIds = new HashSet<Guid>();
        if (request.ClientRequestId is { } requestId)
        {
            // Only an open row of this trip, step and kind is a replay; any other row holding the id is sent as new without the id.
            var (replay, stale) = TripGuards.SplitReplay(
                await unitOfWork.TripEnquiries.GetByClientRequestAsync(callerId, requestId, requested), trip.Id, TripEnquiryKinds.Stay, request.StepKey, now);
            staleIds = stale;
            items.AddRange(replay);
            var replayed = replay.Select(r => r.ListingId).ToHashSet();
            toProcess = requested.Where(id => !replayed.Contains(id)).ToList();
        }

        // A step send is for shortlisted hosts only (hosts already open in the step are handled below as open rows). A host whose
        // shortlist row the server closed since the app loaded it (72 h clock, take-down) is skipped; the rest are still sent.
        if (request.StepKey is { } shortStep && toProcess.Count > 0)
        {
            var open = tripOpen.Where(x => x.StepKey == shortStep).Select(x => x.ListingId).ToHashSet();
            var missing = await TripGuards.NotShortlistedAsync(db, trip.Id, callerId, shortStep, toProcess, open);
            if (missing.Count > 0)
            {
                var (refuse, gone) = TripGuards.ShortlistGaps(missing, await TripGuards.ServerClosedAsync(db, trip.Id, callerId, shortStep, missing));
                if (refuse) return TripGuards.NotShortlistedError();
                skipped.AddRange(gone.Select(id => Skip(id, TripSkipReasons.NotAvailable)));
                toProcess = toProcess.Where(id => !gone.Contains(id)).ToList();
            }
        }

        // One query each for the stays, the blocks and the traveller's own open rows (no per-listing lookups).
        var staysById = await LoadStaysAsync(db, toProcess);
        // Owner roles T4: rooms, live rules and blocks of every asked stay in one statement. Nights touching a block skip the stay;
        // a new row stores the listed total of the party for these nights (server only, never changed afterwards).
        var priceFacts = await StayPriceFacts.LoadAsync(db, toProcess, TripExecutionRules.TodayIst(now));
        var partyGuests = TaxiRequestCreateRules.TravellersOf(trip.Adults, trip.Children, trip.MemberCount + 1);
        var askedNights = TripExecutionRules.Nights(checkIn, checkOut);
        var blockedOwners = await TripBulk.BlockedOwnersAsync(db, callerId, staysById.Values.Select(x => x.UserId).Distinct().ToList());
        var mineByListing = (await unitOfWork.TripEnquiries.GetOpenByTravellerListingsAsync(callerId, TripEnquiryKinds.Stay, toProcess))
            .ToLookup(x => x.ListingId);
        var fullOnDates = new HashSet<Guid>();

        foreach (var listingId in toProcess)
        {
            staysById.TryGetValue(listingId, out var stay);
            if (stay == null || stay.IsDeleted || stay.Status != StayStatuses.Approved || !stay.AcceptingGuests || stay.UserId == callerId
                || !TripBulkRules.HostInLegArea(stay.DistrictId, legDistrict))
            {
                skipped.Add(Skip(listingId, TripSkipReasons.NotAvailable));
                continue;
            }
            if (blockedOwners.Contains(stay.UserId))
            {
                skipped.Add(Skip(listingId, TripSkipReasons.Blocked));
                continue;
            }

            // Matched by the night's date (07 D10: the dates are the identity of a stay ask).
            var same = tripOpen.FirstOrDefault(x => x.ListingId == listingId && Covers(x, checkIn));
            if (same != null && same.CheckIn <= checkIn && checkOut <= same.CheckOut)
            {
                items.Add(same);
                continue;
            }

            if (priceFacts.TryGetValue(listingId, out var stayFacts) && StaySpecialPriceMath.TouchesBlock(checkIn, askedNights, stayFacts.Blocks))
            {
                if (requested.Count == 1 && preSkipped.Count == 0)
                    return ErrorResponse(OwnerErrorTypes.StatusOf(OwnerErrorTypes.StayFullOnDates),
                        OwnerErrorTypes.MessageOf(OwnerErrorTypes.StayFullOnDates), OwnerErrorTypes.StayFullOnDates);
                skipped.Add(Skip(listingId, TripSkipReasons.NotAvailable));
                fullOnDates.Add(listingId);
                continue;
            }

            // One open unconfirmed row per stay and trip, so the shared chat always acts on the right row:
            // an Asked row next to or overlapping the new nights takes their union; any other unconfirmed row blocks a second one.
            var unconfirmed = tripOpen.FirstOrDefault(x => x.ListingId == listingId && TripEnquiryStatuses.IsUnconfirmed(x.Status));
            var joinable = unconfirmed is { Status: TripEnquiryStatuses.Asked }
                && (Adjacent(unconfirmed, checkIn, checkOut) || Overlaps(unconfirmed, checkIn, checkOut));

            // Open rows of this traveller for the same host and nights: one of this trip means the host knows; another trip's row
            // means nothing was sent for this trip.
            var overlapping = mineByListing[listingId]
                .Where(x => Overlaps(x, checkIn, checkOut) && !(joinable && x.Id == unconfirmed!.Id)).ToList();
            if (overlapping.Count > 0)
            {
                var overlapSkip = Skip(listingId, TripBulkRules.OverlapSkipReason(overlapping, trip.Id));
                if (overlapSkip.Reason == TripSkipReasons.OpenInAnotherTrip && overlapping.FirstOrDefault(x => x.TripId != trip.Id) is { } other)
                {
                    overlapSkip.OtherTripId = other.TripId;
                    overlapSkip.OtherEnquiryId = other.Id;
                }
                skipped.Add(overlapSkip);
                continue;
            }

            if (unconfirmed != null)
            {
                if (joinable && TripExecutionRules.FitsNightCap(tripOpen, listingId, candidates.Count + stayMerges.Count, checkIn, checkOut, now))
                    stayMerges.Add(unconfirmed);
                else
                    // The open row does not hold all the requested nights: nothing was sent for the rest.
                    skipped.Add(Skip(listingId, joinable ? TripSkipReasons.LimitReached : TripSkipReasons.OpenForOtherNights));
                continue;
            }

            // Issue 10: one open enquiry per trip and stay; a booked row for other nights refuses a second one.
            if (tripOpen.Any(x => x.ListingId == listingId))
            {
                skipped.Add(Skip(listingId, TripSkipReasons.AlreadyOpen));
                continue;
            }
            if (!TripExecutionRules.FitsNightCap(tripOpen, listingId, candidates.Count + stayMerges.Count, checkIn, checkOut, now))
            {
                skipped.Add(Skip(listingId, TripSkipReasons.LimitReached));
                continue;
            }
            candidates.Add(stay);
        }

        // Only a request that sends or widens an enquiry spends an ask; a request that writes nothing gives it back.
        var asks = new RateLimitPermits(rateLimiter);
        if (candidates.Count > 0 || stayMerges.Count > 0)
            if (await EnquiryRateLimitedAsync(asks, http, callerId, asksHeader: true) is { } limited) return limited;

        var (expiresAt, veryShortNotice) = TripExecutionRules.EnquiryExpiry(trip.StartDate!.Value, checkIn, now);
        var posts = new List<TripChatPost>();
        var pushes = new List<TripPendingPush>();
        var updated = new List<Guid>();
        var counted = new List<Guid>();

        if (candidates.Count > 0 || stayMerges.Count > 0)
        {
            // D5: the places are read from the stored plan by the server (one indexed read), never from the body.
            var places = await outingPlaces.ReadAsync(trip.Id, http.RequestAborted);
            var context = BuildStayContext(trip, places, checkIn, checkOut, travellerName, request.SharePhone);
            var contextJson = JsonSerializer.Serialize(context, TripJson.Options);
            var isUrgent = TripExecutionRules.IsUrgent(trip.StartDate!.Value, now);

            await unitOfWork.BeginTransactionAsync();
            try
            {
                // Parallel sends on one trip are serialised here; the write gate, the dates and the overlap and night-cap rules
                // are re-checked on fresh rows.
                var lockedTrip = await TripGuards.LockTripRowAsync(db, trip.Id);
                var gateNow = lockedTrip == null ? SocialErrorTypes.TripNotFound
                    : OutingWriteGate.Refusal(lockedTrip.State, lockedTrip.LockedAt, lockedTrip.HiddenByAdminAt, true);
                var datesNow = lockedTrip == null ? null : TripStayDates.Check(StayFacts(lockedTrip), checkIn, checkOut, TripExecutionRules.TodayIst(now));
                if (gateNow != null || datesNow != null)
                {
                    await unitOfWork.RollbackTransactionAsync();
                    await asks.ReleaseAllAsync();
                    return gateNow != null
                        ? ErrorResponse(SocialErrorTypes.StatusOf(gateNow), SocialErrorTypes.MessageOf(gateNow), gateNow)
                        : StayDateRefusal(datesNow!, lockedTrip!);
                }
                var fresh = await db.TripEnquiries.AsNoTracking()
                    .Where(x => x.TripId == trip.Id && x.Kind == TripEnquiryKinds.Stay && TripEnquiryStatuses.Open.Contains(x.Status))
                    .ToListAsync();
                var (mergesNow, candidatesNow) = RecheckUnderLock(fresh, stayMerges, candidates, checkIn, checkOut, items, skipped, now);
                if (mergesNow == null)
                {
                    await unitOfWork.RollbackTransactionAsync();
                    await asks.ReleaseAllAsync();
                    return Concurrent();
                }
                if (request.StepKey is { } capStep && candidatesNow.Count > 0)
                {
                    // Quiet asks free their place: 3 counted, 6 with the quiet ones.
                    var stepRows = await TripGuards.OpenStepRowsAsync(db, trip.Id, capStep);
                    var slots = TripStepSlotRules.Compute(stepRows, 0, now);
                    if (TripStepSlotRules.FullCase(slots, candidatesNow.Count, addingIsShortlistRow: false) is { } fullCase)
                    {
                        await unitOfWork.RollbackTransactionAsync();
                        await asks.ReleaseAllAsync();
                        return TripGuards.StepFullError(slots, fullCase, stepRows, now);
                    }
                }

                // Next to an Asked row of the same stay: the row takes the joined nights and the host is told again.
                var reRings = new List<StayRingRequest>();
                var nightsPushes = new List<(TripEnquiry Row, NotificationEvent Push)>();
                foreach (var row in mergesNow)
                {
                    var start = trip.StartDate!.Value;
                    var mergedIn = row.CheckIn!.Value < checkIn ? row.CheckIn.Value : checkIn;
                    var mergedOut = row.CheckOut!.Value > checkOut ? row.CheckOut.Value : checkOut;
                    var mergedContext = BuildStayContext(trip, places, mergedIn, mergedOut, travellerName,
                        request.SharePhone == true || TripEnquiryContexts.Read(row.ContextJson).PhoneShared == true);
                    row.CheckIn = mergedIn;
                    row.CheckOut = mergedOut;
                    row.ContextJson = JsonSerializer.Serialize(mergedContext, TripJson.Options);
                    row.ExpiresAt = TripExecutionRules.EnquiryExpiry(start, mergedIn, now).ExpiresAt;
                    row.IsUrgent = isUrgent;
                    row.UpdatedAt = now;
                    if (priceFacts.TryGetValue(row.ListingId, out var mergeFacts))
                        StayListedQuote.ApplyMerged(row, mergeFacts.Rooms, partyGuests, mergedIn, mergedOut, mergeFacts.Rules, TripJson.Options);
                    await db.SaveChangesAsync();

                    var rowConversation = row.ConversationId is { } rowConversationId
                        ? await db.Conversations.FirstOrDefaultAsync(c => c.Id == rowConversationId) : null;
                    if (rowConversation != null)
                        posts.Add(await chat.PostAsync(rowConversation, callerId, TripMessageTypes.Enquiry,
                            EnquiryCardPayload(row, mergedContext), mergedContext.Text));

                    items.Add(row);
                    updated.Add(row.Id);
                    // The "updated nights" push is an outbox row of this transaction (durable), one unique key per change.
                    var mergeArgs = rowConversation != null && staysById.TryGetValue(row.ListingId, out var mergeStay)
                        ? StayChatArgs(row, mergeStay, rowConversation, travellerName) : null;
                    nightsPushes.Add((row, EnquiryNightsUpdated(row, new TripPushContext(row.OwnerUserId ?? Guid.Empty, travellerName, row.ListingName, mergeArgs))));
                    reRings.Add(new StayRingRequest(row, travellerName, mergedContext.Adults, mergedContext.Kids, mergedContext.Rooms));
                }
                var reRung = await StayRingWriter.StageReRingsAsync(db, reRings, now);
                foreach (var (row, n) in nightsPushes)
                    StageOwnerPush(db, outbox, n, row.Id, now, live, reRung.Contains(row.Id), TripBulkRules.UpdateKey(row.Id, "upd", now));

                var newRows = new List<(TripEnquiry Row, StaySnapshot Stay, Conversation Conversation)>();
                foreach (var stay in candidatesNow)
                {
                    var conv = await conversations.GetOrCreateAsync(callerId, ListingKinds.Stay, stay.Id, skipRateLimit: true, skipNewAccountCooldown: true);
                    if (conv.Conversation == null || conv.Status is not (200 or 201))
                    {
                        if (conv.Status is 400 or 404 or 409)
                        {
                            skipped.Add(Skip(stay.Id, TripSkipReasons.NotAvailable));
                            continue;
                        }
                        await unitOfWork.RollbackTransactionAsync();
                        await asks.ReleaseAllAsync();
                        return ErrorResponse(conv.Status, conv.Message ?? "Could not start the chat.", conv.ErrorType ?? "BadRequest");
                    }

                    var listed = priceFacts.TryGetValue(stay.Id, out var facts)
                        ? StayListedQuote.Compute(facts.Rooms, partyGuests > 0 ? partyGuests : null, checkIn, askedNights, facts.Rules)
                        : null;
                    newRows.Add((new TripEnquiry
                    {
                        Id = Guid.NewGuid(),
                        TripId = trip.Id,
                        TravellerUserId = callerId,
                        OwnerUserId = stay.UserId,
                        Kind = TripEnquiryKinds.Stay,
                        ListingId = stay.Id,
                        ListingName = ListingName(stay),
                        ListingLatitude = stay.Latitude,
                        ListingLongitude = stay.Longitude,
                        Day = null,
                        CheckIn = checkIn,
                        CheckOut = checkOut,
                        ConversationId = conv.Conversation.Id,
                        ContextJson = contextJson,
                        Status = TripEnquiryStatuses.Asked,
                        ExpiresAt = expiresAt,
                        IsUrgent = isUrgent,
                        StepKey = request.StepKey,
                        ClientRequestId = staleIds.Contains(stay.Id) ? null : request.ClientRequestId,
                        ListedStayTotal = listed?.Total,
                        ListedStayBreakdownJson = listed == null ? null : JsonSerializer.Serialize(listed.Breakdown, TripJson.Options),
                        CreatedAt = now,
                        UpdatedAt = now,
                    }, stay, conv.Conversation));
                }

                // One SaveChanges for every new row; a parallel send that took a night answers with that row.
                var lost = await TripBulk.SaveRowsAsync(db, newRows.Select(x => x.Row).ToList(), IsOpenUniqueViolation);
                var rings = new List<StayRingRequest>();
                var newPushes = new List<(TripEnquiry Row, NotificationEvent Push)>();
                foreach (var (e, stay, conversation) in newRows)
                {
                    if (lost.Contains(e))
                    {
                        var winner = await unitOfWork.TripEnquiries.FindOpenStayAsync(trip.Id, stay.Id);
                        if (winner != null && TripGuards.CoversNights(winner, checkIn, checkOut)) items.Add(winner);
                        else skipped.Add(Skip(stay.Id, winner != null ? TripSkipReasons.OpenForOtherNights : TripSkipReasons.AlreadyOpen));
                        continue;
                    }

                    posts.Add(await chat.PostAsync(conversation, callerId, TripMessageTypes.Enquiry,
                        EnquiryCardPayload(e, context), context.Text));
                    created.Add(e.Id);
                    items.Add(e);
                    var pushContext = new TripPushContext(stay.UserId, travellerName, e.ListingName, StayChatArgs(e, stay, conversation, travellerName));
                    newPushes.Add((e, TripNotifications.TripEnquiryReceived(e, pushContext)));
                    rings.Add(new StayRingRequest(e, travellerName, context.Adults, context.Kids, context.Rooms));
                }
                // Stay enquiry ring: outbox rows of this same transaction. The inbox row is always written; its phone push goes only
                // when the enquiry does not ring (switch off, stay not live, or a ring without a missed-ring fallback).
                var rung = await StayRingWriter.StageRingsAsync(db, rings, now);
                foreach (var (e, n) in newPushes)
                    StageOwnerPush(db, outbox, n, e.Id, now, live, rung.Contains(e.Id));

                var sentIds = newRows.Where(x => created.Contains(x.Row.Id)).Select(x => x.Stay.Id).ToList();
                if (sentIds.Count > 0)
                {
                    counted.AddRange(sentIds);
                    await unitOfWork.TripShortlist.MarkSentAsync(trip.Id, request.StepKey, sentIds, now);
                }
                await db.SaveChangesAsync();
                await unitOfWork.CommitTransactionAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                // The host answered the enquiry while its nights were being joined.
                await unitOfWork.RollbackTransactionAsync();
                await asks.ReleaseAllAsync();
                return Concurrent();
            }
            catch
            {
                await unitOfWork.RollbackTransactionAsync();
                await asks.ReleaseAllAsync();
                throw;
            }
        }

        // Host counters are bumped after commit: inside the transaction they would hold the host row lock while parallel travellers queue on a popular stay.
        if (counted.Count > 0)
            await db.StayListings.Where(x => counted.Contains(x.Id))
                .ExecuteUpdateAsync(x => x.SetProperty(y => y.TripEnquiriesReceived, y => y.TripEnquiriesReceived + 1));

        // Hosts that could not be asked leave the shortlist, whether or not anything was sent.
        await TripBulk.CloseUnavailableAsync(db, trip.Id, request.StepKey, skipped.Select(x => (x.ListingId, x.Reason)), now, loggers.CreateLogger("TripBulk"));

        if (updated.Count == 0 && created.Count == 0) await asks.ReleaseAllAsync();
        outbox.Wake();
        await notifier.PublishLiveAsync(live);
        await AfterCommitAsync(chat, posts, pushes, unitOfWork, notifier, loggers);
        await TripBulk.FillOtherTripTitlesAsync(db, skipped);

        return BatchResponse(trip, new TripEnquiryBatchDto
        {
            Items = await TripEnquiryDtoBuilder.BuildManyAsync(unitOfWork, items, callerId, now),
            Skipped = skipped,
            Updated = updated,
            VeryShortNotice = veryShortNotice,
            Results = TripBulk.MarkFullOnDates(TripBulk.CopyOtherTrip(
                TripBulk.BuildResults(requested, created, updated, skipped.Select(x => (x.ListingId, x.Reason)), items, request.ClientRequestId),
                skipped), fullOnDates),
        }, http, replayOnly: created.Count == 0 && updated.Count == 0 && request.ClientRequestId != null && items.Count > 0 && toProcess.Count == 0);
    }

    // 201 for a send; 200 + Idempotent-Replay when the whole request was already sent under this clientRequestId.
    private static IResult BatchResponse(Trip trip, TripEnquiryBatchDto dto, HttpContext http, bool replayOnly)
    {
        if (!replayOnly) return CreatedResponse(dto, $"/api/v1/trips/{trip.Id}");
        http.Response.Headers[TripBulk.ReplayHeader] = "true";
        return OkResponse(dto);
    }

    // Chat target of the host push, built from rows already in hand (the repository builder costs five queries per push).
    private static string StayChatArgs(TripEnquiry e, StaySnapshot stay, Conversation conversation, string travellerName)
        => JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["conversationId"] = conversation.Id,
            ["listingType"] = conversation.ListingType,
            ["listingId"] = conversation.ListingId,
            ["stayTypeId"] = stay.StayTypeId,
            ["otherPartyId"] = e.TravellerUserId,
            ["otherPartyName"] = travellerName.Length == 0 ? "User" : travellerName,
            ["listingTitle"] = stay.Name ?? e.ListingName,
            ["area"] = stay.CityName ?? stay.DistrictName,
            ["isOwner"] = true,
            ["enquiryId"] = e.Id,
        });

    // Under the trip row lock: a joined row must still be the same Asked range (else null = concurrent change); a new
    // stay is answered with a fresh row that already holds the nights, skipped when the stay has another open row on the
    // trip, and every row must still fit the night cap.
    public static (List<TripEnquiry>? Merges, List<StaySnapshot> Candidates) RecheckUnderLock(
        List<TripEnquiry> fresh, List<TripEnquiry> stayMerges, List<StaySnapshot> candidates, DateOnly checkIn, DateOnly checkOut,
        List<TripEnquiry> items, List<TripSkippedDto> skipped, DateTime? nowUtc = null)
    {
        bool Fits(Guid listingId, int added) => nowUtc is { } at
            ? TripExecutionRules.FitsNightCap(fresh, listingId, added, checkIn, checkOut, at)
            : TripExecutionRules.FitsNightCap(fresh, listingId, added, checkIn, checkOut);
        var merges = new List<TripEnquiry>();
        var news = new List<StaySnapshot>();
        var added = 0;
        foreach (var row in stayMerges)
        {
            var now = fresh.FirstOrDefault(x => x.Id == row.Id);
            if (now == null || now.Status != TripEnquiryStatuses.Asked || now.CheckIn != row.CheckIn || now.CheckOut != row.CheckOut)
                return (null, news);
            if (!Fits(row.ListingId, added))
            {
                skipped.Add(Skip(row.ListingId, TripSkipReasons.LimitReached));
                continue;
            }
            merges.Add(row);
            added++;
        }

        foreach (var stay in candidates)
        {
            var mine = fresh.Where(x => x.ListingId == stay.Id).ToList();
            if (mine.FirstOrDefault(x => x.CheckIn <= checkIn && checkOut <= x.CheckOut) is { } holder)
            {
                items.Add(holder);
                continue;
            }
            if (mine.Count > 0)
            {
                skipped.Add(Skip(stay.Id, mine.Any(x => TripEnquiryStatuses.IsUnconfirmed(x.Status) || Overlaps(x, checkIn, checkOut))
                    ? TripSkipReasons.OpenForOtherNights : TripSkipReasons.AlreadyOpen));
                continue;
            }
            if (!Fits(stay.Id, added))
            {
                skipped.Add(Skip(stay.Id, TripSkipReasons.LimitReached));
                continue;
            }
            news.Add(stay);
            added++;
        }
        return (merges, news);
    }

    private static object EnquiryCardPayload(TripEnquiry e, TripEnquiryContext context) => new
    {
        enquiryId = e.Id,
        checkIn = IsoDate(e.CheckIn),
        checkOut = IsoDate(e.CheckOut),
        nights = TripExecutionRules.Nights(e.CheckIn, e.CheckOut),
        adults = context.Adults,
        kids = context.Kids,
        rooms = context.Rooms,
        text = context.Text,
    };

    // A ringing enquiry keeps its inbox row and live event, but its phone push is the ring alone (like a taxi ring).
    internal static void StageOwnerPush(ApplicationDbContext db, IOutboxWriter outbox, NotificationEvent n, Guid enquiryId, DateTime now,
        ICollection<NotificationEvent> live, bool rings, string? key = null)
    {
        if (!rings)
        {
            TripBulk.StagePush(db, outbox, n, enquiryId, now, live, key);
            return;
        }
        if (n.TargetUserId is null) return;
        db.NotificationEvents.Add(n);
        live.Add(n);
    }

    private static NotificationEvent EnquiryNightsUpdated(TripEnquiry e, TripPushContext ctx)
    {
        var n = TripNotifications.TripEnquiryReceived(e, ctx);
        n.Title += " (updated nights)";
        return n;
    }

    // The new nights touch the row's range (night before check-in or the check-out night) without overlapping it.
    private static bool Adjacent(TripEnquiry x, DateOnly checkIn, DateOnly checkOut)
        => x.CheckIn is { } a && x.CheckOut is { } b && (checkOut == a || checkIn == b);

    // ---------- POST /trips/enquiries/{id}/refresh-context ----------

    public const string ContextRefreshLimitType = "ContextRefreshLimit";
    public const int MaxContextRefreshes = 3;

    // The traveller sends the host the plan's current places and people (07 3.8): the row's dates stay, the context and text
    // are rebuilt from the stored plan. A refresh that changes nothing is free; each real one counts, three at most per row.
    public static async Task<IResult> RefreshContext(
        Guid id, ClaimsPrincipal principal, IUnitOfWork unitOfWork, ApplicationDbContext db, ITripChatService chat,
        ITripNotifier notifier, ILoggerFactory loggers, IOutingPlacesReader outingPlaces)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var callerId)) return UnauthorizedResponse();

        var e = await unitOfWork.TripEnquiries.GetByIdTrackedAsync(id);
        if (TripEnquiryAuth.RequireTraveller(e, callerId) is { } denied) return denied;
        if (e!.Kind != TripEnquiryKinds.Stay || e.TripId is not { } tripId || !TripEnquiryStatuses.IsOpen(e.Status)
            || e.CheckIn is not { } checkIn || e.CheckOut is not { } checkOut)
            return Closed("This enquiry is closed.");

        var trip = await db.Trips.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == tripId && t.OwnerUserId == callerId && t.State != OutingStates.Deleted);
        if (trip != null && TripGuards.TripNotCompleted(trip) is { } tripDone) return tripDone;
        if (trip == null) return Closed("This enquiry is closed.");

        var now = DateTime.UtcNow;
        var old = TripEnquiryDtoBuilder.ReadContext(e.ContextJson);
        var places = await outingPlaces.ReadAsync(tripId);
        var context = BuildStayContext(trip, places, checkIn, checkOut, ReadTravellerName(e), old.PhoneShared);
        if (ContextKey(context) == ContextKey(old))
            return OkResponse(await TripEnquiryDtoBuilder.BuildOneAsync(unitOfWork, e, callerId, now));
        if (e.ContextRefreshCount >= MaxContextRefreshes)
            return ConflictResponse("You already sent the host the new plan 3 times.", ContextRefreshLimitType);

        context.Rooms = old.Rooms;
        e.ContextJson = JsonSerializer.Serialize(context, TripJson.Options);
        e.ContextRefreshCount++;
        e.UpdatedAt = now;
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateConcurrencyException) { return Concurrent(); }
        await AfterCommitAsync(chat, [], [new TripPendingPush(e, e.OwnerUserId, StayPlanUpdated)], unitOfWork, notifier, loggers);
        return OkResponse(await TripEnquiryDtoBuilder.BuildOneAsync(unitOfWork, e, callerId, now));
    }

    private static NotificationEvent StayPlanUpdated(TripEnquiry e, TripPushContext ctx)
    {
        var n = TripNotifications.TripEnquiryReceived(e, ctx);
        n.Title = (e.IsUrgent ? "Urgent · " : string.Empty) + "Trip plan updated";
        n.Body = $"New places for {TripNotifications.Dates(e)}.";
        return n;
    }

    // What the host is told about the plan: places and people (the dates of the row never move here).
    private static string ContextKey(TripEnquiryContext c) =>
        JsonSerializer.Serialize(new { c.Places, c.Adults, c.Kids }, TripJson.Options);

    // ---------- POST /trips/enquiries/{id}/withdraw ----------

    public static async Task<IResult> Withdraw(
        Guid id, ClaimsPrincipal principal, IUnitOfWork unitOfWork, ApplicationDbContext db, ITripChatService chat,
        ITripNotifier notifier, ILoggerFactory loggers, IOutboxWriter? outbox = null, bool? undo = null)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var callerId)) return UnauthorizedResponse();

        var e = await unitOfWork.TripEnquiries.GetByIdTrackedAsync(id);
        if (TripEnquiryAuth.RequireTraveller(e, callerId) is { } denied) return denied;

        var now = DateTime.UtcNow;
        // Already closed (withdrawn, expired, declined, cancelled): nothing left to withdraw, answered as done with the row.
        if (TripEnquiryStatuses.IsTerminal(e!.Status))
            return OkResponse(await TripEnquiryDtoBuilder.BuildOneAsync(unitOfWork, e, callerId, now));
        if (!TripEnquiryStatuses.IsWithdrawable(e.Status))
            return Closed("This enquiry can no longer be withdrawn.");

        // Undo: the host push waits in the outbox until the undo window is over (restore deletes it).
        var delayed = undo == true && outbox != null && e.Kind == TripEnquiryKinds.Stay && e.OwnerUserId != null;
        var posts = new List<TripChatPost>();
        await unitOfWork.BeginTransactionAsync();
        try
        {
            e.Status = TripEnquiryStatuses.Closed;
            e.FailReason = TripCloseReasons.Withdrawn;
            e.UpdatedAt = now;
            await TripEnquiryOps.CloseOpenOfferAsync(db, chat, e, TripOfferStatuses.Superseded, TripCardStatuses.Superseded, posts, now);
            await db.SaveChangesAsync();
            await TripEnquiryOps.PostSystemAsync(db, chat, e, callerId, TripSystemLines.Withdrawn, posts);
            await TripBulk.CloseSentRowAsync(db, e, now);
            if (delayed)
            {
                var ownerId = e.OwnerUserId!.Value;
                var n = EnquiryWithdrawn(e, await unitOfWork.TripEnquiries.LoadPushContextAsync(e, ownerId));
                db.NotificationEvents.Add(n);
                outbox!.AddPush(new OutboxPushPayload(TripUndoRules.WithdrawKey(e.Id, now), ownerId, n.Id, n.Title, n.Body,
                    n.ActionRoute, n.ActionArgumentsJson, $"trip-enq-{e.Id:N}"), now.AddSeconds(TripUndoRules.HostPushDelaySeconds));
                await db.SaveChangesAsync();
            }
            await unitOfWork.CommitTransactionAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            await unitOfWork.RollbackTransactionAsync();
            return Concurrent();
        }
        catch
        {
            await unitOfWork.RollbackTransactionAsync();
            throw;
        }

        // The chat line alone sends no push, so the host or driver is told here.
        var pushes = delayed ? new List<TripPendingPush>() : new List<TripPendingPush> { new(e, e.OwnerUserId, EnquiryWithdrawn) };
        await AfterCommitAsync(chat, posts, pushes, unitOfWork, notifier, loggers);
        return OkResponse(await TripEnquiryDtoBuilder.BuildOneAsync(unitOfWork, e, callerId, now));
    }

    // ---------- POST /trips/enquiries/{id}/restore (Undo of a withdraw) ----------

    public static async Task<IResult> Restore(
        Guid id, ClaimsPrincipal principal, IUnitOfWork unitOfWork, ApplicationDbContext db, ITripChatService chat,
        ITripNotifier notifier, ILoggerFactory loggers)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var callerId)) return UnauthorizedResponse();

        var e = await unitOfWork.TripEnquiries.GetByIdTrackedAsync(id);
        if (TripEnquiryAuth.RequireTraveller(e, callerId) is { } denied) return denied;

        var now = DateTime.UtcNow;
        if (e!.Status is TripEnquiryStatuses.Asked or TripEnquiryStatuses.Offered)
            return OkResponse(await TripEnquiryDtoBuilder.BuildOneAsync(unitOfWork, e, callerId, now));
        if (!TripUndoRules.CanRestore(e, now)) return UndoOver();

        var stamp = e.UpdatedAt;
        var posts = new List<TripChatPost>();
        await unitOfWork.BeginTransactionAsync();
        try
        {
            if (e.TripId is { } lockId) await TripGuards.LockTripAsync(db, lockId);

            // Only a host push that has not left yet can be taken back (clock_timestamp: the relay claims at CreatedAt).
            var prefix = TripUndoRules.WithdrawKeyPrefix(e.Id) + "%";
            var payloads = await db.Database.SqlQuery<string>($"""
                DELETE FROM "OutboxMessages" WHERE "Key" LIKE {prefix} AND "PublishedAt" IS NULL AND "CreatedAt" > clock_timestamp()
                RETURNING "Payload" AS "Value"
                """).ToListAsync();
            if (payloads.Count == 0)
            {
                await unitOfWork.RollbackTransactionAsync();
                return UndoOver();
            }
            var inbox = payloads.Select(NotificationIdOf).Where(x => x != null).Select(x => x!.Value).ToList();
            if (inbox.Count > 0) await db.NotificationEvents.Where(n => inbox.Contains(n.Id)).ExecuteDeleteAsync();

            // The offer the withdraw superseded (same stamp) comes back while it is still valid.
            var offers = await db.TripOffers
                .Where(o => o.TripEnquiryId == e.Id && o.Kind == TripOfferKinds.Offer && o.Status == TripOfferStatuses.Superseded
                    && o.RespondedAt == stamp && o.ValidUntil > now)
                .ToListAsync();

            if (e.TripId is { } tripId && e.StepKey is { } stepKey)
            {
                var stepRows = await TripGuards.OpenStepRowsAsync(db, tripId, stepKey);
                var slots = TripStepSlotRules.Compute(stepRows, 0, now);
                var quiet = TripStepSlotRules.ComesBackQuiet(e, offers.Count > 0, now);
                if (TripStepSlotRules.RestoreCase(slots, quiet) is { } fullCase)
                {
                    await unitOfWork.RollbackTransactionAsync();
                    return TripGuards.StepFullError(slots, fullCase, stepRows, now);
                }
            }

            foreach (var offer in offers)
            {
                offer.Status = TripOfferStatuses.Pending;
                offer.RespondedAt = null;
                if (offer.MessageId is { } messageId && await chat.RewriteStatusAsync(messageId, TripCardStatuses.Pending) is { } post)
                    posts.Add(post);
            }

            e.Status = offers.Count > 0 ? TripEnquiryStatuses.Offered : TripEnquiryStatuses.Asked;
            e.FailReason = null;
            e.UpdatedAt = now;
            await db.SaveChangesAsync();

            if (e.TripId is { } rowTrip && e.StepKey is { } rowStep)
                await db.TripShortlistItems
                    .Where(x => x.TripId == rowTrip && x.StepKey == rowStep && x.ListingId == e.ListingId
                        && x.State == TripShortlistStates.Closed && x.ClosedReason == TripShortlistClosedReasons.Declined && x.ClosedAt == stamp)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(x => x.State, TripShortlistStates.Sent)
                        .SetProperty(x => x.ClosedReason, TripShortlistClosedReasons.Sent)
                        .SetProperty(x => x.ClosedAt, e.CreatedAt));
            await TripEnquiryOps.PostSystemAsync(db, chat, e, callerId, TripSystemLines.Restored, posts);
            await unitOfWork.CommitTransactionAsync();
        }
        catch (DbUpdateException ex) when (IsOpenUniqueViolation(ex))
        {
            await unitOfWork.RollbackTransactionAsync();
            return ConflictResponse("You already asked this stay again.", TripEnquiryErrorTypes.EnquiryAlreadyOpen);
        }
        catch (DbUpdateConcurrencyException)
        {
            await unitOfWork.RollbackTransactionAsync();
            return Concurrent();
        }
        catch
        {
            await unitOfWork.RollbackTransactionAsync();
            throw;
        }

        await AfterCommitAsync(chat, posts, [], unitOfWork, notifier, loggers);
        return OkResponse(await TripEnquiryDtoBuilder.BuildOneAsync(unitOfWork, e, callerId, now));
    }

    private static IResult UndoOver() => ConflictResponse("This can no longer be undone.", TripEnquiryErrorTypes.UndoWindowOver);

    private static Guid? NotificationIdOf(string payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            return doc.RootElement.TryGetProperty("notificationId", out var v) && v.ValueKind == JsonValueKind.String && v.TryGetGuid(out var g) ? g : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // A push decided inside a booking transaction: the inbox row and the outbox row commit with it (key unique per change), so a
    // broker or FCM outage after the commit never loses it. The hub event goes out after the commit (live).
    private static async Task StageAsync(
        IUnitOfWork unitOfWork, ApplicationDbContext db, IOutboxWriter outbox, TripEnquiry e, Guid? recipient,
        Func<TripEnquiry, TripPushContext, NotificationEvent> build, string kind, DateTime now, ICollection<NotificationEvent> live)
    {
        if (recipient is not { } userId) return;
        var context = await unitOfWork.TripEnquiries.LoadPushContextAsync(e, userId);
        TripBulk.StagePush(db, outbox, build(e, context), e.Id, now, live, TripBulkRules.UpdateKey(e.Id, kind, now));
    }

    // Existing TripTravellerCancelled type and route; only the wording says withdrawn.
    internal static NotificationEvent EnquiryWithdrawn(TripEnquiry e, TripPushContext ctx)
    {
        var n = TripNotifications.TripTravellerCancelled(e, ctx);
        var who = !string.IsNullOrWhiteSpace(ctx.TravellerName) ? ctx.TravellerName.Trim()
            : e.Kind == TripEnquiryKinds.Taxi ? "A traveller" : "A guest";
        n.Title = (e.IsUrgent ? "Urgent · " : string.Empty) + "Enquiry withdrawn";
        n.Body = $"{who} withdrew the enquiry for {TripNotifications.Dates(e)}.";
        return n;
    }

    // Same type and route; the trip dates moved and this unconfirmed row fell outside them.
    internal static NotificationEvent EnquiryClosedByDateChange(TripEnquiry e, TripPushContext ctx)
    {
        var n = TripNotifications.TripTravellerCancelled(e, ctx);
        var who = string.IsNullOrWhiteSpace(ctx.TravellerName) ? "The guest" : ctx.TravellerName.Trim();
        n.Title = (e.IsUrgent ? "Urgent · " : string.Empty) + "Enquiry closed";
        n.Body = $"{who} changed the trip dates. {TripNotifications.Dates(e)} is no longer needed.";
        return n;
    }

    // Same type and route; the trip got fewer days and this unconfirmed row has a night past the new end.
    internal static NotificationEvent EnquiryClosedByDaysCut(TripEnquiry e, TripPushContext ctx)
    {
        var n = EnquiryClosedByDateChange(e, ctx);
        var who = string.IsNullOrWhiteSpace(ctx.TravellerName) ? "The guest" : ctx.TravellerName.Trim();
        n.Body = $"{who} shortened the trip. {TripNotifications.Dates(e)} is no longer needed.";
        return n;
    }

    // ---------- POST /trips/enquiries/{id}/cancel (either side) ----------

    public static async Task<IResult> Cancel(
        Guid id, CancelTripEnquiryRequest request, IValidator<CancelTripEnquiryRequest> validator, ClaimsPrincipal principal,
        IUnitOfWork unitOfWork, ApplicationDbContext db, ITripChatService chat, ITripNotifier notifier,
        IRateLimitService rateLimiter, ILoggerFactory loggers, HttpContext http)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var callerId)) return UnauthorizedResponse();

        var validation = await validator.ValidateAsync(request);
        if (!validation.IsValid) return Invalid(validation);

        var e = await unitOfWork.TripEnquiries.GetByIdTrackedAsync(id);
        if (TripEnquiryAuth.RequireParty(e, callerId, principal, out var side) is { } denied) return denied;
        var byOwner = side == TripEnquiryAuth.Owner;
        if (byOwner)
        {
            if (await TripEnquiryAuth.RequireOwnerAsync(e, callerId, db) is { } notOwner) return notOwner;
            if (await RateLimitedAsync(rateLimiter, http, $"trip:owner:{callerId}", TripExecutionRules.OwnerActionsPerHour, Hour) is { } limited)
                return limited;
        }

        var now = DateTime.UtcNow;
        var cancelledStatus = byOwner ? TripEnquiryStatuses.CancelledByOwner : TripEnquiryStatuses.CancelledByTraveller;
        // Already closed by either side or by a timer: nothing left to cancel, answered as done with the row.
        if (TripEnquiryStatuses.IsTerminal(e!.Status))
            return OkResponse(await TripEnquiryDtoBuilder.BuildOneAsync(unitOfWork, e, callerId, now));
        if (!TripEnquiryStatuses.IsBooked(e.Status))
            return Closed("Only a confirmed booking can be cancelled.");
        if (e.CheckOut is { } checkOut && checkOut <= TripExecutionRules.TodayIst(now))
            return Closed(e.Kind == TripEnquiryKinds.Taxi ? "This trip has already ended." : "This stay has already ended.");

        var posts = new List<TripChatPost>();
        var pushes = new List<TripPendingPush>();
        await unitOfWork.BeginTransactionAsync();
        try
        {
            e.Status = cancelledStatus;
            e.CancelledAt = now;
            e.CancelledByUserId = callerId;
            e.CancelReason = TripTextSafety.CleanOrNull(request.Reason, TripExecutionRules.CancellationMax);
            e.UpdatedAt = now;
            await TripEnquiryOps.CloseOpenOfferAsync(db, chat, e, TripOfferStatuses.Superseded, TripCardStatuses.Superseded, posts, now);
            await db.SaveChangesAsync();
            await TripEnquiryOps.PostSystemAsync(db, chat, e, callerId,
                byOwner ? TripSystemLines.CancelledByOwner : TripSystemLines.CancelledByTraveller, posts);
            await TripBulk.CloseSentRowAsync(db, e, now);
            await unitOfWork.CommitTransactionAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            await unitOfWork.RollbackTransactionAsync();
            return Concurrent();
        }
        catch
        {
            await unitOfWork.RollbackTransactionAsync();
            throw;
        }

        pushes.Add(byOwner
            ? new TripPendingPush(e, e.TravellerUserId, TripNotifications.TripOwnerCancelled)
            : new TripPendingPush(e, e.OwnerUserId, TripNotifications.TripTravellerCancelled));
        await AfterCommitAsync(chat, posts, pushes, unitOfWork, notifier, loggers);
        return OkResponse(await TripEnquiryDtoBuilder.BuildOneAsync(unitOfWork, e, callerId, now));
    }

    // ---------- POST /trips/enquiries/{id}/offers/{offerId}/accept ----------

    public static async Task<IResult> AcceptOffer(
        Guid id, Guid offerId, AcceptTripOfferRequest request, IValidator<AcceptTripOfferRequest> validator, ClaimsPrincipal principal,
        IUnitOfWork unitOfWork, ApplicationDbContext db, ITripChatService chat, ITripNotifier notifier, ILoggerFactory loggers)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var callerId)) return UnauthorizedResponse();

        var validation = await validator.ValidateAsync(request);
        if (!validation.IsValid) return Invalid(validation);

        var e = await unitOfWork.TripEnquiries.GetByIdTrackedAsync(id);
        if (TripEnquiryAuth.RequireTraveller(e, callerId) is { } denied) return denied;
        var offer = await db.TripOffers.FirstOrDefaultAsync(o => o.Id == offerId && o.TripEnquiryId == id);
        if (offer == null) return ErrorResponse(404, "Offer not found", TripEnquiryErrorTypes.TripEnquiryNotFound);
        if (NotTravellerAnswerable(offer) is { } wrongKind) return wrongKind;
        if (!(offer.Status == TripOfferStatuses.Accepted && e!.AcceptedOfferId == offer.Id))
        {
            if (await TripGuards.TripNotCompletedAsync(db, e!.TripId) is { } completed) return completed;
            if (await TripGuards.ListingApprovedAsync(db, e.Kind, e.ListingId) is { } gone) return gone;
        }
        if (offer.Kind == TripOfferKinds.Revised)
            return await AcceptRevisedAsync(e!, offer, request, callerId, unitOfWork, db, chat, notifier, loggers);

        var now = DateTime.UtcNow;
        if (offer.Status == TripOfferStatuses.Accepted && e!.AcceptedOfferId == offer.Id)
            return OkResponse(await TripEnquiryDtoBuilder.BuildOneAsync(unitOfWork, e, callerId, now));
        if (TripEnquiryStatuses.IsTerminal(e!.Status) || e.TripId == null)
            return Closed("This enquiry is closed.");
        if (offer.Status == TripOfferStatuses.Expired || (offer.ValidUntil is { } validUntil && validUntil <= now))
            return ConflictResponse("This offer has expired.", TripEnquiryErrorTypes.OfferExpired);
        if (offer.Status != TripOfferStatuses.Pending || e.Status != TripEnquiryStatuses.Offered)
            return ConflictResponse("This offer is no longer open.", TripEnquiryErrorTypes.OfferNotPending);

        var checkIn = offer.CheckIn ?? e.CheckIn;
        var checkOut = offer.CheckOut ?? e.CheckOut;
        if (checkIn == null || checkOut == null) return Closed("This enquiry is closed.");
        var (tripStart, tripEnd) = await TripDatesAsync(db, e.TripId);
        if (OutsideTrip(tripStart, tripEnd, checkIn.Value, checkOut.Value) is { } outside) return outside;

        var posts = new List<TripChatPost>();
        var pushes = new List<TripPendingPush>();
        await unitOfWork.BeginTransactionAsync();
        try
        {
            if (await ApplyNightRulesAsync(db, chat, e, checkIn.Value, checkOut.Value, request.CloseOthers, request.ReplaceEnquiryId, callerId, posts, pushes, now) is { } conflict)
            {
                await unitOfWork.RollbackTransactionAsync();
                return conflict;
            }

            if (e.CheckIn != checkIn || e.CheckOut != checkOut)
                RebuildStayContext(e, TripEnquiryDtoBuilder.ReadContext(e.ContextJson), checkIn.Value, checkOut.Value);
            e.Status = TripEnquiryStatuses.ConfirmedByBoth;
            e.AcceptedOfferId = offer.Id;
            e.AgreedTotal = offer.Total;
            e.CheckIn = checkIn;
            e.CheckOut = checkOut;
            e.ConfirmedByTravellerAt = now;
            e.ConfirmedByOwnerAt = now;
            e.UpdatedAt = now;
            offer.Status = TripOfferStatuses.Accepted;
            if (e.TripId is { } bookedTrip && e.StepKey is { } bookedStep)
                await unitOfWork.TripShortlist.MarkBookedAsync(bookedTrip, bookedStep, null, now);
            offer.RespondedAt = now;
            await db.SaveChangesAsync();

            if (offer.MessageId is { } messageId && await chat.RewriteStatusAsync(messageId, TripCardStatuses.Accepted) is { } rewrite)
                posts.Add(rewrite);
            if (e.ConversationId is { } conversationId
                && await db.Conversations.FirstOrDefaultAsync(c => c.Id == conversationId) is { } conv)
            {
                posts.Add(await chat.PostAsync(conv, callerId, TripMessageTypes.OfferResponse,
                    OfferResponsePayload(e, offer, TripCardStatuses.Accepted), "Offer accepted"));
                posts.Add(await chat.PostSystemAsync(conv, callerId, TripSystemLines.ConfirmedBoth,
                    TripSystemLines.Text(TripSystemLines.ConfirmedBoth)));
            }
            await unitOfWork.CommitTransactionAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            await unitOfWork.RollbackTransactionAsync();
            return Concurrent();
        }
        catch (DbUpdateException ex) when (IsOpenUniqueViolation(ex))
        {
            await unitOfWork.RollbackTransactionAsync();
            return Concurrent();
        }
        catch
        {
            await unitOfWork.RollbackTransactionAsync();
            throw;
        }

        pushes.Add(new TripPendingPush(e, e.OwnerUserId, TripNotifications.TripOfferAccepted, Total: offer.Total));
        await AfterCommitAsync(chat, posts, pushes, unitOfWork, notifier, loggers);
        return OkResponse(await TripEnquiryDtoBuilder.BuildOneAsync(unitOfWork, e, callerId, now));
    }

    // ---------- POST /trips/enquiries/{id}/offers/{offerId}/decline ----------

    public static async Task<IResult> DeclineOffer(
        Guid id, Guid offerId, ClaimsPrincipal principal, IUnitOfWork unitOfWork, ApplicationDbContext db,
        ITripChatService chat, ITripNotifier notifier, ILoggerFactory loggers)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var callerId)) return UnauthorizedResponse();

        var e = await unitOfWork.TripEnquiries.GetByIdTrackedAsync(id);
        if (TripEnquiryAuth.RequireTraveller(e, callerId) is { } denied) return denied;
        var offer = await db.TripOffers.FirstOrDefaultAsync(o => o.Id == offerId && o.TripEnquiryId == id);
        if (offer == null) return ErrorResponse(404, "Offer not found", TripEnquiryErrorTypes.TripEnquiryNotFound);
        if (NotTravellerAnswerable(offer) is { } wrongKind) return wrongKind;
        if (offer.Kind == TripOfferKinds.Revised)
            return await KeepRevisedAsync(e!, offer, callerId, unitOfWork, db, chat, notifier, loggers);

        var now = DateTime.UtcNow;
        if (offer.Status == TripOfferStatuses.Declined && e!.Status == TripEnquiryStatuses.Declined)
            return OkResponse(await TripEnquiryDtoBuilder.BuildOneAsync(unitOfWork, e, callerId, now));
        if (TripEnquiryStatuses.IsTerminal(e!.Status))
            return Closed("This enquiry is closed.");
        if (offer.Status != TripOfferStatuses.Pending || e.Status != TripEnquiryStatuses.Offered)
            return ConflictResponse("This offer is no longer open.", TripEnquiryErrorTypes.OfferNotPending);

        var posts = new List<TripChatPost>();
        var pushes = new List<TripPendingPush>();
        await unitOfWork.BeginTransactionAsync();
        try
        {
            e.Status = TripEnquiryStatuses.Declined;
            e.UpdatedAt = now;
            offer.Status = TripOfferStatuses.Declined;
            offer.RespondedAt = now;
            await db.SaveChangesAsync();

            if (offer.MessageId is { } messageId && await chat.RewriteStatusAsync(messageId, TripCardStatuses.Declined) is { } rewrite)
                posts.Add(rewrite);
            if (e.ConversationId is { } conversationId
                && await db.Conversations.FirstOrDefaultAsync(c => c.Id == conversationId) is { } conv)
                posts.Add(await chat.PostAsync(conv, callerId, TripMessageTypes.OfferResponse,
                    OfferResponsePayload(e, offer, TripCardStatuses.Declined), "Offer declined"));
            await TripBulk.CloseSentRowAsync(db, e, now);
            await unitOfWork.CommitTransactionAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            await unitOfWork.RollbackTransactionAsync();
            return Concurrent();
        }
        catch
        {
            await unitOfWork.RollbackTransactionAsync();
            throw;
        }

        pushes.Add(new TripPendingPush(e, e.OwnerUserId, TripNotifications.TripOfferDeclined, Total: offer.Total));
        await AfterCommitAsync(chat, posts, pushes, unitOfWork, notifier, loggers);
        return OkResponse(await TripEnquiryDtoBuilder.BuildOneAsync(unitOfWork, e, callerId, now));
    }

    // ---------- POST /trips/enquiries/{id}/counter (guest proposes a price per night) ----------

    public static async Task<IResult> Counter(
        Guid id, CounterRequest request, IValidator<CounterRequest> validator, ClaimsPrincipal principal,
        IUnitOfWork unitOfWork, ApplicationDbContext db, ITripChatService chat, ITripNotifier notifier, ILoggerFactory loggers)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var callerId)) return UnauthorizedResponse();

        var validation = await validator.ValidateAsync(request);
        if (!validation.IsValid) return Invalid(validation);

        var found = await unitOfWork.TripEnquiries.GetByIdTrackedAsync(id);
        if (TripEnquiryAuth.RequireTraveller(found, callerId) is { } denied) return denied;
        var e = found!;
        if (await TripGuards.TripNotCompletedAsync(db, e.TripId) is { } completed) return completed;
        if (await TripGuards.ListingApprovedAsync(db, e.Kind, e.ListingId) is { } gone) return gone;

        if (e.Kind != TripEnquiryKinds.Stay || !TripEnquiryStatuses.IsUnconfirmed(e.Status) || e.TripId == null
            || e.ConversationId is not { } conversationId)
            return ConflictResponse("You can propose a price while the enquiry is open.", TripEnquiryErrorTypes.CounterNotAllowed);

        var now = DateTime.UtcNow;
        var tripStart = await db.Trips.AsNoTracking().Where(t => t.Id == e.TripId).Select(t => t.StartDate).FirstOrDefaultAsync();
        var offers = await unitOfWork.TripOffers.GetByEnquiryAsync(e.Id);
        var openCounter = offers.FirstOrDefault(o => o.Kind == TripOfferKinds.Counter && o.Status == TripOfferStatuses.Pending);

        // The counter answers the host's latest offer: its rooms, guests and dates at the guest's per-room price.
        var context = TripEnquiryDtoBuilder.ReadContext(e.ContextJson);
        var hostOffer = offers.Where(o => o.Kind == TripOfferKinds.Offer)
            .OrderBy(o => o.Status == TripOfferStatuses.Pending ? 0 : 1)
            .ThenByDescending(o => o.CreatedAt)
            .FirstOrDefault();
        var lines = TripOfferRules.CounterLines(
            hostOffer == null ? null : TripEnquiryDtoBuilder.ReadLines(hostOffer.LinesJson),
            request.PricePerNight, context.Rooms ?? 1, (context.Adults ?? 2) + (context.Kids ?? 0));
        var counterIn = hostOffer?.CheckIn ?? e.CheckIn;
        var counterOut = hostOffer?.CheckOut ?? e.CheckOut;
        var units = lines.Sum(l => l.Units);
        var roomName = lines[0].RoomName;
        var nights = Math.Max(1, TripExecutionRules.Nights(counterIn, counterOut));
        var total = TripExecutionRules.ComputeTotal(lines, nights);

        if (openCounter != null && openCounter.Total == total && openCounter.CheckIn == counterIn && openCounter.CheckOut == counterOut)
        {
            var current = await TripEnquiryDtoBuilder.BuildOneAsync(unitOfWork, e, callerId, now);
            return OkResponse(new TripOfferResultDto { Enquiry = current, Offer = current.PendingCounter ?? new TripOfferDto { Id = openCounter.Id } });
        }
        if (offers.Count(o => o.Kind == TripOfferKinds.Counter) >= TripOfferRules.MaxCounters)
            return ConflictResponse("You can propose a price 3 times.", TripEnquiryErrorTypes.CounterLimit);
        if (total > TripExecutionRules.MaxAmount) return BadRequestResponse(TripExecutionRules.TotalRangeMessage);

        var listed = await ListedPerNightAsync(db, e.ListingId, roomName);
        var note = TripTextSafety.CleanOrNull(request.Note, TripExecutionRules.NoteMax);
        var counter = new TripOffer
        {
            Id = Guid.NewGuid(),
            TripEnquiryId = e.Id,
            Kind = TripOfferKinds.Counter,
            SenderUserId = callerId,
            CheckIn = counterIn,
            CheckOut = counterOut,
            LinesJson = JsonSerializer.Serialize(lines, TripJson.Options),
            Nights = (short)nights,
            Total = total,
            Note = note,
            ValidUntil = null,
            Status = TripOfferStatuses.Pending,
            CreatedAt = now,
        };

        var posts = new List<TripChatPost>();
        await unitOfWork.BeginTransactionAsync();
        try
        {
            foreach (var old in offers.Where(o => o.Status == TripOfferStatuses.Pending
                && (o.Kind == TripOfferKinds.Offer || o.Kind == TripOfferKinds.Counter)))
            {
                old.Status = TripOfferStatuses.Superseded;
                old.RespondedAt ??= now;
                if (old.MessageId is { } oldMessage && await chat.RewriteStatusAsync(oldMessage, TripCardStatuses.Superseded) is { } rewrite)
                    posts.Add(rewrite);
            }

            if (await db.Conversations.FirstOrDefaultAsync(c => c.Id == conversationId) is { } conversation)
            {
                var post = await chat.PostAsync(conversation, callerId, TripMessageTypes.Counter, new
                {
                    enquiryId = e.Id,
                    offerId = counter.Id,
                    pricePerNight = request.PricePerNight,
                    units,
                    nights,
                    total,
                    checkIn = IsoDate(counterIn),
                    checkOut = IsoDate(counterOut),
                    lines,
                    listedPerNight = listed,
                    note,
                    status = TripCardStatuses.Pending,
                }, $"Proposed Rs {request.PricePerNight} per room per night");
                counter.MessageId = post.Message.Id;
                posts.Add(post);
            }

            db.TripOffers.Add(counter);
            e.Status = TripEnquiryStatuses.Countered;
            // The host gets the same reply window an offer gives the guest, so the counter never expires while he decides.
            if (tripStart is { } start && e.CheckIn is { } enquiryIn)
            {
                var hostWindow = TripExecutionRules.OfferValidUntil(start, enquiryIn, now);
                if (hostWindow > e.ExpiresAt) e.ExpiresAt = hostWindow;
            }
            e.UpdatedAt = now;
            await db.SaveChangesAsync();
            await unitOfWork.CommitTransactionAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            await unitOfWork.RollbackTransactionAsync();
            return Concurrent();
        }
        catch
        {
            await unitOfWork.RollbackTransactionAsync();
            throw;
        }

        await AfterCommitAsync(chat, posts,
            [new TripPendingPush(e, e.OwnerUserId,
                (row, ctx) => TripNotifications.TripCounterReceived(row, ctx with { CheckIn = counterIn, CheckOut = counterOut }),
                Total: request.PricePerNight)],
            unitOfWork, notifier, loggers);
        var dto = await TripEnquiryDtoBuilder.BuildOneAsync(unitOfWork, e, callerId, now);
        return CreatedResponse(
            new TripOfferResultDto { Enquiry = dto, Offer = dto.PendingCounter ?? new TripOfferDto { Id = counter.Id } },
            $"/api/v1/trips/enquiries/{e.Id}");
    }

    // ---------- POST /trips/enquiries/{id}/change-request (guest; price lock until the host accepts) ----------

    public static async Task<IResult> ChangeRequest(
        Guid id, ChangeRequestRequest request, IValidator<ChangeRequestRequest> validator, ClaimsPrincipal principal,
        IUnitOfWork unitOfWork, ApplicationDbContext db, ITripChatService chat, ITripNotifier notifier, ILoggerFactory loggers)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var callerId)) return UnauthorizedResponse();

        var validation = await validator.ValidateAsync(request);
        if (!validation.IsValid) return Invalid(validation);

        var found = await unitOfWork.TripEnquiries.GetByIdTrackedAsync(id);
        if (TripEnquiryAuth.RequireTraveller(found, callerId) is { } denied) return denied;
        var e = found!;
        if (await TripGuards.TripNotCompletedAsync(db, e.TripId) is { } completed) return completed;
        if (await TripGuards.ListingApprovedAsync(db, e.Kind, e.ListingId) is { } gone) return gone;

        if (e.Kind != TripEnquiryKinds.Stay || e.Status != TripEnquiryStatuses.ConfirmedByBoth
            || e.AcceptedOfferId == null
            || e.ConversationId is not { } conversationId || e.TripId is not { } tripId)
            return Closed("A change needs a booking confirmed by both.");

        var now = DateTime.UtcNow;
        var trip = await db.Trips.AsNoTracking().Where(t => t.Id == tripId)
            .Select(t => new { t.StartDate, t.EndDate }).FirstOrDefaultAsync();
        if (trip?.StartDate is not { } start || trip.EndDate is not { } end) return Closed("This enquiry is closed.");
        // A stay already running keeps its past check-in; only a moved check-in or a check-out in the past is refused.
        var todayIst = TripExecutionRules.TodayIst(now);
        if ((request.CheckIn != e.CheckIn && request.CheckIn < todayIst) || request.CheckOut <= todayIst)
            return ErrorResponse(422, "That date has passed.", TripEnquiryErrorTypes.DayInPast);
        if (!TripDateRules.InsideTrip(start, end, request.CheckIn, request.CheckOut))
            return ErrorResponse(422, TripDateRules.OutsideTripMessage, TripEnquiryErrorTypes.OfferOutsideTrip);
        if (await FailedNightsBlockAsync(db, e, request.CheckIn, request.CheckOut) is { } failedNights) return failedNights;

        var offers = await unitOfWork.TripOffers.GetByEnquiryAsync(e.Id);
        if (offers.Any(o => o.Kind == TripOfferKinds.ChangeRequest && o.Status == TripOfferStatuses.Pending))
            return ConflictResponse("A change request is already waiting.", TripEnquiryErrorTypes.ChangeNotAllowed);
        var accepted = offers.FirstOrDefault(o => o.Id == e.AcceptedOfferId);
        if (accepted == null) return Closed("A change needs a booking confirmed by both.");

        var acceptedLines = TripEnquiryDtoBuilder.ReadLines(accepted.LinesJson);
        var context = TripEnquiryDtoBuilder.ReadContext(e.ContextJson);
        var oldRooms = acceptedLines.Count > 0 ? acceptedLines.Sum(l => l.Units) : context.Rooms ?? 1;
        var oldKids = context.Kids ?? 0;
        if (request.CheckIn == e.CheckIn && request.CheckOut == e.CheckOut
            && request.Adults == context.Adults && request.Kids == oldKids && request.Rooms == oldRooms)
            return ErrorResponse(422, "Change the dates, people or rooms first.", TripEnquiryErrorTypes.NothingChanged);

        var roomCaps = (await db.StayRooms.AsNoTracking()
                .Where(r => r.StayListingId == e.ListingId)
                .Select(r => new { r.RoomName, r.MaxGuests })
                .ToListAsync())
            .GroupBy(r => r.RoomName.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => (int)g.Max(r => r.MaxGuests), StringComparer.OrdinalIgnoreCase);
        var lines = TripOfferRules.ChangeLines(acceptedLines, request.Rooms, request.Adults + request.Kids, roomCaps);
        if (lines == null)
            return ErrorResponse(422, "These rooms cannot seat everyone. Add a room.", TripEnquiryErrorTypes.PartyDoesNotFit);
        var nights = request.CheckOut.DayNumber - request.CheckIn.DayNumber;
        var total = TripExecutionRules.ComputeTotal(lines, nights);
        if (total < TripExecutionRules.MinAmount || total > TripExecutionRules.MaxAmount)
            return BadRequestResponse(TripExecutionRules.TotalRangeMessage);

        var note = TripTextSafety.CleanOrNull(request.Note, TripExecutionRules.NoteMax);
        var change = new TripOffer
        {
            Id = Guid.NewGuid(),
            TripEnquiryId = e.Id,
            Kind = TripOfferKinds.ChangeRequest,
            SenderUserId = callerId,
            CheckIn = request.CheckIn,
            CheckOut = request.CheckOut,
            LinesJson = JsonSerializer.Serialize(lines, TripJson.Options),
            Nights = (short)nights,
            Total = total,
            Adults = (short)request.Adults,
            Kids = (short)request.Kids,
            Note = note,
            Inclusions = accepted.Inclusions,
            BalanceNote = accepted.BalanceNote,
            CancellationText = accepted.CancellationText,
            GstInvoice = accepted.GstInvoice,
            ValidUntil = TripExecutionRules.OfferValidUntil(start, request.CheckIn, now),
            Status = TripOfferStatuses.Pending,
            CreatedAt = now,
        };

        var posts = new List<TripChatPost>();
        await unitOfWork.BeginTransactionAsync();
        try
        {
            foreach (var old in offers.Where(o => o.Kind == TripOfferKinds.Revised && o.Status == TripOfferStatuses.Pending))
            {
                old.Status = TripOfferStatuses.Superseded;
                old.RespondedAt ??= now;
                if (old.MessageId is { } oldMessage && await chat.RewriteStatusAsync(oldMessage, TripCardStatuses.Superseded) is { } rewrite)
                    posts.Add(rewrite);
            }

            if (await db.Conversations.FirstOrDefaultAsync(c => c.Id == conversationId) is { } conversation)
            {
                var post = await chat.PostAsync(conversation, callerId, TripMessageTypes.ChangeRequest, new
                {
                    enquiryId = e.Id,
                    offerId = change.Id,
                    oldCheckIn = IsoDate(e.CheckIn),
                    oldCheckOut = IsoDate(e.CheckOut),
                    checkIn = IsoDate(request.CheckIn),
                    checkOut = IsoDate(request.CheckOut),
                    oldAdults = context.Adults,
                    oldKids = context.Kids,
                    adults = request.Adults,
                    kids = request.Kids,
                    oldRooms,
                    rooms = request.Rooms,
                    oldTotal = e.AgreedTotal,
                    total,
                    nights,
                    lines,
                    note,
                    status = TripCardStatuses.Pending,
                }, "Change request");
                change.MessageId = post.Message.Id;
                posts.Add(post);
            }

            db.TripOffers.Add(change);
            e.UpdatedAt = now;
            await db.SaveChangesAsync();
            await unitOfWork.CommitTransactionAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            await unitOfWork.RollbackTransactionAsync();
            return Concurrent();
        }
        catch
        {
            await unitOfWork.RollbackTransactionAsync();
            throw;
        }

        await AfterCommitAsync(chat, posts,
            [new TripPendingPush(e, e.OwnerUserId,
                (row, ctx) => TripNotifications.TripChangeRequest(
                    row, ctx with { CheckIn = request.CheckIn, CheckOut = request.CheckOut }, request.Adults, request.Kids),
                Total: total)],
            unitOfWork, notifier, loggers);
        var dto = await TripEnquiryDtoBuilder.BuildOneAsync(unitOfWork, e, callerId, now);
        return CreatedResponse(
            new TripOfferResultDto { Enquiry = dto, Offer = dto.PendingChange ?? new TripOfferDto { Id = change.Id } },
            $"/api/v1/trips/enquiries/{e.Id}");
    }

    // Stay row: the night's date is inside [CheckIn, CheckOut).
    private static bool Covers(TripEnquiry x, DateOnly date)
        => x.CheckIn is { } a && x.CheckOut is { } b && a <= date && date < b;

    internal static async Task<DateOnly?> TripStartAsync(ApplicationDbContext db, Guid? tripId)
        => tripId is not { } id ? null
            : await db.Trips.AsNoTracking().Where(t => t.Id == id).Select(t => t.StartDate).FirstOrDefaultAsync();

    private static async Task<(DateOnly? Start, DateOnly? End)> TripDatesAsync(ApplicationDbContext db, Guid? tripId)
    {
        if (tripId is not { } id) return (null, null);
        var row = await db.Trips.AsNoTracking().Where(t => t.Id == id).Select(t => new { t.StartDate, t.EndDate }).FirstOrDefaultAsync();
        return (row?.StartDate, row?.EndDate);
    }

    // A dated trip only books nights inside it (check-out on the leaving day at the latest).
    private static IResult? OutsideTrip(DateOnly? start, DateOnly? end, DateOnly checkIn, DateOnly checkOut)
        => start is { } s && end is { } t && !TripDateRules.InsideTrip(s, t, checkIn, checkOut)
            ? ErrorResponse(422, TripDateRules.OutsideTripMessage, TripEnquiryErrorTypes.OfferOutsideTrip)
            : null;

    // Nights this host could not give (a Problem split them off) are never booked back onto the same stay by a change.
    internal static async Task<IResult?> FailedNightsBlockAsync(ApplicationDbContext db, TripEnquiry e, DateOnly checkIn, DateOnly checkOut)
    {
        if (e.TripId is not { } tripId) return null;
        var failed = await db.TripEnquiries.AsNoTracking()
            .Where(x => x.TripId == tripId && x.Kind == TripEnquiryKinds.Stay && x.ListingId == e.ListingId && x.Id != e.Id
                && x.Status == TripEnquiryStatuses.Failed && x.FailReason == TripFailReasons.ProblemHostNoRoom)
            .Select(x => new { x.CheckIn, x.CheckOut })
            .ToListAsync();
        return failed.Any(x => x.CheckIn is { } a && x.CheckOut is { } b && TripExecutionRules.NightsOverlap(a, b, checkIn, checkOut))
            ? ErrorResponse(422, "The host could not give the room on some of these nights.", TripEnquiryErrorTypes.NightFailed)
            : null;
    }

    // Counters and change requests are answered by the host, never through the guest's accept / decline.
    private static IResult? NotTravellerAnswerable(TripOffer offer) => offer.Kind switch
    {
        TripOfferKinds.ChangeRequest => ConflictResponse("Only the host can answer a change request.", TripEnquiryErrorTypes.OfferNotPending),
        TripOfferKinds.Counter => ConflictResponse("This offer is no longer open.", TripEnquiryErrorTypes.OfferNotPending),
        _ => null,
    };

    // Accept new price: the only guest path that moves the snapshot (TripOfferRules.MovesSnapshot).
    private static async Task<IResult> AcceptRevisedAsync(
        TripEnquiry e, TripOffer offer, AcceptTripOfferRequest request, Guid callerId, IUnitOfWork unitOfWork,
        ApplicationDbContext db, ITripChatService chat, ITripNotifier notifier, ILoggerFactory loggers)
    {
        var now = DateTime.UtcNow;
        if (e.AcceptedOfferId == offer.Id) return OkResponse(await TripEnquiryDtoBuilder.BuildOneAsync(unitOfWork, e, callerId, now));
        if (TripEnquiryStatuses.IsTerminal(e.Status) || e.TripId == null) return Closed("This enquiry is closed.");
        if (offer.Status == TripOfferStatuses.Expired
            || (offer.Status == TripOfferStatuses.Pending && offer.ValidUntil is { } validUntil && validUntil <= now))
            return ConflictResponse("This offer has expired.", TripEnquiryErrorTypes.OfferExpired);
        if (offer.Status != TripOfferStatuses.Pending || e.Status != TripEnquiryStatuses.ConfirmedByBoth
            || offer.CheckIn is not { } checkIn || offer.CheckOut is not { } checkOut)
            return ConflictResponse("This offer is no longer open.", TripEnquiryErrorTypes.OfferNotPending);
        var (tripStart, tripEnd) = await TripDatesAsync(db, e.TripId);
        if (OutsideTrip(tripStart, tripEnd, checkIn, checkOut) is { } outside) return outside;
        if (await FailedNightsBlockAsync(db, e, checkIn, checkOut) is { } failedNights) return failedNights;

        var posts = new List<TripChatPost>();
        var pushes = new List<TripPendingPush>();
        await unitOfWork.BeginTransactionAsync();
        try
        {
            if (await ApplyNightRulesAsync(db, chat, e, checkIn, checkOut, request.CloseOthers, request.ReplaceEnquiryId, callerId, posts, pushes, now) is { } conflict)
            {
                await unitOfWork.RollbackTransactionAsync();
                return conflict;
            }

            if (e.AcceptedOfferId is { } oldId && await db.TripOffers.FirstOrDefaultAsync(o => o.Id == oldId) is { } old)
                old.Status = TripOfferStatuses.Superseded;
            // A change request was written against the old snapshot; it cannot stay open once the snapshot moves.
            var staleChanges = await db.TripOffers
                .Where(o => o.TripEnquiryId == e.Id && o.Kind == TripOfferKinds.ChangeRequest && o.Status == TripOfferStatuses.Pending)
                .ToListAsync();
            foreach (var stale in staleChanges)
            {
                stale.Status = TripOfferStatuses.Superseded;
                stale.RespondedAt ??= now;
                if (stale.MessageId is { } staleMessage && await chat.RewriteStatusAsync(staleMessage, TripCardStatuses.Superseded) is { } staleRewrite)
                    posts.Add(staleRewrite);
            }

            if (e.CheckIn != checkIn || e.CheckOut != checkOut)
                RebuildStayContext(e, TripEnquiryDtoBuilder.ReadContext(e.ContextJson), checkIn, checkOut);
            offer.Status = TripOfferStatuses.Accepted;
            if (e.TripId is { } bookedTrip && e.StepKey is { } bookedStep)
                await unitOfWork.TripShortlist.MarkBookedAsync(bookedTrip, bookedStep, null, now);
            offer.RespondedAt = now;
            e.AcceptedOfferId = offer.Id;
            e.AgreedTotal = offer.Total;
            e.CheckIn = checkIn;
            e.CheckOut = checkOut;
            e.UpdatedAt = now;
            await db.SaveChangesAsync();

            if (offer.MessageId is { } messageId && await chat.RewriteStatusAsync(messageId, TripCardStatuses.Accepted) is { } rewrite)
                posts.Add(rewrite);
            await TripEnquiryOps.PostSystemAsync(db, chat, e, callerId, TripSystemLines.RevisedAccepted, posts);
            await unitOfWork.CommitTransactionAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            await unitOfWork.RollbackTransactionAsync();
            return Concurrent();
        }
        catch (DbUpdateException ex) when (IsOpenUniqueViolation(ex))
        {
            await unitOfWork.RollbackTransactionAsync();
            return Concurrent();
        }
        catch
        {
            await unitOfWork.RollbackTransactionAsync();
            throw;
        }

        pushes.Add(new TripPendingPush(e, e.OwnerUserId, TripNotifications.TripOfferAccepted, Total: offer.Total));
        await AfterCommitAsync(chat, posts, pushes, unitOfWork, notifier, loggers);
        return OkResponse(await TripEnquiryDtoBuilder.BuildOneAsync(unitOfWork, e, callerId, now));
    }

    // Keep price: the revised row is declined, the booking stays exactly as it was.
    private static async Task<IResult> KeepRevisedAsync(
        TripEnquiry e, TripOffer offer, Guid callerId, IUnitOfWork unitOfWork, ApplicationDbContext db,
        ITripChatService chat, ITripNotifier notifier, ILoggerFactory loggers)
    {
        var now = DateTime.UtcNow;
        if (offer.Status == TripOfferStatuses.Declined) return OkResponse(await TripEnquiryDtoBuilder.BuildOneAsync(unitOfWork, e, callerId, now));
        if (TripEnquiryStatuses.IsTerminal(e.Status)) return Closed("This enquiry is closed.");
        if (offer.Status == TripOfferStatuses.Expired
            || (offer.Status == TripOfferStatuses.Pending && offer.ValidUntil is { } validUntil && validUntil <= now))
            return ConflictResponse("This offer has expired.", TripEnquiryErrorTypes.OfferExpired);
        if (offer.Status != TripOfferStatuses.Pending || e.Status != TripEnquiryStatuses.ConfirmedByBoth)
            return ConflictResponse("This offer is no longer open.", TripEnquiryErrorTypes.OfferNotPending);

        var posts = new List<TripChatPost>();
        await unitOfWork.BeginTransactionAsync();
        try
        {
            offer.Status = TripOfferStatuses.Declined;
            offer.RespondedAt = now;
            e.UpdatedAt = now;
            await db.SaveChangesAsync();

            if (offer.MessageId is { } messageId && await chat.RewriteStatusAsync(messageId, TripCardStatuses.Kept) is { } rewrite)
                posts.Add(rewrite);
            await TripEnquiryOps.PostSystemAsync(db, chat, e, callerId, TripSystemLines.RevisedKept, posts);
            await unitOfWork.CommitTransactionAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            await unitOfWork.RollbackTransactionAsync();
            return Concurrent();
        }
        catch
        {
            await unitOfWork.RollbackTransactionAsync();
            throw;
        }

        await AfterCommitAsync(chat, posts,
            [new TripPendingPush(e, e.OwnerUserId, TripNotifications.TripRevisedKept, Total: e.AgreedTotal)],
            unitOfWork, notifier, loggers);
        return OkResponse(await TripEnquiryDtoBuilder.BuildOneAsync(unitOfWork, e, callerId, now));
    }

    // The stay's own price of the room named on the open offer, shown next to the guest's price.
    private static async Task<int?> ListedPerNightAsync(ApplicationDbContext db, Guid stayId, string? roomName)
    {
        if (string.IsNullOrEmpty(roomName)) return null;
        return await db.StayRooms.AsNoTracking()
            .Where(r => r.StayListingId == stayId && r.RoomName == roomName)
            .Select(r => (int?)r.PricePerNight).FirstOrDefaultAsync();
    }


    // ---------- GET /trips/enquiries/{id} ----------

    public static async Task<IResult> GetOne(Guid id, ClaimsPrincipal principal, IUnitOfWork unitOfWork, ApplicationDbContext db)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var callerId)) return UnauthorizedResponse();

        var e = await unitOfWork.TripEnquiries.GetByIdAsync(id);
        if (TripEnquiryAuth.RequireParty(e, callerId, principal, out _) is { } denied) return denied;
        return OkResponse(await TripEnquiryDtoBuilder.BuildOneAsync(unitOfWork, e!, callerId, DateTime.UtcNow, db));
    }

    // ---------- GET /trips/enquiries/by-conversation/{conversationId} ----------

    public static async Task<IResult> GetByConversation(
        Guid conversationId, ClaimsPrincipal principal, IUnitOfWork unitOfWork, ApplicationDbContext db)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var callerId)) return UnauthorizedResponse();

        var isParty = await db.Conversations.AsNoTracking()
            .AnyAsync(c => c.Id == conversationId && (c.RenterId == callerId || c.OwnerId == callerId));
        if (!isParty) return TripEnquiryAuth.NotFound();

        var e = await unitOfWork.TripEnquiries.GetLatestByConversationAsync(conversationId);
        if (TripEnquiryAuth.RequireParty(e, callerId, principal, out _) != null) return TripEnquiryAuth.NotFound();
        return OkResponse(await TripEnquiryDtoBuilder.BuildOneAsync(unitOfWork, e!, callerId, DateTime.UtcNow, db));
    }

    // ---------- shared ----------

    internal static async Task AfterCommitAsync(
        ITripChatService chat, List<TripChatPost> posts, IReadOnlyList<TripPendingPush> pushes, IUnitOfWork unitOfWork,
        ITripNotifier notifier, ILoggerFactory loggers)
    {
        var logger = loggers.CreateLogger("TripEnquiry");
        try { await chat.AfterCommitAsync(posts); }
        catch (Exception ex) { logger.LogError(ex, "trip.chat.broadcast_failed"); }
        await TripPushSender.SendAsync(pushes, unitOfWork.TripEnquiries, notifier, logger);
    }

    // One stay per night: a confirmed row on any overlapping night blocks (409 with data) unless it is replaceId, whose
    // overlapping nights are cancelled by the guest here (the rest of it stays booked); closeOthers closes the other
    // unconfirmed rows on those nights. The target's own stay never keeps a second open row on those nights. No mutation on 409.
    // callerId must be the guest: it is the actor of the system lines.
    internal static async Task<IResult?> ApplyNightRulesAsync(
        ApplicationDbContext db, ITripChatService chat, TripEnquiry target, DateOnly checkIn, DateOnly checkOut,
        bool closeOthers, Guid? replaceId, Guid callerId, List<TripChatPost> posts, List<TripPendingPush> pushes, DateTime now)
    {
        if (target.TripId is not { } tripId) return null;
        // Parallel accepts on one trip run one after the other; the night rows are read after the lock.
        await TripGuards.LockTripAsync(db, tripId);
        // Complete and a take-down commit under the same lock or just before it: re-check after the lock.
        if (await TripGuards.TripNotCompletedAsync(db, tripId) is { } completed) return completed;
        if (await TripGuards.ListingApprovedAsync(db, target.Kind, target.ListingId) is { } gone) return gone;
        var others = await db.TripEnquiries
            .Where(x => x.TripId == tripId && x.Kind == TripEnquiryKinds.Stay && x.Id != target.Id
                && TripEnquiryStatuses.Open.Contains(x.Status))
            .ToListAsync();
        var overlapping = others.Where(x => Overlaps(x, checkIn, checkOut)).ToList();
        var confirmed = overlapping.Where(x => TripEnquiryStatuses.IsConfirmed(x.Status)).ToList();

        var blocking = confirmed.FirstOrDefault(x => x.Id != replaceId);
        if (blocking != null)
            return ErrorResponse(409, $"This night already has {blocking.ListingName}.", TripEnquiryErrorTypes.NightAlreadyConfirmed,
                new TripNightConflictDto { EnquiryId = blocking.Id, ListingName = blocking.ListingName });

        foreach (var replaced in confirmed)
            await ReplaceNightsAsync(db, chat, replaced, checkIn, checkOut, callerId, posts, pushes, now);

        // Same stay, same nights: the row being booked takes them, so the other open ask closes (else ix_tripenquiries_open_unique).
        foreach (var same in overlapping.Where(x => x.ListingId == target.ListingId && TripEnquiryStatuses.IsUnconfirmed(x.Status)))
        {
            same.Status = TripEnquiryStatuses.Closed;
            same.FailReason = TripCloseReasons.BookedElsewhere;
            same.UpdatedAt = now;
            await TripEnquiryOps.CloseOpenOfferAsync(db, chat, same, TripOfferStatuses.Superseded, TripCardStatuses.Superseded, posts, now);
        }

        if (closeOthers)
        {
            foreach (var other in overlapping.Where(x => x.ListingId != target.ListingId && TripEnquiryStatuses.IsUnconfirmed(x.Status)))
            {
                other.Status = TripEnquiryStatuses.Closed;
                other.FailReason = TripCloseReasons.BookedElsewhere;
                other.UpdatedAt = now;
                await TripEnquiryOps.CloseOpenOfferAsync(db, chat, other, TripOfferStatuses.Superseded, TripCardStatuses.Superseded, posts, now);
                await TripEnquiryOps.PostSystemAsync(db, chat, other, callerId, TripSystemLines.BookedElsewhere, posts);
            }
        }
        // Saved before the caller moves the target's Day: the filtered unique index is checked per statement.
        await db.SaveChangesAsync();
        return null;
    }

    // Per night: only the nights [checkIn, checkOut) are cancelled; the nights before and after stay booked at their share.
    private static async Task ReplaceNightsAsync(
        ApplicationDbContext db, ITripChatService chat, TripEnquiry replaced, DateOnly checkIn, DateOnly checkOut, Guid callerId,
        List<TripChatPost> posts, List<TripPendingPush> pushes, DateTime now)
    {
        var split = TripReplaceSplit.Plan(replaced, checkIn, checkOut, callerId, now);
        if (split.Kept is not { } kept)
        {
            await TripEnquiryOps.PostSystemAsync(db, chat, replaced, callerId, TripSystemLines.CancelledByTraveller, posts);
            pushes.Add(new TripPendingPush(replaced, replaced.OwnerUserId, TripNotifications.TripTravellerCancelled));
            return;
        }

        var cancelled = split.Cancelled;
        db.TripEnquiries.Add(cancelled);
        if (split.KeptAfter is { } keptAfter) db.TripEnquiries.Add(keptAfter);
        // Revised offers and change requests were written for the old range: none survives the split.
        await TripEnquiryOps.CloseOpenOfferAsync(db, chat, kept, TripOfferStatuses.Superseded, TripCardStatuses.Superseded, posts, now);

        var conversation = kept.ConversationId is { } conversationId
            ? await db.Conversations.FirstOrDefaultAsync(c => c.Id == conversationId)
            : null;
        IReadOnlyList<TripEnquiry> keptRows = split.KeptAfter is { } second ? [kept, second] : [kept];
        if (kept.AcceptedOfferId is { } acceptedId && await db.TripOffers.FirstOrDefaultAsync(o => o.Id == acceptedId) is { } accepted)
        {
            accepted.Status = TripOfferStatuses.Superseded;
            if (accepted.MessageId is { } oldCard && await chat.RewriteStatusAsync(oldCard, TripCardStatuses.Superseded) is { } rewrite)
                posts.Add(rewrite);
            foreach (var row in keptRows)
            {
                var shrunk = TripProblemSplit.ShrinkAcceptedOffer(accepted, row, now);
                if (conversation != null)
                {
                    var card = await chat.PostAsync(conversation, shrunk.SenderUserId, TripMessageTypes.Offer,
                        KeptOfferCardPayload(row, shrunk), $"Offer · Rs {shrunk.Total}");
                    shrunk.MessageId = card.Message.Id;
                    posts.Add(card);
                }
                db.TripOffers.Add(shrunk);
                row.AcceptedOfferId = shrunk.Id;
            }
        }

        var cut = TripReplaceSplit.NightsText(cancelled.CheckIn, cancelled.CheckOut);
        var keep = string.Join(" and ", keptRows.Select(r => TripReplaceSplit.NightsText(r.CheckIn, r.CheckOut)));
        if (conversation != null && cancelled.TravellerUserId is { } guestId)
            posts.Add(await chat.PostSystemAsync(conversation, guestId, TripSystemLines.CancelledByTraveller,
                $"The guest cancelled {cut}. The other nights stay booked."));
        pushes.Add(new TripPendingPush(cancelled, cancelled.OwnerUserId, NightsCancelled(cut, keep)));
    }

    private static Func<TripEnquiry, TripPushContext, NotificationEvent> NightsCancelled(string cut, string keep) => (e, ctx) =>
    {
        var n = TripNotifications.TripTravellerCancelled(e, ctx);
        n.Title = "Booking changed";
        n.Body = $"{TripDateText.FirstName(ctx.TravellerName)} cancelled {cut}. You keep {keep}.";
        return n;
    };

    private static object KeptOfferCardPayload(TripEnquiry kept, TripOffer shrunk) => new
    {
        enquiryId = kept.Id,
        offerId = shrunk.Id,
        checkIn = shrunk.CheckIn,
        checkOut = shrunk.CheckOut,
        nights = (int)shrunk.Nights,
        lines = TripEnquiryDtoBuilder.ReadLines(shrunk.LinesJson),
        total = shrunk.Total,
        listedPerNight = (int?)null,
        inclusions = shrunk.Inclusions,
        balanceNote = shrunk.BalanceNote,
        cancellationText = shrunk.CancellationText,
        gstInvoice = shrunk.GstInvoice,
        validUntil = shrunk.ValidUntil,
        status = TripCardStatuses.Accepted,
        datesDiffer = false,
    };

    // The stay row's context follows a new range [checkIn, checkOut) (offer accepted on other dates): people, places and
    // phone stay, the nights and the text follow.
    public static void RebuildStayContext(TripEnquiry e, TripEnquiryContext context, DateOnly checkIn, DateOnly checkOut)
    {
        context.Days = [];
        context.Nights = TripStayDates.Nights(checkIn, checkOut);
        context.Text = TripEnquiryText.BuildStay(context, checkIn, checkOut);
        e.ContextJson = JsonSerializer.Serialize(context, TripJson.Options);
    }

    // A racing write took the same stay (ux_tripenquiries_open_stay): answered as a concurrent change, never a 500.
    internal static bool IsOpenUniqueViolation(DbUpdateException ex)
        => ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: OpenUniqueIndex };

    public static TripStayFacts StayFacts(Trip trip)
        => new(trip.Kind, trip.DateMode, trip.StartDate, trip.EndDate, trip.WindowMonths);

    // 07 D14: rough dates = 409 TripDatesRequired {dateMode:"rough", windowMonths} (the app opens travel details once).
    public static IResult StayDateRefusal(TripStayDateError error, Trip trip)
        => ErrorResponse(error.Status, SocialErrorTypes.MessageOf(error.Type), error.Type,
            error.Type == SocialErrorTypes.TripDatesRequired
                ? new RentNearBy.Core.DTOs.TaxiRequests.TripDatesRequiredData { DateMode = OutingDateModes.WireRough, WindowMonths = trip.WindowMonths }
                : null);

    private static bool Overlaps(TripEnquiry x, DateOnly checkIn, DateOnly checkOut)
        => x.CheckIn is { } a && x.CheckOut is { } b && TripExecutionRules.NightsOverlap(a, b, checkIn, checkOut);

    // D7: a taxi row covers {CheckIn + (d - min(days))}, so it keeps its dates when the trip start moves.
    public static List<DateOnly> TaxiDates(TripEnquiry x)
    {
        if (x.CheckIn is not { } first) return [];
        if (TripEnquiryDtoBuilder.ReadDays(x.DaysJson) is { Length: > 0 } days)
        {
            var min = days.Min();
            return days.Distinct().Order().Select(d => first.AddDays(d - min)).ToList();
        }
        var dates = new List<DateOnly>();
        var end = x.CheckOut is { } last && last > first ? last : first.AddDays(1);
        for (var d = first; d < end; d = d.AddDays(1)) dates.Add(d);
        return dates;
    }

    // 07 3.6: the context a host reads. People = the stored adults / children (else the going count as adults); places = the
    // plan's place names, cleaned and cut (null when none); the text is D13 word for word.
    internal static TripEnquiryContext BuildStayContext(
        Trip trip, OutingPlaces places, DateOnly checkIn, DateOnly checkOut, string travellerName, bool? sharePhone)
    {
        var names = places.All.Select(p => TripTextSafety.Clean(p.Name, TaxiTripSnapshot.MaxPlaceLength))
            .Where(n => n.Length > 0).Distinct().Take(TaxiTripSnapshot.MaxPlaces).ToList();
        var context = new TripEnquiryContext
        {
            TripTitle = null,
            City = TripTextSafety.Clean(trip.CityName),
            Adults = trip.Adults ?? TaxiRequestCreateRules.PartyDefault(trip.MemberCount + 1),
            Kids = trip.Adults is null ? 0 : trip.Children ?? 0,
            Rooms = null,
            TravellerName = travellerName.Length == 0 ? null : travellerName,
            Days = [],
            Nights = TripStayDates.Nights(checkIn, checkOut),
            Places = names.Count == 0 ? null : names,
            PhoneShared = sharePhone == true ? true : null,
        };
        context.Text = TripEnquiryText.BuildStay(context, checkIn, checkOut);
        return context;
    }

    public sealed record StaySnapshot(
        Guid Id, Guid UserId, string? Name, string Status, bool AcceptingGuests, bool IsDeleted, double? Latitude, double? Longitude,
        Guid? StayTypeId, string? CityName, string? DistrictName, Guid? DistrictId);

    // One query for every requested stay.
    private static async Task<Dictionary<Guid, StaySnapshot>> LoadStaysAsync(ApplicationDbContext db, IReadOnlyCollection<Guid> stayIds)
        => stayIds.Count == 0
            ? []
            : (await db.StayListings.AsNoTracking()
                .Where(s => stayIds.Contains(s.Id))
                .Select(s => new StaySnapshot(
                    s.Id, s.UserId, s.Name, s.Status, s.AcceptingGuests, s.IsDeleted,
                    s.Latitude == null ? null : (double?)s.Latitude, s.Longitude == null ? null : (double?)s.Longitude,
                    s.StayTypeId, s.City != null ? s.City.Name : null, s.District != null ? s.District.Name : null, s.DistrictId))
                .ToListAsync()).ToDictionary(x => x.Id);

    private static string ListingName(StaySnapshot stay)
    {
        var name = TripTextSafety.Clean(stay.Name, 120);
        return name.Length == 0 ? "Stay" : name;
    }

    private static async Task<bool> IsBlockedAsync(IUnitOfWork unitOfWork, Guid a, Guid b)
        => await unitOfWork.UserBlocks.ExistsAsync(a, b) || await unitOfWork.UserBlocks.ExistsAsync(b, a);

    private static TripSkippedDto Skip(Guid listingId, string reason) => new() { ListingId = listingId, Reason = reason };

    // One count per request on both keys, held by the caller's lease (a daily denial gives the hourly permit back);
    // asksHeader adds X-Trip-Asks-Left (hourly asks left) to the answer, 2xx or 429.
    private static async Task<IResult?> EnquiryRateLimitedAsync(RateLimitPermits lease, HttpContext http, Guid userId, bool asksHeader = false)
    {
        var hourly = await lease.TakeAsync($"trip:enquiry:h:{userId}", TripExecutionRules.EnquiriesPerHour, Hour);
        if (asksHeader) http.Response.Headers[TripExecutionRules.AsksLeftHeader] = Math.Max(0, hourly.RemainingAttempts).ToString();
        if (!hourly.IsAllowed) return EnquiryLimited(http, hourly.RetryAfter ?? Hour);

        var daily = await lease.TakeAsync($"trip:enquiry:d:{userId}", TripExecutionRules.EnquiriesPerDay, Day24);
        return daily.IsAllowed ? null : EnquiryLimited(http, daily.RetryAfter ?? Day24);
    }

    private static IResult EnquiryLimited(HttpContext http, TimeSpan retryAfter)
    {
        http.Response.Headers["Retry-After"] = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
        return ErrorResponse(429, $"Up to {TripExecutionRules.EnquiriesPerHour} asks an hour and {TripExecutionRules.EnquiriesPerDay} a day.",
            TripEnquiryErrorTypes.EnquiryLimitReached, new { retryAfterSeconds = RateLimitRetry.Seconds(retryAfter) });
    }

    internal static async Task<IResult?> RateLimitedAsync(
        IRateLimitService rateLimiter, HttpContext http, string key, int max, TimeSpan window)
    {
        var rl = await rateLimiter.CheckAsync(key, max, window);
        if (rl.IsAllowed) return null;
        http.Response.Headers["Retry-After"] = ((int)(rl.RetryAfter ?? window).TotalSeconds).ToString();
        return TooManyRequestsResponse(http);
    }

    private static string IsoDate(DateOnly? d) => d?.ToString("yyyy-MM-dd") ?? string.Empty;

    private static string ReadTravellerName(TripEnquiry e)
        => TripEnquiryDtoBuilder.ReadContext(e.ContextJson).TravellerName ?? string.Empty;

    private static object OfferResponsePayload(TripEnquiry e, TripOffer offer, string answer) => new
    {
        enquiryId = e.Id,
        offerId = offer.Id,
        answer,
        total = offer.Total,
        checkIn = IsoDate(offer.CheckIn ?? e.CheckIn),
        checkOut = IsoDate(offer.CheckOut ?? e.CheckOut),
    };
}
