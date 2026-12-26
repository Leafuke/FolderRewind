using FolderRewind.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

public static partial class AutomationService
{
    internal enum Round { Startup, Schedule, Condition }

    private static bool Enabled(AutomationSettings settings, Round kind) => settings.AutoBackupEnabled && (kind switch
    {
        Round.Startup => settings.RunOnAppStart,
        Round.Schedule => settings.ScheduledMode || settings.IntervalMode,
        Round.Condition => settings.ConditionalModeEnabled && settings.ConditionType == AutomationConditionType.FileUnlocked,
        _ => false
    });

    internal sealed record SourceSnapshot(ManagedFolder Folder, string Id, string Path, string Name)
    {
        public bool Matches(ManagedFolder source) => ReferenceEquals(Folder, source) && Id == source.Id && Path == source.Path;
    }

    // Model references are for UI-owner validation and handoff only. Background checks use captured values.
    internal sealed class RoundSnapshot(BackupConfig config, Round kind)
    {
        public Round Kind => kind;
        public BackupConfig Config => config;
        public string Id { get; } = config.Id;
        public string Name { get; } = config.Name;
        public string? Permission { get; } = config.CloudAdoptionPermissionId;
        private string Revision { get; } = config.ConfigRevision;
        public AutomationSettings Settings { get; } = config.Automation;
        public bool Single { get; } = config.Automation.Scope == AutomationScope.SingleFolder;
        private string TargetPath { get; } = config.Automation.TargetFolderPath;
        public bool ScheduledMode { get; } = config.Automation.ScheduledMode;
        public bool IntervalMode { get; } = config.Automation.IntervalMode;
        public int IntervalMinutes { get; } = config.Automation.IntervalMinutes;
        public DateTime LastAutoBackupUtc { get; } = config.Automation.LastAutoBackupUtc;
        public string RelativePath { get; } = kind == Round.Condition
            ? NormalizeConditionRelativePath(config.Automation.ConditionRelativePath) : string.Empty;
        public AutomationScheduleCandidate[] ScheduleEntries { get; } = kind == Round.Schedule && config.Automation.ScheduledMode
            ? config.Automation.ScheduleEntries.Select(entry => entry.ToCandidate()).ToArray() : [];
        public SourceSnapshot[] Folders { get; } = config.SourceFolders.Select(folder =>
            new SourceSnapshot(folder, folder.Id, folder.Path, GetFolderDisplayName(folder))).ToArray();

        public SourceSnapshot? TargetFolder => Single && !string.IsNullOrWhiteSpace(TargetPath)
            ? Folders.FirstOrDefault(f => string.Equals(f.Path, TargetPath, StringComparison.OrdinalIgnoreCase)) : null;

        public IEnumerable<SourceSnapshot> ConditionFolders => Single
            ? TargetFolder is { } target ? [target] : []
            : Folders.Where(f => !string.IsNullOrWhiteSpace(f.Path));

        public bool MatchesProject()
        {
            if (!ConfigService.CurrentConfig.BackupConfigs.Contains(config) || config.Id != Id || config.ConfigRevision != Revision
                || config.CloudAdoptionPermissionId != Permission || !ReferenceEquals(config.Automation, Settings)
                || config.SourceFolders.Count != Folders.Length || Single != (Settings.Scope == AutomationScope.SingleFolder)
                || Single && TargetPath != Settings.TargetFolderPath) return false;
            for (var i = 0; i < Folders.Length; i++)
                if (!Folders[i].Matches(config.SourceFolders[i])) return false;
            return true;
        }

        public bool IsCurrent()
        {
            if (!MatchesProject() || !Enabled(Settings, kind)) return false;
            if (kind == Round.Condition) return RelativePath == NormalizeConditionRelativePath(Settings.ConditionRelativePath);
            if (kind != Round.Schedule) return true;
            if (ScheduledMode != Settings.ScheduledMode || IntervalMode != Settings.IntervalMode
                || IntervalMinutes != Settings.IntervalMinutes || LastAutoBackupUtc != Settings.LastAutoBackupUtc) return false;
            if (!ScheduledMode) return true;
            if (ScheduleEntries.Length != Settings.ScheduleEntries.Count) return false;
            for (var i = 0; i < ScheduleEntries.Length; i++)
                if (ScheduleEntries[i] != Settings.ScheduleEntries[i].ToCandidate()) return false;
            return true;
        }
    }

    internal static async Task<List<RoundSnapshot>> CaptureRoundAsync(Round kind, CancellationToken token)
    {
        var snapshots = await UiDispatcherService.RunOnUiAsync(() =>
        {
            token.ThrowIfCancellationRequested();
            var candidates = new List<RoundSnapshot>();
            foreach (var config in ConfigService.CurrentConfig.BackupConfigs)
            {
                if (config?.Automation is not { } settings || !Enabled(settings, kind)) continue;
                if (kind == Round.Condition && string.IsNullOrWhiteSpace(settings.ConditionRelativePath)) continue;
                settings.Normalize(config.SourceFolders);
                candidates.Add(new RoundSnapshot(config, kind));
            }
            return candidates;
        }).ConfigureAwait(false);
        if (snapshots.Count == 0) return snapshots;
        return await Task.Run(() =>
        {
            var pending = MigrationSetupStateStore.CreateBackupRoundProbe(ConfigService.ConfigDirectory);
            snapshots.RemoveAll(candidate =>
            {
                token.ThrowIfCancellationRequested();
                return pending(candidate.Id, candidate.Permission);
            });
            return snapshots;
        }, token).ConfigureAwait(false);
    }

    internal static async Task<bool> MarkScheduleTriggeredAsync(RoundSnapshot snapshot, int index, DateTime triggeredUtc,
        CancellationToken cancellationToken)
    {
        var applied = false;
        var result = await ConfigService.UpdateAndSaveAsync((_, edit) =>
        {
            if (!snapshot.IsCurrent()) return;
            var entry = snapshot.Settings.ScheduleEntries[index];
            edit.Set(() => entry.LastTriggeredUtc, v => entry.LastTriggeredUtc = v, triggeredUtc);
            applied = true;
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!result.Success)
        {
            LogService.LogWarning($"Failed to persist scheduled automation trigger for '{snapshot.Id}': {result.ErrorMessage}",
                nameof(AutomationService));
        }
        else if (applied)
        {
            snapshot.ScheduleEntries[index] = snapshot.ScheduleEntries[index] with { LastTriggeredUtc = triggeredUtc };
        }
        // A failed write may have been compensated. Admission validates the actual model again.
        return applied;
    }
}
