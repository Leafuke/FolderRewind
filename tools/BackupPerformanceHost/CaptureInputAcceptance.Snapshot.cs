using FolderRewind.History.Application;
using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services;
using FolderRewind.Services.Plugins.V3;
using System.Text.Json;
using static FolderRewind.PerformanceHost.Program;

namespace FolderRewind.PerformanceHost;

internal static partial class CaptureInputAcceptance
{
    internal static async Task VerifyPolicySnapshotAsync()
    {
        var provider = new PolicyProvider();
        var id = PolicyProvider.Id;
        var label = new LocalizedText("Policy", new Dictionary<string, string>());
        var manifest = new PluginManifestContract(id, "1.0.0", PluginApiVersion.HostVersion, "fixture.dll", "Fixture",
            label, label, [new(provider.Kind, label, label, "", BackupFallbackPolicy.Block, RestoreCoordinationPolicy.None)],
            "fixture.json", [], [PluginCapabilityKind.FilePolicy, PluginCapabilityKind.BackupConsistency,
                PluginCapabilityKind.BackupRunCoordination], [], [], [], false);
        var activation = await PluginV3RuntimeService.ActivateAsync(new(id, () => provider, new(id, new Dictionary<string, JsonElement>()), [],
            new UnusedHost(), new ActivationStore(), manifest));
        Require(activation.Success, "Cannot activate policy fixture: " + JsonSerializer.Serialize(activation.Diagnostics));
        try
        {
            ConfigService.CurrentConfig.GlobalSettings.EnableNotices = false;
            var config = new BackupConfig { Name = "policy-snapshot", DestinationPath = Path.Combine(Root, "archives"),
                Kind = new() { OwnerId = id.Value, KindId = provider.Kind.KindId }, RequiredPluginId = id.Value };
            config.Archive.Mode = BackupMode.Full;
            config.ProviderStates[id.Value] = new() { SchemaVersion = 1, Data = JsonSerializer.SerializeToElement(new { revision = 1 }) };
            foreach (var name in new[] { "first", "second" })
            {
                var folder = new ManagedFolder { DisplayName = name, Path = CreateInput(name) };
                folder.ProviderStates[id.Value] = new() { SchemaVersion = 1, Data = JsonSerializer.SerializeToElement(new { name }) };
                config.SourceFolders.Add(folder);
            }
            ConfigService.CurrentConfig.BackupConfigs.Add(config);
            Require((await ConfigService.SaveAsync()).Success, "Could not persist policy fixture.");
            var changing = config.SourceFolders[1];
            var backup = BackupService.BackupConfigAsync(config, BackupInvocationOptions.ForInternal());
            await provider.Prepared.Task.WaitAsync(TimeSpan.FromSeconds(10));
            try
            {
                changing.Path = CreateInput("replacement");
                config.ProviderStates[id.Value].Data = JsonSerializer.SerializeToElement(new { revision = 2 });
            }
            finally { provider.Resume.TrySetResult(); }
            var result = await backup;
            Require(result.IsSuccessful && result.CreatedNewArchive, "Readmission failed: " + result.Outcome);
            Require(provider.Sessions.Count == 2 && provider.Sessions.All(s => s.Completed == 1 && s.Disposed == 1)
                && provider.Sessions[0].Consumed.Count == 0 && provider.Sessions[1].Consumed.Count == 2,
                "Stale coordination admitted a capture or session completion was duplicated.");
            Require(provider.ReadsSealed == 2 && provider.LeasesDisposed == 2, "Incorrect read or lease lifetime.");
            Require(provider.Sessions[0].Request.Config.ProviderStates.Values.Single().Data.GetProperty("revision").GetInt32() == 1
                && provider.Sessions[1].Request.Config.ProviderStates.Values.Single().Data.GetProperty("revision").GetInt32() == 2
                && provider.Sessions[1].Request.Config.Folders[1].Path == changing.Path, "Readmission reused the wrong provider state or path.");
            Require(BackupService.ActiveTasks.Where(t => t.ConfigId == config.Id && t.IsSourceBackup).All(t => t.IsCompleted),
                "Readmission left a source task running.");
            var history = NativeHistoryCoreGateway.GetRequiredRuntime(config.Id);
            var versions = await history.Query.GetAllVersionsAsync();
            Require(versions.Count == 2 && versions.Select(v => v.CreatedByRunId).Distinct().Count() == 1, "Duplicate source facts.");
            foreach (var source in config.SourceFolders)
            {
                var version = versions.Single(v => v.SourceId.Value == Guid.Parse(source.Id));
                var cache = await history.CaptureBaselines.LoadAsync(version.SourceId);
                Require(version.SourceDescriptorSnapshot.PathHint == source.Path && cache is not null && cache.FileStates.Count == 1
                    && !cache.FileStates.ContainsKey(source.DisplayName + ".txt"), "Source policy leaked to a different folder.");
            }
            Require(config.Filters.Blacklist.Count == 0, "Policy changed the original project.");
            var scopes = HistoryOperationDiagnostics.GetRecent();
            var transaction = scopes.Last(s => s.Operation == "backup");
            var coordination = scopes.Last(s => s.InclusivePhases.ContainsKey("backup-coordination-prepare"));
            Require(transaction.Counters["runtime-config-clones"] == 1 && transaction.Counters["plugin-config-snapshots"] == 1
                && coordination.Counters["runtime-config-clones"] == 2 && coordination.Counters["plugin-config-snapshots"] == 2,
                "Expected one detached snapshot per pass, including readmission.");
            await File.WriteAllTextAsync(Path.Combine(Root, "policy-snapshot.json"),
                JsonSerializer.Serialize(new { coordination, transaction, provider.ReadsSealed, provider.LeasesDisposed }));
        }
        finally { await PluginV3RuntimeService.DeactivateAsync(id); }

        static string CreateInput(string name)
        {
            var path = Directory.CreateDirectory(Path.Combine(Root, "inputs", name)).FullName;
            File.WriteAllText(Path.Combine(path, "first.txt"), "first " + name);
            File.WriteAllText(Path.Combine(path, "second.txt"), "second " + name);
            return path;
        }
    }

    private sealed class PolicyProvider : IFolderRewindPlugin, IBackupRunCoordinationCapability, IBackupConsistencyCapability, IFilePolicyCapability
    {
        internal static readonly PluginId Id = new("test.policy-snapshot");
        internal List<Session> Sessions { get; } = [];
        internal TaskCompletionSource Prepared { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int LeasesDisposed { get; set; }
        internal int ReadsSealed { get; set; }
        public ConfigKindRef Kind => new(new(Id.Value), "policy");
        public ValueTask<PluginActivationResult> ActivateAsync(IPluginActivationContext context, CancellationToken token)
        { context.RegisterCapability<IFilePolicyCapability>(this); return ValueTask.FromResult(PluginActivationResult.Empty); }
        public ValueTask DeactivateAsync(CancellationToken token) => ValueTask.CompletedTask;
        public ValueTask<FilePolicyResult> ResolveAsync(FilePolicyRequest request, PluginInvocationContext context)
        {
            var config = request.Config;
            Require(config.Folders.Count == 2 && config.Folders.Single(f => f.FolderId == request.Folder.FolderId) == request.Folder
                && request.Folder.ProviderStates.Values.Single().Data.GetProperty("name").GetString() == request.Folder.DisplayName,
                "The provider did not see the complete project and scoped state.");
            if (config.Folders is IList<FolderSnapshot> folders)
            {
                try { folders[0] = folders[1]; throw new IOException("A plugin could mutate the shared folder list."); }
                catch (NotSupportedException) { }
            }
            if (request.Folder.ProviderStates is IDictionary<StateOwnerId, ProviderStateSnapshot> state)
            {
                try { state.Clear(); throw new IOException("A plugin could mutate shared state."); }
                catch (NotSupportedException) { }
            }
            return ValueTask.FromResult(new FilePolicyResult([request.Folder.DisplayName + ".txt"], [], []));
        }
        public async ValueTask<IBackupRunCoordinationSession> CreateSessionAsync(BackupRunCoordinationRequest request, PluginInvocationContext context)
        {
            var session = new Session(this, request);
            Sessions.Add(session);
            if (Sessions.Count == 1)
            {
                Prepared.TrySetResult();
                await Resume.Task.WaitAsync(context.OperationCancellation);
            }
            return session;
        }
        public ValueTask<BackupCoordinationStatus> GetStatusAsync(PluginInvocationContext context)
            => ValueTask.FromResult(new BackupCoordinationStatus(BackupCoordinationState.Ready, []));
        public ValueTask<PluginCommandResult> ResetAsync(PluginInvocationContext context) => throw new NotSupportedException();
        public ValueTask<IConsistencyLease> AcquireAsync(BackupConsistencyRequest request, PluginInvocationContext context)
            => throw new InvalidOperationException("The run coordinator must own captures.");
        internal sealed class Session(PolicyProvider provider, BackupRunCoordinationRequest request) : IBackupRunCoordinationSession
        {
            internal BackupRunCoordinationRequest Request { get; } = request;
            internal HashSet<Guid> Consumed { get; } = [];
            internal int Completed, Disposed;
            public bool RequiresExclusiveKnotLinkSession => false;
            public CancellationToken CaptureCancellation => CancellationToken.None;
            public IReadOnlyList<PluginDiagnostic> Diagnostics => [];
            public ValueTask<IConsistencyLease> AcquireSourceAsync(BackupConsistencyRequest input, PluginInvocationContext context)
            {
                Require(Consumed.Add(input.Folder.FolderId) && Request.Config.Folders.Select(f => f.Path).SequenceEqual(input.Config.Folders.Select(f => f.Path))
                    && !ReferenceEquals(Request.Config, input.Config), "Inconsistent coordination and capture views.");
                return ValueTask.FromResult<IConsistencyLease>(new Lease(provider, input.Folder.Path));
            }
            public void ReportSourceReadCompleted(Guid folderId) { provider.ReadsSealed++; }
            public ValueTask<IReadOnlyList<PluginDiagnostic>> CompleteAsync(BackupRunCoordinationCompletion completion, CancellationToken token)
            { Completed++; return ValueTask.FromResult<IReadOnlyList<PluginDiagnostic>>([]); }
            public ValueTask DisposeAsync() { Disposed++; return ValueTask.CompletedTask; }
        }
        private sealed class Lease(PolicyProvider provider, string path) : IConsistencyLease
        {
            public string SourcePath => path;
            public IReadOnlyList<PluginDiagnostic> Diagnostics => [];
            public ValueTask DisposeAsync() { provider.LeasesDisposed++; return ValueTask.CompletedTask; }
        }
    }
}
