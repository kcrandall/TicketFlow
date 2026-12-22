using TicketFlow.Conversations;
using TicketFlow.Core;

namespace TicketFlow.Channels;

/// <summary>
/// Application storage behind outgoing attachments. Channels that need file content offer attachments only when one is registered (as
/// a singleton). API callers name the storage reference themselves, so implementations must return a file only when it was stored for
/// that exact scope and conversation; anything else lets an agent send files they may not read. Never log references, names or links.
/// </summary>
public interface IChannelAttachmentSource
{
    /// <summary>
    /// A public HTTPS address the messaging provider downloads the file from, or <see langword="null"/> when there is no such file.
    /// Use a signed address that expires within minutes to hours: providers may fetch it shortly after accepting the message.
    /// </summary>
    ValueTask<Uri?> GetLinkAsync(TicketScope scope, ConversationId conversation, AttachmentRef attachment, CancellationToken cancellationToken = default);

    /// <summary>The content, or <see langword="null"/> when there is no such file or it is larger than <paramref name="maximumBytes"/>.</summary>
    ValueTask<ReadOnlyMemory<byte>?> ReadAsync(TicketScope scope, ConversationId conversation, AttachmentRef attachment, int maximumBytes, CancellationToken cancellationToken = default);
}

/// <summary>A file an agent attached to a reply in the console. <see cref="Content"/> is untrusted; <see cref="FileName"/> and <see cref="MediaType"/> are what the browser claimed.</summary>
public sealed record ReplyAttachmentUpload(PrincipalRef Actor, ConversationId Conversation, string FileName, string MediaType, long SizeBytes, Stream Content)
{
    public override string ToString() => $"ReplyAttachmentUpload {{ Conversation = {Conversation}, SizeBytes = {SizeBytes} }}";
}

/// <summary>
/// Optional application storage for files agents attach in the console, usually the same class as <see cref="IChannelAttachmentSource"/>.
/// The caller has already checked <c>conversation:reply</c>. The reply can still be refused afterwards, so remove files no message uses.
/// </summary>
public interface IReplyAttachmentStore
{
    /// <summary>Largest file accepted, in bytes.</summary>
    long MaximumBytes { get; }

    /// <summary>Stores the file for the actor's scope and the conversation, or returns <see langword="null"/> to refuse it (for example its type).</summary>
    Task<AttachmentRef?> StoreAsync(ReplyAttachmentUpload upload, CancellationToken cancellationToken = default);
}
