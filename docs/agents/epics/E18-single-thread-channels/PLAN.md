# E18 — Single-thread channels

Status: **In progress**: T10 waits for an EnvelopeFlow release

WhatsApp, SMS and Apple Messages for Business give each customer one endless thread. Support work still needs separate conversations
with their own status, SLA, assignee and survey. This epic lets an inbox choose how that thread is divided, and lets agents read it
as one history. User documentation: [single-thread-channels.md](../../../single-thread-channels.md).

## Behavior before this epic

- `InboundChannelPipeline` appends to the newest conversation on the thread that is not closed. Resolved conversations always reopen,
  however old; closed ones never do.
- An agent who only resolves therefore keeps one conversation per customer forever: first-response SLA does not restart, and a survey
  is scheduled once per conversation.
- `Conversation` does not record when it was resolved.
- Two first messages arriving together can each start a conversation; the pipeline has no per-thread fence.

## Design

**Channel capability.** `ChannelFeatures.SingleThread` marks channels where the customer cannot open a second thread. SMS, WhatsApp, Telegram and
Apple Messages declare it. Email, Slack, Teams, live chat and the API channel do not, and their behavior does not change.

**Inbox flag.** `Inbox.LockToSingleConversation` (bool) works like Chatwoot's `lock_to_single_conversation`, and applies only to
single-thread channels:

| Flag | Customer writes after resolve |
| --- | --- |
| On | The resolved conversation reopens, whatever its age (today's behavior) |
| Off | A new conversation starts on the same thread |

- `Inbox.ResolvedGracePeriod` is an optional addition for the off mode: a reply within it (for example "thanks!") reopens the resolved
  conversation instead. It is 0 to 30 days, default 0 (plain flag behavior), and ignored while the flag is on.
- `InboxThreadSettings.CarryOver` copies the assignee, team, labels or priority to a new conversation. `ISingleThreadPolicy` replaces the
  whole rule, and `ChannelsOptions.SingleThreadKinds` applies it to other channels.
- Existing inboxes and the constructor default keep the flag **on**, so upgrading changes nothing. The console preselects **off** when
  creating an inbox on a single-thread channel.
- Closed stays final in both modes: the next message starts a new conversation.

**Selection order** on a single-thread channel, always limited to the same scope, inbox and contact:

1. A quoted message's conversation, if it is active (open, pending or snoozed) or eligible to reopen.
2. The active conversation where an agent spoke last (creation counts as speaking).
3. The most recently resolved conversation, if eligible to reopen.
4. A new conversation.

"Eligible to reopen" means resolved and either the flag is on, or the grace period is above 0 and now is before the later of resolved
time and last outgoing message plus that period. Counting the last outgoing message keeps the answer to an agent's follow-up in the
conversation that asked.

**Older conversations stay resolved.** Starting a new one does not close or edit the previous one, so no extra permission, survey or
reporting event is produced.

## Boundaries

- The setting belongs to Workspaces, the capability to Channels.Abstractions, and the decision to the inbound pipeline.
- Thread ids and addresses remain correlation evidence, never authentication.
- History across conversations goes through Access queries. Conversations the agent cannot read are not shown or counted.
- Provider transports belong in EnvelopeFlow (its epic E64). WhatsApp connects directly to Meta, or through Twilio or Bird; Telegram and
  Apple Messages (through Bird) use the chat contract. Apple requires a messaging service provider, so there is no direct connection.
- The flag's behavior and name follow Chatwoot at the user's request. No Chatwoot code or schema is copied.
- Existing migrations are not edited; new ones are appended.

Not included: automatic topic detection, moving existing messages between conversations, and automatically closing resolved conversations.

## Completion gate

Public APIs implement the outcome with focused tests (in-memory and PostgreSQL), Release builds of the touched projects and the
solution, and parallel post-ticket reviews. T06 can be deferred without blocking T01–T05.

## Execution order

| Ticket | Status | Dependencies |
| --- | --- | --- |
| [T01 — Single-thread capability and inbox flag](tickets/T01-capability-and-inbox-flag.md) | Completed | E3, E6 |
| [T02 — Resolved time on conversations](tickets/T02-resolved-time.md) | Completed | E5 |
| [T03 — Conversation selection and concurrency](tickets/T03-conversation-selection.md) | Completed | E18 T01, T02 |
| [T04 — Console settings and continuous history](tickets/T04-console-and-history.md) | Completed | E18 T01, T03, E11 |
| [T05 — Split a conversation](tickets/T05-split-conversation.md) | Completed | E18 T03, T04 |
| [T06 — Apple Messages for Business readiness](tickets/T06-apple-messages-readiness.md) | Completed | E18 T03; an EnvelopeFlow Apple provider for the adapter |
| [T07 — Agents can split](tickets/T07-agents-can-split.md) | Completed | E18 T05, E2 |
| [T08 — Hidden numbers, groups and entry hints](tickets/T08-hidden-numbers-groups-and-entry-hints.md) | Completed | E18 T03, T06 |
| [T09 — Send files](tickets/T09-send-files.md) | Completed | E6, E11 |
| [T10 — Pass on the new EnvelopeFlow fields](tickets/T10-new-envelopeflow-fields.md) | Implemented on branch `envelopeflow-next`; needs a published EnvelopeFlow | E18 T08, T09; EnvelopeFlow E64 T04 |

## Verification record

2026-12-22, Release, PostgreSQL 18.1:

- `dotnet build TicketFlow.slnx -c Release`: no warnings or errors.
- Every test project passes, including the PostgreSQL suites. `SingleThreadScenarios` runs against both the in-memory and PostgreSQL stores.
- Four parallel reviews (security, correctness, tests, performance and API). Fixed: quotes of agent messages now find their conversation;
  the HTTP API, console and MCP tools use the channel reply rules; rows written by old workers during a rolling upgrade stay readable; the
  migration no longer rewrites rows; list cursors do not reveal a masked number; a known but unregistered provider stops the message
  instead of using another transport; redelivery does not reopen a reply window; inbox updates need only `inbox:manage`.
- Not tested against live WhatsApp, Twilio, Bird, Telegram or Apple services. The new EnvelopeFlow packages are not published.

T07–T09, 2026-12-22, Release, PostgreSQL 18.1:

- `dotnet build TicketFlow.slnx -c Release`: no warnings or errors. All 57 test projects pass.
- Two parallel reviews (security and correctness; tests, performance and API). Fixed: a blocked customer could return by hiding their
  number; starting a conversation let agents write as the customer; an unproven match could prove another address; two phone numbers
  could share a thread; the console stored files for replies that were then refused; missing tests.

Review round over the whole epic, 2026-12-23, Release, PostgreSQL 18.1:

- `dotnet build TicketFlow.slnx -c Release`: no warnings or errors. All 57 test projects pass; one WalFlow test is skipped because it needs
  logical replication.
- Eight parallel reviews of the epic and the EnvelopeFlow providers, then five of the fixes. Fixed: the new owner of a phone number was
  treated as the previous one; answers missed the conversation an agent had started; a private message could enter a group conversation of
  a merged contact; automation and survey messages skipped the channel's reply rules; a split failed when its team was deleted; of several
  resolved conversations the wrong one could reopen; split links named conversations the reader may not see; retries ignored the
  provider's failure code.

T10 on branch `envelopeflow-next`, 2026-12-23, against packages built locally from EnvelopeFlow `1125f32`:

- `dotnet build TicketFlow.slnx -c Release`: no warnings or errors. All 57 test projects and the release script tests pass.
- Three parallel reviews. Fixed: a number's new owner who first wrote in a group was merged with the previous one; receipts of Bird group
  replies were lost; text with a file Twilio cannot caption failed without a reason; packing accepted a local EnvelopeFlow version.
