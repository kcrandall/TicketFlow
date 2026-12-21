using Microsoft.Extensions.DependencyInjection;
using TicketFlow.Channels.Testing;
using TicketFlow.Contacts;
using TicketFlow.Conversations;
using TicketFlow.Core;
using TicketFlow.Workspaces;
using static TicketFlow.Channels.Tests.ChannelTestSupport;

namespace TicketFlow.Channels.Tests;

[TestClass]
public sealed class SendRecoveryTests
{
    [TestMethod]
    public async Task LateConfirmationSupersedesACompetingWorkersRetry()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var email = Recoverable().ThenAsync(async _ =>
        {
            started.SetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(15));
            return new ChannelSendAccepted("slow-acceptance", "reply@x");
        }).Then(new ChannelSendRejected("busy", true));
        await using var host = await HostAsync(email);
        var (conversation, message) = await EnqueueAsync(host);
        var first = host.Outbox.RunOnceAsync();
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            host.Clock.Advance(TimeSpan.FromMinutes(2));
            Assert.AreEqual(1, (await host.DispatchAsync()).Retried);
        }
        finally
        {
            release.TrySetResult();
            await first;
        }
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        await host.DispatchAsync();
        Assert.AreEqual(2, email.Requests.Count);
        var sent = await MessageAsync(host, conversation, message);
        Assert.AreEqual(MessageDeliveryState.Sent, sent.Delivery.State);
        Assert.AreEqual("slow-acceptance", sent.ExternalId);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task MissingChannelCompletesRetryInsteadOfLeavingItPending(bool uncertain)
    {
        var email = Recoverable();
        if (uncertain)
            email.Then(new ChannelSendUnknown());
        else
            email.Then(new ChannelSendRejected("busy", true));
        var registry = new SwitchableRegistry(email);
        await using var host = await ChannelHost.CreateAsync(services => services.AddSingleton<IChannelRegistry>(registry));
        var (conversation, message) = await EnqueueAsync(host);
        Assert.AreEqual(1, (await host.DispatchAsync()).Retried);
        registry.Enabled = false;
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        await host.DispatchAsync();
        Assert.AreEqual(1, email.Requests.Count);
        Assert.AreEqual(uncertain ? "outcome-unknown" : "channel-unavailable", (await MessageAsync(host, conversation, message)).Delivery.FailureCode);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RemovedAddressCannotBeReusedFromCachedInboundState(bool uncertain)
    {
        var email = Recoverable();
        if (uncertain)
            email.Then(new ChannelSendUnknown());
        else
            email.Then(new ChannelSendRejected("busy", true));
        await using var host = await HostAsync(email);
        var (conversation, message) = await EnqueueAsync(host);
        Assert.AreEqual(1, (await host.DispatchAsync()).Retried);
        var contact = ChannelHost.Is<TicketValue<ContactView>>((await host.Contacts.GetAsync(host.Owner, email.Requests.Single().Contact)).Value).Value;
        var removed = await host.Contacts.UpdateAsync(host.Owner, contact.Id, contact.Revision,
            [new RemoveContactIdentity(ContactIdentityAddress.Parse(ContactIdentityKind.Email, "ada@example.com"))]);
        Assert.IsInstanceOfType<TicketValue<ContactView>>(removed.Value);
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        await host.DispatchAsync();
        Assert.AreEqual(1, email.Requests.Count);
        Assert.AreEqual(uncertain ? "outcome-unknown" : "no-recipient", (await MessageAsync(host, conversation, message)).Delivery.FailureCode);
    }

    [TestMethod]
    public async Task ARejectionDuringRecoveryDoesNotRuleOutEarlierDelivery()
    {
        var email = Recoverable().Then(new ChannelSendUnknown()).Then(new ChannelSendRejected("invalid-recipient", false));
        await using var host = await HostAsync(email);
        var (conversation, message) = await EnqueueAsync(host);
        Assert.AreEqual(1, (await host.DispatchAsync()).Retried);
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        await host.DispatchAsync();
        Assert.AreEqual(2, email.Requests.Count);
        Assert.AreEqual("outcome-unknown", (await MessageAsync(host, conversation, message)).Delivery.FailureCode);
        Assert.AreEqual(ChannelDispatchState.Unknown, (await host.Dispatches.GetAsync(host.Scope, conversation, message))!.Dispatch.State);
    }

    [TestMethod]
    public async Task InterruptedSendResumesOnceAfterLeaseExpiryUsingTheOriginalKey()
    {
        using var stop = new CancellationTokenSource();
        var email = Recoverable().Then(_ => Interrupt(stop)).Then(new ChannelSendAccepted("queued", "reference@x"));
        await using var host = await HostAsync(email);
        var (conversation, message) = await EnqueueAsync(host);
        await Assert.ThrowsAsync<OperationCanceledException>(() => host.Outbox.RunOnceAsync(stop.Token));
        await host.DispatchAsync();
        Assert.AreEqual(1, email.Requests.Count, "A live lease prevents a second submission.");
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        await host.DispatchAsync();
        Assert.AreEqual(2, email.Requests.Count);
        Assert.AreEqual(email.Requests[0].IdempotencyKey, email.Requests[1].IdempotencyKey);
        var sent = await MessageAsync(host, conversation, message);
        Assert.AreEqual(MessageDeliveryState.Sent, sent.Delivery.State);
        Assert.AreEqual("queued", sent.ExternalId);
    }

    [TestMethod]
    public async Task TwoInterruptedSubmissionsNeverCauseAThird()
    {
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();
        var email = Recoverable().Then(_ => Interrupt(first)).Then(_ => Interrupt(second));
        await using var host = await HostAsync(email);
        var (conversation, message) = await EnqueueAsync(host);
        foreach (var stop in new[] { first, second })
        {
            await Assert.ThrowsAsync<OperationCanceledException>(() => host.Outbox.RunOnceAsync(stop.Token));
            host.Clock.Advance(TimeSpan.FromMinutes(2));
        }
        await host.DispatchAsync();
        Assert.AreEqual(2, email.Requests.Count);
        Assert.AreEqual("outcome-unknown", (await MessageAsync(host, conversation, message)).Delivery.FailureCode);
    }

    [TestMethod]
    public async Task DefiniteRejectionsNeitherSpendNorResetTheUncertainSendAllowance()
    {
        var rejection = new ChannelSendRejected("busy", retryable: true);
        var email = Recoverable().Then(rejection).Then(new ChannelSendUnknown()).Then(rejection).Then(new ChannelSendUnknown());
        await using var host = await HostAsync(email);
        var (conversation, message) = await EnqueueAsync(host);
        for (var run = 0; run < 6; run++)
        {
            await host.DispatchAsync();
            host.Clock.Advance(TimeSpan.FromMinutes(2));
        }
        Assert.AreEqual(4, email.Requests.Count);
        Assert.AreEqual(1, email.Requests.Select(request => request.IdempotencyKey).Distinct().Count());
        Assert.AreEqual("outcome-unknown", (await MessageAsync(host, conversation, message)).Delivery.FailureCode);
    }

    [TestMethod]
    public async Task AddressRemovedDuringReservationPreventsRecovery()
    {
        var email = Recoverable().Then(new ChannelSendUnknown());
        var store = new InterceptingDispatchStore();
        await using var host = await ChannelHost.CreateAsync(services => services.AddSingleton<ITicketChannel>(email).AddSingleton<IChannelDispatchStore>(store));
        var (conversation, message) = await EnqueueAsync(host);
        Assert.AreEqual(1, (await host.DispatchAsync()).Retried);
        store.AfterClaim = async () =>
        {
            var contact = ChannelHost.Is<TicketValue<ContactView>>((await host.Contacts.GetAsync(host.Owner, email.Requests.Single().Contact)).Value).Value;
            var removed = await host.Contacts.UpdateAsync(host.Owner, contact.Id, contact.Revision,
                [new RemoveContactIdentity(ContactIdentityAddress.Parse(ContactIdentityKind.Email, "ada@example.com"))]);
            Assert.IsInstanceOfType<TicketValue<ContactView>>(removed.Value);
        };
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        await host.DispatchAsync();
        Assert.AreEqual(1, email.Requests.Count);
        Assert.AreEqual("outcome-unknown", (await MessageAsync(host, conversation, message)).Delivery.FailureCode);
    }

    [TestMethod]
    public async Task ConfirmationDuringAReplaySupersedesItsAmbiguousOutcome()
    {
        var email = Recoverable().Then(new ChannelSendUnknown());
        await using var host = await HostAsync(email);
        var (conversation, message) = await EnqueueAsync(host);
        Assert.AreEqual(1, (await host.DispatchAsync()).Retried);
        email.ThenAsync(async _ =>
        {
            var update = DeliveryStatusUpdate.ByMessage(conversation, message, MessageDeliveryState.Sent, providerMessageId: "confirmed");
            await host.Conversations.UpdateDeliveryStatusAsync(host.Worker, update);
            return new ChannelSendUnknown();
        });
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        await host.DispatchAsync();
        Assert.AreEqual(2, email.Requests.Count);
        Assert.AreEqual(MessageDeliveryState.Sent, (await MessageAsync(host, conversation, message)).Delivery.State);
        Assert.AreEqual(ChannelDispatchState.Accepted, (await host.Dispatches.GetAsync(host.Scope, conversation, message))!.Dispatch.State);
    }

    [TestMethod]
    public async Task ConfirmationBetweenTheInitialReadAndRecoveryClaimPreventsResubmission()
    {
        var email = Recoverable().Then(new ChannelSendUnknown());
        var store = new InterceptingDispatchStore();
        await using var host = await ChannelHost.CreateAsync(services => services.AddSingleton<ITicketChannel>(email).AddSingleton<IChannelDispatchStore>(store));
        var (conversation, message) = await EnqueueAsync(host);
        Assert.AreEqual(1, (await host.DispatchAsync()).Retried);
        store.AfterClaim = async () =>
        {
            var update = DeliveryStatusUpdate.ByMessage(conversation, message, MessageDeliveryState.Delivered, providerMessageId: "confirmed");
            Assert.IsInstanceOfType<ConversationApplied>((await host.Conversations.UpdateDeliveryStatusAsync(host.Worker, update)).Value);
        };
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        await host.DispatchAsync();
        Assert.AreEqual(1, email.Requests.Count);
        Assert.AreEqual("confirmed", (await host.Dispatches.GetAsync(host.Scope, conversation, message))!.Dispatch.ExternalMessageId);
    }

    [TestMethod]
    public async Task TerminalUnknownCannotOverwriteAConfirmationOnRedelivery()
    {
        using var stop = new CancellationTokenSource();
        var email = Recoverable().Then(new ChannelSendUnknown()).Then(_ =>
        {
            stop.Cancel();
            return new ChannelSendUnknown();
        });
        await using var host = await HostAsync(email);
        var (conversation, message) = await EnqueueAsync(host);
        Assert.AreEqual(1, (await host.DispatchAsync()).Retried);
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        await Assert.ThrowsAsync<OperationCanceledException>(() => host.Outbox.RunOnceAsync(stop.Token));
        Assert.AreEqual(ChannelDispatchState.Unknown, (await host.Dispatches.GetAsync(host.Scope, conversation, message))!.Dispatch.State);
        var update = DeliveryStatusUpdate.ByMessage(conversation, message, MessageDeliveryState.Sent, providerMessageId: "confirmed");
        Assert.IsInstanceOfType<ConversationApplied>((await host.Conversations.UpdateDeliveryStatusAsync(host.Worker, update)).Value);
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        await host.DispatchAsync();
        Assert.AreEqual(2, email.Requests.Count);
        Assert.AreEqual(MessageDeliveryState.Sent, (await MessageAsync(host, conversation, message)).Delivery.State);
        Assert.AreEqual(ChannelDispatchState.Accepted, (await host.Dispatches.GetAsync(host.Scope, conversation, message))!.Dispatch.State);
    }

    [TestMethod]
    public async Task IndependentFailureClosesRecoveryWithoutOverwritingTheProviderCode()
    {
        var email = Recoverable().Then(new ChannelSendUnknown());
        await using var host = await HostAsync(email);
        var (conversation, message) = await EnqueueAsync(host);
        Assert.AreEqual(1, (await host.DispatchAsync()).Retried);
        var update = DeliveryStatusUpdate.ByMessage(conversation, message, MessageDeliveryState.Failed, "bounced");
        Assert.IsInstanceOfType<ConversationApplied>((await host.Conversations.UpdateDeliveryStatusAsync(host.Worker, update)).Value);
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        await host.DispatchAsync();
        Assert.AreEqual(1, email.Requests.Count);
        Assert.AreEqual("bounced", (await MessageAsync(host, conversation, message)).Delivery.FailureCode);
        Assert.IsTrue((await host.Dispatches.GetAsync(host.Scope, conversation, message))!.Dispatch.IsTerminal);
    }

    [TestMethod]
    public async Task AnIndependentDeliveryConfirmationSuppressesARecovery()
    {
        var email = Recoverable().Then(new ChannelSendUnknown());
        await using var host = await HostAsync(email);
        var (conversation, message) = await EnqueueAsync(host);
        Assert.AreEqual(1, (await host.DispatchAsync()).Retried);
        var update = DeliveryStatusUpdate.ByMessage(conversation, message, MessageDeliveryState.Delivered, providerMessageId: "confirmed");
        Assert.IsInstanceOfType<ConversationApplied>((await host.Conversations.UpdateDeliveryStatusAsync(host.Worker, update)).Value);
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        await host.DispatchAsync();
        Assert.AreEqual(1, email.Requests.Count);
        Assert.AreEqual(MessageDeliveryState.Delivered, (await MessageAsync(host, conversation, message)).Delivery.State);
        var confirmed = (await host.Dispatches.GetAsync(host.Scope, conversation, message))!.Dispatch;
        Assert.AreEqual(ChannelDispatchState.Accepted, confirmed.State);
        Assert.AreEqual("confirmed", confirmed.ExternalMessageId);
    }

    [TestMethod]
    public async Task ConfirmedSendSurvivesShutdownBeforeThreadAndDeliveryUpdates()
    {
        using var stop = new CancellationTokenSource();
        var email = Recoverable().Then(_ =>
        {
            stop.Cancel();
            return new ChannelSendAccepted("queued", "<reference@x>");
        });
        await using var host = await HostAsync(email);
        var (conversation, message) = await EnqueueAsync(host);
        await Assert.ThrowsAsync<OperationCanceledException>(() => host.Outbox.RunOnceAsync(stop.Token));
        Assert.AreEqual(ChannelDispatchState.Accepted, (await host.Dispatches.GetAsync(host.Scope, conversation, message))!.Dispatch.State);
        Assert.AreEqual(MessageDeliveryState.Pending, (await MessageAsync(host, conversation, message)).Delivery.State);
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        await host.DispatchAsync();
        Assert.AreEqual(1, email.Requests.Count);
        var sent = await MessageAsync(host, conversation, message);
        Assert.AreEqual(MessageDeliveryState.Sent, sent.Delivery.State);
        Assert.AreEqual("queued", sent.ExternalId);
        Assert.AreEqual(1, (await host.Threads.ListAsync(host.Scope, conversation)).Count(item => item.Reference.Reference == "reference@x"));
    }

    [TestMethod]
    public async Task ChangedProviderCannotResumeAnUncertainSubmission()
    {
        var email = Recoverable().Then(new ChannelSendUnknown());
        await using var host = await HostAsync(email);
        var (conversation, message) = await EnqueueAsync(host);
        Assert.AreEqual(1, (await host.DispatchAsync()).Retried);
        email.RecoveryScope = "different-provider";
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        await host.DispatchAsync();
        Assert.AreEqual(1, email.Requests.Count);
        Assert.AreEqual("outcome-unknown", (await MessageAsync(host, conversation, message)).Delivery.FailureCode);
    }

    [TestMethod]
    public async Task AStoreThatLostTheRecoveryMetadataCannotIssueAnotherSend()
    {
        var email = Recoverable().Then(new ChannelSendUnknown());
        await using var host = await HostAsync(email);
        var (conversation, message) = await EnqueueAsync(host);
        Assert.AreEqual(1, (await host.DispatchAsync()).Retried);
        var stored = (await host.Dispatches.GetAsync(host.Scope, conversation, message))!;
        Assert.AreEqual(ChannelDispatchState.RecoveryScheduled, stored.Dispatch.State);
        var missing = stored.Dispatch with { RecoveryFingerprint = null, UnconfirmedAttempts = 0 };
        Assert.IsInstanceOfType<StoreApplied<StoredChannelDispatch>>((await host.Dispatches.WriteAsync(host.Scope, missing, stored.Revision)).Value);
        host.Clock.Advance(TimeSpan.FromMinutes(2));
        await host.DispatchAsync();
        Assert.AreEqual(1, email.Requests.Count);
        Assert.AreEqual("outcome-unknown", (await MessageAsync(host, conversation, message)).Delivery.FailureCode);
    }

    [TestMethod]
    public async Task LegacySendingRowCannotGainRecoveryOnUpgrade()
    {
        var email = Recoverable();
        await using var host = await HostAsync(email);
        var (conversation, message) = await EnqueueAsync(host);
        Assert.IsInstanceOfType<StoreApplied<StoredChannelDispatch>>((await host.Dispatches.WriteAsync(host.Scope, new ChannelDispatch(conversation, message,
            new InboxId("email-inbox"), email.Kind, ChannelDispatchState.Sending, 1, host.Clock.GetUtcNow()), null)).Value);
        await host.DispatchAsync();
        Assert.AreEqual(0, email.Requests.Count);
        Assert.AreEqual("outcome-unknown", (await MessageAsync(host, conversation, message)).Delivery.FailureCode);
    }

    private static FakeChannel Recoverable()
    {
        var email = EmailChannel();
        email.RecoveryScope = "provider-v1";
        return email;
    }

    private sealed class SwitchableRegistry(ITicketChannel email) : IChannelRegistry
    {
        public bool Enabled { get; set; } = true;
        public IReadOnlyCollection<ITicketChannel> Channels => Enabled ? [email] : [];
        public ITicketChannel? Find(ChannelKind kind) => Enabled && email.Kind == kind ? email : null;
    }

    private sealed class InterceptingDispatchStore : IChannelDispatchStore
    {
        private readonly InMemoryChannelStore inner = new();
        public Func<Task>? AfterClaim { get; set; }

        public Task<StoredChannelDispatch?> GetAsync(TicketScope scope, ConversationId conversation, MessageId message, CancellationToken cancellationToken = default)
            => inner.GetAsync(scope, conversation, message, cancellationToken);

        public async Task<StoreWriteResult<StoredChannelDispatch, ChannelWriteRejection>> WriteAsync(TicketScope scope, ChannelDispatch dispatch, long? expectedRevision,
            CancellationToken cancellationToken = default)
        {
            var result = await inner.WriteAsync(scope, dispatch, expectedRevision, cancellationToken);
            if (dispatch.State == ChannelDispatchState.Sending && AfterClaim is not null)
                await AfterClaim();
            return result;
        }
    }

    private static ChannelSendResult Interrupt(CancellationTokenSource stop)
    {
        stop.Cancel();
        throw new OperationCanceledException(stop.Token);
    }

    private static async Task<(ConversationId Conversation, MessageId Message)> EnqueueAsync(ChannelHost host)
    {
        var inbound = Recorded(await host.Pipeline.ReceiveAsync(host.Worker, host.Email("<root@x>")));
        await host.DispatchAsync();
        return (inbound.Conversation, OutgoingId(Applied(await ReplyAsync(host, inbound.Conversation))));
    }
}
