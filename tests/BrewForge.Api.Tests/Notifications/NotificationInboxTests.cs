using System.Net;
using System.Net.Http.Json;
using BrewForge.Api.Scheduling;
using BrewForge.Api.Tests.Infrastructure;
using BrewForge.Domain.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BrewForge.Api.Tests.Notifications;

/// <summary>
/// The in-app inbox: read state, category and deep link kept by the server,
/// the live stream, and a notification sent once however many dispatchers run.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class NotificationInboxTests(BrewForgeApiFactory factory)
{
    private const string Inbox = "/api/v1/me/notifications";

    private NotificationDispatcher Dispatcher => factory.Services.GetRequiredService<NotificationDispatcher>();

    [Fact]
    public async Task Course_assignment_carries_category_and_a_link_to_the_learning_page()
    {
        var notification = await NotifyTraineeAsync();
        using var trainee = await factory.ClientForAsync(TestUsers.Trainee);

        var page = await (await trainee.GetAsync($"{Inbox}?page=1&size=50")).ShouldBeAsync(HttpStatusCode.OK);
        var item = page.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetInt64() == notification.Id);

        Assert.Equal("COURSE", item.GetProperty("category").GetString());
        Assert.StartsWith("/trainee/", item.GetProperty("deepLink").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, item.GetProperty("readAt").ValueKind);
    }

    [Fact]
    public async Task Marking_read_is_kept_by_the_server_and_counted()
    {
        await MarkAllReadAsync();
        var first = await NotifyTraineeAsync();
        var second = await NotifyTraineeAsync();
        using var trainee = await factory.ClientForAsync(TestUsers.Trainee);

        var count = await (await trainee.GetAsync($"{Inbox}/count")).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal(2, count.GetProperty("unread").GetInt32());
        Assert.Equal(second.Id, count.GetProperty("latestId").GetInt64());

        var read = await (await trainee.PostAsync($"{Inbox}/{first.Id}/read", null)).ShouldBeAsync(HttpStatusCode.OK);
        var firstReadAt = read.GetProperty("readAt").GetDateTimeOffset();
        // Reading it again keeps the first time.
        var again = await (await trainee.PostAsync($"{Inbox}/{first.Id}/read", null)).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal(firstReadAt, again.GetProperty("readAt").GetDateTimeOffset());

        var unread = await (await trainee.GetAsync($"{Inbox}?unread=true&page=1&size=50")).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal([second.Id], unread.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetInt64()));

        var after = await (await trainee.PostAsync($"{Inbox}/read-all?upToId={second.Id}", null)).ShouldBeAsync(HttpStatusCode.OK);
        Assert.Equal(0, after.GetProperty("unread").GetInt32());
    }

    [Fact]
    public async Task Somebody_elses_notification_cannot_be_marked_read()
    {
        var notification = await NotifyTraineeAsync();
        using var trainer = await factory.ClientForAsync(TestUsers.Trainer);

        await (await trainer.PostAsync($"{Inbox}/{notification.Id}/read", null))
            .ShouldBeErrorAsync(HttpStatusCode.NotFound, "NOT_FOUND");
        Assert.Null((await factory.WithDbAsync(db => db.Notifications.AsNoTracking()
            .SingleAsync(n => n.Id == notification.Id))).ReadAt);
    }

    [Fact]
    public async Task Stream_sends_new_notifications_as_server_sent_events()
    {
        var before = await NotifyTraineeAsync();
        using var trainee = await factory.ClientForAsync(TestUsers.Trainee);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        using var response = await trainee.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, $"{Inbox}/stream?after={before.Id}"),
            HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

        var next = await NotifyTraineeAsync();
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        string? line;
        var seen = false;
        while (!seen && (line = await reader.ReadLineAsync(timeout.Token)) is not null)
        {
            seen = line == $"id: {next.Id}";
        }
        Assert.True(seen, "the new notification was not streamed");
    }

    [Fact]
    public async Task Overlapping_dispatchers_send_each_notification_once()
    {
        while ((await Dispatcher.RunOnceAsync(CancellationToken.None)).Processed > 0)
        {
        }
        factory.Email.Reset();
        var notification = await NotifyTraineeAsync();

        // Each run has its own scope and connection: as if four API instances ran it at the same moment.
        var runs = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => Task.Run(() => Dispatcher.RunOnceAsync(CancellationToken.None))));

        Assert.Equal(1, runs.Sum(r => r.Processed));
        Assert.Single(factory.Email.Sent, m => m.Subject == notification.Subject);
        var settled = await factory.WithDbAsync(db => db.Notifications.AsNoTracking().SingleAsync(n => n.Id == notification.Id));
        Assert.Equal((1, true, (DateTimeOffset?)null), (settled.Attempts, settled.IsProcessed, settled.ClaimedUntil));
    }

    private async Task MarkAllReadAsync()
    {
        using var trainee = await factory.ClientForAsync(TestUsers.Trainee);
        await (await trainee.PostAsync($"{Inbox}/read-all", null)).ShouldBeAsync(HttpStatusCode.OK);
    }

    private async Task<Notification> NotifyTraineeAsync()
    {
        var traineeId = await factory.UserIdAsync(TestUsers.Trainee);
        var setup = await factory.NewClassAsync();
        await factory.OpenClassAsync(setup.ClassId, [traineeId]);
        return await factory.WithDbAsync(db => db.Notifications.AsNoTracking()
            .Where(n => n.UserId == traineeId && n.Subject == "Course assigned").OrderByDescending(n => n.Id).FirstAsync());
    }
}
