# Background History maintenance owns automatic reclamation

Status: accepted.

Backup completion confirms durable capture and its required protection/coordination results. Automatic retention is a separate Host-owned maintenance operation. Before finishing a changed capture, the Host atomically records device-local maintenance demand; an independent worker executes after the backup session ends. Reused or unchanged captures do not create new demand. Requests coalesce by configuration and generation without postponing the first deadline. Startup replays pending demand and reconciles existing reclamation evidence.

Automatic ordinary-archive retention only removes controlled payloads outside all protected dependency closures. It never constructs replacement Full or Delta archives. Batches select descendants before bases and still pass the existing rewrite planner, transaction, integrity witnesses and deletion checks with zero rewrite steps. A retained chain may therefore exceed KeepCount; chain rewriting remains an explicit manual operation. KeepCount zero preserves registered history, while unregistered Native orphan collection remains available.

One maintenance execution runs globally, under its configuration operation lease. Automatic admission requires cooldown and sustained input/CPU/disk idle evidence. Foreground operations request yielding before waiting for that lease. Preparation, hashing and physical reclamation are cancelable and resource limited; only durable publication and required local-state repair form the noncancelable commit segment. Manual cleanup shares execution serialization and resource limits, and hands remaining reclamation back to the persistent worker. Held or unknown cloud protection never acquires deletion authority from the queue.

Pending maintenance is visible separately from backup results and does not count as an executing task. Shutdown stops the worker and waits for active foreground leases; waiting or paused demand persists. Repeated failures stop automatic attempts and remain visible as needing attention. Device-local scheduling records and display reports never authorize deletion; existing History, Catalog, ownership and integrity evidence remain authoritative.

A source group contains sources that share a registered path or a representation dependency. A confirmed local fault is reported once per incident. Each group retries independently after one and five minutes. After a third failure it waits for a relevant change, project reopen, or explicit retry. Uncertain project-wide protection blocks the project. A metadata-only publication holds no local payloads.

When a retained Native version depends on several objects, the reclamation journal binds its registered root and reachable ledger facts to verified payload and envelope digests. Pending journals protect these objects during Native orphan collection. Recovery verifies the binding before reclaiming fallback files.

This deliberately trades immediate count convergence for predictable backup completion and lower foreground contention. A future automatic compactor needs its own resumable preparation and resource policy; moving the old synchronous rewrite into an unbounded Task.Run is insufficient.
