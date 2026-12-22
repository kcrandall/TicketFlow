using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using TicketFlow.Access;
using TicketFlow.Channels;
using TicketFlow.Contacts;
using TicketFlow.Conversations;
using TicketFlow.Core;
using TicketFlow.SampleHost;
using TicketFlow.Workspaces;

namespace TicketFlow.UI.Blazor.Tests;

/// <summary>Inbox threading settings, continuous history and splitting in the console.</summary>
public sealed partial class SmokeTests
{
    private static readonly ChannelKind Telegram = new("telegram");

    private static async Task<InboxId> TelegramInboxAsync(string id, Dictionary<string, string>? fields = null)
    {
        var client = Client("admin");
        var (token, cookie, _) = await FormAsync(client, "/support/inboxes");
        var form = new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token, ["_action"] = "inbox.create", ["_return"] = "/support/inboxes",
            ["id"] = id, ["name"] = id, ["kind"] = "telegram", ["configuration"] = id, ["enabled"] = "on", ["threading"] = "default",
        };
        foreach (var (name, value) in fields ?? [])
            form[name] = value;
        var response = await PostAsync(client, "/support/inboxes", cookie, form);
        Assert.AreEqual(HttpStatusCode.Redirect, response.StatusCode);
        return new InboxId(id);
    }

    private static async Task<InboxThreadSettings> SettingsAsync(InboxId id)
    {
        await using var scope = app.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IInboxStore>().GetAsync(scope.ServiceProvider.GetRequiredService<SampleSettings>().Scope, id))!.Inbox.Threading;
    }

    private static async Task<ConversationId> ReceiveAsync(InboxId inbox, string id, string body)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var settings = scope.ServiceProvider.GetRequiredService<SampleSettings>();
        var result = await scope.ServiceProvider.GetRequiredService<IInboundChannelPipeline>().ReceiveAsync(new UserPrincipal(settings.Scope, new UserId("admin")),
            new InboundChannelMessage(settings.Scope, Telegram, inbox.Value, id, new ChannelSenderEvidence(ContactIdentityKind.ExternalUser, inbox.Value + "-customer", verified: true, "telegram"),
                TimeProvider.System.GetUtcNow(), body, externalThreadId: inbox.Value + "-customer"));
        return ((InboundRecorded)result.Value!).Conversation;
    }

    [TestMethod]
    public async Task InboxFormStoresTheThreadingChoiceAndDefaultsByChannel()
    {
        Assert.AreEqual(new InboxThreadSettings(false), await SettingsAsync(await TelegramInboxAsync("ui-default")), "Messengers start a new conversation by default.");
        Assert.AreEqual(InboxThreadSettings.Default, await SettingsAsync(await TelegramInboxAsync("ui-email", new() { ["kind"] = "email" })));
        var inbox = await TelegramInboxAsync("ui-custom", new() { ["threading"] = "new", ["grace"] = "90", ["carry"] = "Assignee" });
        Assert.AreEqual(new InboxThreadSettings(false, TimeSpan.FromMinutes(90), InboxCarryOver.Assignee), await SettingsAsync(inbox));

        var client = Client("admin");
        var path = "/support/inboxes/" + inbox.Value;
        var html = await client.GetStringAsync(path);
        StringAssert.Matches(html, SelectedNew());
        StringAssert.Contains(html, "value=\"90\"", StringComparison.Ordinal);
        var (token, cookie, revision) = await FormAsync(client, path);
        Dictionary<string, string> Form(string grace) => new()
        {
            ["__RequestVerificationToken"] = token, ["_action"] = "inbox.update", ["_return"] = path, ["_revision"] = revision,
            ["name"] = "Custom", ["kind"] = "telegram", ["configuration"] = inbox.Value, ["enabled"] = "on", ["threading"] = "single", ["grace"] = grace,
        };
        Assert.AreNotEqual(HttpStatusCode.Redirect, (await PostAsync(client, path, cookie, Form("43201"))).StatusCode);
        Assert.AreEqual(TimeSpan.FromMinutes(90), (await SettingsAsync(inbox)).ResolvedGracePeriod, "An invalid period changes nothing.");
        Assert.AreEqual(HttpStatusCode.Redirect, (await PostAsync(client, path, cookie, Form("0"))).StatusCode);
        Assert.AreEqual(InboxThreadSettings.Default, await SettingsAsync(inbox));

        var seconds = await TelegramInboxAsync("ui-seconds", new() { ["threading"] = "new", ["grace"] = "1", ["graceSeconds"] = "90" });
        Assert.AreEqual(TimeSpan.FromSeconds(90), (await SettingsAsync(seconds)).ResolvedGracePeriod, "Seconds set through the API survive an unchanged form.");
        StringAssert.Contains(await client.GetStringAsync("/support/inboxes/" + seconds.Value), "name=\"graceSeconds\" value=\"90\"", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task HistoryContinuationAndSplitFollowTheThread()
    {
        var inbox = await TelegramInboxAsync("ui-thread");
        await using (var scope = app.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IChannelEndpointStore>().CreateAsync(scope.ServiceProvider.GetRequiredService<SampleSettings>().Scope,
                new ChannelEndpoint(Telegram, inbox.Value, inbox, "telegram:ui-thread"));
        var first = await ReceiveAsync(inbox, "ui-1", "The blue kettle leaks");
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var admin = new UserPrincipal(scope.ServiceProvider.GetRequiredService<SampleSettings>().Scope, new UserId("admin"));
            var conversations = scope.ServiceProvider.GetRequiredService<IConversationService>();
            var current = (ConversationView)(await conversations.GetAsync(admin, first)).Value!;
            Assert.IsInstanceOfType<ConversationApplied>((await conversations.ChangeStatusAsync(admin, first, ResolvedStatus.Instance, current.Revision)).Value);
        }
        var second = await ReceiveAsync(inbox, "ui-2", "Now about my invoice");
        Assert.AreNotEqual(first, second);

        var client = Client("admin");
        var path = "/support/conversations/" + second.Value;
        var page = await client.GetStringAsync(path);
        StringAssert.Contains(page, "Show earlier conversations", StringComparison.Ordinal);
        Assert.IsFalse(page.Contains("The blue kettle leaks", StringComparison.Ordinal), "History loads on request.");
        var history = await client.GetStringAsync(path + "?history=1");
        Assert.IsLessThan(history.IndexOf("Now about my invoice", StringComparison.Ordinal), history.IndexOf("The blue kettle leaks", StringComparison.Ordinal), "Oldest first.");
        StringAssert.Contains(history, $"data-thread-conversation=\"{first.Value}\"", StringComparison.Ordinal);

        var finished = await client.GetStringAsync("/support/conversations/" + first.Value);
        StringAssert.Contains(finished, "id=\"tf-continued\"", StringComparison.Ordinal);
        Assert.IsFalse(finished.Contains("value=\"reply\"", StringComparison.Ordinal), "Replies belong to the newer conversation.");

        var stale = await FormAsync(client, "/support/conversations/" + first.Value);
        var refused = await PostAsync(client, "/support/conversations/" + first.Value, stale.Cookie, new()
        {
            ["__RequestVerificationToken"] = stale.Token, ["_action"] = "conversation.send", ["_revision"] = stale.Revision, ["kind"] = "reply", ["body"] = "Sent from an old page",
        });
        Assert.AreNotEqual(HttpStatusCode.Redirect, refused.StatusCode);
        StringAssert.Contains(await refused.Content.ReadAsStringAsync(), "continued in a newer conversation", StringComparison.Ordinal);

        var (token, cookie, _) = await FormAsync(client, path);
        var split = await PostAsync(client, path, cookie, new() { ["__RequestVerificationToken"] = token, ["_action"] = "conversation.split", ["_return"] = path, ["request"] = "ui-split" });
        Assert.AreEqual(HttpStatusCode.Redirect, split.StatusCode);
        var created = split.Headers.Location!.OriginalString.Split('/')[^1];
        Assert.AreEqual(created, (await ReceiveAsync(inbox, "ui-3", "A third topic")).Value);
    }

    [GeneratedRegex("<option value=\"new\" selected", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex SelectedNew();
}
