# ADR-004 — Hub trust and controlled actions
Status: implemented, awaiting the owner's review.

**Hub trust.** Nodes pin the hub's own public key from the join ticket, and sign each request with their own key. The alternative of public certificates needs a domain name for each private network. Shared secrets would let one node act as another. The owner approves each node by its fingerprint.

**One direction.** A node sends, and the hub confirms. The hub has no way to command a node. A stolen hub therefore exposes the metadata that nodes shared, and cannot reach their computers.

**Control.** Evidence, leases and proposals live beside monitoring and never inside it. A write outside Atlas is a class with one named kind, a preview and an execution. There is no general command action. Approval belongs to a digest of the exact action and works once.
