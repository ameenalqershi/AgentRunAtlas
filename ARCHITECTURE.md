# AgentRunAtlas architecture (ARC-02 — draft)
C#/.NET 10 modular monolith for local preview; React/TypeScript web studio, SQLite as local persistence, ASP.NET Core/SignalR for authorized local reads.
Domain: provider-scoped identity, immutable event and lifecycle types, no dependency on persistence, HTTP, or provider schemas.
Contracts: versioned transport DTOs; Application maps between contracts/domain and defines ports (event store, reader, project registry, clock, audit).
Adapters: provider log readers (Claude/Codex), optional hooks, filesystem and read-only Git. They depend on contracts/application, not one another. Storage: implements event/checkpoint/projection ports. Host/API: composition root only; UI consumes versioned DTOs, never direct DB.
Pipeline: authorized source -> bounded discovery/reading -> parse/redact -> normalized event -> transaction (event + projection + cursor) -> committed watermark -> API snapshot/SignalR. No event publication before commit. Unknown/partial/gap statuses explicitly visible.
IDs: scope is device + project + provider + session, run/turn/tool/call IDs distinct. Event identity includes stable source identity and source-native position/ID; never merge provider-local IDs across scopes. Time provenance and ingestion timestamps separate. Unknown events are bounded diagnostics, not fabricated observations.
Trust boundaries: local loopback default; host/origin checks plus scoped auth for non-public endpoints; no unsafe shell or writable repo operations during watch. Optional integrations use explicit consent and scopes. See docs/security/threat-model.md.
Future distributed Node/Hub uses authenticated enrollment and durable outbox/ACK, no change to domain contract without versioning. Future coordination is a separate application module with lease/revision/approval receipts; monitoring remains read-only.
Tests: architecture reference-direction tests, unit lifecycle/parser, integration SQLite and provider fixtures, security boundaries, E2E local preview, independent cross-platform CI.
This review branch contains Domain identities/lifecycles/events, versioned Contracts, Application normalization, the Runtime bounded JSONL reader, native source confinement, SQLite storage and the normalized-reader bridge. Codex discovery/mapping uses a provider-local metadata journal to persist its multi-effect context and reader cursor; publishing those effects into the shared store requires a downstream identity/consumer contract. See [the event contract](docs/engineering/event-contract.md), [reader recovery](docs/engineering/reader-sqlite-recovery.md) and [Codex checkpoint](docs/engineering/codex-rollouts.md). A composed monitoring host and UI are not implemented on this branch. Other task PRs remain independently reviewable. Names and framework choices beyond the local preview (mobile, desktop) need ADR and real qualification.

MON-01 adds a provider-neutral session reducer to Runtime and an outer Monitoring
composition module. Monitoring consumes authenticated Claude/Codex journal receipts
and atomically saves projection, deduplication and consumer positions in private
SQLite storage. Runtime retains its Domain-only dependency direction. The scheduler
has explicit feed and page limits. Source catalogs authorize every file open, and
the host controls polling, source ordering and historical/live observation. Shared
EVT/API publication remains a separate integration step. See [session monitoring](docs/engineering/session-monitoring.md).
