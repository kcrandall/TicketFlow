# T06 — Apple Messages for Business readiness

Epic: [E18 — Single-thread channels](../PLAN.md)

Status: **Completed**, except routing hints

## Goal

Prepare the channel contracts for Apple Messages for Business, then add a thin adapter once EnvelopeFlow publishes a provider.

## Dependencies

E18 T03. The adapter also needs a published EnvelopeFlow Apple provider; the provider-neutral work does not.

## Acceptance criteria

- Before design, confirm these assumptions against current Apple documentation and record the sources here: customer ids are opaque and
  specific to the business, the customer must write first, the customer can end the chat, and entry points can pass intent and group.
- Provider-neutral: an inbound "customer left" signal blocks replies with a distinct result until the customer writes again. It is
  idempotent, and an out-of-order older signal cannot block a newer message.
- Provider-neutral: bounded intent and group values are available to routing and automation as untrusted hints.
- Adapter: customer ids map to `ContactIdentityKind.ExternalUser` with an Apple namespace, preserving case. They are never matched to a
  phone number or email without separate verified linking.
- Adapter: the channel declares `SingleThread` and passes the T03 tests.

## Verification

- `dotnet test tests/Channels/TicketFlow.Channels.Tests -c Release`
- `dotnet test tests/Channels/TicketFlow.Channels.Stores.Postgres.Tests -c Release`
- `dotnet test tests/Integrations/TicketFlow.Integrations.EnvelopeFlow.Tests -c Release`

## Risks and boundaries

Signature checks, media and provider credentials stay in EnvelopeFlow.

## Results

`ChannelDeparture`, `ChannelCustomerLeft`, the `apple-messages` channel and its Bird provider. Confirmed: Apple requires a messaging service
provider, customer identifiers are opaque and only the customer can open a conversation. Source: Bird's published API description.
Not done: intent and group values for routing and automation. The published EnvelopeFlow event has no field for them.
