# T08 — Hidden numbers, groups and entry hints

Epic: [E18 — Single-thread channels](../PLAN.md)

Status: **Completed**

## Goal

Support WhatsApp customers without a visible number, WhatsApp groups, and Apple's intent and group values in the channel contracts.

## Acceptance criteria

- A message can carry several identities of its sender. They find one contact, are added to it, and the thread continues when the
  customer's number disappears or appears. Two phone numbers remain two threads.
- Ambiguous further identities, or a worker without `contact:update`, never cost the message.
- A block covers every address of the customer. Only verified matches add addresses.
- A group is the conversation's contact and receives the replies; members are message authors. A blocked member is dropped alone.
- Intent and group become attributes of new conversations, only where the workspace defined them as text.
- Channels can tell external-user namespaces apart, so an identifier is never sent to another messenger.
- The EnvelopeFlow adapter accepts and answers WhatsApp user identifiers with the published packages.

## Verification

- `dotnet test tests/Channels/TicketFlow.Channels.Tests -c Release`
- `dotnet test tests/Channels/TicketFlow.Channels.Stores.Postgres.Tests -c Release`
- `dotnet test tests/Integrations/TicketFlow.Integrations.EnvelopeFlow.Tests -c Release`

## Results

`InboundChannelMessage.AlternateSenders`, `Group`, `EntryPoint` and `ThreadFollowsContact`; `ITicketChannel.DeliversTo`;
`ChannelsOptions.EntryIntentAttribute` and `EntryGroupAttribute`; `IncomingMessageDraft.Author`. No migration is needed.
