# HTTP API, version 1

The host serves `http://127.0.0.1:PORT/api/v1`. `agentrunatlas status --json` gives the address. The API is for the dashboard, MCP and scripts on the same computer.

## Access

A request needs the exact host name and, when it has an `Origin`, the same origin. Then it needs one credential in the `Authorization` header. Credentials in a URL are refused.

| Credential | Rights |
|---|---|
| `Bearer` from a sign-in link (`POST /auth/redeem` with `{"code":"…"}`) | Read, export and delete. One hour, renewable for twelve |
| `Bearer` from `agentrunatlas token` | Send events to one project |
| Owner proof, made by the command line program from the private key | Everything, including `/control` |

## Read

Paths start with `/projects/PROJECT`, except the first. A project or session that does not exist and one that you cannot see give the same `404`.

| Path | Answer |
|---|---|
| `/status` | Host, projects, and nodes on a hub |
| `/snapshot` | Sessions with their current work, at one sequence |
| `/sessions/ID` | One session with its work |
| `/activity?after=N&limit=N&session=ID` | Committed activity in order. `reset: true` means that the position was removed, so read the snapshot again |
| `/timeline?minutes=N` | When each session worked in the last 5 to 1440 minutes. A span without `endedAt` still runs, or no source stated its end |
| `/map`, `/files?prefix=&offset=&limit=`, `/changes?limit=`, `/git` | Plan, files, file changes and repository |
| `/analysis?against=BRANCH`, `/conflicts`, `/metrics?session=ID` | Insights |
| `/evidence?commit=&task=&before=&limit=`, `/gate?commit=&task=`, `/coordination` | Evidence and tasks |
| `/panel` | Terminal feed |
| `/export?session=ID` | Everything stored for the project or session, as one JSON document |

`DELETE /projects/PROJECT/sessions/ID` deletes the stored data of a session. `POST /projects/PROJECT/events` accepts a [generic event](../integrations/generic-events.md).

## Live

Connect a SignalR client to `/live` with the same header. The message `changed` holds project identifiers and sequences, without content. Read the snapshot or the next activity page after it. A change is announced only after it is stored, so a read never returns less than the announcement.

## Errors and compatibility

An error is `{"code":"…","message":"…"}`. The codes are stable and the messages are not. Lists have limits and say when they are cut. Version 1 can gain fields and codes, so ignore what you do not know. A removed or changed field needs a new version.
