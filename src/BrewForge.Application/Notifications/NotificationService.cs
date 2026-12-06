using System.Text.Json;
using System.Text.Json.Nodes;
using BrewForge.Application.Abstractions;
using BrewForge.Application.Common;
using BrewForge.Domain.Common;
using BrewForge.Domain.Identity;
using BrewForge.Domain.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BrewForge.Application.Notifications;

public static class NotificationExtensions
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Notifies a user. The message is recorded in the audit log (NOTIFY,
    /// with <paramref name="context"/> beside it) and queued for delivery by
    /// e-mail and Web Push, both in the same transaction as the next save:
    /// a notification never exists for a change that was not stored.
    /// </summary>
    /// <param name="about">
    /// BE-05: the row the notification is about, when its id is not known yet (a row saved in the same step).
    /// Without it, the most specific id of <paramref name="context"/> is taken (<see cref="NotificationReference.ByPriority"/>).
    /// </param>
    public static void Notify(this IBrewForgeDbContext db, long userId, string subject, string message,
        DateTimeOffset now, object? context = null, (string Type, Func<long> Id)? about = null)
    {
        var payload = new JsonObject { ["subject"] = subject, ["message"] = message };
        var extra = context is null ? null : JsonSerializer.SerializeToNode(context, Web) as JsonObject;
        if (extra is not null)
        {
            foreach (var (key, value) in extra.ToList()) payload[key] = value?.DeepClone();
        }

        db.Audit(AuditEntities.User, () => userId, AuditActions.Notify, payload);
        var notification = new Notification(userId, subject, message, now);
        var contextJson = extra?.ToJsonString();
        if (about is { } reference)
        {
            notification.About(reference.Type, reference.Id, contextJson);
        }
        else if (extra is not null
                 && NotificationReference.ByPriority.FirstOrDefault(p => extra[p.ContextKey] is JsonValue) is { Type: not null } found
                 && extra[found.ContextKey]!.GetValue<long>() is var id and > 0)
        {
            notification.About(found.Type, () => id, contextJson);
        }
        else
        {
            notification.WithContext(contextJson);
        }
        db.Notifications.Add(notification);
    }
}

/// <summary>What a browser sends to subscribe: the JSON of its <c>PushSubscription</c>.</summary>
public sealed record PushSubscriptionRequest(string? Endpoint, PushSubscriptionKeys? Keys);

public sealed record PushSubscriptionKeys(string? P256dh, string? Auth);

public sealed record PushSubscriptionDto(long Id, string Endpoint, DateTimeOffset CreatedAt);

/// <summary>What a browser needs before it can subscribe. <c>PublicKey</c> is null while push is not configured.</summary>
public sealed record PushConfigDto(bool Enabled, string? PublicKey);

/// <summary>A notification as its user reads it in the application.</summary>
/// <param name="ReferenceType">BE-05: what to open (<see cref="NotificationReference"/>); null when nothing.</param>
/// <param name="ReferenceId">The id of that row.</param>
/// <param name="Context">Every id the notification was raised with, e.g. <c>{ branchId, recipeId, recipeVersionId }</c>.</param>
/// <param name="EmailStatus">Delivery by e-mail; with <paramref name="PushStatus"/> and <paramref name="ProcessedAt"/>, what the web app shows beside each notification.</param>
public sealed record NotificationDto(long Id, string Subject, string Message, DateTimeOffset CreatedAt,
    DateTimeOffset? ReadAt, bool Read, string? ReferenceType, long? ReferenceId, JsonElement? Context,
    DeliveryStatus EmailStatus = DeliveryStatus.Pending, DeliveryStatus PushStatus = DeliveryStatus.Pending,
    DateTimeOffset? ProcessedAt = null)
{
    public static NotificationDto From(Notification n) =>
        new(n.Id, n.Subject, n.Message, n.CreatedAt, n.ReadAt, n.ReadAt is not null, n.ReferenceType, n.ReferenceId,
            n.ContextJson is null ? null : JsonSerializer.Deserialize<JsonElement>(n.ContextJson),
            n.EmailStatus, n.PushStatus, n.ProcessedAt);
}

public sealed record UnreadCountDto(int Count);

/// <summary>How many notifications one run of the dispatcher handled.</summary>
public sealed record DispatchResult(int Processed, int Emails, int Pushes);

/// <summary>
/// Web Push subscriptions of the caller, and the delivery of queued
/// notifications by e-mail and Web Push.
/// </summary>
public sealed class NotificationService(IBrewForgeDbContext db, IEmailSender email, IPushSender push,
    ICurrentUser currentUser, TimeProvider clock, ILogger<NotificationService> logger)
{
    private const int BatchSize = 50;

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public PushConfigDto PushConfig() => new(push.IsConfigured, push.PublicKey);

    public async Task<IReadOnlyList<PushSubscriptionDto>> MySubscriptionsAsync(CancellationToken cancellationToken)
    {
        var userId = currentUser.RequireUserId();
        return await db.PushSubscriptions.AsNoTracking().Where(s => s.UserId == userId).OrderBy(s => s.Id)
            .Select(s => new PushSubscriptionDto(s.Id, s.Endpoint, s.CreatedAt)).ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Registers the browser the caller is signed in on. Subscribing a
    /// browser that is already known hands it over to the caller: a browser
    /// receives the notifications of one user, the one who uses it now.
    /// </summary>
    public async Task<PushSubscriptionDto> SubscribeAsync(PushSubscriptionRequest request,
        CancellationToken cancellationToken)
    {
        var userId = currentUser.RequireUserId();
        var subscription = PushSubscription.Create(userId, request.Endpoint, request.Keys?.P256dh, request.Keys?.Auth,
            clock.GetUtcNow());

        var known = await db.PushSubscriptions.SingleOrDefaultAsync(s => s.Endpoint == subscription.Endpoint,
            cancellationToken);
        if (known is null) db.PushSubscriptions.Add(subscription);
        else known.Reassign(userId, subscription.P256dh, subscription.Auth);

        await db.SaveChangesAsync(cancellationToken);
        var stored = known ?? subscription;
        return new PushSubscriptionDto(stored.Id, stored.Endpoint, stored.CreatedAt);
    }

    // ---------------------------------------------------------------- the inbox

    private static readonly SortMap<Notification> InboxSorting = new SortMap<Notification>("id,desc", n => n.Id)
        .Add("id", n => n.Id)
        .Add("createdAt", n => n.CreatedAt);

    /// <summary>The caller's notifications, latest first; <paramref name="unread"/> narrows them to those not read.</summary>
    public async Task<PagedResult<NotificationDto>> MyNotificationsAsync(PageQuery paging, bool? unread,
        CancellationToken cancellationToken)
    {
        var userId = currentUser.RequireUserId();
        var query = db.Notifications.AsNoTracking().Where(n => n.UserId == userId);
        if (unread == true) query = query.Where(n => n.ReadAt == null);
        return await query.ToPagedAsync(paging, InboxSorting, NotificationDto.From, cancellationToken);
    }

    public async Task<UnreadCountDto> UnreadCountAsync(CancellationToken cancellationToken)
    {
        var userId = currentUser.RequireUserId();
        return new UnreadCountDto(await db.Notifications.CountAsync(n => n.UserId == userId && n.ReadAt == null,
            cancellationToken));
    }

    /// <summary>Marks one of the caller's notifications read. Somebody else's does not exist for them.</summary>
    public async Task<NotificationDto> MarkReadAsync(long id, CancellationToken cancellationToken)
    {
        var userId = currentUser.RequireUserId();
        var notification = await db.Notifications.SingleOrDefaultAsync(n => n.Id == id && n.UserId == userId,
                               cancellationToken)
                           ?? throw DomainException.NotFound("Notification", id);
        notification.MarkRead(clock.GetUtcNow());
        await db.SaveChangesAsync(cancellationToken);
        return NotificationDto.From(notification);
    }

    /// <summary>Marks every unread notification of the caller read. Returns how many there were.</summary>
    public async Task<UnreadCountDto> MarkAllReadAsync(CancellationToken cancellationToken)
    {
        var userId = currentUser.RequireUserId();
        var unread = await db.Notifications.Where(n => n.UserId == userId && n.ReadAt == null)
            .ToListAsync(cancellationToken);
        var now = clock.GetUtcNow();
        foreach (var notification in unread) notification.MarkRead(now);
        await db.SaveChangesAsync(cancellationToken);
        return new UnreadCountDto(unread.Count);
    }

    /// <summary>Forgets a browser of the caller. Somebody else's does not exist for them.</summary>
    public async Task UnsubscribeAsync(string? endpoint, CancellationToken cancellationToken)
    {
        var userId = currentUser.RequireUserId();
        endpoint = endpoint?.Trim();
        new FieldErrors().Required("endpoint", endpoint).ThrowIfAny();

        var subscription = await db.PushSubscriptions
                               .SingleOrDefaultAsync(s => s.Endpoint == endpoint && s.UserId == userId, cancellationToken)
                           ?? throw DomainException.NotFound("Push subscription", endpoint!);
        db.PushSubscriptions.Remove(subscription);
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Delivers the notifications that are waiting, oldest first, a batch at
    /// a time. A channel that is not configured, a user who has left or has
    /// no browser subscribed, is skipped, not failed. A failure is tried
    /// again on a later run. A browser its push service no longer knows is
    /// forgotten.
    /// </summary>
    public async Task<DispatchResult> DispatchPendingAsync(CancellationToken cancellationToken)
    {
        var (processed, emails, pushes) = (0, 0, 0);

        // Drain the whole backlog, but touch each notification at most once in this round: the cursor
        // moves past what was handled, so a channel that fails here (the row stays PENDING) is not
        // picked up again until the next run. That gives the retry a gap and keeps one failing channel
        // from burning through all of its attempts in a single round, or blocking the ones behind it.
        long afterId = 0;
        while (true)
        {
            var pending = await db.Notifications.Where(n => n.ProcessedAt == null && n.Id > afterId)
                .OrderBy(n => n.Id).Take(BatchSize).ToListAsync(cancellationToken);
            if (pending.Count == 0) break;
            afterId = pending[^1].Id;

            var userIds = pending.Select(n => n.UserId).Distinct().ToList();
            var users = await db.Users.IgnoreQueryFilters().AsNoTracking().Where(u => userIds.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, cancellationToken);
            var browsers = (await db.PushSubscriptions.Where(s => userIds.Contains(s.UserId)).ToListAsync(cancellationToken))
                .ToLookup(s => s.UserId);
            var gone = new HashSet<PushSubscription>();

            foreach (var notification in pending)
            {
                var user = users.GetValueOrDefault(notification.UserId);
                var reachable = user is { Status: UserStatus.Active };

                var byEmail = notification.EmailStatus != DeliveryStatus.Pending ? DeliveryOutcome.Untouched
                    : !reachable || !email.IsConfigured ? DeliveryOutcome.Skipped
                    : await SendEmailAsync(user!, notification, cancellationToken);
                var byPush = notification.PushStatus != DeliveryStatus.Pending ? DeliveryOutcome.Untouched
                    : !reachable || !push.IsConfigured ? DeliveryOutcome.Skipped
                    : await SendPushAsync(browsers[notification.UserId].Where(b => !gone.Contains(b)).ToList(), notification,
                        gone, cancellationToken);

                notification.RecordAttempt(byEmail, byPush, clock.GetUtcNow());
                if (byEmail.Status == DeliveryStatus.Sent) emails++;
                if (byPush.Status == DeliveryStatus.Sent) pushes++;
            }

            db.PushSubscriptions.RemoveRange(gone);
            await db.SaveChangesAsync(cancellationToken);
            processed += pending.Count;
            if (pending.Count < BatchSize) break;
        }

        return new DispatchResult(processed, emails, pushes);
    }

    private async Task<DeliveryOutcome> SendEmailAsync(AppUser user, Notification notification,
        CancellationToken cancellationToken)
    {
        try
        {
            await email.SendAsync(user.Email, user.FullName, notification.Subject, notification.Message, cancellationToken);
            return DeliveryOutcome.Sent;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "E-mail of notification {NotificationId} was not sent", notification.Id);
            return DeliveryOutcome.Failed($"email: {exception.Message}");
        }
    }

    /// <summary>Sent when at least one browser of the user took it.</summary>
    private async Task<DeliveryOutcome> SendPushAsync(IReadOnlyList<PushSubscription> targets, Notification notification,
        HashSet<PushSubscription> gone, CancellationToken cancellationToken)
    {
        if (targets.Count == 0) return DeliveryOutcome.Skipped;

        var payload = JsonSerializer.Serialize(new { title = notification.Subject, body = notification.Message }, Web);
        var (delivered, failed) = (0, 0);
        string? error = null;
        foreach (var target in targets)
        {
            try
            {
                var result = await push.SendAsync(new PushTarget(target.Endpoint, target.P256dh, target.Auth), payload,
                    cancellationToken);
                if (result == PushResult.Delivered) delivered++;
                else if (result == PushResult.Gone) gone.Add(target);
                else failed++;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "Push of notification {NotificationId} was not sent", notification.Id);
                failed++;
                error = exception.Message;
            }
        }

        return delivered > 0 ? DeliveryOutcome.Sent
            : failed > 0 ? DeliveryOutcome.Failed($"push: {error ?? "the push service refused the message"}")
            // Every browser of the user turned out to be gone: nothing is left to send to.
            : DeliveryOutcome.Skipped;
    }
}
