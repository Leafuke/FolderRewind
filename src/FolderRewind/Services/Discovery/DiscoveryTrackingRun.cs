using FolderRewind.Models;
using FolderRewind.Services.Discovery;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

/// <summary>All configuration edits occur on the dispatcher and re-check consent at the actual commit.</summary>
internal sealed class DiscoveryTrackingRun(bool recipes)
{
    private readonly HashSet<string> _reviews = [];
    private int _created;
    private int _added;
    private static AppConfig App => ConfigService.CurrentConfig;

    public void Review(params string[] identity)
    {
        var key = DiscoveryTrackingSettings.Key([recipes ? "recipe" : "ordinary", .. identity]);
        if (!App.DiscoveryTracking.Acknowledged.Contains(key)) _reviews.Add(key);
    }

    internal static bool Eligible(BackupResourceCandidate? resource) => resource is
    {
        WasExcluded: false, IsSuppressed: false, FixedRootExists: true, RequiresExplicitConfirmation: false,
        RequiresAccountConfirmation: false, SupportState: BackupResourceSupportState.Supported,
        Confidence: DiscoveryConfidence.High
    };

    private static string[] CurrentPaths() => App.BackupConfigs.SelectMany(config =>
        config.SourceFolders.Select(folder => folder.Path).Append(config.DestinationPath)).ToArray();

    private static bool Local(string path) => DiscoveryPathPolicy.TryNormalizeAbsolutePath(path, out var full)
        && !full.StartsWith(@"\\", StringComparison.Ordinal);

    private static bool Disjoint(string[] sources, string[] paths, string destination, bool create, CancellationToken token)
    {
        if (!Local(destination) || !Directory.Exists(create ? Path.GetDirectoryName(destination) : destination)) return false;
        if (create && (Directory.Exists(destination) || File.Exists(destination))) return false;
        if (create && !BackupPathOverlapPolicy.Validate(destination, paths).IsSafe) return false;
        for (int i = 0; i < sources.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var path = sources[i];
            if (!Local(path) || !Directory.Exists(path) || BackupSourceRootSafetyPolicy.IsBroadRoot(path)
                || !BackupPathOverlapPolicy.Validate(path, paths).IsSafe
                || !BackupPathOverlapPolicy.Validate(path, sources[..i]).IsSafe) return false;
        }
        return true;
    }

    public async Task<bool> ApplyAsync(BackupConfig project, IReadOnlyList<ManagedFolder>? additions,
        Func<bool> authorized, CancellationToken token, DiscoveryOrigin? reviewed = null, RecipeCommit? recipe = null)
    {
        var create = additions == null;
        var sources = (additions ?? project.SourceFolders).Select(folder => folder.Path).ToArray();
        if (sources.Length == 0 || !authorized()) return false;
        var paths = CurrentPaths();
        var signature = NativeHistoryConfigLease.Signature(project);
        var destination = project.DestinationPath;
        bool Current() => !ConfigService.IsRecoveryMode && authorized() && !project.Cloud.Enabled
            && string.IsNullOrWhiteSpace(project.Cloud.ConnectionProfileId)
            && (!project.IsEncrypted || !create && EncryptionService.HasStoredPassword(project.Id))
            && sources.All(path => !App.DiscoveryTracking.WasExcluded(path))
            && CurrentPaths().SequenceEqual(paths, StringComparer.OrdinalIgnoreCase);
        if (!Current() || !await Task.Run(() => Disjoint(sources, paths, destination, create, token), token)) return false;
        if (!Current()) return false;
        if (create)
        {
            await BackupSetupCoordinator.CommitAsync([project], token: token, requireCurrent: Current, recipe: recipe);
            _created++;
        }
        else
        {
            await BackupSetupCoordinator.AddSourcesAsync(project, signature, additions!, token,
                requireCurrent: Current, reviewedOrigin: reviewed, recipe: recipe);
            _added += sources.Length;
        }
        return true;
    }

    public async Task ReportAsync(CancellationToken token)
    {
        if (_created + _added + _reviews.Count == 0) return;
        token.ThrowIfCancellationRequested();
        var message = I18n.Format(recipes ? "Discovery_Tracking_RecipeSummary" : "Discovery_Tracking_Summary",
            _created, _added, _reviews.Count);
        if (_reviews.Count == 0) { NotificationService.ShowSuccess(message); return; }
        NotificationService.ShowInfo(message, autoCloseMs: 12000,
            action: () => NavigationService.NavigateTo(recipes ? "Recipes" : "GameDiscovery", recipes ? "instances" : null),
            actionText: I18n.GetString("Discovery_Tracking_Review"));
        var state = App.DiscoveryTracking;
        var previous = state.Acknowledged;
        state.Acknowledged = previous.TakeLast(Math.Max(0, 4096 - _reviews.Count)).Concat(_reviews.Take(4096)).ToHashSet();
        if (!(await ConfigService.SaveAsync()).Success) state.Acknowledged = previous;
    }
}
