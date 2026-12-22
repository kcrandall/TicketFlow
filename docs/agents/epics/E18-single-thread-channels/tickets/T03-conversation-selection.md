# T03 — Conversation selection and concurrency

Epic: [E18 — Single-thread channels](../PLAN.md)

Status: **Completed**

## Goal

Apply the selection order in the epic plan to inbound messages on single-thread channels, and ensure simultaneous messages start only one
conversation.

## Dependencies

E18 T01 and T02.

## Acceptance criteria

- Flag on: a resolved conversation reopens at any age. Flag off: it reopens before the grace period ends and a new conversation starts at
  or after the end. A grace period of 0 always starts a new one.
- An active conversation wins over a newer resolved one. Without a quote, the active conversation where an agent
  spoke last wins.
- A quoted message cannot reopen an expired conversation or reach another contact, inbox or scope. The existing `FindByThreadAsync`
  fallback follows the same rules.
- The grace period uses the server clock, so a provider timestamp cannot extend it.
- Two different messages arriving together on a thread with nothing to reopen produce one conversation containing both, across nodes.
  The store contract defines the fence; a process-local lock is not sufficient.
- Redelivery returns the original message and conversation, even after the grace period or a newer conversation.
- A new conversation gets its own routing, first-response SLA, survey eligibility and created event. The previous one is unchanged.
- Replying from an older conversation while a newer active one exists is refused by `IChannelReplyService` with a distinct result. It
  names the newer conversation only if the actor may read it.
- Email, Slack, live chat and API channel regression tests pass unchanged.
- `docs/channels.md`, `docs/conversations.md` and `docs/envelopeflow-integration.md` describe the behavior.

## Verification

- `dotnet test tests/Channels/TicketFlow.Channels.Tests -c Release`
- `dotnet test tests/Channels/TicketFlow.Channels.Stores.Postgres.Tests -c Release`
- `dotnet test tests/Conversations/TicketFlow.Conversations.Stores.Postgres.Tests -c Release` (concurrent start)
- `dotnet test tests/Integrations/TicketFlow.Integrations.EnvelopeFlow.Tests -c Release`

## Risks and boundaries

A new `ChannelReplyResult` case breaks exhaustive switches in consumers; list it in the release notes. The fence must not serialize
unrelated threads.

## Results

`InboxSingleThreadPolicy`, `ConversationThreadFence` (an advisory lock in PostgreSQL) and `ConversationSuperseded`. Resolved time counts from
the later of resolution and the last agent message.
