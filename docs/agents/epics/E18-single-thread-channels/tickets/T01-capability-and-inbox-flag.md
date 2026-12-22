# T01 — Single-thread capability and inbox flag

Epic: [E18 — Single-thread channels](../PLAN.md)

Status: **Completed**

## Goal

Add `ChannelFeatures.SingleThread`, `Inbox.LockToSingleConversation` and `Inbox.ResolvedGracePeriod`, and carry the settings through storage
and the HTTP API. This ticket stores the choice; T03 acts on it.

## Dependencies

E3, E6.

## Acceptance criteria

- The EnvelopeFlow SMS and WhatsApp channels declare `SingleThread`; other built-in channels do not. `SingleThread` and `Threading`
  cannot be combined.
- The flag defaults to on and the grace period to 0; periods outside 0–30 days are rejected.
- A new Workspaces PostgreSQL migration gives existing rows the flag on. In-memory and PostgreSQL stores round-trip both values.
- Inbox HTTP requests and responses include both. An update that omits them keeps the stored values, so older clients cannot reset them.
- The read-only MCP inbox tools return both values.

## Verification

- `dotnet test tests/Workspaces/TicketFlow.Workspaces.Tests -c Release`
- `dotnet test tests/Workspaces/TicketFlow.Workspaces.Stores.Postgres.Tests -c Release`
- `dotnet test tests/Channels/TicketFlow.Channels.Tests -c Release`
- `dotnet test tests/Hosting/TicketFlow.Hosting.AspNetCore.Tests -c Release`
- `dotnet test tests/Mcp/TicketFlow.Mcp.Tests -c Release`

## Risks and boundaries

Workspaces cannot see channel capabilities, so the flag is accepted on any inbox and documented as having no effect elsewhere.

## Results

Implemented as `Inbox.Threading` (`InboxThreadSettings`), with carry-over added. Workspaces migration 5.
