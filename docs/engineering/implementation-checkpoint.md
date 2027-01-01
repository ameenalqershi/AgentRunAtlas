# Implementation checkpoint

## Current state, 2027-01-01

Branch `claude/project-thread-xnntx6`, pull request [#78](https://github.com/ameenalqershi/AgentRunAtlas/pull/78). It contains the commits of the stacked pull requests #1 and #65 to #77 and continues them. The results for its exact revision are in the checks of that pull request.

| Milestone | Implemented | Open before its gate can close |
|---|---|---|
| v0.1 | Sources, stores, host, API, command line, sessions view | Independent review; use with real logs on each platform |
| v0.2 | Plans, map, files, Git, hooks, pi, panel, retention | RES-01 and RES-02 need the reference repository, which was outside the authorized scope. pi and Herdr were tested with stand-ins |
| v0.3 | Nodes, hub, fleet health | Separate machines and long outages |
| v0.4 | Conflicts, C# changes, timing, evidence, GitHub evidence | Semantic analysis covers C# only and works by name |
| v0.5 | MCP, GitHub, desktop window, installable web application | A window on Windows and macOS, real phones, other MCP clients. No native mobile application, see [ADR-003](../adr/003-desktop-mobile-alerts.md) |
| v0.6 | Tasks, leases, handoffs, approvals, two actions | Use by several real agents |
| v1.0 | Packages, checksums, component lists, operations guide | Signing, upgrade between two releases, external security review, every gate above |

The author of this work also tested it. That is not independent review, so no task is marked as accepted and no release exists.

**Next safe action:** an independent reviewer reads the threat model and the pull request, and tries the candidate packages on their own computer. After the merge, the owner decides about the older pull requests, which the merge makes redundant.

---

The sections below are the history of earlier increments and describe the state at their time.

## MON-01 checkpoint

PR [#76](https://github.com/ameenalqershi/AgentRunAtlas/pull/76) continues the existing
session-monitor branch from `350c2d5`. It builds on Codex PR #75 and the previously
integrated Claude metadata dependency. Increment `0be785e` adds transactional monitor
storage. Increment `c201710` adds committed provider consumption, bounded scheduling,
authorized source pumping and process-termination recovery. Both increments passed
all eight CI workflows on Linux, Windows and macOS.

The next correction gives each work item its own live observation time. A regression
test reproduced stale/historical work appearing active when unrelated work resumed.
The corrected local suite passes 75 unit cases, including six monitoring scenarios,
and seven monitoring integration cases. CI evidence for the final revision belongs
in PR #76 and issue #9. The [monitoring contract](session-monitoring.md) contains
composition, bounds and limitations.

The next implementation step is host composition with the existing API-01 work,
authorized project registration and CLI-01 lifecycle. Independent review and
prerequisite acceptance remain open. This checkpoint does not qualify a runnable
release. Earlier checkpoints below preserve their original implementation history.

## Scope and baseline

DOM-01 (#8), FND-02 (#64), and the executable dependency boundary in ARC-02 (#3).
The implementation branch is stacked on foundation PR #1 at
`4b84df29bd36a85ea83e663aee30cbae89fba4de`; foundation acceptance and merge remain pending.
Commits are pushed as coherent increments, with evidence added to the issues and Trello cards.

## Increment 1

Implemented normalized UUID identities scoped by device, project, provider, session,
run, turn and tool call. Session and work lifecycles reject invalid transitions,
terminal restarts and backwards observation time. Unknown agent identity stays absent.
The Domain project has no package, transport, storage or other project dependencies.

Added a solution containing only working projects, locked xUnit dependencies and a
product CI matrix for Linux, Windows and macOS. The workflow tests the PR head SHA.
The unit suite exercises scope collisions, malformed IDs, lifecycle rejection and
UTC semantics; architecture tests inspect both the project and compiled assembly.

Local verification: .NET SDK 10.0.405 (official SHA-512 verified), Release build
with zero warnings/errors, 16 passing xUnit cases, and the foundation validator
with seven rejection/recovery fixtures. CI and independent review are still pending
for this increment; exact commit receipts belong in the PR and tracking issues.

## Increment 2

Implemented immutable event envelopes, source-generation/position deduplication keys,
versioned transport DTOs and Application normalization. The input boundary rejects
oversized/deep/duplicate JSON, invalid metadata, cross-session links and unsupported
major versions. Unknown fields are discarded; no raw payload is retained. Source
events cannot claim independent verification. See [contract](event-contract.md).

The Linux unit suite now has 45 cases and the Release build has zero
warnings/errors. First-increment CI passed on all three platforms at
`f2606ce1c91c44d9fa6e43dc83c1d0663c9ffb01`:
[product](https://github.com/ameenalqershi/AgentRunAtlas/actions/runs/48694662271),
[foundation](https://github.com/ameenalqershi/AgentRunAtlas/actions/runs/48694662192).
Those runs do not qualify subsequent changes; each pushed revision needs fresh CI.

Malformed-text checks exposed deferred `JsonDocument` decoding exceptions for
invalid UTF-8 and lone surrogate keys. The parser now validates every key/string,
including ignored extensions, and converts decoding failures to a sanitized JSON
rejection. The regression suite includes 256 deterministic byte corruptions.

## MON-02 initial increment

DOM-01 is ready for independent review at `062097e6086c2daf953855ada4536b30d7cf332e`:
[product CI](https://github.com/ameenalqershi/AgentRunAtlas/actions/runs/48695712062),
[foundation CI](https://github.com/ameenalqershi/AgentRunAtlas/actions/runs/48695711987).
Both workflows passed on Linux, Windows and macOS. GitHub #8 and its Trello card are
in review/verification; independent review and merge remain open.

The next stacked branch implements a bounded JSONL stream reader, generation-aware
cursors, gap receipts and a commit port. Local locked build/tests pass: 69 total
cases, including a sparse 1 GiB source and managed-memory bound. See
[reader contract and integration limits](incremental-jsonl-reader.md).

## Next action at that time

The initial reader CI exposed excessive temporary buffer allocations on Ubuntu.
The recovery patch pools and clears buffers, preserves the 64 MiB test bound and
adds source-race, in-flight cancellation, actual file replacement and dense-record
tests. Local peak managed growth for the sparse 1 GiB fixture is 1,725,384 bytes.
Current CI receipts belong to [PR #66](https://github.com/ameenalqershi/AgentRunAtlas/pull/66).

After pushing this patch and verifying CI, implement EVT-01 transactional SQLite
event/cursor storage and connect it to the reader commit port. Keep MON-02 active
until real source identity and persistence integration satisfy its acceptance gates.
Foundation and DOM-01 review/merge gates remain open. No local monitor, release or
parity is claimed.
