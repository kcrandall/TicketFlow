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
2. Unset the environment variables `EnvelopeFlowVersion` and `RestoreAdditionalProjectSources`; `scripts/pack.sh` refuses to run with them.
3. On this branch, set `EnvelopeFlowVersion` in `Directory.Packages.props` to that release. The branch does not build with 0.1.0-alpha.8.1.
4. Restore from nuget.org and run the tests.
5. Name the version in `docs/single-thread-channels.md` and `docs/envelopeflow-integration.md`, and remove their notes about unpublished packages.
6. Set this ticket and the epic to Completed, and merge.

## Verification

- Pack EnvelopeFlow's abstraction packages to a folder, then set the environment variables `EnvelopeFlowVersion` and
  `RestoreAdditionalProjectSources` to that version and folder.
- `dotnet build TicketFlow.slnx -c Release`
- `dotnet test tests/Integrations/TicketFlow.Integrations.EnvelopeFlow.Tests -c Release`

## Results

Implemented and verified against packages built from EnvelopeFlow `1125f32`. Not tested against live providers.

The review round of 2026-12-23 added: receipts of Bird group replies, which name no sender, reach the reply; Bird quotes are sent; packing
refuses a local EnvelopeFlow version.
