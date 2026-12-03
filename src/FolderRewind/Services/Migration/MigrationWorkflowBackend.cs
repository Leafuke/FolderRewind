using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.Representation;
using FolderRewind.Models;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal sealed class MigrationWorkflowBackend : IMigrationWorkflowBackend
{
    private static Task<BackupConfig?> FindAsync(string id) => FindCoreAsync(id);
    private static async Task<BackupConfig?> FindCoreAsync(string id)
        => (await MigrationBatchRecoveryService.CaptureAsync().ConfigureAwait(false)).SingleOrDefault(c => new HistoryConfigId(id).Matches(c.Id));

    private static bool HasApprovedAdoptionBackup(BackupConfig config)
        => config.CloudAdoptionPermissionId is { } token
            && !MigrationSetupStateStore.IsBackupPending(ConfigService.ConfigDirectory, config.Id, token);

    public async Task<bool> IsRecoveryCurrentAsync(MigrationWorkflowProject project, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); var config = await FindAsync(project.ConfigId).ConfigureAwait(false);
        if (config is null) return false;
        var state = DataMigrationStateStore.Load(ConfigService.ConfigDirectory, new(config.Id));
        if (state is not { RecoveryCompleted: true } || !DataMigrationStateStore.IsActive(ConfigService.ConfigDirectory, state)
            || state.ConfigImportId != project.ConfigImportId) return false;
        if (project.RecoveryEvidence.Length == 0) return false;
        // A separately authorized local backup may advance the Workspace while cloud consent is still pending.
        if (HasApprovedAdoptionBackup(config)) return true;
        if (NativeHistoryConfigLease.Signature(config) != project.ConfigurationSignature
            || state.CompletedConfigSignature != project.ConfigurationSignature) return false;
        var runtime = await NativeHistoryCoreGateway.EnsureReadyAsync(config.Id, token).ConfigureAwait(false);
        // Recheck real encrypted payloads as well as local revisions before permission confirmation.
        if (await NativeMigrationConsumerSession.RequiresCredentialAsync(config, runtime, token).ConfigureAwait(false))
        {
            var password = EncryptionService.RetrievePassword(config.Id);
            if (password is null || !await VerifyCredentialAsync(await DataMigrationService.PrepareRecoveryAsync(config, token).ConfigureAwait(false),
                project, password, token).ConfigureAwait(false)) return false;
        }
        return project.RecoveryEvidence == await CaptureEvidenceAsync(runtime, config, token).ConfigureAwait(false);
    }

    private static async Task<string> CaptureEvidenceAsync(HistoryRuntime runtime, BackupConfig snapshot, CancellationToken token)
    {
        var stamp = new StringBuilder();
        var paths = runtime.Repository.Paths;
        var files = Directory.EnumerateFiles(paths.PacksRoot, "*.frpack", SearchOption.AllDirectories).Concat(new[] { paths.DescriptorPath,
            Path.Combine(paths.LocalStateRoot, "workspace.json"), Path.Combine(paths.LocalStateRoot, "replicas.json") }).ToList();
        var catalog = (await runtime.LocalReplicaCatalogStore.LoadAsync(token).ConfigureAwait(false)).Value;
        foreach (var entry in catalog?.Entries ?? [])
            if (entry.Locator.Kind == FolderRewind.History.LocalState.LocalReplicaLocatorKind.ControlledAbsolutePath)
            {
                var path = entry.Locator.AbsolutePath;
                if (Directory.Exists(path)) files.AddRange(Directory.EnumerateFiles(path, "*", new EnumerationOptions
                    { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false }));
                else files.Add(path);
            }
        foreach (var path in files.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested(); stamp.Append(path).Append(':');
            if (!File.Exists(path)) { stamp.Append("missing;"); continue; }
            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
            stamp.Append(Convert.ToHexString(await SHA256.HashDataAsync(input, token).ConfigureAwait(false))).Append(';');
        }
        stamp.Append(await NativeMigrationConsumerSession.EvidenceAsync(snapshot, runtime, token).ConfigureAwait(false));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stamp.ToString())));
    }

    public async Task<MigrationProjectInspection> InspectAsync(MigrationWorkflowProject project, CancellationToken token)
    {
        var config = await FindAsync(project.ConfigId).ConfigureAwait(false);
        MigrationProjectInspection Block(MigrationProjectPhase phase, string reason) => new(project.ConfigId,
            config is null ? "" : NativeHistoryConfigLease.Signature(config), config is null ? "" : new ConfigImportTransactionStore(ConfigService.ConfigFilePath).PendingToken(config.Id) ?? "", [], [])
            { BlockingPhase = phase, Diagnostics = [reason], CloudEnabled = config?.Cloud.Enabled == true,
                CurrentPaths = config is null ? null : MigrationWorkflowCoordinator.PathsFor(config) };
        if (config is null) return Block(MigrationProjectPhase.AwaitingConfiguration, I18n.GetString("Migration_AwaitingConfig"));
        if (DataMigrationService.IsAwaitingHistory(config)) return Block(MigrationProjectPhase.AwaitingHistory, I18n.GetString("Migration_AwaitingHistory"));
        var pathErrors = MigrationProjectSetupService.Check(config, requireExecutionReady: false);
        if (pathErrors.Count > 0 || config.SourceFolders.Any(f => !Directory.Exists(f.Path)))
            return Block(MigrationProjectPhase.AwaitingPaths, string.Join(Environment.NewLine, pathErrors.Append(I18n.GetString("MigrationWizard_CheckPaths"))));
        var context = await DataMigrationService.PrepareRecoveryAsync(config, token).ConfigureAwait(false);
        foreach (var selected in project.ArchiveSelections.Where(s => !context.Replicas.Candidates.Any(c => c.RepresentationId.ToString() == s.RepresentationId && c.Path == s.Path)))
        {
            if (!File.Exists(selected.Path)) continue;
            var candidate = await MigrationWorkflowCoordinator.ReadCandidateAsync(project, selected.RepresentationId, selected.Path, token).ConfigureAwait(false);
            if (candidate.Sha256 != selected.Sha256 || candidate.Size != selected.Size) continue;
            context = context with { Replicas = context.Replicas with { Candidates = context.Replicas.Candidates.Add(new(new(Guid.Parse(selected.RepresentationId)), candidate.Path, candidate.Size, candidate.Sha256, candidate.IdentityVerified)) } };
        }
        var graph = await context.Runtime.Query.GetAllRepresentationsAsync(token).ConfigureAwait(false);
        var versions = await context.Runtime.Query.GetAllVersionsAsync(token).ConfigureAwait(false);
        if (versions.Count > 0 && !Directory.Exists(config.DestinationPath))
            return Block(MigrationProjectPhase.AwaitingPaths, I18n.GetString("MigrationWizard_CheckPaths"));
        var archives = ImmutableArray.CreateBuilder<MigrationArchiveChoice>();
        var incoming = graph.Any(NativePluginArtifactBackend.IsSupported)
            ? await NativeMigrationConsumerSession.IncomingAsync(config, token).ConfigureAwait(false) : null;
        var localCatalog = (await context.Runtime.LocalReplicaCatalogStore.LoadAsync(token).ConfigureAwait(false)).Value;
        foreach (var representation in graph)
        {
            if (representation.Kind == RepresentationKind.PluginArtifact
                && (NativePluginArtifactBackend.IsSupported(representation)
                    && (incoming?.NativePayloads.IsDefault == false && incoming.NativePayloads.Any(p => p.RepresentationId == representation.RepresentationId)
                        || localCatalog?.Entries.Any(e => e.RepresentationId == representation.RepresentationId) == true)
                    || !NativePluginArtifactBackend.IsSupported(representation) && graph.Any(r => r.VersionId == representation.VersionId && r.Kind != RepresentationKind.PluginArtifact))) continue;
            var version = versions.Single(v => v.VersionId == representation.VersionId);
            var source = config.SourceFolders.SingleOrDefault(f => new SourceId(Guid.Parse(f.Id)) == version.SourceId);
            var candidates = context.Replicas.Candidates.Where(c => c.RepresentationId == representation.RepresentationId).ToArray();
            var choices = ImmutableArray.CreateBuilder<MigrationArchiveCandidate>();
            foreach (var candidate in candidates)
            {
                bool verified = false;
                if (!candidate.IdentityVerified && !config.IsEncrypted)
                    verified = (await BackupPasswordPreparationService.CreateBackend(config).VerifyAsync(representation, candidate.Path, token).ConfigureAwait(false)).Success;
                choices.Add(new(candidate.Path, candidate.Size, candidate.StorageSha256, candidate.IdentityVerified, verified, File.GetLastWriteTimeUtc(candidate.Path)));
            }
            archives.Add(new(representation.RepresentationId.ToString(), source?.DisplayName ?? version.SourceDescriptorSnapshot.DisplayName,
                representation.RepresentationSpecificMetadata.GetValueOrDefault("fileName")
                    ?? representation.RepresentationSpecificMetadata.GetValueOrDefault("legacyFileName")
                    ?? I18n.GetString("MigrationWizard_ArchiveFile"), choices.ToImmutable())
            { HasHashMismatch = context.Replicas.ConflictingCandidates.Any(c => c.RepresentationId == representation.RepresentationId) });
        }
        var branches = context.Continuation.Sources.Select(s => new MigrationBranchChoice(s.SourceId.ToString(),
            config.SourceFolders.Single(f => Guid.Parse(f.Id) == s.SourceId.Value).DisplayName, s.HasHistory, s.RequiresReconciliation,
            s.SuggestedUpdateId?.ToString(), [.. s.Candidates.Select(c => new MigrationBranchCandidate(c.UpdateId.ToString(), c.Name, c.VersionId.ToString()))]));
        var result = new MigrationProjectInspection(project.ConfigId, NativeHistoryConfigLease.Signature(config), new ConfigImportTransactionStore(ConfigService.ConfigFilePath).PendingToken(config.Id) ?? "",
            archives.ToImmutable(), [.. branches]) { Context = context, CloudEnabled = config.Cloud.Enabled, CurrentPaths = MigrationWorkflowCoordinator.PathsFor(config) };
        if (await NativeMigrationConsumerSession.RequiresCredentialAsync(config, context.Runtime, token).ConfigureAwait(false))
        {
            var stored = EncryptionService.RetrievePassword(config.Id);
            if (stored is null || !await VerifyCredentialAsync(context, project, stored, token).ConfigureAwait(false))
                result = result with { BlockingPhase = MigrationProjectPhase.AwaitingPassword, Diagnostics = [I18n.GetString("Migration_PasswordPending")] };
        }
        return result;
    }

    private static async Task<bool> VerifyCredentialAsync(DataMigrationRecoveryContext context, MigrationWorkflowProject project, string password, CancellationToken token)
    {
        var catalog = (await context.Runtime.LocalReplicaCatalogStore.LoadAsync(token).ConfigureAwait(false)).Value;
        var unique = context.Replicas.Candidates.GroupBy(c => c.RepresentationId).Select(g =>
            g.SingleOrDefault(c => project.ArchiveSelections.Any(s => s.RepresentationId == c.RepresentationId.ToString() && s.Path == c.Path && s.Sha256 == c.StorageSha256))
                ?? (g.Count() == 1 ? g.Single() : null)).Where(c => c is not null).Select(c => c!);
        var entries = (catalog?.Entries ?? []).Concat(unique.Select(c => new FolderRewind.History.LocalState.LocalReplicaCatalogEntry(c.RepresentationId,
            LocalReplicaId.New(), FolderRewind.History.LocalState.LocalReplicaLocator.ControlledAbsolute(c.Path), DateTimeOffset.UtcNow)));
        var graph = await context.Runtime.Query.GetAllRepresentationsAsync(token).ConfigureAwait(false);
        var environment = new RepresentationEnvironment(entries, [], []);
        return await NativeMigrationConsumerSession.VerifyCredentialAsync(context.Snapshot, context.Runtime,
            BackupPasswordPreparationService.CreateBackend(context.Snapshot, password), graph, environment, token).ConfigureAwait(false);
    }

    public async Task<MigrationWorkflowRecovery> RecoverAsync(MigrationProjectInspection inspection, MigrationRecoveryDecision decision, CancellationToken token)
    {
        var context = (DataMigrationRecoveryContext)inspection.Context!;
        var candidates = decision.Archives.Select(a => context.Replicas.Candidates.Single(c => c.RepresentationId.ToString() == a.RepresentationId
            && c.Path == a.Path && c.Size == a.Size && c.StorageSha256 == a.Sha256)).ToArray();
        var selections = decision.Branches.Select(b => new HistoryContinuationSelection(new(Guid.Parse(b.SourceId)), b.UpdateId is null ? null : new BranchUpdateId(Guid.Parse(b.UpdateId)))).ToArray();
        var result = await DataMigrationService.CompleteRecoveryAsync(context, candidates, selections, token).ConfigureAwait(false);
        return new(result.Replicas.Versions.Count(v => v.Readiness == HistoryReadiness.Ready), result.Replicas.Versions.Length,
            result.Workspace.SourceBaselines.Count(s => s.RequiresFullCapture), result.CredentialReady,
            [.. result.Replicas.Failures.Select(f => f.Diagnostic)], await CaptureEvidenceAsync(context.Runtime, context.Snapshot, token).ConfigureAwait(false));
    }

    public async Task<MigrationWorkflowPermission> InspectPermissionsAsync(MigrationWorkflowProject project, CancellationToken token)
    {
        var config = await FindAsync(project.ConfigId).ConfigureAwait(false) ?? throw new InvalidOperationException(I18n.GetString("Migration_AwaitingConfig"));
        var assessment = await MigrationBatchRecoveryService.CheckProjectAsync(config, token).ConfigureAwait(false);
        var cloudConfigured = MigrationBatchRecoveryService.HasCloudConfiguration(config);
        return new(assessment.CanConfirmBackup, cloudConfigured && assessment.CanConfirmCloud, config.Cloud.Enabled,
            assessment.Backup == MigrationCapabilityStatus.Released, assessment.Cloud == MigrationCapabilityStatus.Released,
            [.. new[] { assessment.BackupReason, assessment.CloudReason }.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct()])
        { CloudConfigured = cloudConfigured };
    }

    public async Task GrantAsync(MigrationWorkflowProject project, CancellationToken token)
    {
        var config = await FindAsync(project.ConfigId).ConfigureAwait(false) ?? throw new InvalidOperationException(I18n.GetString("Migration_AwaitingConfig"));
        if (!HasApprovedAdoptionBackup(config) && NativeHistoryConfigLease.Signature(config) != project.ConfigurationSignature)
            throw new InvalidOperationException(I18n.GetString("Migration_CheckExpired"));
        var assessment = await MigrationBatchRecoveryService.CheckProjectAsync(config, token).ConfigureAwait(false);
        if (project.CloudSelected && !MigrationBatchRecoveryService.HasCloudConfiguration(config))
            throw new InvalidOperationException(I18n.GetString("Migration_CloudBindingRequired"));
        if (project.BackupSelected && assessment.Backup == MigrationCapabilityStatus.Blocked || project.CloudSelected && assessment.Cloud == MigrationCapabilityStatus.Blocked)
            throw new InvalidOperationException(string.Join(Environment.NewLine, new[] { assessment.BackupReason, assessment.CloudReason }.Where(s => !string.IsNullOrWhiteSpace(s))));
        var result = await MigrationBatchRecoveryService.ResumeAsync([new(assessment, project.BackupSelected, project.CloudSelected)], token).ConfigureAwait(false);
        var failure = result.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.Diagnostic));
        if (failure is not null) throw new InvalidOperationException(failure.Diagnostic);
    }
}
