using EnvelopeFlow.Email;
using EnvelopeFlow.WhatsApp;
using TicketFlow.Channels;
using TicketFlow.Conversations;

namespace TicketFlow.Integrations.EnvelopeFlow;

/// <summary>Turns stored attachments into what a transport sends. An exception means nothing was submitted, so the dispatcher may retry.</summary>
internal static class EnvelopeFlowAttachments
{
    public const string Unsupported = "attachments-unsupported";

    /// <summary>Longest text WhatsApp and Telegram accept next to a file.</summary>
    public const int MaximumCaptionLength = 1024;

    /// <summary>
    /// The WhatsApp message for one file. Types WhatsApp does not show inline are sent as documents, and so is audio with text, because
    /// WhatsApp would refuse the caption.
    /// </summary>
    public static WhatsAppMedia Media(AttachmentRef attachment, Uri link, string body)
    {
        var caption = string.IsNullOrWhiteSpace(body) ? null : body;
        var kind = attachment.MediaType.ToLowerInvariant() switch
        {
            "image/jpeg" or "image/png" => WhatsAppMediaKind.Image,
            "video/mp4" or "video/3gpp" => WhatsAppMediaKind.Video,
            "audio/aac" or "audio/amr" or "audio/mpeg" or "audio/mp4" or "audio/ogg" when caption is null => WhatsAppMediaKind.Audio,
            _ => WhatsAppMediaKind.Document,
        };
        return WhatsAppMedia.FromLink(kind, link, caption, kind == WhatsAppMediaKind.Document ? FileName(attachment.FileName, 100) : null);
    }

    /// <summary>A name without path separators, shortened from the front so the extension stays.</summary>
    public static string FileName(string name, int maximumLength)
    {
        var clean = name.Replace('/', '_').Replace('\\', '_');
        if (clean.Length <= maximumLength)
            return clean;
        clean = clean[^maximumLength..];
        return char.IsLowSurrogate(clean[0]) ? clean[1..] : clean;
    }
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
