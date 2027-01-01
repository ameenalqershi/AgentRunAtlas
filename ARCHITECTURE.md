# Architecture (ARC-02)

A .NET 10 modular monolith, SQLite, ASP.NET Core with SignalR, and a React and TypeScript web application that the host embeds. One local host serves one state directory. Decisions are in [docs/adr](docs/adr).

## Flow

Approved source → bounded read → metadata only → one transaction (event, projection, position) → committed sequence → snapshot and live notice.

Nothing is announced before it is stored. Every list, queue and file read has a limit, and reaching it is stated as unknown, a gap or *capacity*. Host time controls inactivity. Provider time is kept apart and is never invented.

## Modules

| Layer | Projects | Role |
|---|---|---|
| Core | `Domain`, `Contracts`, `Application`, `Runtime` | Scoped identities and lifecycles, public DTOs, normalization, bounded reader and session reducer |
| Boundaries | `Security`, `Storage`, `Eventing`, `Monitoring` | Safe opening of files, credentials, keyed identities, and authenticated SQLite stores |
| Sources | `Providers.Claude`, `Providers.Codex`, `Providers.Generic`, `FileSystem`, `Git`, `Planning`, `Graph` | Each reads one kind of source. None can write to a project |
| Features | `Intelligence`, `Verification`, `Coordination`, `Integrations`, `Mcp` | Analysis, evidence, tasks and approvals, GitHub, and the MCP server over the API |
| Fleet | `Node`, `Hub` | Signed outgoing synchronization, and the hub that receives it |
| Hosts | `Api`, `Host`, `Cli`, `apps/desktop`, `apps/web` | Composition and the interfaces |

Dependencies point inwards. `tests/AgentRunAtlas.UnitTests/ArchitectureTests.cs` checks that Domain and Contracts depend on nothing, and that each feature module references only its listed modules. Feature modules do not know the host.

`Storage`, `Eventing`, the feed types directly in `Api` and the `LocalIngressHost` in `Security` are the first event pipeline (EVT-01, API-01, SEC-01). They are complete and tested, but no program starts them: the host uses the stores in `Monitoring` and the endpoints in `Api/Dashboard`. They stay until the acceptance of those tasks is decided.

The web application and MCP use only the public API.

## Rules

- **Identity** is scoped by device, project, provider and session. A source's own identifiers are replaced by keyed ones before storage, so equal identifiers in two scopes never meet.
- **Provenance** is part of the data: reported, observed, inferred or verified. Only a source that Atlas read itself can verify.
- **Monitoring is read-only.** Control is a separate module with leases, exact approvals and named actions. See [ADR-004](docs/adr/004-hub-and-control.md).
- **Access** starts on loopback with exact host and origin checks and a scoped credential. See the [threat model](docs/security/threat-model.md).

## Tests

Unit and architecture tests, integration tests with real SQLite, Git and files, security boundary tests, process-termination tests, browser journeys against the built program, a benchmark, and package checks. CI runs the .NET suites on Linux, Windows and macOS. The browser journeys run on Linux with Chromium.
