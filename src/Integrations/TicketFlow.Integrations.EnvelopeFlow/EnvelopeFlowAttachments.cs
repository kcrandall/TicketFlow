using EnvelopeFlow.Email;
using TicketFlow.Channels;

namespace TicketFlow.Integrations.EnvelopeFlow;

/// <summary>Turns stored attachments into what a transport sends. An exception means nothing was submitted, so the dispatcher may retry.</summary>
internal static class EnvelopeFlowAttachments
{
    public const string Unsupported = "attachments-unsupported";
    private const string Unavailable = "attachment-unavailable";

    public static async Task<(IReadOnlyList<Uri> Links, ChannelSendRejected? Rejection)> LinksAsync(IChannelAttachmentSource? source, OutboundChannelMessage message, CancellationToken cancellationToken)
    {
        if (message.Attachments.Count == 0)
            return ([], null);
        if (source is null)
            return ([], new ChannelSendRejected(Unsupported, retryable: false));
        var links = new List<Uri>(message.Attachments.Count);
        foreach (var attachment in message.Attachments)
        {
            // Providers fetch the address themselves, so it may be neither unencrypted nor carry credentials.
            if (await source.GetLinkAsync(message.Scope, message.Conversation, attachment, cancellationToken).ConfigureAwait(false) is not { IsAbsoluteUri: true, UserInfo.Length: 0 } link
                || !string.Equals(link.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal))
                return ([], new ChannelSendRejected(Unavailable, retryable: false));
            links.Add(link);
        }
        return (links, null);
    }

    public static async Task<(IReadOnlyList<EmailAttachment> Files, ChannelSendRejected? Rejection)> FilesAsync(IChannelAttachmentSource? source, OutboundChannelMessage message, int maximumBytes,
        CancellationToken cancellationToken)
    {
        if (message.Attachments.Count == 0)
            return ([], null);
        if (source is null)
            return ([], new ChannelSendRejected(Unsupported, retryable: false));
        var remaining = maximumBytes;
        var files = new List<EmailAttachment>(message.Attachments.Count);
        foreach (var attachment in message.Attachments)
        {
            if (attachment.SizeBytes > remaining)
                return ([], new ChannelSendRejected("attachments-too-large", retryable: false));
            if (await source.ReadAsync(message.Scope, message.Conversation, attachment, remaining, cancellationToken).ConfigureAwait(false) is not { } content)
                return ([], new ChannelSendRejected(Unavailable, retryable: false));
            if (content.Length > remaining)
                return ([], new ChannelSendRejected("attachments-too-large", retryable: false));
            remaining -= content.Length;
            files.Add(new EmailAttachment(attachment.FileName, content, attachment.MediaType));
        }
        return (files, null);
    }
}
