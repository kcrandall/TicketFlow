# T02 — Resolved time on conversations

Epic: [E18 — Single-thread channels](../PLAN.md)

Status: **Completed**

## Goal

Record when a conversation was last resolved, so the grace period does not depend on last activity, which later notes can move.

## Dependencies

E5.

## Acceptance criteria

- `Conversation.ResolvedAt` is set on the change to Resolved and cleared when the conversation becomes active. Closing a resolved
  conversation keeps it.
- Every status path sets it: agent, automation, live chat and incoming-message reopen.
- A new Conversations PostgreSQL migration adds the column. Changed in review: no backfill, because updating every resolved row in the
  migration could block a large table past its time limit. Earlier resolved rows stay empty and use their last activity.
- Store contract tests cover both stores, including the revision fence.

## Verification

- `dotnet test tests/Conversations/TicketFlow.Conversations.Tests -c Release`
- `dotnet test tests/Conversations/TicketFlow.Conversations.Stores.Postgres.Tests -c Release`

## Risks and boundaries

The migration builds one index on the conversations table, which blocks writes to it meanwhile. Workers of the previous version may leave
a stale time on a conversation they reopen; it is ignored on read and cleared by the next write.

## Results

Conversations migration 5 adds the column without a backfill. Tests: `UpgradeToleratesRowsWrittenByThePreviousVersion`, `GraceBoundaries`.
