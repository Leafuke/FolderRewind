# FolderRewind Plugin Abstractions

Public, BCL-only contracts for FolderRewind Plugin API 3. Plugins reference this package, never the application, Core or Runtime projects.

The target framework is `net10.0`. The package version is declared by its project; assembly identity remains `FolderRewind.Plugin.Abstractions, Version=3.0.0.0` throughout API 3.x. A Host accepts a matching API major and a requested minor no newer than its own. Source development versions do not imply that a package is already publicly available.

API 3.21 adds an optional, bounded captured-source validation view and exposes the original live-read deadline separately from capture cancellation. Existing consistency providers and leases remain compatible.

API 3.20 adds optional physical target matching on a KnotLink integration, Host-scoped correlated steps on an invocation, and asynchronous verification at the end of a Source's live read. The Host binds each action to an operation and peer, authorizes reopening independently, and awaits continuous-input evidence before accepting coordinated output. Existing invocation constructors and run sessions remain compatible.

API 3.19 adds optional `stoppedSourceProtection` for a single physically bound Source with a fixed effective boundary. Strict operations require a live provider lease with state `Stopped`. The Host revalidates that lease before using the Source, borrows it for nested safety captures, and holds it through writes and immediate rollback. A restart must reacquire protection for the persisted Source identity before replay. Acquisition and revalidation are local and read-only. They never request a save, exit, or reopen. Older plugins retain their existing ordinary operations.

API 3.18 adds optional backup-run coordination, idle recovery status/reset, and a Host-supplied restore output byte budget. A run observes only its requested Sources and effective boundaries; source leases retain the physical input path. Capture cancellation ends before History commit, while run ownership lasts through authoritative terminal submission and idempotent completion. Terminal submission does not acknowledge remote consumption. Legacy `IBackupConsistencyCapability` implementations remain supported.

Restore coordinators may register one read-only mutation safety check before continuation. The Host invokes it after waiting/preparation and before changing the destination; validation must never send protocol requests or start nested mutations.

API 3.18 also requires every spatial preview provider to implement `ISpatialPreviewDemandCapability`. Each view submits a complete priority-ordered demand with a stable non-empty `ViewId` and increasing positive `Revision` before rendering. Tile requests carry that identity and revision. Older revisions are ignored; identical revisions are idempotent, conflicting contents are rejected. An empty demand releases the view. A generation admits at most eight view identities and 256 distinct tiles across views. Single-call cancellation does not cancel work shared with other calls or views. Closing a generation releases all demand and rejects late calls; there is no legacy rendering branch. Navigation can attach localized diagnostics through its additive `Diagnostics` property. See the [demand protocol](../../docs/specifications/spatial-preview-demand.md) for lifecycle and budget invariants.

API 3.24 adds optional `Tool` presentation to `PluginCommandDescriptor`. Set it to a `PluginToolPresentation` with a localized name and description to list a standalone command under the providing plugin in Tools. Such commands accept an empty arguments object without a selected project or folder. Opening the entry displays its details. The user's Run action invokes the command through its existing capability and displays the outcome. Commands without this metadata keep their existing entry points.

API 3.28 adds the optional `IStandaloneTextTools` extension on a registered file comparison provider. Tools accept bounded in-memory files without project identifiers or absolute paths. Counts cover the input, even when the display is truncated. Merge choices apply to the same immutable inputs only. The Host selects files, enumerates directories, and saves separate copies.

API 3.27 recognizes the text-diff/v2 presentation (schema 2). A single-output file group can expose separately selectable text regions, JSON fields and file format decisions. Each subject describes its unitKind and at most one conflict location. The Host owns whole-file imports, restores the previous unit decisions when the import is cleared, and verifies the candidate before publishing it.

API 3.26 adds an optional `IFileComparisonCapability` for two fixed versions of one Source. A request provides the selected path, the presence of that path on each side, scoped read handles and preview budgets. A provider may decline the file or return bounded line, field and format differences. Merge providers can attach optional presentation data to a `MergeSubject` to describe its input ranges and declared output. The Host owns candidate construction, review and commit verification.

Plugins register declared capabilities during activation. The Host owns configuration persistence, operations, history, transactions, integrity, encryption, retention, cloud ordering and target writes. In-process capability declarations gate formal Host services and disclose intent; they do not sandbox arbitrary .NET or OS access.

Distribute root-manifest `.frplugin` packages without the Host Abstractions DLL. See the [plugin guide](https://folderrewind.top/en/docs/plugins/overview) for capability, lifecycle, settings and packaging documentation. Public API changes must pass the contract baseline tests.
