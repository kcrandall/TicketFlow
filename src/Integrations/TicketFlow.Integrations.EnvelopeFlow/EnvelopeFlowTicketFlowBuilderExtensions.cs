using EnvelopeFlow.Chat;
using EnvelopeFlow.Email;
using EnvelopeFlow.Inbound;
using EnvelopeFlow.Sms;
using EnvelopeFlow.WhatsApp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TicketFlow.Channels;

namespace TicketFlow.Integrations.EnvelopeFlow;

public static class EnvelopeFlowTicketFlowBuilderExtensions
{
    /// <summary>
    /// Registers the EnvelopeFlow inbound adapter (<see cref="EnvelopeFlowInboundEventHandler"/> as the scoped
    /// <see cref="IInboundEventHandler"/>) and <see cref="EnvelopeFlowDestinationContextResolver"/>. Requires <c>AddChannels()</c>.
    /// </summary>
    public static TicketFlowBuilder AddEnvelopeFlowIntegration(this TicketFlowBuilder builder, Action<EnvelopeFlowIntegrationOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var services = builder.Services;
        services.AddOptions<EnvelopeFlowIntegrationOptions>();
        if (configure is not null)
            services.Configure(configure);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<IInboundEventHandler, EnvelopeFlowInboundEventHandler>();
        services.TryAddScoped<EnvelopeFlowDestinationContextResolver>();
        return builder;
    }

    /// <summary>Registers the email channel over the host's <see cref="IEmailTransport"/>; requires an <see cref="IEnvelopeFlowSenderDirectory"/>.</summary>
    public static TicketFlowBuilder AddEnvelopeFlowEmailChannel(this TicketFlowBuilder builder) => Channel(builder, EnvelopeFlowChannelKinds.Email, provider =>
        new EnvelopeFlowEmailChannel(provider.GetRequiredService<IEmailTransport>(), provider.GetRequiredService<IEnvelopeFlowSenderDirectory>(),
            provider.GetRequiredService<IOptions<EnvelopeFlowIntegrationOptions>>(), provider.GetService<IChannelAttachmentSource>()));

    /// <summary>Registers the SMS channel over the host's <see cref="ISmsTransport"/>; requires an <see cref="IEnvelopeFlowSenderDirectory"/>.</summary>
    public static TicketFlowBuilder AddEnvelopeFlowSmsChannel(this TicketFlowBuilder builder) => Channel(builder, EnvelopeFlowChannelKinds.Sms, provider =>
        new EnvelopeFlowSmsChannel(provider.GetRequiredService<ISmsTransport>(), provider.GetRequiredService<IEnvelopeFlowSenderDirectory>(), provider.GetService<IChannelAttachmentSource>()));

    /// <summary>
    /// Registers the WhatsApp channel over the host's <see cref="IWhatsAppTransport"/>, or over several providers registered with
    /// <see cref="EnvelopeFlowProviderBuilderExtensions.AddEnvelopeFlowWhatsAppProvider"/> and chosen per inbox by the provider name in
    /// the endpoint address or an <see cref="IEnvelopeFlowProviderDirectory"/>.
    /// </summary>
    public static TicketFlowBuilder AddEnvelopeFlowWhatsAppChannel(this TicketFlowBuilder builder) => Channel(builder, EnvelopeFlowChannelKinds.WhatsApp, provider =>
        new EnvelopeFlowWhatsAppChannel(new EnvelopeFlowTransportSelector<IWhatsAppTransport>(provider, EnvelopeFlowChannelKinds.WhatsApp, allowUnkeyed: true).SelectAsync,
            provider.GetRequiredService<IOptions<EnvelopeFlowIntegrationOptions>>(), provider.GetService<IChannelAttachmentSource>()));

    /// <summary>
    /// Registers the Telegram channel (one thread per customer) over the transport registered with
    /// <see cref="EnvelopeFlowProviderBuilderExtensions.AddEnvelopeFlowChatProvider"/> as <see cref="EnvelopeFlowProviderNames.Telegram"/>.
    /// </summary>
    public static TicketFlowBuilder AddEnvelopeFlowTelegramChannel(this TicketFlowBuilder builder) =>
        Messenger(builder, EnvelopeFlowChannelKinds.Telegram, files => files
            ? new ChannelCapabilities(ChannelFeatures.SingleThread | ChannelFeatures.Attachments, maximumAttachments: 1, maximumBodyLength: 4000, maximumCaptionLength: EnvelopeFlowAttachments.MaximumCaptionLength)
            : new ChannelCapabilities(ChannelFeatures.SingleThread, maximumBodyLength: 4000));

    /// <summary>
    /// Registers the Apple Messages for Business channel (one thread per customer) over a keyed chat transport such as
    /// <see cref="EnvelopeFlowProviderNames.AppleMessagesBird"/>. Apple requires a messaging service provider.
    /// </summary>
    public static TicketFlowBuilder AddEnvelopeFlowAppleMessagesChannel(this TicketFlowBuilder builder) =>
        Messenger(builder, EnvelopeFlowChannelKinds.AppleMessages, files => files
            ? new ChannelCapabilities(ChannelFeatures.SingleThread | ChannelFeatures.DeliveryReceipts | ChannelFeatures.Attachments, maximumAttachments: 10, maximumBodyLength: 4000)
            : new ChannelCapabilities(ChannelFeatures.SingleThread | ChannelFeatures.DeliveryReceipts, maximumBodyLength: 4000));

    /// <summary>
    /// Registers any other messenger over keyed chat transports. Also map its provider name and identity namespace in
    /// <see cref="EnvelopeFlowIntegrationOptions.ProviderKinds"/> and <see cref="EnvelopeFlowIntegrationOptions.ExternalUserKinds"/>.
    /// Capabilities with <see cref="ChannelFeatures.Attachments"/> need a registered <see cref="IChannelAttachmentSource"/>.
    /// </summary>
    public static TicketFlowBuilder AddEnvelopeFlowMessengerChannel(this TicketFlowBuilder builder, Workspaces.ChannelKind kind, ChannelCapabilities capabilities) => Messenger(builder, kind, _ => capabilities);

    private static TicketFlowBuilder Messenger(TicketFlowBuilder builder, Workspaces.ChannelKind kind, Func<bool, ChannelCapabilities> capabilities) => Channel(builder, kind, provider =>
    {
        var attachments = provider.GetService<IChannelAttachmentSource>();
        return new EnvelopeFlowChatChannel(new EnvelopeFlowTransportSelector<IChatTransport>(provider, kind, allowUnkeyed: false).SelectAsync, kind, capabilities(attachments is not null),
            provider.GetRequiredService<IOptions<EnvelopeFlowIntegrationOptions>>().Value.ExternalUserKinds.TryGetValue(kind, out var identityNamespace) ? identityNamespace : null, attachments);
    });

    /// <summary>Registers the Slack channel (kind <c>slack</c>, threaded) over the host's <see cref="IChatTransport"/>.</summary>
    public static TicketFlowBuilder AddEnvelopeFlowSlackChannel(this TicketFlowBuilder builder) => Channel(builder, EnvelopeFlowChannelKinds.Slack, provider =>
        new EnvelopeFlowChatChannel(provider.GetRequiredService<IChatTransport>(), EnvelopeFlowChannelKinds.Slack, threaded: true, EnvelopeFlowIdentityNamespaces.Slack));

    /// <summary>Registers one channel per kind: repeated calls are no-ops (TryAdd semantics), so the registry never sees duplicates.</summary>
    private static TicketFlowBuilder Channel(TicketFlowBuilder builder, Workspaces.ChannelKind kind, Func<IServiceProvider, ITicketChannel> factory)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var services = builder.Services;
        services.AddOptions<EnvelopeFlowIntegrationOptions>();
        if (services.Any(descriptor => descriptor.ServiceType == typeof(EnvelopeFlowChannelRegistration) && descriptor.ImplementationInstance is EnvelopeFlowChannelRegistration registered
            && registered.Kind == kind))
            return builder;
        services.AddSingleton(new EnvelopeFlowChannelRegistration(kind));
        services.AddSingleton(factory);
        return builder;
    }

    private sealed record EnvelopeFlowChannelRegistration(Workspaces.ChannelKind Kind);
}
