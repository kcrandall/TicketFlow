# T10 — Pass on the new EnvelopeFlow fields

Epic: [E18 — Single-thread channels](../PLAN.md)

Status: **Blocked** on a published EnvelopeFlow release that contains its E64 T04. Implemented on branch `envelopeflow-next`.

## Goal

Connect T08 and T09 to WhatsApp, Telegram and Apple Messages.

## Acceptance criteria

- `FromUserId`, `FromName`, `GroupId` and `EntryPoint` on inbound events reach the pipeline.
- WhatsApp sends one file per reply as a link; Telegram one; Apple Messages up to ten.

## Release steps

1. Publish EnvelopeFlow.
2. On this branch, set `EnvelopeFlowVersion` in `Directory.Packages.props` to that release. The branch does not build with 0.1.0-alpha.8.1.
3. Run the tests, set this ticket and the epic to Completed, and merge.

## Verification

- Pack EnvelopeFlow's abstraction packages to a folder, then set the environment variables `EnvelopeFlowVersion` and
  `RestoreAdditionalProjectSources` to that version and folder.
- `dotnet build TicketFlow.slnx -c Release`
- `dotnet test tests/Integrations/TicketFlow.Integrations.EnvelopeFlow.Tests -c Release`

## Results

Implemented and verified against packages built from EnvelopeFlow `156a7d9`. Not tested against live providers.
