using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using TicketFlow.Access;
using TicketFlow.Core;

namespace TicketFlow.Channels;

internal static class ChannelAuthorization
{
    [ThreadStatic]
    private static ArrayBufferWriter<byte>? sharedBuffer;

    [ThreadStatic]
    private static Utf8JsonWriter? sharedWriter;

    public static async Task<bool> PermittedAsync(this IAccessEvaluator evaluator, PrincipalRef actor, Permission permission, AccessResource resource, CancellationToken cancellationToken)
    {
        var decision = await evaluator.AuthorizeAsync(new AccessRequest(actor, permission, resource), cancellationToken).ConfigureAwait(false);
        return decision.IsPermitted;
    }

    /// <summary>A short, printable, stable idempotency key for a conversation message submission.</summary>
    public static string IdempotencyKey(TicketScope scope, string kind, string conversation, string message)
    {
        var buffer = sharedBuffer;
        var writer = sharedWriter;
        sharedBuffer = null;
        sharedWriter = null;
        if (buffer is null)
            buffer = new ArrayBufferWriter<byte>(256);
        else
            buffer.ResetWrittenCount();
        if (writer is null)
            writer = new Utf8JsonWriter(buffer);
        else
            writer.Reset(buffer);
        Span<byte> hash = stackalloc byte[32];
        try
        {
            writer.WriteStartArray();
            writer.WriteStringValue(scope.TenantId);
            writer.WriteStringValue(scope.ProjectId);
            writer.WriteStringValue(scope.EnvironmentId);
            writer.WriteStringValue(scope.AppId);
            writer.WriteStringValue(scope.WorkspaceId.Value);
            writer.WriteStringValue(kind);
            writer.WriteStringValue(conversation);
            writer.WriteStringValue(message);
            writer.WriteEndArray();
            writer.Flush();
            SHA256.HashData(buffer.WrittenSpan, hash);
        }
        finally
        {
            if (buffer.Capacity <= 8192)
            {
                buffer.ResetWrittenCount();
                sharedBuffer = buffer;
                sharedWriter = writer;
            }
            else
                writer.Dispose();
        }
        return FormatIdempotencyKey(hash);
    }

    private static string FormatIdempotencyKey(ReadOnlySpan<byte> hash)
    {
        Span<char> chars = stackalloc char[68];
        chars[0] = 't';
        chars[1] = 'f';
        chars[2] = '1';
        chars[3] = '-';
        Convert.TryToHexStringLower(hash, chars[4..], out _);
        return new string(chars);
    }

    // Protect a replay against changed providers, rerouting and redaction. Thread references can
    // advance independently of the outgoing message, so do not include the live reference chain.
    public static string? RecoveryFingerprint(ITicketChannel channel, OutboundChannelMessage message)
    {
        if (channel is not IRecoverableTicketChannel { RecoveryScope: { } provider } || string.IsNullOrWhiteSpace(provider))
            return null;

        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartArray();
        writer.WriteStringValue(provider);
        writer.WriteStringValue(message.IdempotencyKey);
        writer.WriteStringValue(message.Inbox.Value);
        writer.WriteStringValue(message.Binding.ConfigurationId);
        writer.WriteStringValue(message.Contact.Value);
        writer.WriteNumberValue((int)message.Recipient.Kind);
        writer.WriteStringValue(message.Recipient.Namespace);
        writer.WriteStringValue(message.Recipient.Value);
        writer.WriteStringValue(message.Thread.ExternalThreadId);
        writer.WriteNumberValue((int)message.ContentType);
        writer.WriteStringValue(message.Body);
        foreach (var attachment in message.Attachments)
            writer.WriteStringValue(attachment.StorageRef);
        writer.WriteEndArray();
        writer.Flush();
        return Convert.ToHexStringLower(SHA256.HashData(buffer.WrittenSpan));
    }
}
