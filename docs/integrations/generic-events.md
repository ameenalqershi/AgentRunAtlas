# Generic events, version 1

Any tool can report a session. Send one JSON object for each event, with `agentrunatlas emit` or with HTTP. [minimal-agent.mjs](../../integrations/sdk/minimal-agent.mjs) is a complete example.

```json
{"schema":1,"provider":"generic","session":"run-42","event":"7","kind":"tool.started","at":"2026-12-01T09:00:00Z","turn":"3","call":"c1","tool":"edit","path":"src/app.ts"}
```

| Field | Rule |
|---|---|
| `schema` | The number `1` |
| `provider` | `generic` or `pi`. Claude Code and Codex are read from their own logs |
| `session`, `event` | Required. At most 256 characters. `event` is unique in its session |
| `kind` | See below |
| `at` | Optional time with `Z` or an offset. Without it, the time is unknown and is not guessed |
| `turn`, `call`, `tool`, `path`, `parent`, `task`, `taskStatus` | As the kind requires. All values are strings |

Kinds: `session.started`, `session.resumed`, `session.ended`, `turn.started`, `turn.completed`, `turn.failed`, `turn.interrupted`, `tool.started`, `tool.completed`, `tool.failed`, `subagent.started`, `subagent.ended`, `attention.requested`, `task.updated`. A turn kind needs `turn`. Tool and subagent kinds need `call`. `task.updated` needs `task` and a `taskStatus` of `pending`, `in_progress`, `completed` or `deleted`.

There is no field for a prompt, an argument, output or file content. An unknown or repeated field rejects the whole event, so private data cannot arrive by mistake. Atlas replaces every identifier with a keyed identity before it stores anything. A path outside the project is counted but not named.

## Delivery

An event is stored when the command succeeds or the response is `202`. Sending the same event again answers `200` and changes nothing. The same `event` with different content is refused with `409`. An event is at most 8 KiB.

```sh
echo '{"schema":1, ...}' | agentrunatlas emit --project my-app
my-agent | agentrunatlas emit --project my-app --stream     # one event on each line
```

`emit` works when no host is running. The events wait in the project's ingress store.

For HTTP, create a token that can only send events to one project: `agentrunatlas token --project my-app --minutes 60`. Then send `POST /api/v1/projects/PROJECT/events` with `Authorization: Bearer TOKEN`.
