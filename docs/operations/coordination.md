# Evidence and coordination

Both are optional and belong to one project on one computer. The commands work with and without a running host. Monitoring never depends on them.

## Evidence

A receipt records one fact about one exact commit: a check, a review, an artifact or a claim.

```sh
agentrunatlas evidence sync --repo owner/name                     # verified: read from GitHub
agentrunatlas evidence add --file app.zip --subject app.zip       # observed: Atlas measured the SHA-256
agentrunatlas evidence add --kind check --subject build --task API-1   # reported: somebody said so
agentrunatlas evidence gate --task API-1
```

The gate answers `qualified`, `pending` or `rejected` and gives a reason for each item:

- Only evidence for the same commit counts. A new commit starts from nothing.
- The default policy needs one verified check and one approving review by somebody other than the author. `evidence policy --check NAME --artifact NAME` names what you require.
- Any failed verified check or a review that asks for changes rejects, also when the policy does not name it.
- A repeated run replaces the earlier result of the same check.
- A reported fact never qualifies, and never hides a verified failure.

The exit code is 0 for qualified, 1 for pending and 4 for rejected. The gate never closes a task.

The ledger is a chain of authenticated records with a sealed end. `evidence verify` finds a changed, removed or reordered receipt. It protects against accidents and against programs without the owner key. It does not protect against somebody who can read `owner.key`.

## Tasks and leases

```sh
agentrunatlas tasks add API-1 --title "Write the endpoint" --scope 'src/api/**'
agentrunatlas tasks claim API-1 --agent claude        # prints a lease token
agentrunatlas tasks check-scope API-1 src/api/users.cs --lease TOKEN
agentrunatlas tasks release API-1 --lease TOKEN
```

One agent holds a task at a time, for 1 minute to 12 hours. Two held tasks cannot have overlapping scopes. An expired lease ends by itself and its token stops working. `check-scope` names paths outside the task's scope, records them and exits with 4, so a script can stop. Atlas cannot prevent an agent from writing a file.

A change needs the revision that you read, so nobody overwrites a newer change. An agent's name is what the agent calls itself. It is not proof of identity.

## Handoffs

`tasks handoff` stores a commit, evidence receipts, blockers and the next step. The other agent runs `tasks accept` at the same commit. This moves the lease once. Atlas refuses a handoff that is older than the task, was replaced, was already accepted, or names evidence that does not exist. Text that looks like a credential is refused.

## Controlled actions

Atlas can do exactly two things outside its own records, and both are refused at first:

| Kind | Effect |
|---|---|
| `task.complete` | Closes a task, when the gate qualifies for the named commit |
| `github.issue-comment` | Writes one comment on one issue or pull request |

1. You allow the kind once: `agentrunatlas actions allow task.complete`.
2. An agent that holds the task proposes one action: `actions propose`. Atlas shows its exact effect.
3. You approve it: `actions approve PROPOSAL`. You must type a word in a terminal. There is no option that skips this.
4. `actions run` does it once, within 15 minutes.

An approval belongs to the exact target and values. It ends when the task changes, when you withdraw the permission, and after one attempt, also when that attempt fails. Atlas records each step. There is no action that runs a command, and no permission for every action.

A program that runs as your user and controls a terminal can type the word too. Keep the approval on an account or computer that the agent cannot use when this matters.
