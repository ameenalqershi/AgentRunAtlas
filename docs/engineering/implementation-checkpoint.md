# Implementation checkpoint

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

## Next safe action

Implement immutable event envelopes and versioned DTO normalization with source-scoped
deduplication, explicit provenance, bounded input and metadata-only serialization.
Record exact commits, local test results and CI runs in the PR; request independent
review before acceptance. No local monitor, release or parity is claimed.
