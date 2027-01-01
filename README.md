# AgentRunAtlas

Universal Agent Engineering Intelligence Platform. See what your coding agents do, on your own computer.

AgentRunAtlas reads the local logs of Claude Code and Codex CLI, and events from pi or any other tool. It shows sessions, tools, files, plans and Git state live, and says for each fact whether it was reported, observed, inferred or verified. It is local, needs no account and no paid service, and never changes a project that it watches.

![The sessions of a synthetic project](docs/images/sessions.png)

> **Status: 0.6 preview, not released.** The features of milestones v0.1 to v0.6 are implemented and tested automatically. Independent review and the release gates are open, so no version is supported yet. [What is open](docs/engineering/implementation-checkpoint.md)

```sh
(cd apps/web && npm ci && npm run build)
dotnet build src/AgentRunAtlas.Cli -c Release
dotnet src/AgentRunAtlas.Cli/bin/Release/net10.0/agentrunatlas.dll watch ~/work/my-app --logs claude,codex
```

[Getting started](docs/getting-started.md) explains the first session, the desktop window and packages.

## What it does

- **Live sessions** of several agents and projects, with a timeline of their turns and tool calls, attention requests and honest *unknown* states.
- **A map** of the components in your `PLAN.md`, with who touched what. **A file explorer** and **repository** view.
- **Insights:** possible conflicts between sessions and branches, changed C# symbols, files that may be affected, and timing.
- **Evidence** for an exact commit from GitHub checks, reviews and artifacts, and a gate that explains its answer.
- **Coordination** with leases, scopes, handoffs and single actions that a person approves in a terminal.
- **Several computers** through a hub that you run yourself.
- **Integrations:** [MCP server](docs/integrations/mcp.md), [GitHub](docs/integrations/github.md), [Claude hooks](docs/integrations/claude-hooks.md), [pi](docs/integrations/pi.md), [Herdr](docs/integrations/herdr.md) and [generic events](docs/integrations/generic-events.md).

Prompts, answers, tool arguments, tool output and file contents are never stored.

## Documentation

- Use: [getting started](docs/getting-started.md), [operations](docs/operations/operations.md), [several computers](docs/operations/hub.md), [evidence and coordination](docs/operations/coordination.md), [HTTP API](docs/reference/http-api.md)
- Design: [architecture](ARCHITECTURE.md), [threat model](docs/security/threat-model.md), [decisions](docs/adr), [session monitoring](docs/engineering/session-monitoring.md), [benchmarks](docs/benchmarks/README.md)
- Project: [roadmap](ROADMAP.md), [master plan](docs/engineering/master-plan.md), [changelog](CHANGELOG.md), [contributing](CONTRIBUTING.md), [security](SECURITY.md)

Repository documentation and issues use English. Arabic task descriptions are on the project's Trello board.

AgentTrail is a functional reference and not a dependency. See the [comparison](docs/research/agenttrail/feature-parity-matrix.md) and the [third-party notices](THIRD_PARTY_NOTICES.md). Original project materials are licensed under Apache-2.0.
