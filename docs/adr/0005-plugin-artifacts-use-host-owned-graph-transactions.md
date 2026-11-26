---
status: accepted
---

# Plugin artifacts use Host-owned graph transactions

Plugin System v3 allows trusted in-process plugins to transform staged Backup Artifacts and materialize plugin-owned formats, but it does not provide free post-backup mutation or Backup/Restore Engine takeover. The Host owns immutable Artifact identities, dependency integrity, copy-on-write transaction commit, encryption envelopes, retention, Cloud, verification, and target mutation; Native History alone associates an explicit Artifact root with a Version Representation. This boundary lets semantic formats such as reverse MCA deltas participate without restoring an independent Artifact-owned history authority.

## Consequences

- Core Full and Smart provide primary capture. Historical Rolling archives remain readable. Users can select an optional Artifact transformer independently.
- A transformer may be owned by a different plugin than the Config Kind, but only through an explicit user-owned policy and static compatibility declaration; the Host never discovers cross-plugin middleware by claim order.
- Transformation occurs after Core primary capture, so it can optimize retained history representation but does not claim to reduce source scanning or primary capture cost; content-aware capture remains a separate future engine boundary.
- Committed Artifact payloads are immutable. A transform transaction returns a result Artifact root; the Native Version Representation records that root, and retention supplies the complete protected root set before Artifact garbage collection.
- Restore Mode, Restore Materializer, and Restore Coordinator remain separate: the materializer builds an isolated staging tree, the Host applies it to the destination, and the coordinator surrounds that once-only mutation.
- A read-only completion observer may perform integration work only after Native History facts are durable; it cannot alter Artifact graph state or retroactively change a successful core result.
