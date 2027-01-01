# Changelog

No version has been released. This section describes what the next candidate contains.

## 0.6.0-preview.1 — unreleased

### Added
- Local host with the `agentrunatlas` command, authenticated loopback API, live updates and web dashboard: sessions, map, files, repository.
- Claude Code and Codex CLI log monitoring, optional Claude hooks, generic events, the pi extension and the terminal panel for Herdr.
- Timeline of turns, tool calls and subagents for the last 15 minutes to 24 hours.
- Plan, file and read-only Git observation, several projects, retention, export and deletion.
- Hub and nodes with signed requests, owner approval, gap detection and fleet health.
- Conflict candidates, C# change and impact analysis, and timing.
- Evidence ledger, acceptance gate and GitHub evidence. Tasks, leases, handoffs and controlled actions.
- Read-only MCP server. Desktop window. Installable web application.
- Self-contained packages for four platforms in CI, with checksums, licences and a component list.

### Fixed
- The Claude adapter stopped at 32,768 rows of one session.
- Claude Code sessions that started in a subdirectory of a project were not shown.
- The activity list did not name the tool of a finished call.
- A sign-in link opened in a tab that already showed Atlas did nothing.

### Notes
- State has version 1. Earlier development builds used the program name `atlas`. Run `hooks install` and `autostart enable` again after such a build.
