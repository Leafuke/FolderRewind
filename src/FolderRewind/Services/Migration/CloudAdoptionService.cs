using FolderRewind.History.Application;
using FolderRewind.History.Cloud;
using FolderRewind.History.Domain;
using FolderRewind.History.LocalState;
using FolderRewind.History.Merge;
using FolderRewind.History.Representation;
using FolderRewind.History.Retention;
using FolderRewind.History.Storage;
using FolderRewind.Models;
using FolderRewind.Plugin.Runtime.IO;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal sealed record CloudAdoptionSelection(string Name, string Parent, ImmutableArray<CloudAdoptionSource> Sources,
    string KindOwner, string KindId, bool IsEncrypted, string? ExistingRevision = null);
internal sealed record CloudAdoptionResult(HistoryConfigId ConfigId, string? WorkflowId, bool ExistingProject);

internal static class CloudAdoptionService
{
    internal static async Task<CloudAdoptionResult> BeginAsync(CloudAdoptionHistory preview, CloudAdoptionSelection selection,
        ICloudRepositoryDiscoveryReader reader, RcloneExecutionContext connection, CancellationToken token)
    {
        var directory = ConfigService.ConfigDirectory;
        if (preview.Target != CloudRepositoryDiscoveryTarget.FromConnection(connection, preview.Target.ProfileId, preview.Target.ProfileRevision))
            throw new InvalidOperationException(I18n.GetString("CloudSetup_ConnectionChanged"));
        var current = await CloudAdoptionHistoryReader.ReadAsync(preview.Target, preview.Repository, reader, token).ConfigureAwait(false);
        if (current.Fingerprint != preview.Fingerprint) throw new InvalidOperationException(I18n.GetString("CloudAdoption_HistoryChanged"));
        connection.RequireUnchanged();
        var id = current.Repository.ConfigId;
        var projects = await MigrationBatchRecoveryService.CaptureAsync().ConfigureAwait(false);
        if (projects.SingleOrDefault(project => id.Matches(project.Id)) is { } existing)
        {
            if (selection.ExistingRevision is null || existing.ConfigRevision != selection.ExistingRevision)
                throw new InvalidOperationException(I18n.GetString("SettingsProject_Stale"));
            await ReconnectAsync(existing, current.Target, token).ConfigureAwait(false);
            return new(id, null, true);
        }
        if (selection.ExistingRevision is not null) throw new InvalidOperationException(I18n.GetString("SettingsProject_Stale"));
        await using var operation = await NativeHistoryConfigurationOperationGate.EnterHistoryAsync(id, token).ConfigureAwait(false);
        ValidateLocalIdentities(await MigrationBatchRecoveryService.CaptureAsync().ConfigureAwait(false), id, selection.Name, selection.Sources);
        var branches = selection.Sources.Select(selected =>
        {
            if (!Guid.TryParse(selected.SourceId, out var sourceId)) throw new InvalidDataException(I18n.GetString("CloudAdoption_InvalidSources"));
            var origin = current.Sources.SingleOrDefault(candidate => candidate.SourceId.Value == sourceId)
                ?? throw new InvalidDataException(I18n.GetString("CloudAdoption_InvalidSources"));
            return origin.Branches.SingleOrDefault(branch => branch.UpdateId.ToString() == selected.BranchUpdateId)
                ?? throw new InvalidDataException(I18n.GetString("CloudAdoption_BranchRequired"));
        }).ToArray();
        var old = CloudAdoptionStateStore.Load(directory, id);
        var format = old?.FormatVersion ?? 2;
        var plannedRoot = AdoptionRoot(selection.Parent, id, format);
        var project = BuildProject(current.Target, id, selection, plannedRoot);
        var setupError = BackupSetupCoordinator.ValidateSources(project, project.SourceFolders, []);
        if (setupError.Length != 0) throw new InvalidOperationException(setupError);
        await ValidateKindAsync(project, token).ConfigureAwait(false);
        var permission = old?.Token ?? CloudAdoptionStateStore.PendingTokenForResume(directory, id) ?? Guid.NewGuid().ToString("N");
        var transaction = new ConfigImportTransactionStore(ConfigService.ConfigFilePath);
        var intent = new CloudAdoptionIntent(format, id, permission, current.Target, current.Repository.Folder, project.Name,
            selection.Parent, selection.Sources, selection.KindOwner, selection.KindId, selection.IsEncrypted, current.Fingerprint);
        if (old is not null && transaction.ImportForWorkflow(permission, out var previousActivation)?.Status == ConfigImportStatus.StagedRequiresRestart)
        {
            if ((intent with { Sources = old.Sources, Phase = old.Phase, ActivationId = old.ActivationId }) != old
                || !intent.Sources.SequenceEqual(old.Sources))
                throw new InvalidOperationException(I18n.GetString("CloudAdoption_PendingOtherSelection"));
            WriteWorkflowIfMissing(old with { ActivationId = previousActivation, Phase = CloudAdoptionPhase.ConfigurationStaged }, project);
            return new(id, permission, false);
        }
        if (old is not null && (old.Phase == CloudAdoptionPhase.Active || old.Target.Key != intent.Target.Key))
            throw new InvalidOperationException(I18n.GetString("CloudAdoption_PendingOtherSelection"));
        if (transaction.Result.Status is ConfigImportStatus.StagedRequiresRestart or ConfigImportStatus.Activating)
            throw new InvalidOperationException(I18n.GetString("CloudAdoption_ActivationBusy"));
        token.ThrowIfCancellationRequested();
        CloudAdoptionStateStore.Begin(directory, intent);
        project.CloudAdoptionPermissionId = intent.Token;

        using var reservation = ProjectBackupRootReservation.Reserve(plannedRoot, id);
        using (await ProjectArchiveStorage.Ownership.PinAsync(id, [reservation.Root], token).ConfigureAwait(false)) { }
        reservation.Record(directory);
        reservation.Keep();
        project.DestinationPath = reservation.Root;
        var paths = HistoryRepositoryPaths.ForConfigDirectory(directory, id);
        RequireCompatibleRepository(paths, id);
        using (var repository = new FileHistoryRepository(id, paths))
        {
            await repository.InitializeAsync(token).ConfigureAwait(false);
            var existingPacks = await repository.ReadAllPacksAsync(token).ConfigureAwait(false);
            new HistoryRepositoryValidator(new HistoryPackCodec()).Validate(id, existingPacks.Concat(current.Packs));
            new HistoryMigrationStateStore(id, paths.LocalStateRoot).MarkImported();
            await repository.ImportAsync(current.Packs.Select(pack => (ReadOnlyMemory<byte>)pack.OriginalBytes), token).ConfigureAwait(false);
        }
        intent = intent with { Phase = CloudAdoptionPhase.HistoryInstalled };
        CloudAdoptionStateStore.Save(directory, intent);
        await using (var runtime = new HistoryRuntime(new FileHistoryRepository(id, paths)))
        {
            await runtime.InitializeReadableAsync(token).ConfigureAwait(false);
            var tips = HistoryBranchProjection.Build(await runtime.Query.GetAllBranchUpdatesAsync(token).ConfigureAwait(false));
            if (branches.Any(selected => !tips.Any(branch => branch.BranchId == selected.BranchId
                && !branch.IsDeleted && !branch.IsMultiTip && branch.Tips.Single().UpdateId == selected.UpdateId)))
                throw new InvalidOperationException(I18n.GetString("CloudAdoption_HistoryChanged"));
            await new HistoryMigrationInitializationService(runtime).InitializeInsideOperationAsync(selection.Sources.Select(s => new SourceId(Guid.Parse(s.SourceId))),
                operation, [], token).ConfigureAwait(false);
            using var remoteAccess = await reader.AcquireAsync(token).ConfigureAwait(false);
            await PrepareTipReplicasAsync(project, runtime, branches, connection, token).ConfigureAwait(false);
        }
        var selectedHints = selection.Sources.Zip(branches).Select(pair =>
            new WorkspaceSourceBaseline(new SourceId(Guid.Parse(pair.First.SourceId)), null, WorkspaceBaselineRelation.Unknown,
                pair.Second.BranchId, pair.Second.UpdateId, pair.Second.CheckpointId, RequiresFullCapture: true));
        var transferredProject = new HistoryTransferProject(id, project.Name,
            [.. selection.Sources.Select(s => new HistoryTransferSource(new SourceId(Guid.Parse(s.SourceId)), s.Name, s.LocalPath))],
            current.Packs.SelectMany(pack => pack.Pack.Objects).Where(o => o.Kind == HistoryObjectKinds.SourceVersion).DistinctBy(o => o.Id).Count(),
            branches.Length,
            current.Packs.ToImmutableSortedDictionary(p => p.Pack.PackId.ToString(), p => HistoryPackCodec.ComputeSha256(p.OriginalBytes), StringComparer.Ordinal))
        { Migration = new(project.DestinationPath, [], [.. selectedHints], [], PayloadDirectories: [], NativePayloads: [], NativeObjects: []) };
        DataMigrationStateStore.Save(directory, new(1, transferredProject, current.Fingerprint, ""));
        var last = await CloudAdoptionHistoryReader.ReadAsync(current.Target, current.Repository, reader, token).ConfigureAwait(false);
        if (last.Fingerprint != current.Fingerprint)
            throw new InvalidOperationException(I18n.GetString("CloudAdoption_HistoryChanged"));
        reservation.Verify();
        connection.RequireUnchanged();
        var staged = await ConfigService.StageCloudAdoptionAsync(intent, project, token).ConfigureAwait(false);
        if (!staged.Success || transaction.StagedImportId is not { } activation)
            throw new InvalidOperationException(staged.Diagnostic);
        intent = intent with { Phase = CloudAdoptionPhase.ConfigurationStaged, ActivationId = activation };
        CloudAdoptionStateStore.Save(directory, intent);
        WriteWorkflowIfMissing(intent, project);
        return new(id, intent.Token, false);
    }

    internal static void ValidateLocalIdentities(IEnumerable<BackupConfig> projects, HistoryConfigId id, string name,
        ImmutableArray<CloudAdoptionSource> sources)
    {
        if (projects.Any(project => id.Matches(project.Id)))
            throw new InvalidOperationException(I18n.GetString("SettingsProject_Stale"));
        if (string.IsNullOrWhiteSpace(name) || projects.Any(c => StringComparer.OrdinalIgnoreCase.Equals(c.Name.Trim(), name.Trim())))
            throw new InvalidOperationException(I18n.GetString("CloudAdoption_NameConflict"));
        if (sources.IsDefaultOrEmpty || sources.Any(s => !Guid.TryParse(s.SourceId, out var source) || source == Guid.Empty
                || !Path.IsPathFullyQualified(s.LocalPath) || string.IsNullOrWhiteSpace(s.Name))
            || sources.Select(s => Guid.Parse(s.SourceId)).Distinct().Count() != sources.Length)
            throw new InvalidOperationException(I18n.GetString("CloudAdoption_InvalidSources"));
        var occupied = projects.SelectMany(project => project.SourceFolders).Where(folder => Guid.TryParse(folder.Id, out _))
            .Select(folder => Guid.Parse(folder.Id)).ToHashSet();
        if (sources.Any(s => occupied.Contains(Guid.Parse(s.SourceId))))
            throw new InvalidOperationException(I18n.GetString("CloudAdoption_SourceConflict"));
    }

    private static BackupConfig BuildProject(CloudRepositoryDiscoveryTarget target, HistoryConfigId id, CloudAdoptionSelection selection, string destination)
    {
        var project = new BackupConfig
        {
            Id = Guid.Parse(id.Value).ToString("D"),
            Name = selection.Name.Trim(),
            DestinationPath = destination,
            Kind = new() { OwnerId = selection.KindOwner, KindId = selection.KindId },
            SourceFolders = new ObservableCollection<ManagedFolder>(selection.Sources.Select(source => new ManagedFolder
            { Id = Guid.Parse(source.SourceId).ToString("D"), DisplayName = source.Name.Trim(), Path = source.LocalPath })),
            HistoryRepositoryBinding = new() { FormatVersion = HistoryRepositoryDescriptor.CurrentFormatVersion },
            IsEncrypted = selection.IsEncrypted
        };
        if (target.ProfileId is { } profileId)
        {
            var profile = ConfigService.CurrentConfig.CloudConnections.SingleOrDefault(p => p.Id == profileId && p.ProfileRevision == target.ProfileRevision)
                ?? throw new InvalidOperationException(I18n.GetString("CloudSetup_ConnectionChanged"));
            CloudConnectionEditPolicy.ValidateScope(profile, [project.Id]);
            project.Cloud.ConnectionProfileId = profileId;
            project.Cloud.RemotePathSuffix = CloudRemotePath.Split(target.RemoteRoot).Suffix;
            project.Cloud.BindingRevision = Guid.NewGuid().ToString("N");
            project.Cloud.ReadableEvidence = target.TargetRevision + "|" + target.RemoteRoot;
        }
        return project;
    }

    private static async Task ValidateKindAsync(BackupConfig project, CancellationToken token)
    {
        foreach (var source in project.SourceFolders)
        {
            var resolution = await Plugins.V3.PluginV3BackupSourceResolver.ResolveAsync(project, source, token).ConfigureAwait(false);
            if (resolution.IsBoundaryBlocked)
                throw new InvalidOperationException(I18n.GetString("Migration_RuntimePending"));
        }
    }

    private static async Task ReconnectAsync(BackupConfig project, CloudRepositoryDiscoveryTarget target, CancellationToken token)
    {
        if (target.ProfileId is not { } id)
            throw new InvalidOperationException(I18n.GetString("CloudAdoption_UseSavedConnection"));
        var persistence = new CloudSetupPersistence();
        var profile = await UiDispatcherService.RunOnUiAsync(() => persistence.FindProfile(id)).ConfigureAwait(false);
        if (profile?.ProfileRevision != target.ProfileRevision || profile is null)
            throw new InvalidOperationException(I18n.GetString("CloudSetup_ConnectionChanged"));
        await UiDispatcherService.RunOnUiAsync(async () =>
        {
            var result = await persistence.BindProjectAsync(new(profile, project.Id, target.RemoteRoot,
                target.TargetRevision + "|" + target.RemoteRoot, "", project.ConfigRevision), token);
            if (!result.Success) throw result.Error ?? new InvalidOperationException(I18n.GetString("CloudWizard_BindingFailed"));
        }).ConfigureAwait(false);
    }

    private static void RequireCompatibleRepository(HistoryRepositoryPaths paths, HistoryConfigId id)
    {
        if (!File.Exists(paths.DescriptorPath)) return;
        if (HistoryRepositoryDescriptor.Parse(File.ReadAllBytes(paths.DescriptorPath)).ConfigId != id)
            throw new InvalidDataException("The existing local repository belongs to another project.");
        new HistoryPackImportJournalStore(id, paths).RequireRecovered();
        new HistoryTransactionJournalStore(paths).RequireRecovered();
        HistoryRestoreTransactionJournalStore.RequireRecovered(paths.TransactionsRoot);
        HistoryChainRewriteJournalStore.RequireRecovered(paths.LocalStateRoot);
    }

    private static async Task PrepareTipReplicasAsync(BackupConfig project, HistoryRuntime runtime,
        IReadOnlyList<HistoryContinuationCandidate> branches, RcloneExecutionContext connection, CancellationToken token)
    {
        // This explicit read prepares only selected tips and their dependencies, with no remote writes.
        var graph = (await runtime.Query.GetAllRepresentationsAsync(token).ConfigureAwait(false)).ToDictionary(item => item.RepresentationId);
        var catalog = (await runtime.LocalReplicaCatalogStore.LoadAsync(token).ConfigureAwait(false)).Value;
        var local = (catalog?.Entries ?? []).Where(entry => entry.Locator.Kind == LocalReplicaLocatorKind.ControlledAbsolutePath
            && (File.Exists(entry.Locator.AbsolutePath) || Directory.Exists(entry.Locator.AbsolutePath)))
            .Select(entry => entry.RepresentationId).ToHashSet();
        var archive = new SevenZipHistoryArchiveBackend(project, freezeInput: true);
        var representationRuntime = HistoryRepresentationRuntimeFactory.Create(project, runtime, archive);
        var replicas = new HistoryReplicaSyncService(runtime, new RcloneNativeHistoryTransport(connection),
            _ => throw new InvalidOperationException("Cloud adoption only reads the remote repository."));
        var payloadRoot = Path.Combine(runtime.Repository.Paths.LocalStateRoot, "adoption-payloads");
        DirectoryPathBoundary.RequireUnlinkedPath(payloadRoot, ConfigService.ConfigDirectory);
        Directory.CreateDirectory(payloadRoot);
        using var payloadLease = new DirectoryPathLease(payloadRoot);
        DirectoryPathBoundary.RequireUnlinkedPath(payloadRoot, ConfigService.ConfigDirectory);
        foreach (var tip in branches)
        {
            var version = await runtime.Query.GetVersionAsync(tip.VersionId, token).ConfigureAwait(false)
                ?? throw new InvalidDataException(I18n.GetString("CloudAdoption_HistoryChanged"));
            var assessment = await representationRuntime.AssessVersionAsync(tip.VersionId, graph.Values.ToArray(),
                await NativeHistoryApplicationService.BuildEnvironmentAsync(runtime, token).ConfigureAwait(false),
                AssessmentDepth.Fast, HistoryRecoveryPreview.FidelityFor(version), token).ConfigureAwait(false);
            if (assessment is not { Readiness: HistoryReadiness.PreparationRequired, Selected: { } selected }) continue;
            foreach (var item in ExactReplicaPreparation.Closure(graph[selected.RepresentationId], graph))
            {
                if (local.Contains(item.RepresentationId)) continue;
                foreach (var replica in await CloudReadOnlyRecoveryService.GetActiveCloudReplicasAsync(runtime, item.RepresentationId, token).ConfigureAwait(false))
                {
                    var manifest = new HistoryReplicaManifest(item.RepresentationId, replica.ReplicaId,
                        HistoryCloudReplicaValidity.ArtifactRoot(item), replica.ObjectKey, replica.ExpectedSize!.Value, replica.ExpectedStorageSha256!);
                    var downloaded = item.Kind == RepresentationKind.PluginArtifact
                        ? await new NativeArtifactReplicaService(Plugins.V3.NativeArtifactHostService.Store(project, archive), replicas)
                            .DownloadAsync(item, manifest, project.Id, version.SourceId.Value, token).ConfigureAwait(false)
                        : await replicas.DownloadAsync(manifest, Path.Combine(payloadRoot, item.RepresentationId + ".payload"), token).ConfigureAwait(false);
                    if (downloaded.Status != HistoryReplicaOperationStatus.Succeeded) continue;
                    local.Add(item.RepresentationId);
                    break;
                }
            }
        }
    }

    internal static void ReconcileActive(BackupConfig config)
    {
        if (config.CloudAdoptionPermissionId is not { } token) return;
        var directory = ConfigService.ConfigDirectory;
        var id = new HistoryConfigId(config.Id);
        _ = CloudAdoptionStateStore.RequiredToken(directory, id, token);
        var intent = CloudAdoptionStateStore.Load(directory, id)!;
        if (intent.Phase == CloudAdoptionPhase.Active)
        {
            WriteWorkflowIfMissing(intent, config);
            return;
        }
        var registry = new ConfigImportTransactionStore(ConfigService.ConfigFilePath);
        var actual = registry.PendingToken(config.Id);
        if (actual is null || intent.Phase < CloudAdoptionPhase.HistoryInstalled
            || intent.ActivationId.Length > 0 && intent.ActivationId != actual)
            throw new InvalidDataException("Cloud adoption activation does not match its confirmed project.");
        ValidatePendingConfiguration(config, intent);
        intent = intent with { Phase = CloudAdoptionPhase.Active, ActivationId = actual };
        CloudAdoptionStateStore.Save(directory, intent);
        WriteWorkflowIfMissing(intent, config);
    }

    private static string AdoptionRoot(string selected, HistoryConfigId id, int format)
        => format == 1 ? Path.Combine(ProjectBackupRootReservation.NormalizeRoot(selected), "project-" + HistoryRepositoryPaths.EncodeConfigPathSegment(id))
            : ProjectBackupRootReservation.NormalizeRoot(selected);

    internal static void ValidatePendingConfiguration(BackupConfig config, CloudAdoptionIntent intent)
    {
        var directory = ConfigService.ConfigDirectory;
        var id = new HistoryConfigId(config.Id);
        if (id != intent.ConfigId || intent.Phase < CloudAdoptionPhase.HistoryInstalled
            || config.CloudAdoptionPermissionId != CloudAdoptionStateStore.RequiredToken(directory, id, intent.Token)
            || config.Automation.AutoBackupEnabled || config.Cloud.Enabled || config.SourceFolders.Count != intent.Sources.Length
            || !intent.Sources.All(source => config.SourceFolders.Any(s => Guid.Parse(s.Id) == Guid.Parse(source.SourceId)
                && StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(s.Path), Path.GetFullPath(source.LocalPath))))
            || config.Kind.OwnerId != intent.KindOwner || config.Kind.KindId != intent.KindId || config.IsEncrypted != intent.IsEncrypted
            || !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(config.DestinationPath),
                AdoptionRoot(intent.Parent, id, intent.FormatVersion)))
            throw new InvalidDataException("Cloud adoption activation does not match its confirmed project or sources.");
        var paths = HistoryRepositoryPaths.ForConfigDirectory(directory, id);
        if (!File.Exists(paths.DescriptorPath)) throw new IOException("The adopted repository is missing.");
        RequireCompatibleRepository(paths, id);
        ProjectBackupRootReservation.RequireRecordedOwnership(config.DestinationPath, id, directory);
        var state = DataMigrationStateStore.Load(directory, id) ?? throw new InvalidDataException(I18n.GetString("Migration_RecoveryPending"));
        _ = CloudAdoptionLocalEvidence.ReadConfirmedTips(directory, intent, state);
    }

    private static void WriteWorkflowIfMissing(CloudAdoptionIntent intent, BackupConfig config)
    {
        var store = MigrationWorkflowCoordinator.Store;
        var previous = store.Load(intent.Token);
        if (previous is not null && previous.ActivationToken == intent.ActivationId) return;
        var project = new MigrationWorkflowProject(intent.ConfigId.Value, config.Name)
        {
            Paths = MigrationWorkflowCoordinator.PathsFor(config),
            ConfigImportId = intent.ActivationId,
            HistoryImported = true,
            BranchSelections = [.. intent.Sources.Select(source => new MigrationBranchSelection(source.SourceId, source.BranchUpdateId))]
        };
        store.Save(new(intent.Token, [project])
        {
            Stage = intent.Phase == CloudAdoptionPhase.Active ? MigrationWorkflowStage.NeedsAttention : MigrationWorkflowStage.AwaitingRestart,
            ImportCommitted = true,
            ActivationToken = intent.ActivationId
        });
    }
}
