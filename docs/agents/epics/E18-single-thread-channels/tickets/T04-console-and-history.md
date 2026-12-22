# T04 — Console settings and continuous history

Epic: [E18 — Single-thread channels](../PLAN.md)

Status: **Completed**

## Goal

Let administrators set the flag in the console, and let agents read all conversations on a thread as one scroll.

## Dependencies

E18 T01 and T03, E11.

## Acceptance criteria

- Inbox forms offer the choice and the grace period. New inboxes on single-thread channels start with the lock off; existing inboxes show
  their stored value.
- The conversation page loads earlier conversations from the same inbox, contact and thread on demand, separated by dividers with
  resolved date and labels. Older entries are read-only.
- A paged history query applies Access filters in the store and masks fields per conversation. Unreadable conversations produce no
  divider, count or gap marker.
- Internal notes in older conversations follow the same rules as in their own timeline.
- When a newer active conversation exists, the composer is replaced by a link to it, if the agent may read it.
- The HTTP API exposes the same history query. `docs/ui-blazor.md` is updated.

## Verification

- `dotnet test tests/UI/TicketFlow.UI.Blazor.Tests -c Release`
- `dotnet test tests/Hosting/TicketFlow.Hosting.AspNetCore.Tests -c Release`
- `dotnet test tests/Conversations/TicketFlow.Conversations.Stores.Postgres.Tests -c Release` (query plan and Access filter)

## Risks and boundaries

Contact merges can bring in another number; match the thread as well as the contact so unrelated histories are not joined.

## Results

The setting is shown for every inbox with a note on where it applies, because the form does not know the chosen channel before it is
submitted. "Channel default" turns the lock off for messaging channels. Up to 10 earlier conversations of 100 events each are shown.
HTTP: `GET /conversations/{id}/thread` and `/reply-window`.
