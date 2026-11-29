using System.Buffers;
using System.Collections.Frozen;
using System.Net;
using System.Net.Sockets;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;

namespace TicketFlow.Channels.Mailbox;

/// <summary>An IMAP mailbox connection was blocked by the destination or transport-security policy. No credentials were sent.</summary>
public sealed class MailboxConnectionBlockedException(string message) : InvalidOperationException(message);

/// <summary>Folder identity returned when opening an IMAP folder.</summary>
public sealed record MailboxFolderState(uint UidValidity, uint UidNext);

/// <summary>One fetched raw MIME email (or a size-exceeded marker when the message is larger than configured bounds).</summary>
public sealed record MailboxFetchedMessage(uint Uid, long SizeBytes, byte[]? RawMimeBytes, bool TooLarge = false);

/// <summary>Lightweight IMAP message summary (UID, RFC822 size, and optional envelope Message-Id) fetched in batch before downloading MIME bodies.</summary>
public sealed record MailboxMessageSummary(uint Uid, long SizeBytes, string? MessageId);

/// <summary>Testable IMAP client session for one polled folder.</summary>
public interface IMailboxClient : IAsyncDisposable
{
    Task<MailboxFolderState> OpenFolderAsync(string folder, CancellationToken cancellationToken = default);

    /// <summary>Returns UIDs strictly greater than <paramref name="afterUid"/> in ascending UID order, bounded to <paramref name="maxCount"/>.</summary>
    Task<IReadOnlyList<uint>> ListUidsAfterAsync(uint afterUid, int maxCount, CancellationToken cancellationToken = default);

    /// <summary>Fetches raw MIME bytes for <paramref name="uid"/> if its size does not exceed <paramref name="maxBytes"/>.</summary>
    Task<MailboxFetchedMessage?> FetchMessageAsync(uint uid, int maxBytes, CancellationToken cancellationToken = default);

    /// <summary>Optionally fetches batch metadata summaries (size and envelope Message-Id) for <paramref name="uids"/> in one round-trip.</summary>
    Task<IReadOnlyList<MailboxMessageSummary>?> FetchSummariesAsync(IReadOnlyList<uint> uids, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<MailboxMessageSummary>?>(null);
}

/// <summary>Creates connected, authenticated <see cref="IMailboxClient"/> sessions for a mailbox endpoint.</summary>
public interface IMailboxClientFactory
{
    Task<IMailboxClient> ConnectAsync(MailboxEndpointConfig config, MailboxCredentials credentials, CancellationToken cancellationToken = default);
}

/// <summary>
/// Production <see cref="IMailboxClientFactory"/> backed by MailKit <see cref="ImapClient"/>. Resolves DNS once, rejects private,
/// loopback, link-local, metadata, multicast and non-global addresses unless <see cref="MailboxEndpointConfig.AllowPrivateNetwork"/>
/// is set, connects directly to the validated address (preventing DNS rebinding) while preserving TLS SNI/certificate hostname checks,
/// and never silently downgrades STARTTLS to cleartext authentication.
/// </summary>
public sealed class MailKitMailboxClientFactory : IMailboxClientFactory
{
    private readonly FrozenSet<string> allowedHosts;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>>? resolve;
    private readonly Func<IPAddress, MailboxEndpointConfig, SecureSocketOptions, MailboxCredentials, CancellationToken, Task<IMailboxClient>>? connect;

    public MailKitMailboxClientFactory()
        : this(allowedHosts: null, resolve: null, connect: null)
    {
    }

    public MailKitMailboxClientFactory(IEnumerable<string>? allowedHosts)
        : this(allowedHosts, resolve: null, connect: null)
    {
    }

    internal MailKitMailboxClientFactory(
        IEnumerable<string>? allowedHosts,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolve,
        Func<IPAddress, MailboxEndpointConfig, SecureSocketOptions, MailboxCredentials, CancellationToken, Task<IMailboxClient>>? connect)
    {
        var hostSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var host in allowedHosts ?? [])
        {
            if (string.IsNullOrWhiteSpace(host) || host.Length > 253 || host.Any(char.IsControl) || host.Contains('*') || host.Contains('/') || host.EndsWith('.')
                || !Uri.TryCreate("https://" + host, UriKind.Absolute, out var parsed) || parsed.HostNameType != UriHostNameType.Dns
                || !string.Equals(parsed.Host, host, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Allowed hosts must be exact DNS host names.", nameof(allowedHosts));
            hostSet.Add(parsed.IdnHost);
        }
        this.allowedHosts = hostSet.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        this.resolve = resolve;
        this.connect = connect;
    }

    public IReadOnlyCollection<string> AllowedHosts => allowedHosts;

    public async Task<IMailboxClient> ConnectAsync(MailboxEndpointConfig config, MailboxCredentials credentials, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(credentials);
        var socketOptions = ResolveSocketOptions(config);
        var addresses = await ResolveValidatedAddressesAsync(config, cancellationToken).ConfigureAwait(false);
        SocketException? lastSocketError = null;
        foreach (var address in addresses.Distinct())
        {
            if (connect is not null)
            {
                try
                {
                    return await connect(address, config, socketOptions, credentials, cancellationToken).ConfigureAwait(false);
                }
                catch (SocketException ex)
                {
                    lastSocketError = ex;
                    continue;
                }
            }

            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            var socketOwnedByClient = false;
            try
            {
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                connectCts.CancelAfter(config.ConnectTimeout);
                await socket.ConnectAsync(new IPEndPoint(address, config.Port), connectCts.Token).ConfigureAwait(false);
            }
            catch (SocketException ex)
            {
                socket.Dispose();
                lastSocketError = ex;
                continue;
            }
            catch
            {
                socket.Dispose();
                throw;
            }

            var client = new ImapClient { Timeout = (int)config.ConnectTimeout.TotalMilliseconds };
            try
            {
                await client.ConnectAsync(socket, config.Host, config.Port, socketOptions, cancellationToken).ConfigureAwait(false);
                socketOwnedByClient = true;
                if (config.RequireTls && !client.IsSecure)
                    throw new MailboxConnectionBlockedException("The IMAP server did not establish a TLS session.");
                await client.AuthenticateAsync(credentials.Username, credentials.Password, cancellationToken).ConfigureAwait(false);
                return new MailKitMailboxClient(client);
            }
            catch
            {
                await client.DisposeAsync().ConfigureAwait(false);
                if (!socketOwnedByClient)
                    socket.Dispose();
                throw;
            }
        }
        if (lastSocketError is not null)
            throw lastSocketError;
        throw new MailboxConnectionBlockedException("The mailbox host could not be reached.");
    }

    internal static SecureSocketOptions ResolveSocketOptions(MailboxEndpointConfig config)
    {
        if (config.RequireTls)
            return config.Port == 993 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls;
        if (!config.AllowCleartextAuthentication)
            throw new MailboxConnectionBlockedException("Cleartext IMAP authentication is blocked unless AllowCleartextAuthentication is explicitly enabled.");
        return SecureSocketOptions.None;
    }

    internal async Task<IPAddress[]> ResolveValidatedAddressesAsync(MailboxEndpointConfig config, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var host = config.Host;
        var hostSpan = host.AsSpan().Trim(['[', ']']);
        if (IPAddress.TryParse(hostSpan, out var literal))
        {
            if (allowedHosts.Count > 0)
                throw new MailboxConnectionBlockedException("The mailbox host is not in the configured allow-list.");
            if (!config.AllowPrivateNetwork && !IsPublicAddress(literal))
                throw new MailboxConnectionBlockedException("The mailbox host resolves to a prohibited private or non-global network.");
            return [literal];
        }
        if (!config.AllowPrivateNetwork && (host.EndsWith('.') || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)))
            throw new MailboxConnectionBlockedException("The mailbox host is blocked by the private-network policy.");
        if (Uri.CheckHostName(host) != UriHostNameType.Dns)
            throw new MailboxConnectionBlockedException("The mailbox host is not a valid DNS host name.");
        if (allowedHosts.Count > 0)
        {
            if (!Uri.TryCreate($"https://{host}", UriKind.Absolute, out var parsed)
                || parsed.HostNameType != UriHostNameType.Dns
                || !allowedHosts.Contains(parsed.IdnHost))
                throw new MailboxConnectionBlockedException("The mailbox host is not in the configured allow-list.");
        }
        var addresses = await (resolve is null
            ? Dns.GetHostAddressesAsync(host, cancellationToken)
            : resolve(host, cancellationToken)).ConfigureAwait(false);
        if (addresses.Length is 0 or > 64)
            throw new MailboxConnectionBlockedException("The mailbox host resolved to a prohibited or empty address set.");
        if (!config.AllowPrivateNetwork)
            for (var i = 0; i < addresses.Length; i++)
                if (!IsPublicAddress(addresses[i]))
                    throw new MailboxConnectionBlockedException("The mailbox host resolves to a prohibited private or non-global network.");
        return addresses;
    }

    /// <summary>True for globally routable unicast addresses (matching TicketFlow's SSRF destination policy).</summary>
    public static bool IsPublicAddress(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        Span<byte> bytes = stackalloc byte[16];
        if (!address.TryWriteBytes(bytes, out var length))
            return false;
        if (address.AddressFamily == AddressFamily.InterNetwork && length == 4)
        {
            var a = bytes[0];
            var b = bytes[1];
            return a is not (0 or 10 or 127) && a < 224
                && !(a == 100 && b is >= 64 and <= 127)
                && !(a == 169 && b == 254)
                && !(a == 172 && b is >= 16 and <= 31)
                && !(a == 192 && (b == 168 || b == 0 && bytes[2] is 0 or 2 || b == 88 && bytes[2] == 99))
                && !(a == 198 && (b is 18 or 19 || b == 51 && bytes[2] == 100))
                && !(a == 203 && b == 0 && bytes[2] == 113)
                && !(a == 168 && b == 63 && bytes[2] == 129 && bytes[3] == 16);
        }
        if (address.AddressFamily != AddressFamily.InterNetworkV6 || length != 16 || address.ScopeId != 0 || (bytes[0] & 0xe0) != 0x20)
            return false;
        return !(bytes[0] == 0x20 && bytes[1] == 0x02)
            && !(bytes[0] == 0x20 && bytes[1] == 0x01 && (bytes[2] == 0 && bytes[3] <= 0x2f || bytes[2] == 0x0d && bytes[3] == 0xb8))
            && !(bytes[0] == 0x3f && bytes[1] == 0xff && (bytes[2] & 0xf0) == 0);
    }
}

internal sealed class MailKitMailboxClient(ImapClient client) : IMailboxClient
{
    private IMailFolder? folder;
    private Dictionary<uint, long>? cachedSizes;

    public async Task<MailboxFolderState> OpenFolderAsync(string folderName, CancellationToken cancellationToken = default)
    {
        folder = string.Equals(folderName, "INBOX", StringComparison.OrdinalIgnoreCase)
            ? client.Inbox
            : await client.GetFolderAsync(folderName, cancellationToken).ConfigureAwait(false);
        await folder.OpenAsync(FolderAccess.ReadOnly, cancellationToken).ConfigureAwait(false);
        cachedSizes = null;
        return new MailboxFolderState(folder.UidValidity, folder.UidNext?.Id ?? 0);
    }

    public async Task<IReadOnlyList<uint>> ListUidsAfterAsync(uint afterUid, int maxCount, CancellationToken cancellationToken = default)
    {
        var open = folder ?? throw new InvalidOperationException("Call OpenFolderAsync before listing UIDs.");
        if (afterUid == uint.MaxValue)
            return [];
        var start = new UniqueId(afterUid + 1);
        var range = new UniqueIdRange(start, UniqueId.MaxValue);
        var uids = await open.SearchAsync(SearchQuery.Uids(range), cancellationToken).ConfigureAwait(false);
        return [.. uids.Select(u => u.Id).Where(id => id > afterUid).Order().Take(maxCount)];
    }

    public async Task<IReadOnlyList<MailboxMessageSummary>?> FetchSummariesAsync(IReadOnlyList<uint> uids, CancellationToken cancellationToken = default)
    {
        var open = folder ?? throw new InvalidOperationException("Call OpenFolderAsync before fetching summaries.");
        if (uids.Count == 0)
            return [];
        var uniqueIds = new UniqueId[uids.Count];
        for (var i = 0; i < uids.Count; i++)
            uniqueIds[i] = new UniqueId(uids[i]);
        var summaries = await open.FetchAsync(uniqueIds, MessageSummaryItems.Size | MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope, cancellationToken).ConfigureAwait(false);
        cachedSizes = new Dictionary<uint, long>(summaries.Count);
        var results = new List<MailboxMessageSummary>(summaries.Count);
        for (var i = 0; i < summaries.Count; i++)
        {
            var s = summaries[i];
            var size = s.Size ?? 0;
            cachedSizes[s.UniqueId.Id] = size;
            results.Add(new MailboxMessageSummary(s.UniqueId.Id, size, s.Envelope?.MessageId));
        }
        return results;
    }

    public async Task<MailboxFetchedMessage?> FetchMessageAsync(uint uid, int maxBytes, CancellationToken cancellationToken = default)
    {
        var open = folder ?? throw new InvalidOperationException("Call OpenFolderAsync before fetching messages.");
        var uniqueId = new UniqueId(uid);
        long size;
        if (cachedSizes is not null && cachedSizes.TryGetValue(uid, out var knownSize))
            size = knownSize;
        else
        {
            var summaries = await open.FetchAsync([uniqueId], MessageSummaryItems.Size | MessageSummaryItems.UniqueId, cancellationToken).ConfigureAwait(false);
            var summary = summaries.FirstOrDefault();
            if (summary is null)
                return null;
            size = summary.Size ?? 0;
        }
        if (size > maxBytes)
            return new MailboxFetchedMessage(uid, size, null, TooLarge: true);
        await using var rawStream = await open.GetStreamAsync(uniqueId, cancellationToken).ConfigureAwait(false);
        using var ms = size is > 0 and <= int.MaxValue ? new MemoryStream((int)size) : new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            long total = 0;
            int read;
            while ((read = await rawStream.ReadAsync(buffer.AsMemory(0, 8192), cancellationToken).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > maxBytes)
                    return new MailboxFetchedMessage(uid, total, null, TooLarge: true);
                await ms.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
            return new MailboxFetchedMessage(uid, total, ms.ToArray(), TooLarge: false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (client.IsConnected)
                await client.DisconnectAsync(true).ConfigureAwait(false);
        }
        catch
        {
        }
        finally
        {
            client.Dispose();
        }
    }
}
