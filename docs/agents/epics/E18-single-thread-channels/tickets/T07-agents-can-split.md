# T07 — Agents can split

Epic: [E18 — Single-thread channels](../PLAN.md)

Status: **Completed**

## Goal

Let the built-in Agent role split a conversation without a custom role.

## Acceptance criteria

- `conversation:create` is an Access built-in permission held by Agent, and so by Supervisor, Admin and Owner. LightAgent and Viewer lack it.
- A principal with only read and reply still cannot split.
- Starting with an initial customer message also needs `conversation:ingest`, so agents cannot write as the customer.

## Verification

- `dotnet test tests/Access/TicketFlow.Access.Tests -c Release`
- `dotnet test tests/Conversations/TicketFlow.Conversations.Tests -c Release`
- `dotnet test tests/Channels/TicketFlow.Channels.Tests -c Release`
- `dotnet test tests/Hosting/TicketFlow.Hosting.AspNetCore.Tests -c Release`
- `dotnet test tests/Mcp/TicketFlow.Mcp.Tests -c Release`

## Results

Agents can now also start conversations through the HTTP API and MCP (`conversations_start`), because it is the same permission.
