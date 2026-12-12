# AgentRunAtlas

Universal Agent Engineering Intelligence Platform.

**Local ingestion and session monitoring components are implemented on review branches. A runnable product release remains pending.**

AgentRunAtlas aims to observe, understand, coordinate and verify engineering work of authorized AI agents. The first planned release is a local-first, read-only monitor of Claude Code and Codex CLI logs, using C#/.NET 10, SQLite, ASP.NET Core, SignalR and React/TypeScript. No paid AI subscription is required for the intended local monitor. Component tests have been run; independent acceptance and a runnable end-to-end release remain pending.

- [Architecture draft](ARCHITECTURE.md)
- [Roadmap](ROADMAP.md)
- [Master plan and traceability](docs/engineering/master-plan.md)
- [Implemented event contract and development commands](docs/engineering/event-contract.md)
- [Implementation checkpoint](docs/engineering/implementation-checkpoint.md)
- [Bounded reader and SQLite recovery](docs/engineering/reader-sqlite-recovery.md)
- [Codex rollout discovery, durable context and scenario evidence](docs/engineering/codex-rollouts.md)
- [Committed session monitoring, recovery and composition](docs/engineering/session-monitoring.md)

Project documentation, issue discussions and contributions use English. Arabic task descriptions and planning explanations are maintained in the project Trello board.
- [Contribution policy](CONTRIBUTING.md)
- [Security](SECURITY.md)
- [Reference comparison](docs/research/agenttrail/feature-parity-matrix.md)

AgentTrail is a functional reference, not a dependency of the planned implementation. See [third-party notices](THIRD_PARTY_NOTICES.md). Original project materials are licensed under Apache-2.0.
