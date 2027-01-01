# MCP server

`agentrunatlas mcp` is a read-only [Model Context Protocol](https://modelcontextprotocol.io) server on standard input and output. An agent can ask what other agents do, and check evidence, without access to the store.

```sh
claude mcp add agentrunatlas -- agentrunatlas mcp --project my-app
```

For other clients, use the command `agentrunatlas` with the arguments `mcp --project my-app`. Name each project that the client may see. Another project is answered as if it did not exist. Without `--project`, the client sees every project of the host. `--hub` reads the hub on this computer.

| Tool | Answer |
|---|---|
| `list_projects`, `list_sessions`, `get_session`, `list_activity` | Status and committed activity, in pages |
| `get_component_map`, `get_repository` | The plan with touches, and Git state |
| `analyze_changes`, `list_conflicts`, `get_timing` | The Insights view |
| `list_evidence`, `check_acceptance`, `list_tasks` | The Tasks view |

Every tool is marked read-only. There is no tool that writes, approves or starts anything. A result is at most 256 KiB. A failed call returns a stable `code`, such as `not-running`, `project-not-found` or `invalid-range`. The server connects for each call, so it survives a restart of the host.

The tests use the official C# client. The server was also started over standard input and output with protocol version `2025-06-18`. Other clients were not tested.
