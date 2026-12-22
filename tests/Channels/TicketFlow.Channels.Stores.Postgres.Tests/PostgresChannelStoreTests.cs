using Microsoft.Extensions.DependencyInjection;
using TicketFlow.Access.Stores.Postgres;
using TicketFlow.Channels.StoreContracts;
using TicketFlow.Channels.Testing;
using TicketFlow.Contacts;
using TicketFlow.Contacts.Stores.Postgres;
using TicketFlow.Conversations;
using TicketFlow.Conversations.Stores.Postgres;
using TicketFlow.Testing;
using TicketFlow.Workspaces;
using TicketFlow.Workspaces.Stores.Postgres;

namespace TicketFlow.Channels.Stores.Postgres.Tests;

[TestClass]
public sealed class PostgresChannelStoreTests
{
    internal sealed class Database : IAsyncDisposable
    {
        private readonly PostgresTestDatabase storage;

        private Database(PostgresTestDatabase storage)
        {
            this.storage = storage;
            Store = new(storage.First);
            Competing = new(storage.Second);
        }

        public PostgresChannelStore Store { get; }
        public PostgresChannelStore Competing { get; }
        public PostgresTestDatabase Storage => storage;

        public static Task<Database> CreateAsync() => PostgresTestDatabase.CreateAsync("tf_channels_test_", async storage =>
        {
            var database = new Database(storage);
            await database.Store.InitializeAsync();
            await database.Competing.InitializeAsync();
            return database;
        }, maximumPoolSize: 16);

        public ValueTask DisposeAsync() => storage.DisposeAsync();
    }

    [TestMethod]
    public async Task EndpointContract()
    {
        await using var database = await Database.CreateAsync();
        await ChannelStoreContract.VerifyEndpointsAsync(database.Store, database.Competing);
    }

    [TestMethod]
    public async Task ReceiptRetentionContract()
    {
        await using var database = await Database.CreateAsync();
        await ChannelStoreContract.VerifyReceiptRetentionAsync(database.Store, database.Competing);
    }

    [TestMethod]
    public async Task PreScopeReceiptRecordsArePrunedGloballyAndBackfilledOnReuse()
    {
        await using var database = await Database.CreateAsync();
        var scope = TestScopes.Create();
        var old = DateTimeOffset.UnixEpoch.AddDays(400);
        // Rows written before the scope columns existed carry only the scope-hashing key and the first-seen time.
        foreach (var receipt in new[] { "legacy-reused", "legacy-orphan" })
            await using (var command = database.Storage.First.CreateCommand(
                "INSERT INTO tf_channel_receipt_times(receipt_key, first_seen) VALUES(tf_key_v1(@tenant,@project,@environment,@app,@workspace,@receipt), @seen)"))
            {
                command.Parameters.AddWithValue("tenant", scope.TenantId);
                command.Parameters.AddWithValue("project", scope.ProjectId);
                command.Parameters.AddWithValue("environment", scope.EnvironmentId);
                command.Parameters.AddWithValue("app", scope.AppId);
                command.Parameters.AddWithValue("workspace", scope.WorkspaceId.Value);
                command.Parameters.AddWithValue("receipt", receipt);
                command.Parameters.AddWithValue("seen", old);
                await command.ExecuteNonQueryAsync();
            }

        Assert.AreEqual(0, await database.Store.PruneReceiptTimesAsync(scope, old.AddDays(1), 10), "Unscoped legacy rows never match a scope.");
        Assert.AreEqual(old, await database.Competing.GetOrAddReceiptTimeAsync(scope, "legacy-reused", old.AddDays(2)), "The legacy first-seen time is kept.");
        Assert.AreEqual(1, await database.Store.PruneReceiptTimesAsync(scope, old.AddDays(1), 10), "Reuse backfilled the legacy row's scope.");
        Assert.AreEqual(1, await database.Store.PruneReceiptTimesAsync(null, old.AddDays(1), 10), "Global pruning removes the orphaned legacy row.");
        await using var count = database.Storage.First.CreateCommand("SELECT count(*) FROM tf_channel_receipt_times");
        Assert.AreEqual(0L, await count.ExecuteScalarAsync());
        await using var indexes = database.Storage.First.CreateCommand(
            "SELECT count(*) FROM pg_indexes WHERE schemaname = current_schema() AND tablename = 'tf_channel_receipt_times' AND indexname IN ('tf_channel_receipt_times_first_seen', 'tf_channel_receipt_times_scope')");
        Assert.AreEqual(2L, await indexes.ExecuteScalarAsync());
    }

    [TestMethod]
    public async Task ConversationStateContract()
    {
        await using var database = await Database.CreateAsync();
        await ChannelStoreContract.VerifyConversationStateAsync(database.Store, database.Competing);
    }

    [TestMethod]
    public async Task ThreadContract()
    {
        await using var database = await Database.CreateAsync();
        await ChannelStoreContract.VerifyThreadsAsync(database.Store, database.Competing);
    }

    [TestMethod]
    public async Task ThreadActivityContract()
    {
        await using var database = await Database.CreateAsync();
        await ChannelStoreContract.VerifyThreadActivityAsync(database.Store, database.Competing);
    }

    [TestMethod]
    public async Task DispatchContract()
    {
        await using var database = await Database.CreateAsync();
        await ChannelStoreContract.VerifyDispatchesAsync(database.Store, database.Competing);
    }

    [TestMethod]
    public async Task UndecodableRowsThrow()
    {
        await using var database = await Database.CreateAsync();
        var scope = TestScopes.Create();
        var conversation = new Core.ConversationId("c-1");
        await database.Store.WriteAsync(scope, new ChannelConversationState(conversation, new Core.InboxId("inbox"), new ChannelKind("email"),
            new ChannelRecipient(ContactIdentityKind.Email, "ada@example.com")), null);
        await using (var command = database.Storage.First.CreateCommand("UPDATE tf_channel_conversation_states SET channel_kind = 'Not A Token'"))
            await command.ExecuteNonQueryAsync();
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => database.Store.GetAsync(scope, conversation));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ShutdownAfterDefiniteRejectionPreservesTheOutcomeAndRetryAfter(bool retryable)
    {
        await using var database = await Database.CreateAsync();
        using var stop = new CancellationTokenSource();
        var email = new FakeChannel(new ChannelKind("email"), new ChannelCapabilities(ChannelFeatures.Threading), ContactIdentityKind.Email)
            { RecoveryScope = "provider-v1" };
        email.Then(_ =>
        {
            stop.Cancel();
            return new ChannelSendRejected("unavailable", retryable, TimeSpan.FromMinutes(10));
        });
        await using var host = await CreatePostgresHostAsync(database, email);
        var inbound = ChannelHost.Is<InboundRecorded>((await host.Pipeline.ReceiveAsync(host.Worker, host.Email("<root@x>"))).Value);
        await host.DispatchAsync();
        var reply = ChannelHost.Is<ConversationApplied>((await host.Replies.ReplyAsync(host.Agent, inbound.Conversation, new OutgoingMessageDraft("On it"))).Value);
        var messageId = reply.Events.Select(item => item.Event.Value).OfType<MessageEvent>().Single().Id;
        await Assert.ThrowsAsync<OperationCanceledException>(() => host.Outbox.RunOnceAsync(stop.Token));
        var durable = (await database.Competing.GetAsync(host.Scope, inbound.Conversation, messageId))!.Dispatch;
        Assert.AreEqual(retryable ? ChannelDispatchState.RetryScheduled : ChannelDispatchState.Rejected, durable.State);
        Assert.AreEqual(0, durable.UnconfirmedAttempts);
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        await host.DispatchAsync();
        Assert.AreEqual(1, email.Requests.Count);
        host.Clock.Advance(TimeSpan.FromMinutes(10));
        await host.DispatchAsync();
        Assert.AreEqual(retryable ? 2 : 1, email.Requests.Count);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task NewWorkerResumesOnlyUnconfirmedSends(bool confirmed)
    {
        await using var database = await Database.CreateAsync();
        using var stop = new CancellationTokenSource();
        var email = new FakeChannel(new ChannelKind("email"), new ChannelCapabilities(ChannelFeatures.Threading), ContactIdentityKind.Email)
            { RecoveryScope = "provider-v1" };
        email.Then(_ =>
        {
            stop.Cancel();
            if (!confirmed)
                throw new OperationCanceledException(stop.Token);
            return new ChannelSendAccepted("queued", "<reply@x>");
        }).Then(new ChannelSendAccepted("queued", "<reply@x>"));
        await using var host = await CreatePostgresHostAsync(database, email);
        var inbound = ChannelHost.Is<InboundRecorded>((await host.Pipeline.ReceiveAsync(host.Worker, host.Email("<root@x>"))).Value);
        await host.DispatchAsync();
        var reply = ChannelHost.Is<ConversationApplied>((await host.Replies.ReplyAsync(host.Agent, inbound.Conversation, new OutgoingMessageDraft("On it"))).Value);
        var messageId = reply.Events.Select(item => item.Event.Value).OfType<MessageEvent>().Single().Id;
        await Assert.ThrowsAsync<OperationCanceledException>(() => host.Outbox.RunOnceAsync(stop.Token));
        var durable = (await database.Competing.GetAsync(host.Scope, inbound.Conversation, messageId))!.Dispatch;
        Assert.AreEqual(confirmed ? ChannelDispatchState.Accepted : ChannelDispatchState.Sending, durable.State);

        host.Clock.Advance(TimeSpan.FromMinutes(2));
        await using var next = host.Provider.CreateAsyncScope();
        await next.ServiceProvider.GetRequiredService<ConversationOutboxDispatcher>().RunOnceAsync();
        Assert.AreEqual(confirmed ? 1 : 2, email.Requests.Count);
        Assert.AreEqual(email.Requests[0].IdempotencyKey, email.Requests[^1].IdempotencyKey);
        var receipt = (await database.Competing.GetAsync(host.Scope, inbound.Conversation, messageId))!.Dispatch;
        Assert.AreEqual(ChannelDispatchState.Accepted, receipt.State);
        Assert.AreEqual("queued", receipt.ExternalMessageId);
        Assert.AreEqual(1, (await database.Competing.ListAsync(host.Scope, inbound.Conversation)).Count(item => item.Reference.Reference == "reply@x"));
        var timeline = ChannelHost.Is<TimelinePage>((await host.Conversations.ReadTimelineAsync(host.Owner, inbound.Conversation)).Value);
        var sent = timeline.Events.Select(item => item.Event.Event.Value).OfType<MessageEvent>().Single(message => message.Id == messageId);
        Assert.AreEqual(MessageDeliveryState.Sent, sent.Delivery.State);
    }

    [TestMethod]
    public async Task PostgresRoundTripFromInboundToDeliveryStatus()
    {
        await using var database = await Database.CreateAsync();
        var email = new FakeChannel(new ChannelKind("email"), new ChannelCapabilities(ChannelFeatures.Threading | ChannelFeatures.DeliveryReceipts), ContactIdentityKind.Email)
            .Then(new ChannelSendAccepted("provider-1", "<out-1@ticketflow.example>"));
        await using var host = await CreatePostgresHostAsync(database, email);

        var inbound = await host.Pipeline.ReceiveAsync(host.Worker, host.Email("<root@x>", subject: "Order 42"));
        var recorded = ChannelHost.Is<InboundRecorded>(inbound.Value);
        Assert.IsTrue(ChannelHost.Is<InboundRecorded>((await host.Pipeline.ReceiveAsync(host.Worker, host.Email("<root@x>"))).Value).Replayed);
        var reply = ChannelHost.Is<ConversationApplied>((await host.Replies.ReplyAsync(host.Agent, recorded.Conversation, new OutgoingMessageDraft("On it"))).Value);
        var messageId = reply.Events.Select(item => item.Event.Value).OfType<MessageEvent>().Single().Id;
        await host.DispatchAsync();
        var request = email.Requests.Single();
        Assert.AreEqual("root@x", request.Thread.InReplyTo);
        Assert.AreEqual("Order 42", request.Thread.Subject);
        Assert.AreEqual(ChannelDispatchState.Accepted, (await host.Dispatches.GetAsync(host.Scope, recorded.Conversation, messageId))!.Dispatch.State);

        var answer = ChannelHost.Is<InboundRecorded>((await host.Pipeline.ReceiveAsync(host.Worker, host.Email("<answer@x>", inReplyTo: "<out-1@ticketflow.example>"))).Value);
        Assert.AreEqual(recorded.Conversation, answer.Conversation);
        Assert.IsInstanceOfType<DeliveryReportApplied>((await host.Deliveries.ReportAsync(host.Worker, new ChannelDeliveryReport(host.Scope, new ChannelKind("email"), "cfg-email",
            "provider-1", ChannelDeliveryState.Read, host.Clock.GetUtcNow()))).Value);
        var timeline = ChannelHost.Is<TimelinePage>((await host.Conversations.ReadTimelineAsync(host.Owner, recorded.Conversation)).Value);
        var sent = timeline.Events.Select(item => item.Event.Event.Value).OfType<MessageEvent>().Single(message => message.Id == messageId);
        Assert.AreEqual(MessageDeliveryState.Read, sent.Delivery.State);
        Assert.AreEqual("provider-1", sent.ExternalId);
    }

    internal static Task<ChannelHost> CreatePostgresHostAsync(Database database, ITicketChannel email)
    {
        var source = database.Storage.First;
        return ChannelHost.CreateAsync(
            services => services.AddSingleton(email),
            builder => builder.AddPostgresAccessStores(source).AddPostgresWorkspaceStores(source).AddPostgresContactStores(source)
                .AddPostgresConversationStores(source).AddPostgresChannelStores(source),
            initialize: async provider =>
            {
                await new PostgresAccessStore(source).InitializeAsync();
                await new PostgresWorkspaceStore(source).InitializeAsync();
                await new PostgresContactStore(source).InitializeAsync();
                await new PostgresConversationStore(source).InitializeAsync();
            });
    }
}
