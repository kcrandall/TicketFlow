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
2. On the branch, set the EnvelopeFlow versions in `Directory.Packages.props` to that release, run the tests and merge.
