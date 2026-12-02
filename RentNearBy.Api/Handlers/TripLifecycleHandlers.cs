using System.Security.Claims;
using System.Text.Json;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using RentNearBy.Api.Validators;
using RentNearBy.Core.DTOs.Requests;
using RentNearBy.Core.DTOs.Responses;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Repositories;
using RentNearBy.Infrastructure.Services;
using RentNearBy.Infrastructure.Services.Outings;
using RentNearBy.Api.Handlers.Buddy;
using RentNearBy.Api.Handlers.Trips;
using static RentNearBy.Api.Extensions.ApiResults;

namespace RentNearBy.Api.Handlers;

// Trip-level lifecycle: problem, complete, mute, and the owner's report of a traveller. The day-by-day summary record was
// built on the removed plan document and is gone with it.
public static class TripLifecycleHandlers
{
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private static readonly TimeSpan Day24 = TimeSpan.FromHours(24);
    private const int ProblemsPerDay = 10;
    private const int ReportSubmitMax = 5;
    private const int ReportDetailsMax = 500;

    private static IResult TripNotFound() => ErrorResponse(404, "Trip not found", TripErrorTypes.TripNotFound);

    private static IResult Concurrent()
        => ConflictResponse("This trip just changed.", TripEnquiryErrorTypes.ConcurrentUpdate);

    // The kept nights as an accepted offer card (same shape as a sent offer).
    private static object KeptOfferPayload(TripEnquiry kept, TripOffer shrunk) => new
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

    // The enquiry id a stay/taxi report may carry: only the caller's own enquiry for this listing, else ignored.
    public static async Task<Guid?> OwnTripEnquiryIdAsync(IUnitOfWork unitOfWork, Guid? tripEnquiryId, Guid listingId, Guid callerId)
    {
        if (tripEnquiryId is not { } id) return null;
        var e = await unitOfWork.TripEnquiries.GetByIdAsync(id);
        return e != null && e.ListingId == listingId && e.TravellerUserId == callerId ? id : null;
    }

    // ---------- POST /trips/{tripId}/problems ----------

    // Plan day 1 = start date; a day before today's plan day is over.
    public static bool ProblemDayOver(DateOnly start, int day, DateOnly todayIst) => day < todayIst.DayNumber - start.DayNumber + 1;

    public static async Task<IResult> Problem(
        Guid tripId, TripProblemRequest request, IValidator<TripProblemRequest> validator, ClaimsPrincipal principal,
        IUnitOfWork unitOfWork, ApplicationDbContext db, ITripChatService chat, ITripNotifier notifier,
        IRateLimitService rateLimiter, ILoggerFactory loggers, HttpContext http)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var userId)) return UnauthorizedResponse();

        var validation = await validator.ValidateAsync(request);
        if (!validation.IsValid) return BadRequestResponse(validation.Errors[0].ErrorMessage);

        var trip = await unitOfWork.Trips.GetByIdForOwnerAsync(tripId, userId);
        if (trip == null) return TripNotFound();

        var now = DateTime.UtcNow;
        if (!TripReminderRules.ProblemAllowed(trip, TripExecutionRules.TodayIst(now)))
            return ErrorResponse(422, "Problem can be reported during the trip.", TripEnquiryErrorTypes.ProblemOutsideTrip);

        if (await TripEnquiryHandlers.RateLimitedAsync(rateLimiter, http, $"trip:problem:{userId}", ProblemsPerDay, Day24) is { } limited)
            return limited;

        TripEnquiry? e = null;
        if (TripProblemKinds.MarksBooking(request.Kind) && request.EnquiryId is { } enquiryId)
        {
            e = await unitOfWork.TripEnquiries.GetByIdTrackedAsync(enquiryId);
            if (e == null || e.TripId != tripId || e.TravellerUserId != userId || e.Kind != TripProblemKinds.ExpectedKind(request.Kind))
                return BadRequestResponse("That booking does not match the problem");
            // A day already over (e.g. the last night on the check-out morning) never fails a booking that was used.
            if (trip.StartDate is { } dayStart
                && ProblemDayOver(dayStart, request.Day, TripExecutionRules.TodayIst(now)))
                return ErrorResponse(422, "That day is already over.", TripEnquiryErrorTypes.ProblemOutsideTrip);
        }

        var posts = new List<TripChatPost>();
        var pushes = new List<TripPendingPush>();
        var marked = false;
        TripEnquiry? kept = null, failed = null;
        var log = new TripProblemLog
        {
            Id = Guid.NewGuid(),
            TripId = tripId,
            TripEnquiryId = e?.Id,
            Day = (short)request.Day,
            Kind = request.Kind,
            Note = TripTextSafety.CleanOrNull(request.Note, TripProblemRequestValidator.NoteMax),
            Latitude = request.Latitude,
            Longitude = request.Longitude,
            CreatedAt = now,
        };

        await unitOfWork.BeginTransactionAsync();
        try
        {
            db.TripProblemLogs.Add(log);
            var tripStart = trip.StartDate;
            if (e != null && tripStart is { } start && TripEnquiryStatuses.IsBooked(e.Status)
                && TripProblemSplit.Affects(e, start, request.Day))
            {
                // Only nights/days from the reported day on fail; the ones already used stay booked.
                (kept, failed) = TripProblemSplit.Plan(e, start, request.Day, now);
                marked = true;
                if (kept != null) db.TripEnquiries.Add(failed);
                log.TripEnquiryId = failed.Id;
                if (e.Kind == TripEnquiryKinds.Stay)
                {
                    // Pending revised offers and change requests were written for the old range: none survives the split.
                    await TripEnquiryOps.CloseOpenOfferAsync(db, chat, e, TripOfferStatuses.Superseded, TripCardStatuses.Superseded, posts, now);
                    if (kept != null && kept.AcceptedOfferId is { } acceptedId
                        && await db.TripOffers.FirstOrDefaultAsync(o => o.Id == acceptedId) is { } accepted)
                    {
                        var shrunk = TripProblemSplit.ShrinkAcceptedOffer(accepted, kept, now);
                        accepted.Status = TripOfferStatuses.Superseded;
                        if (accepted.MessageId is { } oldCard && await chat.RewriteStatusAsync(oldCard, TripCardStatuses.Superseded) is { } rewrite)
                            posts.Add(rewrite);
                        if (kept.ConversationId is { } keptConversationId
                            && await db.Conversations.FirstOrDefaultAsync(c => c.Id == keptConversationId) is { } conversation)
                        {
                            var card = await chat.PostAsync(conversation, shrunk.SenderUserId, TripMessageTypes.Offer,
                                KeptOfferPayload(kept, shrunk), $"Offer · Rs {shrunk.Total}");
                            shrunk.MessageId = card.Message.Id;
                            posts.Add(card);
                        }
                        db.TripOffers.Add(shrunk);
                        kept.AcceptedOfferId = shrunk.Id;
                    }
                    await TripEnquiryOps.PostSystemAsync(db, chat, failed, userId, TripSystemLines.ProblemHostNoRoom, posts);
                }
            }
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

        loggers.CreateLogger("TripLifecycle").LogInformation("trip.problem {Kind} {TripId}", request.Kind, tripId);
        if (marked && failed != null)
            pushes.Add(new TripPendingPush(failed, failed.OwnerUserId, TripNotifications.TripProblemReported));
        await TripEnquiryHandlers.AfterCommitAsync(chat, posts, pushes, unitOfWork, notifier, loggers);

        return CreatedResponse(new TripProblemResultDto
        {
            ProblemId = log.Id,
            Enquiry = e == null ? null : await TripEnquiryDtoBuilder.BuildOneAsync(unitOfWork, failed ?? e, userId, now),
            KeptEnquiry = kept == null ? null : await TripEnquiryDtoBuilder.BuildOneAsync(unitOfWork, kept, userId, now),
            Marked = marked,
        }, $"/api/v1/trips/{tripId}");
    }


    // ---------- POST /trips/{tripId}/complete ----------

    // The owner's complete is the outing rule (after the start day, never a rough plan, TripNotStarted); the hosts of
    // confirmed stays then see a system line, best effort.
    public static async Task<IResult> Complete(
        Guid tripId, ClaimsPrincipal principal, HttpContext http, IRateLimitService limiter, OutingService outings,
        IUnitOfWork unitOfWork, ApplicationDbContext db, ITripChatService chat, ILoggerFactory loggers, CancellationToken ct)
    {
        var result = await TripItemHandlers.Complete(tripId, principal, http, limiter, outings, ct);
        if (BuddyHttp.IsSuccess(result) && UsersHandlers.TryGetUserId(principal, out var userId))
            await PostCompletedLinesAsync(unitOfWork, db, chat, loggers, tripId, userId);
        return result;
    }

    // Best effort: the hosts of confirmed stays see that the trip ended; a failure never undoes the completion.
    private static async Task PostCompletedLinesAsync(
        IUnitOfWork unitOfWork, ApplicationDbContext db, ITripChatService chat, ILoggerFactory loggers, Guid tripId, Guid userId)
    {
        var posts = new List<TripChatPost>();
        try
        {
            var stays = await db.TripEnquiries.AsNoTracking()
                .Where(e => e.TripId == tripId && e.Kind == TripEnquiryKinds.Stay && e.ConversationId != null
                    && e.Status == TripEnquiryStatuses.ConfirmedByBoth)
                .ToListAsync();
            if (stays.Count == 0) return;

            await unitOfWork.BeginTransactionAsync();
            try
            {
                foreach (var e in stays)
                    await TripEnquiryOps.PostSystemAsync(db, chat, e, userId, TripSystemLines.TripCompleted, posts);
                await db.SaveChangesAsync();
                await unitOfWork.CommitTransactionAsync();
            }
            catch
            {
                await unitOfWork.RollbackTransactionAsync();
                posts.Clear();
                throw;
            }
            await chat.AfterCommitAsync(posts);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            loggers.CreateLogger("TripLifecycle").LogWarning(ex, "trip.completed.lines_failed {TripId}", tripId);
        }
    }

    // ---------- PUT /trips/{tripId}/mute ----------

    // Mute silences the owner's own date reminders. Answers the outing page.
    public static async Task<IResult> Mute(
        Guid tripId, MuteTripRequest request, ClaimsPrincipal principal, IUnitOfWork unitOfWork, OutingReader reader, CancellationToken ct)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var userId)) return UnauthorizedResponse();

        var trip = await unitOfWork.Trips.GetByIdForOwnerAsync(tripId, userId);
        if (trip == null) return TripNotFound();

        var now = DateTime.UtcNow;
        var changed = request.Muted ? trip.MutedAt == null : trip.MutedAt != null;
        if (changed)
        {
            trip.MutedAt = request.Muted ? now : null;
            trip.UpdatedAt = now;
            await unitOfWork.SaveChangesAsync();
        }

        return await reader.PageAsync(userId, tripId, ct) is { } page ? OkResponse(page) : TripNotFound();
    }

    // ---------- POST /trips/enquiries/{id}/report-traveller ----------

    public static async Task<IResult> ReportTraveller(
        Guid id, ReportTravellerRequest request, IValidator<ReportTravellerRequest> validator, ClaimsPrincipal principal,
        IUnitOfWork unitOfWork, ApplicationDbContext db, IRabbitMqPublisher publisher, IRateLimitService rateLimiter,
        HttpContext http)
    {
        if (!UsersHandlers.TryGetUserId(principal, out var callerId)) return UnauthorizedResponse();

        var validation = await validator.ValidateAsync(request);
        if (!validation.IsValid) return BadRequestResponse(validation.Errors[0].ErrorMessage);

        var e = await unitOfWork.TripEnquiries.GetByIdTrackedAsync(id);
        if (await TripEnquiryAuth.RequireOwnerAsync(e, callerId, db) is { } denied) return denied;
        if (await TripEnquiryHandlers.RateLimitedAsync(
                rateLimiter, http, $"trip:owner:{callerId}", TripExecutionRules.OwnerActionsPerHour, Hour) is { } limited)
            return limited;
        if (await TripEnquiryHandlers.RateLimitedAsync(rateLimiter, http, $"report:submit:{callerId}", ReportSubmitMax, Hour) is { } reportLimited)
            return reportLimited;

        if (e!.TravellerUserId is not { } travellerId)
            return ConflictResponse("This traveller left Bakhli.", TripEnquiryErrorTypes.TripEnquiryClosed);

        var reason = await unitOfWork.ReportReasons.GetByIdAsync(request.ReasonId);
        if (reason == null) return BadRequestResponse("Invalid reason");

        var reporter = await unitOfWork.Users.GetByIdAsync(callerId);
        var traveller = await unitOfWork.Users.GetByIdAsync(travellerId);

        var report = new ListingReport
        {
            Id = Guid.NewGuid(),
            ListingId = e.Id,
            ListingType = ListingReportTypes.TripEnquiry,
            ReporterUserId = callerId,
            ReporterName = reporter?.Name ?? "Unknown",
            ReporterMobile = reporter?.PhoneNumber ?? "",
            ReportedUserId = travellerId,
            ReportedName = traveller?.Name ?? "Unknown",
            ReportedMobile = traveller?.PhoneNumber ?? "",
            ReasonId = request.ReasonId,
            Details = TripTextSafety.Clean(request.Details, ReportDetailsMax),
            Status = "Pending",
            CreatedAt = DateTime.UtcNow,
            TripEnquiryId = e.Id,
        };

        await unitOfWork.ListingReports.AddAsync(report);
        try
        {
            await unitOfWork.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            return ConflictResponse("You have already reported this traveller");
        }

        var message = new ReportFiledMessage
        {
            OwnerId = callerId,
            ListingId = e.Id,
            ListingType = ListingReportTypes.TripEnquiry,
            ReasonName = reason.Name,
            ListingTitle = $"{TripDateText.FirstName(traveller?.Name)} · {e.ListingName}",
            NotifyOwner = false,
        };
        try { await publisher.PublishAsync("report.filed", JsonSerializer.Serialize(message)); }
        catch (Exception) { /* best-effort: the report row is already saved */ }

        return CreatedResponse(new { reportId = report.Id }, $"/api/v1/admin/reports/{report.Id}");
    }
}
