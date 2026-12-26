# Protected backup protocol (2026-10-03)

Versions and protocol framing are unchanged. Source: the actual FolderRewind checkout, not the MineBackup reference mirror.

- `MARK_IMPORTANT`: existing config/folder (or plugin current-save selector), `file`, optional `important=true|false`. Successful responses now include `file` and lowercase `important` as well as the message. Repeating the same flag succeeds.
- `GET_IMPORTANCE`: same target and `file`; returns `file` and lowercase `important`. Missing entries return an error. This queries Version Pin, not BackupRun importance or restore readiness.
- `BACKUP`: new optional `protect=true|false`, default false. It is not supported on `BACKUP_ALL` or `AUTO_BACKUP`.

Protected creation requires one complete source with unrestricted effective scope and no filter rules after inherited configuration and request overrides are resolved. Ordinary backups retain their existing scope behavior. Capture facts and Pin=true are committed together in one immutable history pack. Reused/no-change captures resolve through their actual result or reliable workspace baseline, require a deep Ready Exact assessment, and preserve the original version comment/name. They do not manufacture another archive.

After the commit, normal retention sees the Pin before cleanup. Success is reported only after a Ready Exact result, persisted Pin and filename can be confirmed. The final `command_completed` carries `result=created|reused`, `file`, `important=true`. Intermediate source-success signals are not protection acknowledgements. Recovery-required or unconfirmed states never receive this success receipt; callers must not retry automatically. A confirmed Pin is not a promise that the physical archive filename never changes.

MineRewind includes the `GET_IMPORTANCE` current-save selector. Use the companion plugin package with the companion desktop build; version numbers remain unchanged. Current filename ambiguity and compaction behavior are intentionally not modified.

## Device-local offline protection in 1.11

An offline selection belongs to one installation and project. The device stores the Source, Version, selected Representation and its ordered dependency IDs under the repository's local state. A source policy also protects new versions while this device selects their representations. Each device can independently keep or release its offline selections. History Pin continues to express protection shared through immutable Packs.

Preparing a pinned version first records the protection, then downloads missing entities and verifies the chosen closure. The device records offline readiness after deep assessment succeeds with that representation. Files awaiting a password or a compatible materializer have separate states. Removing a pin changes the policy. A separate cache release operation verifies that a complete remote copy is still retrievable and checks all current local references under the mutation gate.

Managed archive downloads record the volume and file ID created by the no-replace installation. Reclamation checks the installation identity, size and hash. Previously existing files and replacements at the same path retain their bytes. Native reclamation uses the artifact ledger, committed import ownership and protected object references.

## Divergent checkpoints

Reconciling different branch tips writes preservation branches for the displaced checkpoints and their common merge bases in the same immutable Pack as the reconciliation. Branch-tip retention protects those versions after the repository reopens. The command compares the full set of current tip IDs under the mutation gate. A new tip requires a fresh choice. Reconciliation changes the branch reference. A content merge uses the history merge workflow and records its content ancestry separately.
