# TicketFlow.Integrations.EnvelopeFlow

EnvelopeFlow adapter for TicketFlow channels. References only EnvelopeFlow abstraction packages (pinned central version
`EnvelopeFlowVersion`); hosts add the EnvelopeFlow provider packages and webhook routes they need.

- `EnvelopeFlowInboundEventHandler` (`IInboundEventHandler`): maps verified `InboundEvent` messages to `InboundChannelMessage`
  (email In-Reply-To, SMS/WhatsApp/Telegram/Apple Messages sender threads, Slack channel + thread root), delivery receipts to delivery
  reports, and customers leaving a messenger to departures; other feedback is ignored. Endpoints are found by `{provider}:{account}[:{local}]` addresses within the event's scope partition.
- Channels: `EnvelopeFlowEmailChannel` (In-Reply-To/References, `Re:` subject, submission context), `EnvelopeFlowSmsChannel`,
  `EnvelopeFlowWhatsAppChannel` (24-hour window, templates, optional quoted reply) and `EnvelopeFlowChatChannel` (Slack thread ts;
  Teams unthreaded). WhatsApp/chat destinations use `EnvelopeFlowDestinations`; host binding delegates call
  `EnvelopeFlowDestinationContextResolver` for the recipient and `LastCustomerMessageAtUtc`.
- WhatsApp, Telegram and Apple Messages run over interchangeable providers (`AddEnvelopeFlowWhatsAppProvider`,
  `AddEnvelopeFlowChatProvider`), chosen per inbox by the endpoint address or an `IEnvelopeFlowProviderDirectory`.
- Email, SMS, WhatsApp, Telegram and Apple Messages send attachments when the host registers an `IChannelAttachmentSource` singleton;
  Slack and Teams do not.
- Depends only on `TicketFlow.Channels.Abstractions`; workers resolve their principal through `IChannelWorkerPrincipalResolver`.
- Survey invitations over EnvelopeFlow live in `TicketFlow.Integrations.EnvelopeFlow.Surveys`.

```csharp
services.AddSingleton<IEmailTransport>(smtpTransport);
services.AddSingleton<IEnvelopeFlowSenderDirectory, MySenders>();
services.AddTicketFlow()
    .AddChannels(options => options.WorkerPrincipal = scope => new ApiClientPrincipal(scope, new ApiClientId("channels")))
    .AddEnvelopeFlowIntegration()
    .AddEnvelopeFlowEmailChannel();
```
