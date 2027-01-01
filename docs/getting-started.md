# Getting started

AgentRunAtlas shows what coding agents do in your projects. It reads the local logs of Claude Code and Codex CLI. It changes nothing in a project that it watches, needs no account and sends nothing to the internet.

There is no published release yet. Build the program from source, or use the candidate archives that CI attaches to each revision.

## Build

You need the .NET SDK from [global.json](../global.json), Node.js 22 or later, and Git for repository features.

```sh
(cd apps/web && npm ci && npm run build)      # the host embeds this, so build it first
dotnet build src/AgentRunAtlas.Cli -c Release
dotnet src/AgentRunAtlas.Cli/bin/Release/net10.0/agentrunatlas.dll help
```

`eng/package.sh linux-x64 artifacts` creates the self-contained archives. They need no .NET installation. Use the identifier of your own platform: `linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64`, `win-x64` or `win-arm64`.

## First session

```sh
agentrunatlas watch ~/work/my-app --logs claude,codex
```

The command names what it will read and asks you to approve it. It then starts the host on `127.0.0.1` and opens the dashboard with a one-time sign-in link. Start an agent in that directory, or in one below it, and its session appears within about a second. To tell your project from a neighbour with a similar name, Atlas can read the working directory in that neighbour's log. It keeps nothing of it.

- `agentrunatlas up --detach` runs the host in the background for every approved project.
- `agentrunatlas open` gives a new sign-in link. `status`, `doctor` and `stop` do what they say.
- `agentrunatlas projects` lists the approved projects. `projects remove NAME --purge` also deletes their stored data.
- `agentrunatlas autostart enable` shows the service file that it would install. Add `--apply` to install it.

## What you see

| View | Content |
|---|---|
| Sessions | A timeline of turns and tool calls, status, running tools, reported tasks and attention requests, for each session |
| Tasks | Coordinated tasks, lease holders, handoffs, evidence and the acceptance result |
| Map | Components from `PLAN.md`, their dependencies, and who touched their files |
| Files | The project's files with reported writes and observed changes |
| Insights | Possible conflicts, changed C# symbols, files that may be affected, and timing |
| Repository | Branches, worktrees and the current commit |

![Possible conflicts, committed changes and timing of a synthetic project](images/insights.png)

Each fact has a source. **Reported** means that an agent or its log said so. **Observed** means that the host saw it in the file system or in Git. **Inferred** means that Atlas derived it, and it can be wrong. **Verified** means that Atlas read it from the system that produced it. Missing data is shown as unknown and never as success.

`agentrunatlas init` previews a starter `PLAN.md` for the map. Without a plan, the map shows areas that are inferred from directories.

![The component map of a synthetic project, coloured by recent file touches](images/map.png)

## Desktop window

`agentrunatlas-desktop` shows the same dashboard in its own window. It attaches to a host that already runs, and then leaves that host running when you close the window. Otherwise it starts a host and stops it with the window. It needs the system's web view:

| Platform | Needs |
|---|---|
| Linux | `libwebkit2gtk-4.1` and `libnotify` |
| Windows | Microsoft Edge WebView2, which current Windows versions include |
| macOS | Nothing |

Only Linux x64 was tested with a real window. CI builds the other platforms but does not open a window there. Opening links to other sites from this window was not tested.

## Phone

The dashboard adapts to a phone and can be installed from the browser's menu. There is no native mobile application. The host listens only on this computer, so a phone needs a tunnel that you control and that runs on the same computer as the host, with HTTPS:

```sh
agentrunatlas up --public-origin https://atlas.example.net
```

Whoever can reach that address sees the sign-in page, and needs a link from `agentrunatlas open --print` to continue. See the [threat model](security/threat-model.md) before you do this. Alerts are off until you turn them on in the page. They contain only the project's name and a count, and they arrive while the page or the installed application is open.

## Where data is

State is in `ATLAS_HOME`. The default is `~/.local/state/agentrunatlas` on Linux, `~/Library/Application Support/AgentRunAtlas` on macOS and `%LOCALAPPDATA%\AgentRunAtlas` on Windows. Only your user can read it. Prompts, answers, tool arguments, tool output and file contents are never stored. See [operations](operations/operations.md) for backup, retention and upgrade.

## Next

- [Generic events](integrations/generic-events.md), [Claude hooks](integrations/claude-hooks.md), [pi](integrations/pi.md), [Herdr](integrations/herdr.md), [MCP](integrations/mcp.md), [GitHub](integrations/github.md)
- [Several computers](operations/hub.md)
- [Evidence and coordination](operations/coordination.md)
- [HTTP API](reference/http-api.md)
