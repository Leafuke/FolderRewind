using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using FolderRewind.Models;
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Plugin.Runtime.IO;
using FolderRewind.Services.Plugins.V3;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal sealed record ManagedCloudFolderRequest(string ProjectId, string SourceId, bool Upload, Guid? Job = null);
internal sealed record ManagedFolderLocation(string ProfileId, string Root, string Directory, string Revision);
internal sealed record ManagedFolderJob(Guid Id, ManagedCloudFolderRequest Request, ManagedFolderLocation Location,
    string Source, string Destination, DateTimeOffset Started, string State, string Detail)
{
    public string? ProjectRevision { get; init; }
    public bool Encrypted { get; init; }
}
internal sealed record ManagedFolderTarget(CloudConnectionProfile Profile, string Root, string Read, string Write)
{
    public override string ToString() => Profile.DisplayName + "  ·  " + Root;
    public ManagedFolderLocation Location(string relative) => new(Profile.Id, Root, relative, Profile.ProfileRevision);
}

internal sealed class ManagedFolderCloudTransfer(ManagedCloudFolderRequest request)
{
    internal static string Store => Path.Combine(ConfigService.ConfigDirectory, "folder-transfers");
    private static string JobFile(Guid id) => Path.Combine(Store, "managed", id.ToString("N") + ".job.json");
    private string Mapping => Path.Combine(Store, "sources", HistoryRepositoryPaths.EncodeConfigPathSegment(new(request.ProjectId)),
        HistoryRepositoryPaths.EncodeConfigPathSegment(new(request.SourceId)) + ".json");
    internal BackupConfig Project => ConfigService.CurrentConfig.BackupConfigs.Single(c => c.Id == request.ProjectId);
    internal ManagedFolder Source => Project.SourceFolders.Single(f => f.Id == request.SourceId);
    internal string DefaultDirectory => Project.Cloud.FolderTransferDirectory + "/" + Path.GetFileName(Path.TrimEndingDirectorySeparator(Source.Path));
    internal ManagedFolderLocation? LastLocation => Read<ManagedFolderLocation>(Mapping);
    private static T? Read<T>(string path) where T : class
    {
        if (!File.Exists(path)) return null;
        // Task history can read the previous record while the worker atomically replaces it.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return JsonSerializer.Deserialize<T>(stream, FolderTransferManifest.Json);
    }
    private static void Write<T>(string path, T value)
    {
        if (!Directory.Exists(Store)) FolderRewind.Plugin.Runtime.Artifacts.HostArtifactWorkspace.CreatePrivateDirectory(Store);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        AtomicFileService.Write(path, stream => JsonSerializer.Serialize(stream, value, FolderTransferManifest.Json));
    }
    internal static void Record(ManagedFolderJob job) => Write(JobFile(job.Id), job);
    internal static ManagedFolderJob? Find(Guid id) => Read<ManagedFolderJob>(JobFile(id));
    internal static IEnumerable<ManagedFolderJob> Jobs()
    {
        var directory = Path.Combine(Store, "managed");
        if (!Directory.Exists(directory)) yield break;
        foreach (var path in Directory.EnumerateFiles(directory, "*.job.json"))
        {
            ManagedFolderJob? job;
            try { job = Read<ManagedFolderJob>(path); }
            catch (Exception ex) when (ex is IOException or JsonException) { LogService.LogWarning(ex.Message, nameof(ManagedFolderCloudTransfer)); continue; }
            if (job is not null) yield return job;
        }
    }

    internal IEnumerable<ManagedFolderTarget> Targets()
    {
        var project = Project;
        foreach (var profile in ConfigService.CurrentConfig.CloudConnections.Where(p => p.OwnerProjectId == project.Id || p.Scope == CloudConnectionScope.Shared))
        {
            var bound = profile.Id == project.Cloud.ConnectionProfileId;
            var root = bound ? CloudConnectionCatalog.RemoteRoot(ConfigService.CurrentConfig, project) : profile.VerificationEvidence.Split('|', 2).Last();
            if (!root.StartsWith(profile.RemoteName + ":", StringComparison.Ordinal)) continue;
            var read = CloudConnectionResolver.VerifiedAccessEvidence(profile, root, false);
            var write = CloudConnectionResolver.VerifiedAccessEvidence(profile, root, true);
            if (bound)
            {
                if (project.Cloud.ReadableEvidence.Length != 0) read = project.Cloud.ReadableEvidence;
                if (project.Cloud.WritableEvidence.Length != 0) write = project.Cloud.WritableEvidence;
            }
            if (request.Upload ? write.Length != 0 : read.Length != 0 || write.Length != 0) yield return new(profile, root, read, write);
        }
    }

    private RcloneExecutionContext Open(ManagedFolderTarget selected)
    {
        var profile = selected.Profile;
        string exe = Path.IsPathFullyQualified(profile.ExecutablePath) ? profile.ExecutablePath : ConfigService.CurrentConfig.GlobalSettings.RcloneExecutablePath;
        var context = new RcloneExecutionContext(exe, profile.CredentialReference, profile.WorkingDirectory, selected.Root,
            ConfigService.RcloneTasksDirectory, CloudConnectionCatalog.IsManaged(profile.CredentialReference));
        void Require()
        {
            CloudSyncService.RequireMigrationCloudPermission(Project);
            var live = Targets().SingleOrDefault(p => p.Profile.Id == profile.Id && p.Root == selected.Root && p.Profile.ProfileRevision == profile.ProfileRevision);
            var evidence = context.TargetRevisionEvidence + "|" + selected.Root;
            if (live is null || live.Write != evidence && (request.Upload || live.Read != evidence))
                throw new InvalidOperationException(I18n.GetString("CloudSetup_ConnectionChanged"));
        }
        try { Require(); context.TargetGuard = Require; return context; }
        catch { context.Dispose(); throw; }
    }

    internal async Task<(ManagedFolderDownload? Changes, FolderTransferOffer Offer)> PreviewAsync(ManagedFolderTarget target, string directory, bool inPlace, CancellationToken token)
    {
        var source = Source.Path;
        bool excludeRootSessionLock = inPlace && NativeHistoryApplicationService.IsInteropWorld(Project);
        FolderTransferService.OrdinaryPath(target.Root, directory);
        using var context = Open(target);
        using var access = await OpenListRuntimeService.AcquireForConnectionAsync(target.Profile.DependsOnLocalOpenList, token);
        if (!inPlace) return (null, await FolderTransferService.PreviewOrdinaryAsync(context, directory, token));
        var changes = await Task.Run(() => FolderTransferService.PreviewIntoSourceAsync(context, directory, source,
            token, excludeRootSessionLock), token);
        return (changes, changes.Offer);
    }

    internal async Task ExecuteAsync(ManagedFolderJob job, ManagedFolderTarget target, ManagedFolderDownload? changes,
        FolderTransferOffer? offer, CancellationToken token, Action<long, long> progress)
    {
        if (job.Location != target.Location(job.Location.Directory)) throw new InvalidOperationException(I18n.GetString("CloudSetup_ConnectionChanged"));
        await using var projectGate = await NativeHistoryConfigurationOperationGate.EnterAsync(request.ProjectId, token);
        var project = Project;
        var source = Source;
        if (job.ProjectRevision != project.ConfigRevision || job.Encrypted != project.IsEncrypted)
            throw new InvalidOperationException(I18n.GetString("SettingsProject_Stale"));
        if (!StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(source.Path), Path.GetFullPath(job.Source)))
            throw new IOException(I18n.GetString("ManagedFolder_Changed"));
        using var context = Open(target);
        using var access = await OpenListRuntimeService.AcquireForConnectionAsync(target.Profile.DependsOnLocalOpenList, token);
        var service = new FolderTransferService(Path.Combine(Store, "receipts"), progress);
        Write(Mapping, job.Location);
        var directory = job.Location.Directory;
        if (request.Upload) { await FolderTransferService.UploadOrdinaryAsync(context, source.Path, directory, token, progress); return; }
        if (changes is null)
        {
            if (offer is null || offer.OrdinaryRoot != directory || offer.ExcludeRootSessionLock
                || string.Equals(job.Source, job.Destination, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(I18n.GetString("FolderTransfer_PreviewFirst"));
            using var localSource = new DirectoryPathLease(source.Path);
            using var parent = new DirectoryPathLease(Path.GetDirectoryName(Path.GetFullPath(job.Destination))!);
            FolderTransferService.RequireSeparate(localSource.PhysicalPath, Path.Combine(parent.PhysicalPath, Path.GetFileName(job.Destination)));
            await service.ReceiveAsync(context, offer, job.Destination, token);
            return;
        }
        bool isMinecraftWorldProject = NativeHistoryApplicationService.IsInteropWorld(project);
        if (changes.Offer.OrdinaryRoot != directory || changes.Offer.ExcludeRootSessionLock != isMinecraftWorldProject
            || !StringComparer.OrdinalIgnoreCase.Equals(job.Destination, job.Source))
            throw new IOException(I18n.GetString("ManagedFolder_Changed"));
        var model = PluginV3ModelMapper.ToSnapshot(project);
        var protectedSource = isMinecraftWorldProject || HistoryStoppedSourceProtection.IsAvailable(PluginV3RuntimeService.Runtime, model.Kind);
        var binding = protectedSource ? await NativeHistoryApplicationService.BindingAsync(project, source, token) : null;
        await using var stopped = binding is null ? null : await HistoryStoppedSourceProtection.AcquireAsync(PluginV3RuntimeService.Runtime,
            job.Id, model, binding, StoppedSourceOperation.ProtectCurrentWork, token);
        async Task BeforeWrite(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            context.TargetGuard?.Invoke();
            if (Source.Path != source.Path || !ReferenceEquals(Project, project)) throw new IOException(I18n.GetString("ManagedFolder_Changed"));
            if (stopped is not null) await stopped.RequireAsync(model, binding!, ct);
        }
        await service.InstallIntoSourceAsync(context, changes, job.Id, new SourceId(Guid.Parse(source.Id)), BeforeWrite, token);
    }
}
