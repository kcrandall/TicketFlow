# WhatsApp, Telegram, Apple Messages and SMS

These channels give each customer one endless thread. TicketFlow divides that thread into conversations, so each issue has its own
status, SLA, assignee and survey, while agents can still read the thread as one history.

## Inbox settings

`Inbox.Threading` (`InboxThreadSettings`) has three settings. They have no effect on email, Slack, Teams, live chat or the API channel.

| Setting | Effect | Default |
| --- | --- | --- |
| `LockToSingleConversation` | On: a customer who writes after resolution reopens the resolved conversation, whatever its age. Off: a new conversation starts. | On in the API and for existing inboxes; off for messaging inboxes created in the console |
| `ResolvedGracePeriod` | With the lock off, a message this soon after resolution (for example "thanks!") still reopens it. 0–30 days. Counted from the later of resolution and the last agent message. | 0 |
| `CarryOver` | Copies the assignee, team, labels or priority of the previous conversation to the new one. | None |

A message goes to the first match, always within the same inbox and contact:

1. The conversation of the message the customer quoted, if it is active or may be reopened.
2. The active conversation an agent last wrote in or started.
3. The last resolved conversation, if it may be reopened.
4. A new conversation.

Closed conversations never reopen. Messages arriving at the same time start only one conversation, also across servers. A carried
team or assignee that is no longer valid is dropped instead of refusing the message.

Agents can also:

- **Read earlier conversations** on the thread. Conversations they may not read are left out without a trace.
- **Split** a new topic into its own conversation. This needs `conversation:reply` on the source and `conversation:create`. The built-in
  Agent role does not include `conversation:create`, so grant it through a custom role. The customer's next message goes to the new
  conversation, until an agent replies from the old one.
- **Not reply from a finished conversation** when the thread continued in a newer one. The console links to the newer one.

When a customer blocks the bot or closes the chat, replies are refused (`customer-left`) until they write again.

### Your own rules

- Register an `ISingleThreadPolicy` before `AddChannels` to decide from business hours, message content or another system.
- `ChannelsOptions.SingleThreadKinds` applies the settings to other channel kinds, such as a messenger behind the API channel.
- `AddEnvelopeFlowMessengerChannel(kind, capabilities)`, with `ProviderKinds` and `ExternalUserKinds`, adds another messenger.

Refused replies return 409 with `reply-window-closed`, `customer-left` or `conversation-superseded` (plus `currentConversationId` when the
caller may read it).

HTTP: `lockToSingleConversation`, `resolvedGraceSeconds` and `carryOver` on inboxes; `GET /conversations/{id}/thread`,
`GET /conversations/{id}/reply-window` and `POST /conversations/{id}/split`.

## Providers

| Channel | Provider name | EnvelopeFlow package | Endpoint address |
| --- | --- | --- | --- |
| WhatsApp, direct | `whatsapp-meta` | `EnvelopeFlow.Providers.WhatsApp.Meta` | `whatsapp-meta:{business account id}:{phone number id}` |
| WhatsApp | `whatsapp-twilio` | `EnvelopeFlow.Providers.WhatsApp.Twilio` | `whatsapp-twilio:{account sid}:{+number}` |
| WhatsApp | `whatsapp-bird` | `EnvelopeFlow.Providers.WhatsApp.Bird` | `whatsapp-bird:{workspace id}:{+number}` |
| Telegram | `telegram` | `EnvelopeFlow.Providers.Chat.Telegram` | `telegram:{bot number}` |
| Apple Messages | `apple-messages-bird` | `EnvelopeFlow.Providers.Chat.AppleMessages.Bird` | `apple-messages-bird:{workspace id}:{abz_ id}` |

> The Twilio, Bird and Telegram packages and `MetaWhatsAppWebhook` are in the EnvelopeFlow repository but not yet published to NuGet.
> The adapter itself needs only the published abstractions.

The provider in an inbox's endpoint address chooses the transport, so different inboxes can use different providers. To switch, change
the address: contacts and conversations stay, because every WhatsApp provider reports the same phone number. To choose another way,
register an `IEnvelopeFlowProviderDirectory`. A missing provider fails with `provider-missing`; TicketFlow never sends through
another account instead.

Apple only connects businesses through an approved messaging service provider, so there is no direct Apple connection.

## WhatsApp directly from Meta

No messaging partner is needed. You need a Meta app with the WhatsApp product, a WhatsApp Business account and number, a system user
access token and the app secret.

```csharp
services.AddSingleton<IWhatsAppBindings, WhatsAppBindings>();   // yours, see below
services.AddTicketFlow()
    // … access, workspaces, contacts, conversations and their stores
    .AddChannels(options => options.WorkerPrincipal = scope => new ApiClientPrincipal(scope, new ApiClientId("channels")))
    .AddPostgresChannelStores(dataSource)
    .AddEnvelopeFlowIntegration()
    .AddEnvelopeFlowWhatsAppChannel()
    .AddEnvelopeFlowWhatsAppProvider(EnvelopeFlowProviderNames.WhatsAppMeta, provider => new MetaWhatsAppTransport(
        new MetaWhatsAppOptions("v25.0"), provider.GetRequiredService<IWhatsAppBindings>().ResolveAsync));
```

The binding is resolved for every message, so tokens can rotate and are never stored by TicketFlow:

```csharp
public async Task<MetaWhatsAppBinding?> ResolveAsync(WhatsAppDestination destination, CancellationToken cancellationToken)
{
    await using var services = scopes.CreateAsyncScope();
    var context = await services.ServiceProvider.GetRequiredService<EnvelopeFlowDestinationContextResolver>()
        .ResolveAsync(destination.Owner, destination.DestinationId, cancellationToken);
    if (context is null)
        return null;
    var number = await FindNumberAsync(context.Scope, context.ConfigurationId, cancellationToken);   // your secrets store
    return new MetaWhatsAppBinding(destination, number.BusinessAccountId, number.PhoneNumberId, context.Recipient.Value,
        number.AccessToken, Consented: true, context.LastIncomingAt, number.ApprovedTemplates);
}
```

`Consented` is your statement that the customer agreed to be contacted; replying to someone who wrote to you is the usual case.

1. Add the webhook endpoints from the `EnvelopeFlow.Providers.WhatsApp.Meta` README, and subscribe the app to the `messages` field.
2. Create a WhatsApp inbox, then bind an endpoint with the address in the table above.
3. Run the conversation outbox dispatcher so replies are sent.

Free-text replies work for 24 hours after the customer's last message, counted across the whole thread. After that, send an approved
template.

## Limits

- Set `WhatsAppMaximumBodyLength` to 1600 if any WhatsApp inbox uses Twilio.
- Outgoing attachments are not sent. Incoming media appears as an attachment reference when the provider gives one, otherwise as
  `[Attachment]` (`MediaPlaceholder`).
- WhatsApp groups and customers who hide their phone number are not supported.
- Twilio sends no message time, so receive time is used.
- Apple's intent and group values are not available to routing yet.

## Upgrading

Run the Workspaces (5), Conversations (5) and Channels (6) migrations before starting new workers. Existing inboxes behave as before.
`ChannelReplyResult` gained `ChannelCustomerLeft` and `ConversationSuperseded`, and `ReplyWindowResult` gained `ChannelCustomerLeft`,
so exhaustive switches need the new cases. Custom conversation and channel stores and `IInboxService` implementations need the new members. `POST /conversations/{id}/replies` now
refuses with 409 what earlier versions accepted and failed later.
Conversations resolved before the upgrade have no `ResolvedAt`; their last activity is used.
