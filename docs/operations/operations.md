# Operations

## State

`ATLAS_HOME` holds everything. Only its owner can read it, and the host refuses a key file with wider access.

| File | Content |
|---|---|
| `owner.key` | Authenticates stored data and commands. Losing it makes the stored history unreadable |
| `registry.json` | Approved projects, approved logs and retention |
| `node.json`, `hub.json` | Hub membership or hub settings, when used |
| `projects/ID/*.sqlite`, `projects/ID/journals` | Sessions, files, plan, evidence and coordination of one project |
| `run/` | The lock, the address of the running host and its log |

Nothing is written to a watched project. `init --apply` and `hooks install --apply` are the only commands that write there.

## Health

`agentrunatlas doctor` checks storage, sources and tools. In the dashboard, *Sources* shows the same for each project. A source that reports `incomplete`, `capacity`, `rotated` or `error` has a gap, and Atlas marks affected work as unknown. `run/host.log` has the host's messages, without private content.

## Retention and deletion

Sessions are removed 30 days after their last activity. Use `projects add PATH --retention-days N` for 1 to 365 days. *Delete data* in a session removes its stored data now and keeps it hidden while the agent's own log still exists. `projects remove NAME --purge` deletes everything stored for a project. Evidence and coordination records are kept until the project is purged. The agent's own logs are never changed.

## Backup and restore

Stop the host, then copy the whole `ATLAS_HOME` directory. Restore it to the same path with the same owner. A copy contains the owner key, so protect it like a password. Do not run two hosts with one copied state on a hub: the hub detects the duplicate identity and refuses it.

`agentrunatlas config export FILE` writes only the project list, with paths and without keys, so you can set up another computer.

## Upgrade and rollback

1. Stop the host and make a backup.
2. Replace the program and run `agentrunatlas doctor`.
3. Start the host.

A store records its schema version. A program that meets a newer version stops and changes nothing, so a rollback needs the backup. Versions before 1.0 can change stored formats, and the [changelog](../../CHANGELOG.md) says when they do.

## Limits

| Limit | Value |
|---|---|
| Projects on one host | 64 |
| Work items kept in one session | 512, older finished work is compacted |
| Live dashboard connections | 32 |
| Evidence receipts in one project | 100,000 |
| Coordinated tasks in one project | 2,000 |
| Nodes and projects on one hub | 256 and 1,024 |

Measured behaviour is in [benchmarks](../benchmarks/README.md).

## Problems

| Code or sign | Meaning |
|---|---|
| `not-running` | Start the host with `up` or `watch` |
| `already-running` | One host serves one `ATLAS_HOME`. Use `open` |
| `state-unavailable` | The directory or a key file has the wrong access. The message names it |
| A session stays *unknown* | The agent stopped without saying so, or its log has a gap |
| No session appears | The log is not approved. Use `projects logs NAME --logs claude,codex` |
| `invalid-code` | A sign-in link works once, for two minutes. Use `open` again |
