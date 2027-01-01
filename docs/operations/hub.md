# Several computers

A hub shows the sessions of several computers in one dashboard. Each computer is a node. It monitors its own projects and sends the ones that you choose. The hub never sends a command to a node.

## Set up

On the hub:

```sh
agentrunatlas hub up --listen 192.168.1.10:47821 --allow-remote
agentrunatlas hub enroll
```

`--allow-remote` is required for an address that other computers can reach. Use `--address HOST:PORT` when nodes reach the hub under another name. `hub enroll` prints a join ticket that works once, for 15 minutes. On the other computer:

```sh
agentrunatlas node join TICKET
agentrunatlas node share my-app
agentrunatlas up --detach
```

Both computers show the node's fingerprint. Compare them, then approve the node on the hub with `agentrunatlas hub approve NAME`. A node sends nothing before that.

## What leaves a node

Session status, tool names, times, counts and keyed identifiers of the shared projects. File names, plans, Git data, evidence and coordination records stay on the node, so the hub has the Sessions view and the timing part of Insights only. Nothing is shared until you name it. `node unshare` stops sending, and `hub forget PROJECT` deletes what the hub has. Deleting a session on a node does not delete the hub's copy.

## Security

- The ticket holds the hub's public key. The node trusts exactly this key over TLS, so no certificate authority is involved.
- Each node has its own key. It signs every request with a time and a number that works once.
- `node rotate` replaces a node's key. `hub revoke` ends a node's access at once.
- Two computers with one identity are detected, and the node is marked.

## Failures

A node keeps its history while the hub is away, and continues from the last confirmed position. The hub confirms data only after it stored it, so a repeat changes nothing. The Fleet page shows `offline` after 45 seconds without contact, and `degraded` with reasons for more than 1,000 waiting events, a clock difference above 30 seconds, or a gap. A gap appears when a node's retention removed events before the hub received them. The hub reports it and does not hide it.

The tests run a hub and two nodes as separate processes on one computer, with lost connections, repeats, restarts and wrong keys. Separate machines and long outages were not tested.
