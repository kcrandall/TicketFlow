using System.Buffers;
using System.Text.Unicode;

namespace TicketFlow.HelpCenter;

/// <summary>Shared validation for bounded help center text.</summary>
public static class HelpCenterText
{
    private static readonly SearchValues<char> ControlChars = SearchValues.Create(
        "\u0000\u0001\u0002\u0003\u0004\u0005\u0006\u0007\u0008\u0009\u000A\u000B\u000C\u000D\u000E\u000F" +
        "\u0010\u0011\u0012\u0013\u0014\u0015\u0016\u0017\u0018\u0019\u001A\u001B\u001C\u001D\u001E\u001F" +
        "\u007F\u0080\u0081\u0082\u0083\u0084\u0085\u0086\u0087\u0088\u0089\u008A\u008B\u008C\u008D\u008E\u008F" +
        "\u0090\u0091\u0092\u0093\u0094\u0095\u0096\u0097\u0098\u0099\u009A\u009B\u009C\u009D\u009E\u009F");
    /// <summary>Validates non-blank bounded single-line text without control characters and with well-formed UTF-16.</summary>
    public static string RequireLine(string value, int maximumLength, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(value, parameterName);
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("A non-blank value is required.", parameterName);
        var span = value.AsSpan();
        if (span.Length > maximumLength || span.ContainsAny(ControlChars) || !Utf16.IsValid(span))
            throw new ArgumentException($"Values must contain at most {maximumLength} characters, no control characters and well-formed Unicode.", parameterName);
        return value;
    }

    /// <summary>Validates non-blank bounded multi-line text: line feeds, carriage returns and tabs are allowed, other controls are not.</summary>
    public static string RequireMultiline(string value, int maximumLength, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(value, parameterName);
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("A non-blank value is required.", parameterName);
        if (!IsMultiline(value, maximumLength))
            throw new ArgumentException($"Text must contain at most {maximumLength} characters, no control characters other than line breaks and tabs, and well-formed Unicode.", parameterName);
        return value;
    }

    /// <summary>True when <paramref name="value"/> is bounded multi-line text (possibly empty).</summary>
    public static bool IsMultiline(string value, int maximumLength)
    {
        if (value.Length > maximumLength || !Utf16.IsValid(value))
            return false;
        foreach (var character in value)
            if (character is (< ' ' and not '\n' and not '\r' and not '\t') or (>= '\u007F' and <= '\u009F'))
                return false;
        return true;
    }

    /// <summary>A lowercase ASCII token: 1-<paramref name="maximumLength"/> characters of a-z, 0-9, '-', '_' or '.', starting with a letter or digit.</summary>
    public static bool IsTag(ReadOnlySpan<char> value, int maximumLength)
    {
        if (value.IsEmpty || value.Length > maximumLength || value[0] is not ((>= 'a' and <= 'z') or (>= '0' and <= '9')))
            return false;
        foreach (var character in value)
            if (character is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_' or '.'))
                return false;
        return true;
    }
}
