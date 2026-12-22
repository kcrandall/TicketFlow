# T05 — Split a conversation

Epic: [E18 — Single-thread channels](../PLAN.md)

Status: **Completed**

## Goal

Let an agent start a separate conversation on the same thread when the customer raises a second issue.

## Dependencies

E18 T03 and T04.

## Acceptance criteria

- A split starts an open conversation with the same inbox, contact and thread. Channel state is copied so replies reach the customer and
  the reply window keeps its original end time.
- It requires `conversation:create` for the new conversation and `conversation:reply` on the source.
- New messages go to the split conversation while it is active. If it is resolved while the source is still active, they return to the
  source.
- Both timelines record the link. Changed in review: a reader of one timeline sees the other conversation's identifier, but needs access to
  open it.
- Retrying a split with the same request id returns the first result. Splits on channels without `SingleThread` are refused.
- The console and HTTP API offer the action and state that new messages will go to the new conversation.

## Verification

- `dotnet test tests/Channels/TicketFlow.Channels.Tests -c Release`
- `dotnet test tests/Channels/TicketFlow.Channels.Stores.Postgres.Tests -c Release`
- `dotnet test tests/Hosting/TicketFlow.Hosting.AspNetCore.Tests -c Release`
- `dotnet test tests/UI/TicketFlow.UI.Blazor.Tests -c Release`

## Risks and boundaries

T03 refuses replies only from a resolved or closed source while the split is active. Replying from an open source brings the thread back to
it. Existing messages are not moved.

## Results

`IConversationSplitService`, `POST /conversations/{id}/split` and a console action. The built-in Agent role lacks `conversation:create`, so
agents need a custom role to split. Timeline links also need `conversation:manage`; without it the split works but is not linked.
