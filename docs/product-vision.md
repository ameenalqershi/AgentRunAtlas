# AgentRunAtlas — Product vision (ARC-01, draft)
Owner: Ameen Alqershi. Official name: ADR-001.
Purpose: observe, understand, coordinate and verify engineering work of authorized AI agents; local-first, evidence-first, no mandatory paid AI.
Users: individual developers, maintainers, engineering leads, and authorized agent operators.
Non-goals: autonomous execution by default, collecting private prompts or file contents without explicit consent, declaring task completion from agent claims, replacing Git or CI, accessing cloud agent sessions without official authorized interfaces.
Release gates (planned, not released):
| Release | Scope | Gate |
|---|---|---|
| 0.1.0 | Local read-only Claude/Codex monitoring, normalized events, SQLite, CLI, REST/SignalR, web dashboard | REL-01 + QA-02 |
| 0.2.0 | Reference parity, project graph, Git/PLAN, generic hooks/pi, Herdr, local multi-project | REL-02 + PAR-01 + QA-01/03 |
| 0.3.0 | Authorized distributed Node/Hub, resilient synchronization and fleet health | REL-03 |
| 0.4.0 | Engineering intelligence, evidence ledger, CI verification | REL-04 |
| 0.5.0 | Desktop/mobile monitoring, MCP and external integrations | REL-05 |
| 0.6.0 | Explicitly authorized coordination, handoffs, approvals | REL-06 |
| 1.0.0 | Stable release with security, reliability, upgrade and cross-platform gates | REL-10 |
Desktop may be delivered earlier if independently qualified. No claim of final feature inventory or accepted parity denominator.
