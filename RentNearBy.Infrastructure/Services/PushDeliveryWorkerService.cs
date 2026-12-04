using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Entities.TaxiRequests;
using RentNearBy.Core.Interfaces;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.TaxiRequests;
using RentNearBy.Infrastructure.Data;
using RentNearBy.Infrastructure.Repositories;

namespace RentNearBy.Infrastructure.Services;

public sealed record PushDelivery(ulong Tag, OutboxPushPayload? Payload, int Attempt);

public enum PushVerdict { Ack, Retry, Dead }

// A message on its way to a retry or dead queue. Partial: it replaces an original of which some recipients may be served.
public sealed record PushHop(ulong Tag, ConfirmedMessage Message, bool Partial);

// Verdicts in batch order. Replacements: what to publish again instead of the original (a fan-out page that reached only some
// of its users goes back with the others).
public sealed record PushBatchResult(IReadOnlyList<PushVerdict> Verdicts, IReadOnlyDictionary<int, OutboxPushPayload> Replacements);

public interface IPushDeliveryStore
{
    Task<IReadOnlyList<(Guid UserId, string Token)>> GetTokensAsync(IReadOnlyCollection<Guid> userIds, CancellationToken ct);
    Task<IReadOnlyDictionary<Guid, string>> GetNotificationTypesAsync(IReadOnlyCollection<Guid> notificationIds, CancellationToken ct);
    Task MarkInvalidAsync(IReadOnlyCollection<string> tokens, CancellationToken ct);

    // Ring offers among the ids that are no longer Ringing (answered, closed or gone).
    Task<IReadOnlySet<Guid>> GetEndedRingOffersAsync(IReadOnlyCollection<Guid> offerIds, CancellationToken ct);

    // The users among the ids whose live role is SEEKER.
    Task<IReadOnlySet<Guid>> GetSeekersAsync(IReadOnlyCollection<Guid> userIds, CancellationToken ct);

    // Stay rings: the enquiries among the ids that may no longer ring (no longer Asked, the stay not live, the owner not a Stay Owner,
    // or his ring switch off). Default: none, so a store without stay rings keeps its behaviour.
    Task<IReadOnlySet<Guid>> GetEndedStayRingsAsync(IReadOnlyCollection<Guid> enquiryIds, CancellationToken ct)
        => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>());
}

public sealed class PushDeliveryStore(IServiceScopeFactory scopeFactory) : IPushDeliveryStore
{
    public async Task<IReadOnlyList<(Guid UserId, string Token)>> GetTokensAsync(IReadOnlyCollection<Guid> userIds, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        return await new DeviceTokenRepository(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>()).GetValidByUserIdsAsync(userIds, ct);
    }

    public async Task<IReadOnlyDictionary<Guid, string>> GetNotificationTypesAsync(IReadOnlyCollection<Guid> notificationIds, CancellationToken ct)
    {
        if (notificationIds.Count == 0) return new Dictionary<Guid, string>();
        var ids = notificationIds.ToArray();
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await db.NotificationEvents.AsNoTracking().Where(n => ids.Contains(n.Id)).ToDictionaryAsync(n => n.Id, n => n.Type, ct);
    }

    public async Task MarkInvalidAsync(IReadOnlyCollection<string> tokens, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        await new DeviceTokenRepository(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>()).MarkInvalidManyAsync(tokens, ct);
    }

    public async Task<IReadOnlySet<Guid>> GetEndedRingOffersAsync(IReadOnlyCollection<Guid> offerIds, CancellationToken ct)
    {
        if (offerIds.Count == 0) return new HashSet<Guid>();
        var ids = offerIds.ToArray();
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var ringing = await db.Set<TaxiRequestOffer>().AsNoTracking()
            .Where(o => ids.Contains(o.Id) && o.Status == OfferStates.Ringing).Select(o => o.Id).ToListAsync(ct);
        return ids.Except(ringing).ToHashSet();
    }

    public async Task<IReadOnlySet<Guid>> GetSeekersAsync(IReadOnlyCollection<Guid> userIds, CancellationToken ct)
    {
        if (userIds.Count == 0) return new HashSet<Guid>();
        var ids = userIds.ToArray();
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var seekers = await db.Users.AsNoTracking()
            .Where(u => ids.Contains(u.Id) && u.RoleId == UserRoles.SeekerId).Select(u => u.Id).ToListAsync(ct);
        return seekers.ToHashSet();
    }

    public async Task<IReadOnlySet<Guid>> GetEndedStayRingsAsync(IReadOnlyCollection<Guid> enquiryIds, CancellationToken ct)
    {
        if (enquiryIds.Count == 0) return new HashSet<Guid>();
        var ids = enquiryIds.ToArray();
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var ringing = await db.TripEnquiries.AsNoTracking()
            .Where(e => ids.Contains(e.Id) && e.Kind == TripEnquiryKinds.Stay && e.Status == TripEnquiryStatuses.Asked
                && db.StayListings.Any(s => s.Id == e.ListingId && s.UserId == e.OwnerUserId && s.Status == StayStatuses.Approved && !s.IsDeleted
                    && s.EnquiryRingOn && s.User.RoleId == UserRoles.StayOwnerId))
            .Select(e => e.Id).ToListAsync(ct);
        return ids.Except(ringing).ToHashSet();
    }
}

// One batch: one token query, one NotificationEvent query, one role query (only when it holds a traveller push), FCM in chunks
// of 500, one UPDATE for dead tokens. Tokens are looked up here, at send time, so a queued push of a logged-out user reaches
// nobody (only a payload with its own token copy does).
// A recipient is served when any of his tokens took it; only an all-transient failure retries (so a three-device user never gets
// duplicates). A fan-out page (UserIds) is judged per user and only the users not served go round again.
// A payload past its ExpiresAtUtc is acked and counted, never sent.
// The message itself is PushContract.Build: data-only, high priority, with the recipient's id; a retry hop rebuilds it, so a
// ring's sentAt and TTL are those of this send.
public static class PushBatchProcessor
{
    public static Task<IReadOnlyList<PushVerdict>> ProcessAsync(
        IReadOnlyList<PushDelivery> batch, IPushDeliveryStore store, IFcmService fcm, ILogger logger, CancellationToken ct)
        => ProcessAsync(batch, store, fcm, logger, DateTime.UtcNow, ct);

    public static async Task<IReadOnlyList<PushVerdict>> ProcessAsync(
        IReadOnlyList<PushDelivery> batch, IPushDeliveryStore store, IFcmService fcm, ILogger logger, DateTime utcNow, CancellationToken ct)
        => (await RunAsync(batch, store, fcm, logger, utcNow, ct)).Verdicts;

    public static bool IsPage(OutboxPushPayload? payload) => payload?.UserIds is { Count: > 0 };

    private static IEnumerable<Guid> Recipients(OutboxPushPayload p) => IsPage(p) ? p.UserIds!.Distinct() : [p.UserId];

    public static async Task<PushBatchResult> RunAsync(
        IReadOnlyList<PushDelivery> batch, IPushDeliveryStore store, IFcmService fcm, ILogger logger, DateTime utcNow, CancellationToken ct)
    {
        var verdicts = new PushVerdict[batch.Count];
        var replacements = new Dictionary<int, OutboxPushPayload>();
        var result = new PushBatchResult(verdicts, replacements);
        var live = new List<int>(batch.Count);
        var expired = 0;
        for (var i = 0; i < batch.Count; i++)
        {
            var p = batch[i].Payload;
            if (p is null || (p.UserId == Guid.Empty && !IsPage(p))) verdicts[i] = PushVerdict.Dead;
            else if (IsExpired(p, utcNow)) { verdicts[i] = PushVerdict.Ack; expired++; }
            else live.Add(i);
        }
        if (expired > 0) logger.LogInformation("Dropped {Count} expired pushes without sending", expired);
        if (live.Count == 0) return result;

        // A ring whose offer the driver already answered (in-app list) or that already closed is acked, never sent.
        var ringOffers = live.Select(i => RingOfferId(batch[i].Payload!)).Where(id => id != null).Select(id => id!.Value).Distinct().ToList();
        if (ringOffers.Count > 0)
        {
            var ended = await store.GetEndedRingOffersAsync(ringOffers, ct);
            if (ended.Count > 0)
            {
                var before = live.Count;
                live.RemoveAll(i =>
                {
                    if (RingOfferId(batch[i].Payload!) is not { } id || !ended.Contains(id)) return false;
                    verdicts[i] = PushVerdict.Ack;
                    return true;
                });
                logger.LogInformation("Dropped {Count} rings of offers no longer ringing", before - live.Count);
                if (live.Count == 0) return result;
            }
        }

        // A stay ring or missed ring whose enquiry was answered or closed (or whose owner may no longer be rung) is acked, never sent.
        var stayRings = live.Select(i => StayRingEnquiryId(batch[i].Payload!)).Where(id => id != null).Select(id => id!.Value).Distinct().ToList();
        if (stayRings.Count > 0)
        {
            var ended = await store.GetEndedStayRingsAsync(stayRings, ct);
            if (ended.Count > 0)
            {
                var before = live.Count;
                live.RemoveAll(i =>
                {
                    if (StayRingEnquiryId(batch[i].Payload!) is not { } id || !ended.Contains(id)) return false;
                    verdicts[i] = PushVerdict.Ack;
                    return true;
                });
                logger.LogInformation("Dropped {Count} stay rings of enquiries no longer ringing", before - live.Count);
                if (live.Count == 0) return result;
            }
        }

        var userIds = live.SelectMany(i => Recipients(batch[i].Payload!)).Distinct().ToList();
        var eventIds = live.Select(i => batch[i].Payload!.NotificationId).Where(id => id != null).Select(id => id!.Value).Distinct().ToList();
        var tokenRows = await store.GetTokensAsync(userIds, ct);
        var tokens = tokenRows.ToLookup(r => r.UserId, r => r.Token);
        var types = await store.GetNotificationTypesAsync(eventIds, ct);

        // A traveller push reaches only an account whose live role is SEEKER; the inbox row stays (hidden from other roles).
        var travellerUsers = live.Select(i => batch[i].Payload!)
            .Where(p => HasType(p, types) && TravellerOnly.IsTravellerPush(TypeOf(p, types), p.Route))
            .SelectMany(Recipients).Distinct().ToList();
        IReadOnlySet<Guid> seekers = travellerUsers.Count == 0 ? new HashSet<Guid>() : await store.GetSeekersAsync(travellerUsers, ct);
        var notSeeker = 0;

        var specs = new List<FcmMessageSpec>();
        var owner = new List<(int Index, Guid UserId)>();
        foreach (var i in live)
        {
            var p = batch[i].Payload!;
            if (!HasType(p, types)) { verdicts[i] = PushVerdict.Ack; continue; }
            if (p.NotificationId is null && string.IsNullOrWhiteSpace(p.Kind))
                logger.LogWarning("Push {Key} names no type, sent as a trip reminder", p.Key);
            var type = TypeOf(p, types);
            var traveller = TravellerOnly.IsTravellerPush(type, p.Route);
            var shortened = false;
            foreach (var userId in Recipients(p))
            {
                if (traveller && !seekers.Contains(userId)) { notSeeker++; continue; }
                var userTokens = PushTargets.Tokens(p, tokens[userId]);
                if (userTokens.Count == 0) continue;
                var wire = PushContract.Build(p, userId, type, utcNow);
                shortened |= wire.Shortened;
                var tag = string.IsNullOrEmpty(p.Tag) ? p.Key : p.Tag;
                foreach (var token in userTokens)
                {
                    specs.Add(new FcmMessageSpec(token, p.Title, p.Body, wire.Data, tag, wire.CollapseKey, wire.TimeToLive));
                    owner.Add((i, userId));
                }
            }
            if (shortened) logger.LogWarning("Push {Key} was shortened to fit the FCM data limit", p.Key);
        }
        if (notSeeker > 0) logger.LogInformation("Dropped {Count} traveller pushes to accounts that are not seekers", notSeeker);
        if (specs.Count == 0) return result;

        IReadOnlyList<FcmSendOutcome> outcomes;
        try
        {
            outcomes = await fcm.SendEachAsync(specs, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "FCM batch call failed for {Count} sends", specs.Count);
            outcomes = Enumerable.Repeat(FcmSendOutcome.Failed, specs.Count).ToList();
        }

        var sent = new HashSet<(int, Guid)>();
        var transient = new HashSet<(int, Guid)>();
        var dead = new HashSet<string>();
        for (var s = 0; s < specs.Count; s++)
        {
            var outcome = s < outcomes.Count ? outcomes[s] : FcmSendOutcome.Failed;
            if (outcome == FcmSendOutcome.Sent) sent.Add(owner[s]);
            else if (outcome == FcmSendOutcome.InvalidToken) dead.Add(specs[s].Token);
            else transient.Add(owner[s]);
        }
        foreach (var message in owner.Distinct().GroupBy(o => o.Index))
        {
            var failed = message.Where(o => !sent.Contains(o) && transient.Contains(o)).Select(o => o.UserId).ToList();
            verdicts[message.Key] = failed.Count == 0 ? PushVerdict.Ack : PushVerdict.Retry;
            var p = batch[message.Key].Payload!;
            if (failed.Count > 0 && IsPage(p)) replacements[message.Key] = p with { UserIds = failed };
        }

        if (dead.Count > 0)
        {
            try { await store.MarkInvalidAsync(dead, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning(ex, "Could not mark {Count} dead tokens", dead.Count); }
        }
        return result;
    }

    public static bool IsExpired(OutboxPushPayload payload, DateTime utcNow)
        => payload.ExpiresAtUtc is { } expires && expires <= utcNow;

    // The offer of a real ring; a test ring (empty offerId) and every other push have none.
    public static Guid? RingOfferId(OutboxPushPayload payload)
        => payload.Kind == NotificationTypes.TaxiRequestRing && payload.NotificationId is null
            && payload.Data?.GetValueOrDefault("offerId") is { } raw && Guid.TryParse(raw, out var id) && id != Guid.Empty ? id : null;

    // The enquiry of a real stay ring or missed ring; a stay test ring (empty enquiryId) and every other push have none.
    public static Guid? StayRingEnquiryId(OutboxPushPayload payload)
        => payload.Kind is NotificationTypes.StayEnquiryRing or NotificationTypes.StayEnquiryRingMissed && payload.NotificationId is null
            && payload.Data?.GetValueOrDefault("enquiryId") is { } raw && Guid.TryParse(raw, out var id) && id != Guid.Empty ? id : null;

    // A push of an inbox row that is gone (deleted or rolled back) is acked, never sent.
    private static bool HasType(OutboxPushPayload p, IReadOnlyDictionary<Guid, string> types)
        => p.NotificationId is not { } id || types.ContainsKey(id);

    private static string TypeOf(OutboxPushPayload p, IReadOnlyDictionary<Guid, string> types)
        => p.NotificationId is { } id ? types[id]
            : !string.IsNullOrWhiteSpace(p.Kind) ? p.Kind
            : NotificationTypes.TripReminder;

    // Where a message that was not acked goes next; null = ack and drop (an expiring push past its last useful retry).
    public static string? HopRoute(PushDelivery delivery, PushVerdict verdict, DateTime utcNow)
    {
        if (verdict == PushVerdict.Ack) return null;
        if (verdict == PushVerdict.Dead || delivery.Payload is null) return RabbitTopology.DeadKey;
        return RabbitTopology.NextRoute(delivery.Attempt + 1, delivery.Payload.ExpiresAtUtc, utcNow);
    }
}

// Consumes push.send: prefetch 200, up to 200 messages or 150 ms per batch, two batch loops. Fan-out pages (UserIds) go to a
// third loop, one page at a time, so a ring never waits behind them. Retry hops go through the confirmed publisher (30 s, 5 min,
// 1 h, then push.dead) before the original is acked. Delivery is at-least-once; the app drops a repeat of the same tag and key.
public sealed class PushDeliveryWorkerService : BackgroundService
{
    public const int Prefetch = 200, MaxBatch = 200, BatchWaitMs = 150, Loops = 2, RepublishDelayMs = 5000;

    private readonly ConnectionFactory _factory;
    private readonly IPushDeliveryStore _store;
    private readonly IFcmService _fcm;
    private readonly IConfirmedPublisher _publisher;
    private readonly ILogger<PushDeliveryWorkerService> _logger;
    private readonly WorkerHeartbeats? _heartbeats;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public PushDeliveryWorkerService(
        IConfiguration configuration, IPushDeliveryStore store, IFcmService fcm, IConfirmedPublisher publisher, ILogger<PushDeliveryWorkerService> logger,
        WorkerHeartbeats? heartbeats = null)
    {
        _heartbeats = heartbeats;
        _store = store;
        _fcm = fcm;
        _publisher = publisher;
        _logger = logger;
        _factory = new ConnectionFactory
        {
            Uri = new Uri(RabbitMqUrl.Build(configuration)),
            RequestedHeartbeat = TimeSpan.FromSeconds(30),
            AutomaticRecoveryEnabled = true,
            ClientProvidedName = "rnb-push-consumer",
        };
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var connection = await _factory.CreateConnectionAsync(stoppingToken);
                await using var channel = await connection.CreateChannelAsync(
                    new CreateChannelOptions(false, false, null, consumerDispatchConcurrency: 2), cancellationToken: stoppingToken);
                await RabbitTopology.DeclareAsync(channel, stoppingToken);
                await channel.BasicQosAsync(0, Prefetch, false, stoppingToken);

                var inbox = Channel.CreateUnbounded<PushDelivery>();
                var pages = Channel.CreateUnbounded<PushDelivery>();
                var consumer = new AsyncEventingBasicConsumer(channel);
                consumer.ReceivedAsync += (_, ea) =>
                {
                    var delivery = Parse(ea);
                    (PushBatchProcessor.IsPage(delivery.Payload) ? pages : inbox).Writer.TryWrite(delivery);
                    return Task.CompletedTask;
                };
                await channel.BasicConsumeAsync(RabbitTopology.SendQueue, autoAck: false, consumer: consumer, cancellationToken: stoppingToken);
                _logger.LogInformation("PushDeliveryWorkerService consuming '{Queue}'", RabbitTopology.SendQueue);

                var loops = Enumerable.Range(0, Loops).Select(_ => LoopAsync(channel, inbox.Reader, MaxBatch, stoppingToken))
                    .Append(LoopAsync(channel, pages.Reader, 1, stoppingToken)).ToArray();
                await Task.WhenAny(loops.Append(BeatWhileConnectedAsync(channel, stoppingToken)));
                if (stoppingToken.IsCancellationRequested) break;
                throw new InvalidOperationException("push delivery loop stopped");
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "PushDeliveryWorkerService connection lost, reconnecting in 5 seconds");
                try { await Task.Delay(5000, stoppingToken); } catch (OperationCanceledException) { break; }
            }
        }
    }

    // The loops idle when the queue is empty, so liveness is a timer that beats only while the channel is open.
    private async Task BeatWhileConnectedAsync(IChannel channel, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        do
        {
            if (channel.IsOpen) _heartbeats?.Beat(WorkerNames.PushDelivery);
        }
        while (await timer.WaitForNextTickAsync(ct));
    }

    private async Task LoopAsync(IChannel channel, ChannelReader<PushDelivery> reader, int maxBatch, CancellationToken ct)
    {
        while (await reader.WaitToReadAsync(ct))
        {
            var batch = new List<PushDelivery>(maxBatch);
            using var window = CancellationTokenSource.CreateLinkedTokenSource(ct);
            window.CancelAfter(BatchWaitMs);
            try
            {
                while (batch.Count < maxBatch)
                {
                    if (reader.TryRead(out var next)) { batch.Add(next); continue; }
                    if (batch.Count == 0 || !await reader.WaitToReadAsync(window.Token)) break;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
            }
            if (batch.Count > 0) await HandleBatchAsync(channel, batch, ct);
        }
    }

    private async Task HandleBatchAsync(IChannel channel, List<PushDelivery> batch, CancellationToken ct)
    {
        IReadOnlyList<PushVerdict> verdicts;
        IReadOnlyDictionary<int, OutboxPushPayload> replacements = new Dictionary<int, OutboxPushPayload>();
        try
        {
            var result = await PushBatchProcessor.RunAsync(batch, _store, _fcm, _logger, DateTime.UtcNow, ct);
            (verdicts, replacements) = (result.Verdicts, result.Replacements);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Push batch of {Count} failed before sending, retrying all", batch.Count);
            verdicts = Enumerable.Repeat(PushVerdict.Retry, batch.Count).ToList();
        }

        var hops = new List<PushHop>();
        var now = DateTime.UtcNow;
        var dropped = 0;
        for (var i = 0; i < batch.Count; i++)
        {
            var route = PushBatchProcessor.HopRoute(batch[i], verdicts[i], now);
            if (route == null)
            {
                if (verdicts[i] != PushVerdict.Ack) dropped++;
                await channel.BasicAckAsync(batch[i].Tag, false, ct);
                continue;
            }
            var failures = batch[i].Attempt + 1;
            var replacement = replacements.GetValueOrDefault(i);
            var again = replacement ?? batch[i].Payload;
            var body = again is { } p ? JsonSerializer.Serialize(p with { Attempt = failures }, Json) : string.Empty;
            hops.Add(new PushHop(batch[i].Tag,
                new ConfirmedMessage(RabbitTopology.Exchange, route, body, batch[i].Payload?.Key ?? Guid.NewGuid().ToString("N"), failures),
                replacement is not null));
        }
        if (dropped > 0) _logger.LogInformation("Dropped {Count} expiring pushes that would outlive their retry", dropped);
        if (hops.Count == 0) return;

        await SettleAsync(hops, _publisher,
            tag => channel.BasicAckAsync(tag, false, ct).AsTask(),
            tag => channel.BasicNackAsync(tag, false, true, ct).AsTask(),
            token => Task.Delay(RepublishDelayMs, token), _logger, ct);
    }

    // An original is acked only once its hop is confirmed. An unconfirmed hop of a whole message is requeued (nobody was
    // served). A partial one is never requeued: the original still names the users already served, so its replacement is
    // published again after a pause until confirmed. Only the page loop holds such hops, so rings do not wait. On shutdown
    // the pause is cancelled and the closing channel gives the unacked original back to the broker.
    public static async Task SettleAsync(
        IReadOnlyList<PushHop> hops, IConfirmedPublisher publisher, Func<ulong, Task> ack, Func<ulong, Task> requeue,
        Func<CancellationToken, Task> pause, ILogger logger, CancellationToken ct)
    {
        var pending = hops;
        while (true)
        {
            var confirmed = await PublishHopsAsync(pending, publisher, logger, ct);
            var again = new List<PushHop>();
            for (var i = 0; i < pending.Count; i++)
            {
                if (confirmed[i]) await ack(pending[i].Tag);
                else if (pending[i].Partial) again.Add(pending[i]);
                else await requeue(pending[i].Tag);
            }
            if (again.Count == 0) return;
            logger.LogWarning("{Count} partly delivered pushes could not be queued again, retrying in {Delay} ms", again.Count, RepublishDelayMs);
            await pause(ct);
            pending = again;
        }
    }

    private static async Task<IReadOnlyList<bool>> PublishHopsAsync(
        IReadOnlyList<PushHop> hops, IConfirmedPublisher publisher, ILogger logger, CancellationToken ct)
    {
        try
        {
            var results = await publisher.PublishBatchAsync(hops.Select(h => h.Message).ToList(), ct);
            return hops.Select((_, i) => i < results.Count && results[i].Confirmed).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Publishing {Count} push retries failed", hops.Count);
            return new bool[hops.Count];
        }
    }

    private static PushDelivery Parse(BasicDeliverEventArgs ea)
    {
        var attempt = 0;
        if (ea.BasicProperties.Headers?.TryGetValue(RabbitTopology.AttemptHeader, out var h) == true)
            attempt = h switch { int i => i, long l => (int)l, byte b => b, short s => s, _ => 0 };
        try
        {
            var payload = JsonSerializer.Deserialize<OutboxPushPayload>(Encoding.UTF8.GetString(ea.Body.Span), Json);
            return new PushDelivery(ea.DeliveryTag, payload, attempt);
        }
        catch (JsonException)
        {
            return new PushDelivery(ea.DeliveryTag, null, attempt);
        }
    }
}
