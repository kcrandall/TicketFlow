using TicketFlow.Contacts;
using TicketFlow.Workspaces;

namespace TicketFlow.Channels.Testing;

/// <summary>A scripted <see cref="ITicketChannel"/>: returns queued results (default Accepted with a generated id) and records requests.</summary>
public sealed class FakeChannel(ChannelKind kind, ChannelCapabilities capabilities, params ContactIdentityKind[] recipientKinds) : IRecoverableTicketChannel
{
    private readonly Queue<Func<OutboundChannelMessage, Task<ChannelSendResult>>> results = new();
    private readonly List<OutboundChannelMessage> requests = [];
    private int sent;

    public ChannelKind Kind { get; } = kind;
    public ChannelCapabilities Capabilities { get; } = capabilities;
    public IReadOnlyList<ContactIdentityKind> RecipientKinds { get; } = recipientKinds;
    public IReadOnlyList<OutboundChannelMessage> Requests => requests;
    public string? RecoveryScope { get; set; }

    /// <summary>When set, external users of other namespaces are not deliverable.</summary>
    public string? ExternalNamespace { get; set; }

    public bool DeliversTo(ChannelRecipient recipient) => RecipientKinds.Contains(recipient.Kind)
        && (ExternalNamespace is null || recipient.Kind != ContactIdentityKind.ExternalUser || string.Equals(recipient.Namespace, ExternalNamespace, StringComparison.Ordinal));

    public FakeChannel ThenAsync(Func<OutboundChannelMessage, Task<ChannelSendResult>> submit)
    {
        results.Enqueue(submit);
        return this;
    }

    public FakeChannel Then(Func<OutboundChannelMessage, ChannelSendResult> submit) => ThenAsync(message => Task.FromResult(submit(message)));

    public FakeChannel Then(ChannelSendResult result) => ThenAsync(_ => Task.FromResult(result));

    public FakeChannel ThenThrow()
    {
        results.Enqueue(_ => throw new InvalidOperationException("transport down"));
        return this;
    }

    public Task<ChannelSendResult> SendAsync(OutboundChannelMessage message, CancellationToken cancellationToken = default)
    {
        requests.Add(message);
        return results.Count > 0 ? results.Dequeue()(message) : Task.FromResult<ChannelSendResult>(new ChannelSendAccepted($"ext-{Kind}-{Interlocked.Increment(ref sent)}"));
    }
}
