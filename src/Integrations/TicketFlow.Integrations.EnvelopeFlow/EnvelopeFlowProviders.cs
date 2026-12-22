using EnvelopeFlow.Chat;
using EnvelopeFlow.WhatsApp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TicketFlow.Channels;
using TicketFlow.Core;
using TicketFlow.Workspaces;

namespace TicketFlow.Integrations.EnvelopeFlow;

/// <summary>
/// Optional application-owned choice of the provider that sends for a channel configuration, for example one WhatsApp number on
/// Meta and another on Twilio. The key names a keyed transport registration. Registered as a singleton.
/// </summary>
public interface IEnvelopeFlowProviderDirectory
{
    /// <summary>The transport's service key, or <see langword="null"/> to use the provider in the endpoint address.</summary>
    ValueTask<string?> GetProviderKeyAsync(TicketScope scope, ChannelKind kind, string configurationId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Finds the transport for a configuration: the key from <see cref="IEnvelopeFlowProviderDirectory"/> (nothing else is tried when
/// it names one), then the provider in the endpoint address (<c>whatsapp-twilio:…</c>; nothing else is tried for a known provider
/// other than Meta), then the channel kind, then the unkeyed registration. The unkeyed step is skipped for a kind that must be keyed,
/// and once any keyed transport of the same type exists, so a missing registration never sends through another provider's account.
/// Meta keeps the later steps because hosts registered it without a key before other providers existed.
/// </summary>
internal sealed class EnvelopeFlowTransportSelector<TTransport>(IServiceProvider services, ChannelKind kind, bool allowUnkeyed) where TTransport : class
{
    public async ValueTask<TTransport?> SelectAsync(TicketScope scope, string configurationId, CancellationToken cancellationToken)
    {
        if (services.GetService<IEnvelopeFlowProviderDirectory>() is { } directory
            && await directory.GetProviderKeyAsync(scope, kind, configurationId, cancellationToken).ConfigureAwait(false) is { } key)
            return services.GetKeyedService<TTransport>(key);
        if (await EndpointProviderAsync(scope, configurationId, cancellationToken).ConfigureAwait(false) is { } provider)
        {
            if (services.GetKeyedService<TTransport>(provider) is { } addressed)
                return addressed;
            if (!string.Equals(provider, EnvelopeFlowProviderNames.WhatsAppMeta, StringComparison.Ordinal)
                && services.GetRequiredService<IOptions<EnvelopeFlowIntegrationOptions>>().Value.ProviderKinds.TryGetValue(provider, out var known) && known == kind)
                return null;
        }
        if (services.GetKeyedService<TTransport>(kind.Value) is { } byKind)
            return byKind;
        return allowUnkeyed && !services.GetKeyedServices<TTransport>(KeyedService.AnyKey).Any() ? services.GetService<TTransport>() : null;
    }

    private async ValueTask<string?> EndpointProviderAsync(TicketScope scope, string configurationId, CancellationToken cancellationToken)
    {
        // Custom endpoint stores may be scoped; the channel itself is a singleton.
        var lifetime = services.CreateAsyncScope();
        await using var _ = lifetime.ConfigureAwait(false);
        if (lifetime.ServiceProvider.GetService<IChannelEndpointStore>() is not { } endpoints
            || await endpoints.GetAsync(scope, kind, configurationId, cancellationToken).ConfigureAwait(false) is not { Endpoint.Address: { } address })
            return null;
        var separator = address.IndexOf(':', StringComparison.Ordinal);
        return separator > 0 ? address[..separator] : null;
    }
}

/// <summary>Provider names used in endpoint addresses and as transport keys.</summary>
public static class EnvelopeFlowProviderNames
{
    public const string WhatsAppMeta = "whatsapp-meta";
    public const string WhatsAppTwilio = "whatsapp-twilio";
    public const string WhatsAppBird = "whatsapp-bird";
    public const string AppleMessagesBird = "apple-messages-bird";
    public const string Telegram = "telegram";
}

public static class EnvelopeFlowProviderBuilderExtensions
{
    /// <summary>Registers a WhatsApp transport under <paramref name="providerKey"/> (see <see cref="EnvelopeFlowProviderNames"/>).</summary>
    public static TicketFlowBuilder AddEnvelopeFlowWhatsAppProvider(this TicketFlowBuilder builder, string providerKey, Func<IServiceProvider, IWhatsAppTransport> factory) =>
        Add(builder, providerKey, factory);

    /// <summary>Registers a chat transport (Telegram, Apple Messages, …) under <paramref name="providerKey"/> (see <see cref="EnvelopeFlowProviderNames"/>).</summary>
    public static TicketFlowBuilder AddEnvelopeFlowChatProvider(this TicketFlowBuilder builder, string providerKey, Func<IServiceProvider, IChatTransport> factory) =>
        Add(builder, providerKey, factory);

    private static TicketFlowBuilder Add<TTransport>(TicketFlowBuilder builder, string providerKey, Func<IServiceProvider, TTransport> factory) where TTransport : class
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);
        ArgumentNullException.ThrowIfNull(factory);
        builder.Services.AddKeyedSingleton(providerKey, (provider, _) => factory(provider));
        return builder;
    }
}
