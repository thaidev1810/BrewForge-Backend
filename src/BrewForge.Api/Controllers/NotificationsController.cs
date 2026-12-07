using System.Text.Json;
using BrewForge.Application.Common;
using BrewForge.Application.Notifications;
using Microsoft.AspNetCore.Http.Timeouts;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace BrewForge.Api.Controllers;

/// <summary>
/// In-app notifications and Web Push for the caller, whatever their role.
/// </summary>
[ApiController]
[Route("api/v1")]
public sealed class NotificationsController(NotificationService notifications, IOptions<JsonOptions> json)
    : ControllerBase
{
    private static readonly TimeSpan StreamTick = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan StreamPing = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan StreamLifetime = TimeSpan.FromMinutes(30);

    /// <summary>The caller's inbox, newest first; <c>?unread=true</c> keeps only what they have not read.</summary>
    [HttpGet("me/notifications")]
    public Task<PagedResult<MyNotificationDto>> MyNotifications([FromQuery] PageQuery paging,
        [FromQuery] bool unread, CancellationToken cancellationToken) =>
        notifications.MyNotificationsAsync(paging, cancellationToken, unread);

    /// <summary><c>{ unread, latestId }</c>: what the bell badge shows.</summary>
    [HttpGet("me/notifications/count")]
    public Task<NotificationCountDto> Count(CancellationToken cancellationToken) =>
        notifications.CountAsync(cancellationToken);

    [HttpPost("me/notifications/{id:long}/read")]
    public Task<MyNotificationDto> MarkRead(long id, CancellationToken cancellationToken) =>
        notifications.MarkReadAsync(id, cancellationToken);

    /// <summary>Marks all read; <c>?upToId=</c> stops at what the user has actually seen.</summary>
    [HttpPost("me/notifications/read-all")]
    public async Task<NotificationCountDto> MarkAllRead([FromQuery] long? upToId, CancellationToken cancellationToken)
    {
        await notifications.MarkAllReadAsync(upToId, cancellationToken);
        return await notifications.CountAsync(cancellationToken);
    }

    /// <summary>
    /// Server-Sent Events: a <c>notification</c> event for each new notification
    /// (its id is the event id, so a reconnect with <c>Last-Event-ID</c> or
    /// <c>?after=</c> misses nothing), an <c>unread</c> event when the count
    /// changes, and a comment line every 20 s to keep proxies from closing it.
    /// The stream ends after 30 minutes; the browser reconnects.
    /// </summary>
    [HttpGet("me/notifications/stream")]
    [DisableRequestTimeout]
    [DisableRateLimiting]
    public async Task Stream([FromQuery] long? after, CancellationToken cancellationToken)
    {
        var lastId = after
                     ?? (long.TryParse(Request.Headers["Last-Event-ID"].ToString(), out var resumed) ? resumed : (long?)null)
                     ?? (await notifications.CountAsync(cancellationToken)).LatestId;

        Response.StatusCode = StatusCodes.Status200OK;
        Response.ContentType = "text/event-stream";
        Response.Headers.CacheControl = "no-cache, no-transform";
        Response.Headers["X-Accel-Buffering"] = "no";
        HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();

        var options = json.Value.JsonSerializerOptions;
        var started = DateTimeOffset.UtcNow;
        var lastPing = started;
        int? lastUnread = null;

        await Response.WriteAsync("retry: 5000\n: connected\n\n", cancellationToken);
        await Response.Body.FlushAsync(cancellationToken);

        try
        {
            while (!cancellationToken.IsCancellationRequested && DateTimeOffset.UtcNow - started < StreamLifetime)
            {
                var update = await notifications.ChangesSinceAsync(lastId, cancellationToken);
                foreach (var item in update.Items)
                {
                    await Response.WriteAsync(
                        $"id: {item.Id}\nevent: notification\ndata: {JsonSerializer.Serialize(item, options)}\n\n",
                        cancellationToken);
                }
                lastId = update.LatestId;
                if (update.Unread != lastUnread || update.Items.Count > 0)
                {
                    lastUnread = update.Unread;
                    await Response.WriteAsync(
                        $"event: unread\ndata: {JsonSerializer.Serialize(new NotificationCountDto(update.Unread, lastId), options)}\n\n",
                        cancellationToken);
                }
                else if (DateTimeOffset.UtcNow - lastPing >= StreamPing)
                {
                    await Response.WriteAsync(": ping\n\n", cancellationToken);
                    lastPing = DateTimeOffset.UtcNow;
                }
                await Response.Body.FlushAsync(cancellationToken);
                await Task.Delay(StreamTick, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The browser left; nothing to answer.
        }
    }
    /// <summary>
    /// <c>{ enabled, publicKey }</c>: the VAPID public key a browser passes
    /// as <c>applicationServerKey</c> when it subscribes. Not enabled means
    /// the server has no keys, and there is nothing to subscribe to.
    /// </summary>
    [HttpGet("push/config")]
    public PushConfigDto PushConfig() => notifications.PushConfig();

    [HttpGet("me/push-subscriptions")]
    public Task<IReadOnlyList<PushSubscriptionDto>> Mine(CancellationToken cancellationToken) =>
        notifications.MySubscriptionsAsync(cancellationToken);

    /// <summary>
    /// Registers this browser: the body is the JSON of its <c>PushSubscription</c>,
    /// <c>{ endpoint, keys: { p256dh, auth } }</c>. Subscribing a browser that
    /// is already known hands it over to the caller.
    /// </summary>
    [HttpPost("me/push-subscriptions")]
    public async Task<ActionResult<PushSubscriptionDto>> Subscribe(PushSubscriptionRequest request,
        CancellationToken cancellationToken)
    {
        var subscription = await notifications.SubscribeAsync(request, cancellationToken);
        return Created("/api/v1/me/push-subscriptions", subscription);
    }

    /// <summary>Forgets a browser of the caller: <c>?endpoint=</c> the endpoint it subscribed with.</summary>
    [HttpDelete("me/push-subscriptions")]
    public async Task<IActionResult> Unsubscribe([FromQuery] string? endpoint, CancellationToken cancellationToken)
    {
        await notifications.UnsubscribeAsync(endpoint, cancellationToken);
        return NoContent();
    }
}
