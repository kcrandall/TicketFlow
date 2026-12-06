using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Unicode;

namespace TicketFlow.Events;

/// <summary>Shared validation for bounded event values.</summary>
public static class EventText
{
    private static ReadOnlySpan<byte> EventIdPrefix => "tf-events-v1\n"u8;
    private static readonly SearchValues<char> ControlChars = SearchValues.Create(
        "\u0000\u0001\u0002\u0003\u0004\u0005\u0006\u0007\u0008\u0009\u000A\u000B\u000C\u000D\u000E\u000F" +
        "\u0010\u0011\u0012\u0013\u0014\u0015\u0016\u0017\u0018\u0019\u001A\u001B\u001C\u001D\u001E\u001F" +
        "\u007F\u0080\u0081\u0082\u0083\u0084\u0085\u0086\u0087\u0088\u0089\u008A\u008B\u008C\u008D\u008E\u008F" +
        "\u0090\u0091\u0092\u0093\u0094\u0095\u0096\u0097\u0098\u0099\u009A\u009B\u009C\u009D\u009E\u009F");

    /// <summary>UTC with whole-microsecond precision, the resolution durable stores (PostgreSQL) keep.</summary>
    public static DateTimeOffset Instant(DateTimeOffset value) => new(value.UtcTicks - value.UtcTicks % 10, TimeSpan.Zero);

    public static DateTimeOffset? Instant(DateTimeOffset? value) => value is { } instant ? Instant(instant) : null;

    /// <summary>True for 1-<paramref name="maximumLength"/> characters of a-z, 0-9, '-', '_' or '.', starting with a letter or digit.</summary>
    public static bool IsToken(string? value, int maximumLength) => value is not null && IsToken(value.AsSpan(), maximumLength);

    internal static bool IsToken(ReadOnlySpan<char> value, int maximumLength)
    {
        if (value.Length == 0 || value.Length > maximumLength)
            return false;
        if (!(char.IsAsciiLetterLower(value[0]) || char.IsAsciiDigit(value[0])))
            return false;
        for (var i = 1; i < value.Length; i++)
        {
            var c = value[i];
            if (!(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '_' or '.'))
                return false;
        }
        return true;
    }

    public static string RequireToken(string value, int maximumLength, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(value, parameterName);
        if (!IsToken(value, maximumLength))
            throw new ArgumentException($"Values must be 1-{maximumLength} characters of a-z, 0-9, '-', '_' or '.', starting with a letter or digit.", parameterName);
        return value;
    }

    /// <summary>Bounded free text: not blank, at most <paramref name="maximumLength"/> characters, no control characters, well-formed UTF-16.</summary>
    public static string RequireText(string value, int maximumLength, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(value, parameterName);
        var span = value.AsSpan();
        if (string.IsNullOrWhiteSpace(value) || span.Length > maximumLength || span.ContainsAny(ControlChars) || !Utf16.IsValid(span))
            throw new ArgumentException($"Values must be non-blank, at most {maximumLength} characters, without control characters and well-formed.", parameterName);
        return value;
    }

    /// <summary>
    /// A deterministic event identifier (an RFC 9562 version 8 UUID) for one source and event type: SHA-256 over
    /// <c>"tf-events-v1\n" + source + "\n" + type</c>. Redelivered or replayed sources therefore map to the same event id.
    /// </summary>
    public static Guid EventId(string source, string type)
    {
        ArgumentException.ThrowIfNullOrEmpty(source);
        ArgumentException.ThrowIfNullOrEmpty(type);
        var maxBytes = EventIdPrefix.Length + Encoding.UTF8.GetMaxByteCount(source.Length) + 1 + Encoding.UTF8.GetMaxByteCount(type.Length);
        byte[]? rented = null;
        Span<byte> buffer = maxBytes <= 512 ? stackalloc byte[512] : (rented = ArrayPool<byte>.Shared.Rent(maxBytes));
        try
        {
            var pos = 0;
            EventIdPrefix.CopyTo(buffer);
            pos += EventIdPrefix.Length;
            pos += Encoding.UTF8.GetBytes(source, buffer[pos..]);
            buffer[pos++] = (byte)'\n';
            pos += Encoding.UTF8.GetBytes(type, buffer[pos..]);
            return HashToGuid(buffer[..pos]);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public static Guid EventId(Guid source, string type)
    {
        ArgumentException.ThrowIfNullOrEmpty(type);
        var maxBytes = EventIdPrefix.Length + 36 + 1 + Encoding.UTF8.GetMaxByteCount(type.Length);
        byte[]? rented = null;
        Span<byte> buffer = maxBytes <= 512 ? stackalloc byte[512] : (rented = ArrayPool<byte>.Shared.Rent(maxBytes));
        try
        {
            var pos = 0;
            EventIdPrefix.CopyTo(buffer);
            pos += EventIdPrefix.Length;
            source.TryFormat(buffer[pos..], out var guidBytes, "D");
            pos += guidBytes;
            buffer[pos++] = (byte)'\n';
            pos += Encoding.UTF8.GetBytes(type, buffer[pos..]);
            return HashToGuid(buffer[..pos]);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    internal static Guid HashToGuid(ReadOnlySpan<byte> payload)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(payload, hash);
        var bytes = hash[..16];
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x80);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true);
    }
}
