using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using TicketFlow.Realtime;

namespace TicketFlow.Channels.LiveChat;

/// <summary>A freshly issued session token (shown once to the visitor) and the hash to store.</summary>
public sealed record IssuedVisitorToken(string Token, ReadOnlyMemory<byte> Hash)
{
    public override string ToString() => "IssuedVisitorToken { <redacted> }";
}

/// <summary>
/// Session token format <c>tfvs1.{sessionId}.{secret}</c>: the secret is 256 random bits (lowercase base32). Stores keep only
/// SHA-256 over the secret; verification compares hashes in constant time. The session id locates the record; it never authenticates.
/// </summary>
public static class VisitorSessionTokens
{
    public const string Prefix = "tfvs1.";
    public const int MaximumTokenLength = 400;
    private const int SecretBytes = 32;
    private const int SecretCharLength = 52;
    private static readonly SearchValues<char> Base32Chars = SearchValues.Create("abcdefghijklmnopqrstuvwxyz234567");

    public static IssuedVisitorToken Issue(VisitorSessionId session)
    {
        if (!session.IsInitialized || session.Value.Contains('.'))
            throw new ArgumentException("Session identifiers used in tokens cannot contain '.'.", nameof(session));
        var secret = RealtimeText.RandomToken(SecretBytes);
        return new IssuedVisitorToken($"{Prefix}{session.Value}.{secret}", Hash(secret.AsSpan()));
    }

    /// <summary>Splits a token into its session id and secret hash, or <see langword="null"/> when malformed.</summary>
    public static (VisitorSessionId Session, byte[] SecretHash)? Parse(string? token)
    {
        if (token is null || token.Length > MaximumTokenLength || !token.StartsWith(Prefix, StringComparison.Ordinal))
            return null;
        var rest = token.AsSpan(Prefix.Length);
        var dot = rest.LastIndexOf('.');
        if (dot <= 0 || dot == rest.Length - 1)
            return null;
        var idSpan = rest[..dot];
        var secretSpan = rest[(dot + 1)..];
        if (idSpan.Contains('.') || secretSpan.Length != SecretCharLength || secretSpan.ContainsAnyExcept(Base32Chars))
            return null;
        try
        {
            return (new VisitorSessionId(idSpan.ToString()), Hash(secretSpan));
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// True when <paramref name="secretHash"/> matches the session's current token hash, or its previous hash within the rotation grace
    /// window. Both comparisons always run (constant time).
    /// </summary>
    public static bool Verify(VisitorSession session, ReadOnlySpan<byte> secretHash, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(session);
        var current = CryptographicOperations.FixedTimeEquals(session.TokenHash.Span, secretHash);
        var previousHash = session.PreviousTokenHash ?? session.TokenHash;
        var previous = CryptographicOperations.FixedTimeEquals(previousHash.Span, secretHash);
        var previousLive = session.PreviousTokenHash is not null && session.PreviousTokenValidUntil is { } until && now < until;
        return current | (previous & previousLive);
    }

    /// <summary>
    /// True only when <paramref name="secretHash"/> matches the session's <em>current</em> token hash (constant time). The previous token
    /// accepted by <see cref="Verify"/> during the rotation grace window never satisfies this: privileged session mutations (token rotation,
    /// identity elevation) require it so a superseded token can never mint a new one and lock out the current holder.
    /// </summary>
    public static bool VerifyCurrent(VisitorSession session, ReadOnlySpan<byte> secretHash)
    {
        ArgumentNullException.ThrowIfNull(session);
        return CryptographicOperations.FixedTimeEquals(session.TokenHash.Span, secretHash);
    }

    private static byte[] Hash(ReadOnlySpan<char> secret)
    {
        Span<byte> ascii = stackalloc byte[SecretCharLength];
        Encoding.ASCII.GetBytes(secret, ascii);
        return SHA256.HashData(ascii);
    }
}
