# T09 — Send files

Epic: [E18 — Single-thread channels](../PLAN.md)

Status: **Completed**

## Goal

Send attachments with replies. TicketFlow keeps references; the application keeps the files.

## Acceptance criteria

- `IChannelAttachmentSource` supplies content or a short-lived link and must check scope and conversation. Channels offer attachments only
  when it is registered.
- Email sends content within a total limit. SMS sends HTTPS links when the transport supports media.
- Attachment count and text length limits are refused before the reply is recorded.
- The console offers a file picker when `IReplyAttachmentStore` is registered, and stores nothing for a reply that fails the
  checks (`IChannelReplyService.CheckReplyAsync`): permission, revision, window, file count and text length.

## Verification

- `dotnet test tests/Channels/TicketFlow.Channels.Tests -c Release`
- `dotnet test tests/Integrations/TicketFlow.Integrations.EnvelopeFlow.Tests -c Release`
- `dotnet test tests/UI/TicketFlow.UI.Blazor.Tests -c Release`

## Risks and boundaries

Scanning, retention and cleanup of uploaded files belong to the application. WhatsApp, Telegram and Apple Messages files are T10.
