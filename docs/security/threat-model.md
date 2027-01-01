# Threat model (SEC-01, SEC-02, SEC-03)

This is the project's own analysis. No independent security review has happened.

**Assets:** private project content and paths, session metadata, the owner key, hub and node keys, evidence and approvals, a GitHub token in the environment.

**Actors:** the owner, other users and programs on the computer, a hostile log or repository, a website in the owner's browser, other computers on the network, a node or hub that was taken over, and an agent that tries to do more than it may.

## Local host

| Threat | Control | Tests |
|---|---|---|
| A website calls the local API | Loopback only, exact `Host` and `Origin`, credential in a header, no cookies, content security policy, no framing | Security.Tests, `Access_is_denied…` |
| Another local user reads or uses Atlas | Private directory and key file, one-time sign-in code for two minutes, one-hour tokens, commands signed with the owner key | Security.Tests, LocalSliceTests |
| A credential leaks through a URL or log | The code is after the `#` and is removed at once. Credentials in a query are refused | e2e dashboard |
| A path or link leaves the project | Each open is confined by the operating system on Linux, Windows and macOS 15.4 or later, and rejects links, devices and files with several names. It fails closed elsewhere | Security.Tests, FileSystem.Tests |
| Private text is stored | Providers keep listed metadata fields only. Generic events refuse unknown fields. Tests search stores, API and page for marked private text | Claude, Codex, Host and e2e tests |
| Hostile text in logs, plans or names | React escapes text. No HTML is rendered. Links accept `https` only | web and API tests |
| A repository runs code through Git | Fixed read-only commands, no hooks, filters, external diff, text conversion, network or optional locks | Git.Tests, `ComparisonRunsNoRepositoryCode…` |
| Large or damaged input | Limits on rows, files, pages, queues and connections. The state then says so | Reader, FileSystem and Monitoring tests |
| Stored data was changed | Authenticated records and chains. Damage stops the affected source and is shown | Storage, Monitoring, Verification and Coordination tests |

## Access from outside the computer

`--public-origin` lets the host accept one more HTTPS name. It does not open a port and does not trust forwarded headers. The tunnel must run on the same computer. Everybody who reaches the name sees the sign-in page. A signed-in browser can read, export and delete stored session data. All requests then come from the tunnel, so the peer address protects nothing. Use a tunnel that asks for its own sign-in.

## Hub and nodes

| Threat | Control |
|---|---|
| A false hub | The join ticket holds the hub's public key, and the node accepts no other |
| A false node | One-time code for 15 minutes, then the owner's approval by fingerprint. Nothing is accepted before it |
| Changed or repeated requests | Each request is signed over its method, path, body, time and a number that works once, also after a restart |
| A node writes another node's data | Each project belongs to one node |
| A node key is stolen | `hub revoke`, `node rotate`. The thief can send false reports for that node until then |
| The hub is taken over | It holds session metadata without file names, and can hide or invent what it shows. It cannot command a node |
| Two computers with one key | Sequences that disagree are detected and the node is marked |

Tests: Hub.Tests and the fleet journey.

## Evidence, coordination and integrations

| Threat | Control |
|---|---|
| An agent claims success | Its claim is *reported* and never qualifies |
| Evidence for other code is used | It counts only for its exact commit |
| An author approves their own change | Author and reviewer are compared. An unknown author proves nothing |
| An agent acts outside its task | Leases, scopes and two named actions, refused at first. There is no command action |
| An approval is reused or changed | It belongs to a digest, works once, and ends after 15 minutes or when the task changes |
| An agent approves for itself | Approval needs a terminal and a typed word, and no option skips it |
| A handoff carries a credential | Known credential forms are refused. This is a filter, not a guarantee |
| The GitHub token leaks | It is read from the environment, sent to `api.github.com` only, and never stored. Redirects are not followed |
| An MCP client reads too much | Only named projects, only read tools, limited results |

## Remaining risks

- **A program that runs as your user** can read `owner.key`, and with it the stored metadata, and can act as the owner. It can also control a terminal and type an approval. Atlas is no sandbox. Keep approval on another account or computer when that matters.
- The stores are not encrypted. Use disk encryption.
- Names of projects, files, branches, tools and components are stored and shown, and can be sensitive by themselves.
- Agent names in coordination are self-declared.
- `check-scope` reports a violation. It cannot prevent a write.
- GitHub's answer is trusted. Somebody who can change checks or reviews there can change the evidence.
- The packages are not signed. CI records their checksums.

Older control details are in [local-trust-controls.md](local-trust-controls.md).
