using FolderRewind.History.Domain;
using FolderRewind.History.Storage;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal sealed record CloudProjectShareSource(SourceId Id, string Name, IReadOnlyList<string> PathHints);

internal sealed record CloudProjectShareScope(HistoryConfigId ProjectId, string LocalBinding,
    IReadOnlyList<DiscoveredCloudRepository> OtherProjects, IReadOnlyList<CloudProjectShareSource> Sources,
    IReadOnlyList<string> RootEntries, IReadOnlyList<string> ProjectSettings, CloudDiscoveryFailure Failure,
    bool ProjectFound)
{
    internal bool CanProvideInstructions => ProjectFound && Failure == CloudDiscoveryFailure.None;
}

internal sealed class CloudProjectShareService(string configDirectory)
{
    internal async Task<CloudProjectShareScope> PreviewAsync(RcloneExecutionContext connection, HistoryConfigId projectId,
        int timeoutSeconds, CancellationToken token)
    {
        var discovery = new CloudRepositoryDiscoveryService(configDirectory);
        var target = CloudRepositoryDiscoveryTarget.FromConnection(connection);
        var reader = new RcloneCloudRepositoryDiscoveryReader(connection);
        var catalog = await discovery.RefreshAsync(target, reader, null, token).ConfigureAwait(false);
        var project = catalog.Repositories.SingleOrDefault(item => item.ConfigId == projectId);
        var others = catalog.Repositories.Where(item => item.ConfigId != projectId).OrderBy(item => item.ConfigId.Value, StringComparer.Ordinal).ToArray();
        var scope = new CloudProjectShareScope(projectId, Label(connection.RemoteRoot), others, [], [], [], catalog.Failure, project is not null);
        if (catalog.Failure != CloudDiscoveryFailure.None || project is null) return scope;

        await using var review = await discovery.OpenAsync(target, project, reader, token).ConfigureAwait(false);
        var sources = review.Versions.GroupBy(version => version.SourceId).Select(group => new CloudProjectShareSource(group.Key,
            Label(group.OrderByDescending(version => version.CreatedAtUtc).First().SourceDescriptorSnapshot.DisplayName),
            group.Select(version => version.SourceDescriptorSnapshot.PathHint).Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(Label).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray())).ToArray();
        if (review.Observation.Failure != CloudDiscoveryFailure.None)
            return scope with { Sources = sources, Failure = review.Observation.Failure };

        var rootEntries = new List<string>();
        var settings = new List<string>();
        var timeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 10, 86400));
        try
        {
            await ListAsync(connection.RemoteRoot, rootEntries, token).ConfigureAwait(false);
            var metadata = CloudRemotePath.Append(connection.RemoteRoot, "_folderrewind");
            var namespaces = new List<string>();
            await ListAsync(metadata, namespaces, token).ConfigureAwait(false);
            rootEntries.Remove("_folderrewind/");
            rootEntries.AddRange(namespaces.Select(name => "_folderrewind/" + name));
            var settingsRoot = CloudRemotePath.Append(metadata, "project-settings", "v1", HistoryRepositoryPaths.EncodeConfigPathSegment(projectId));
            try { await ListAsync(settingsRoot, settings, token).ConfigureAwait(false); }
            catch (RcloneProcessException error) when (error.ExitCode is 3 or 4 && CloudFailurePresentation.Kind(error) is "Unknown" or "History") { }
            return scope with { Sources = sources, RootEntries = rootEntries, ProjectSettings = settings };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException)
        {
            return scope with { Sources = sources, RootEntries = rootEntries, ProjectSettings = settings,
                Failure = CloudFailurePresentation.Kind(error) switch
                {
                    "Authentication" => CloudDiscoveryFailure.Authentication,
                    "Permission" => CloudDiscoveryFailure.Permission,
                    "Offline" => CloudDiscoveryFailure.Offline,
                    "Timeout" => CloudDiscoveryFailure.Timeout,
                    "Connection" => CloudDiscoveryFailure.ConnectionChanged,
                    _ => CloudDiscoveryFailure.ListingIncomplete
                } };
        }

        Task ListAsync(string remote, List<string> names, CancellationToken cancellation)
            => RcloneConnectionService.RunLinesAsync(connection.CreateStartInfo(["lsf", remote]), timeout, cancellation, line =>
            {
                if (names.Count == 4096) throw new IOException("Cloud share listing exceeded the preview limit.");
                names.Add(Label(line));
            });
    }

    private static string Label(string value) => CloudCommandSecurity.Redact(new string(value.Where(c => !char.IsControl(c)).ToArray()));
}
