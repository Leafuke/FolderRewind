using FolderRewind.Models;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services
{
    /// <summary>
    /// 自动备份调度：维护两条可取消异步循环——60 秒的调度/间隔轮询与
    /// 10 秒的条件轮询（文件解锁触发）。
    /// 触发的备份经配置级/文件夹级运行态互斥排队执行，避免同一配置的自动备份重叠；
    /// 循环随配置保存动态启停。
    /// </summary>
    public static partial class AutomationService
    {
        private static readonly SemaphoreSlim _lifecycleGate = new(1, 1);
        private static readonly AutomationConditionStateTracker _conditionStates = new();
        private static readonly object _runStateLock = new();
        private static readonly HashSet<string> _activeConfigRuns = new(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> _activeFolderRuns = new(StringComparer.OrdinalIgnoreCase);
        private static TimeProvider _timeProvider = TimeProvider.System;
        private static AsyncPeriodicLoop? _scheduleLoop;
        private static AsyncPeriodicLoop? _conditionLoop;
        private static CancellationTokenSource? _stopSource;
        private static Task _startupBackupsTask = Task.CompletedTask;
        private static bool _isRunning;

        internal static bool IsRunning => _isRunning;

        public static Task StartAsync(CancellationToken cancellationToken = default)
            => StartAsync(TimeProvider.System, cancellationToken);

        internal static async Task StartAsync(
            TimeProvider timeProvider,
            CancellationToken cancellationToken = default, bool runStartupBackups = true)
        {
            ArgumentNullException.ThrowIfNull(timeProvider);
            await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_isRunning)
                    return;

                _timeProvider = timeProvider;
                _stopSource = new CancellationTokenSource();
                _scheduleLoop = new AsyncPeriodicLoop(
                    _timeProvider,
                    TimeSpan.FromSeconds(60),
                    runImmediately: true,
                    RunScheduleRoundAsync,
                    ex => LogLoopFailure("schedule", ex));
                _conditionLoop = new AsyncPeriodicLoop(
                    _timeProvider,
                    TimeSpan.FromSeconds(10),
                    runImmediately: false,
                    RunConditionRoundAsync,
                    ex => LogLoopFailure("condition", ex));
                _isRunning = true;
                ConfigService.Saved += OnConfigSaved;

                await EvaluateLoopsAsync(_stopSource.Token).ConfigureAwait(false);
                _startupBackupsTask = runStartupBackups ? RunStartupBackupsAsync(_stopSource.Token) : Task.CompletedTask;
            }
            catch
            {
                ConfigService.Saved -= OnConfigSaved;
                _isRunning = false;
                _stopSource?.Cancel();
                if (_scheduleLoop is not null)
                    await _scheduleLoop.StopAsync().ConfigureAwait(false);
                if (_conditionLoop is not null)
                    await _conditionLoop.StopAsync().ConfigureAwait(false);
                _stopSource?.Dispose();
                _stopSource = null;
                _scheduleLoop = null;
                _conditionLoop = null;
                throw;
            }
            finally
            {
                _lifecycleGate.Release();
            }
        }

        public static async Task StopAsync(CancellationToken cancellationToken = default)
        {
            await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!_isRunning)
                    return;

                _isRunning = false;
                ConfigService.Saved -= OnConfigSaved;
                _stopSource?.Cancel();

                if (_scheduleLoop is not null)
                    await _scheduleLoop.StopAsync().ConfigureAwait(false);
                if (_conditionLoop is not null)
                    await _conditionLoop.StopAsync().ConfigureAwait(false);
                await _startupBackupsTask.ConfigureAwait(false);

                _conditionStates.Clear();
                lock (_runStateLock)
                {
                    _activeConfigRuns.Clear();
                    _activeFolderRuns.Clear();
                }

                _stopSource?.Dispose();
                _stopSource = null;
                _scheduleLoop = null;
                _conditionLoop = null;
                _startupBackupsTask = Task.CompletedTask;
            }
            finally
            {
                _lifecycleGate.Release();
            }
        }

        private static async Task RunStartupBackupsAsync(CancellationToken cancellationToken)
        {
            try
            {
                var configs = await CaptureRoundAsync(Round.Startup, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                var tasks = configs.Select(config => QueueAutoBackupAsync(
                    config, I18n.GetString("AutoBackup_Reason_AppStart"), config.TargetFolder, cancellationToken));
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                LogLoopFailure("startup", ex);
            }
        }

        // ── Loop lifecycle ──────────────────────────────────────────

        private static async Task EvaluateLoopsAsync(CancellationToken cancellationToken)
        {
            var requirements = await CaptureLoopRequirementsAsync(cancellationToken).ConfigureAwait(false);
            if (_conditionLoop is not null)
            {
                if (requirements.NeedsConditionLoop)
                    await _conditionLoop.StartAsync(_stopSource?.Token ?? cancellationToken).ConfigureAwait(false);
                else
                    await _conditionLoop.StopAsync().ConfigureAwait(false);
            }

            if (_scheduleLoop is not null)
            {
                if (requirements.NeedsScheduleLoop)
                    await _scheduleLoop.StartAsync(_stopSource?.Token ?? cancellationToken).ConfigureAwait(false);
                else
                    await _scheduleLoop.StopAsync().ConfigureAwait(false);
            }
        }

        private static void OnConfigSaved()
        {
            _ = RefreshLoopRequirementsAsync();
        }

        private static async Task RefreshLoopRequirementsAsync()
        {
            try
            {
                await _lifecycleGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (_isRunning && _stopSource is { IsCancellationRequested: false })
                        await EvaluateLoopsAsync(_stopSource.Token).ConfigureAwait(false);
                }
                finally
                {
                    _lifecycleGate.Release();
                }
            }
            catch (OperationCanceledException) when (_stopSource?.IsCancellationRequested != false)
            {
            }
            catch (Exception ex)
            {
                LogLoopFailure("configuration refresh", ex);
            }
        }

        private static void LogLoopFailure(string loopName, Exception exception)
        {
            LogService.LogError(
                $"[AutomationService] The {loopName} loop iteration failed: {exception.Message}",
                nameof(AutomationService),
                exception);
        }

        // ── Loop iterations ─────────────────────────────────────────

        /// <summary>
        /// 调度/间隔轮询（每 60 秒）：先处理计划任务条目，同一配置每轮只触发
        /// 第一个命中的条目且 2 分钟内不重复触发；计划已触发则本轮跳过间隔判断。
        /// 间隔模式按"距上次自动备份的分钟数"到期触发，间隔被钳制在 1–10080 分钟。
        /// 周期循环串行等待本轮备份完成，慢任务不会与下一轮重叠。
        /// </summary>
        private static async Task RunScheduleRoundAsync(CancellationToken cancellationToken)
        {
            var nowLocal = _timeProvider.GetLocalNow().LocalDateTime;
            var utcNow = _timeProvider.GetUtcNow().UtcDateTime;
            var configs = await CaptureRoundAsync(Round.Schedule, cancellationToken).ConfigureAwait(false);
            var backupTasks = new List<Task>();

            foreach (var config in configs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var decision = AutomationSchedulePolicy.Evaluate(
                    nowLocal,
                    utcNow,
                    config.ScheduledMode,
                    config.ScheduleEntries,
                    config.IntervalMode,
                    config.IntervalMinutes,
                    config.LastAutoBackupUtc);
                if (decision.Kind == AutomationTriggerKind.None)
                    continue;

                string reason;
                if (decision.Kind == AutomationTriggerKind.Scheduled)
                {
                    if (!await MarkScheduleTriggeredAsync(config, decision.ScheduleEntryIndex, utcNow,
                        cancellationToken).ConfigureAwait(false)) continue;
                    reason = I18n.Format(
                        "AutoBackup_Reason_Scheduled",
                        FormatScheduleDescription(config.ScheduleEntries[decision.ScheduleEntryIndex]));
                }
                else
                {
                    reason = I18n.Format("AutoBackup_Reason_Interval", decision.IntervalMinutes);
                }

                backupTasks.Add(QueueAutoBackupAsync(config, reason, config.TargetFolder, cancellationToken));
            }

            await Task.WhenAll(backupTasks).ConfigureAwait(false);
        }

        /// <summary>
        /// 条件轮询（每 10 秒）：按"配置|文件夹|相对路径"三元组跟踪条件文件的状态
        /// （Missing/Locked/Unlocked），仅在状态迁移时动作（Locked→Unlocked 触发备份）；
        /// 首次观测只记录基线不触发。轮末清理不再活跃的三元组，防止配置删除后残留。
        /// </summary>
        private static async Task RunConditionRoundAsync(CancellationToken cancellationToken)
        {
            var configs = await CaptureRoundAsync(Round.Condition, cancellationToken).ConfigureAwait(false);
            var activeStateKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var backupTasks = new List<Task>();

            foreach (var config in configs)
            {
                foreach (var folder in config.ConditionFolders)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var stateKey = BuildConditionStateKey(config.Id, folder.Path, config.RelativePath);
                    activeStateKeys.Add(stateKey);
                    var filePath = TryBuildConditionFilePath(folder.Path, config.RelativePath);
                    var transition = _conditionStates.Observe(stateKey, EvaluateConditionFileState(filePath));
                    if (transition == AutomationConditionTransition.BecameUnlocked)
                    {
                        LogService.Log(I18n.Format(
                            "AutoBackup_Log_ConditionUnlocked",
                            config.Name,
                            folder.Name,
                            config.RelativePath));
                        backupTasks.Add(QueueAutoBackupAsync(
                            config, I18n.Format("AutoBackup_Reason_FileUnlocked", config.RelativePath), folder, cancellationToken));
                    }
                    else if (transition == AutomationConditionTransition.BecameLocked)
                    {
                        LogService.Log(I18n.Format(
                            "AutoBackup_Log_ConditionLocked",
                            config.Name,
                            folder.Name,
                            config.RelativePath));
                    }
                }
            }

            _conditionStates.RetainOnly(activeStateKeys);
            await Task.WhenAll(backupTasks).ConfigureAwait(false);
        }

        private static Task<LoopRequirements> CaptureLoopRequirementsAsync(CancellationToken cancellationToken)
            => UiDispatcherService.RunOnUiAsync(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var configs = ConfigService.CurrentConfig?.BackupConfigs ?? [];
                var needsConditionLoop = configs.Any(c => c?.Automation is { } settings && Enabled(settings, Round.Condition));
                var needsScheduleLoop = configs.Any(c => c?.Automation is { } settings && Enabled(settings, Round.Schedule));
                return Task.FromResult(new LoopRequirements(needsScheduleLoop, needsConditionLoop));
            });

        /// <summary>
        /// 排队执行一次自动备份：SingleFolder 作用域先解析目标文件夹（缺失即放弃），
        /// 再经 TryEnterRunState 互斥进入运行态，执行完毕 finally 释放。
        /// </summary>
        private static async Task QueueAutoBackupAsync(
            RoundSnapshot snapshot, string reason, SourceSnapshot? target, CancellationToken cancellationToken)
        {
            if (target is null && snapshot.Single)
            {
                LogService.Log(I18n.Format("AutoBackup_Log_SingleTargetMissing", snapshot.Name));
                return;
            }

            // The round's permission snapshot cannot authorize a backup. The transaction checks again after its gate.
            if (await Task.Run(() => MigrationSetupStateStore.IsBackupPending(ConfigService.ConfigDirectory,
                snapshot.Id, snapshot.Permission), cancellationToken).ConfigureAwait(false)) return;
            if (!await UiDispatcherService.RunOnUiAsync(snapshot.IsCurrent).ConfigureAwait(false)) return;
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryEnterRunState(snapshot.Id, target?.Path)) return;
            try
            {
                await RunAutoBackupAsync(snapshot, reason, target?.Folder).ConfigureAwait(false);
            }
            finally
            {
                ExitRunState(snapshot.Id, target?.Path);
            }
        }

        /// <summary>
        /// 尝试进入自动备份运行态（配置级与文件夹级互斥）：
        /// 整配置运行（targetFolder=null）要求该配置没有任何进行中的运行；
        /// 单文件夹运行要求配置级无运行且同文件夹无运行。已占用时返回 false 静默放弃。
        /// </summary>
        private static bool TryEnterRunState(string configKey, string? folderPath)
        {
            lock (_runStateLock)
            {
                string folderPrefix = configKey + "|";

                if (folderPath == null)
                {
                    if (_activeConfigRuns.Contains(configKey) ||
                        _activeFolderRuns.Any(key => key.StartsWith(folderPrefix, StringComparison.OrdinalIgnoreCase)))
                    {
                        return false;
                    }

                    _activeConfigRuns.Add(configKey);
                    return true;
                }

                string folderKey = BuildFolderRunKey(configKey, folderPath);
                if (_activeConfigRuns.Contains(configKey) || _activeFolderRuns.Contains(folderKey))
                {
                    return false;
                }

                _activeFolderRuns.Add(folderKey);
                return true;
            }
        }

        /// <summary>
        /// 退出运行态，释放对应的配置级或文件夹级占用。
        /// </summary>
        private static void ExitRunState(string configKey, string? folderPath)
        {
            lock (_runStateLock)
            {
                if (folderPath == null)
                {
                    _activeConfigRuns.Remove(configKey);
                    return;
                }

                _activeFolderRuns.Remove(BuildFolderRunKey(configKey, folderPath));
            }
        }

        private static string BuildFolderRunKey(string configId, string? folderPath)
        {
            return $"{configId}|{folderPath?.Trim() ?? string.Empty}";
        }

        private static string BuildConditionStateKey(string configId, string? folderPath, string relativePath)
        {
            return $"{configId}|{folderPath?.Trim() ?? string.Empty}|{relativePath}";
        }

        private static string NormalizeConditionRelativePath(string? relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath))
            {
                return string.Empty;
            }

            string normalized = relativePath.Trim()
                .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);

            while (normalized.Contains(new string(Path.DirectorySeparatorChar, 2), StringComparison.Ordinal))
            {
                normalized = normalized.Replace(
                    new string(Path.DirectorySeparatorChar, 2),
                    Path.DirectorySeparatorChar.ToString(),
                    StringComparison.Ordinal);
            }

            return normalized.TrimStart(Path.DirectorySeparatorChar);
        }

        /// <summary>
        /// 在文件夹根内解析条件文件路径：拒绝根路径输入，展开后必须仍位于文件夹根内
        /// （路径穿越守卫），否则返回 null。
        /// </summary>
        private static string? TryBuildConditionFilePath(string path, string relativePath)
        {
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(relativePath))
            {
                return null;
            }

            if (Path.IsPathRooted(relativePath))
            {
                return null;
            }

            try
            {
                string folderRoot = Path.GetFullPath(path);
                string candidatePath = Path.GetFullPath(Path.Combine(folderRoot, relativePath));
                string normalizedRoot = folderRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;

                if (!candidatePath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(candidatePath, folderRoot, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                return candidatePath;
            }
            catch
            {
                return null;
            }
        }

        private static AutomationConditionFileState EvaluateConditionFileState(string? filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                return AutomationConditionFileState.Missing;
            }

            return FileLockService.IsFileLocked(filePath)
                ? AutomationConditionFileState.Locked
                : AutomationConditionFileState.Unlocked;
        }

        private static string FormatScheduleDescription(AutomationScheduleCandidate entry)
        {
            string month = entry.MonthSelection == 0 ? "*" : entry.MonthSelection.ToString();
            string day = entry.IsMonthEnd ? I18n.GetString("Schedule_MonthEnd")
                : entry.DaySelection == 0 ? "*" : entry.DaySelection.ToString();
            return $"{month}/{day} {entry.Hour:D2}:{entry.Minute:D2}";
        }

        /// <summary>
        /// 执行一次自动备份并更新自动化状态：记录 LastAutoBackupUtc、应用无变化停用策略、
        /// 保存配置；异常只记录与通知，不向外抛出。
        /// </summary>
        private static async Task RunAutoBackupAsync(RoundSnapshot snapshot, string reason, ManagedFolder? targetFolder)
        {
            var config = snapshot.Config;
            try
            {
                if (targetFolder == null)
                {
                    LogService.Log(I18n.Format("AutoBackup_Log_TriggeredConfig", reason, config.Name));
                }
                else
                {
                    LogService.Log(I18n.Format(
                        "AutoBackup_Log_TriggeredFolder",
                        reason,
                        config.Name,
                        GetFolderDisplayName(targetFolder)));
                }
            }
            catch
            {
            }

            try
            {
                var result = targetFolder == null
                    ? await BackupService.BackupConfigAsync(config, BackupInvocationOptions.ForAutomatic())
                    : await BackupService.BackupFolderAsync(
                        config,
                        targetFolder,
                        invocationOptions: BackupInvocationOptions.ForAutomatic());

                LogService.Log($"Automatic backup '{config.Name}': {result.ProtocolResult} ({result.Outcome}).");
                if (snapshot.Kind != Round.Condition || snapshot.Single)
                    await PersistAutomationStateAsync(snapshot, result).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                try
                {
                    LogService.Log(I18n.Format("AutoBackup_Log_Failed", config.Name, ex.Message));
                    if (!NotificationService.WasExceptionReported(ex))
                        NotificationService.ShowError(I18n.Format("AutoBackup_Notification_Failed", config.Name, ex.Message));
                }
                catch
                {
                }
            }
        }

        /// <summary>
        /// 无变化停用策略：连续 N 次自动备份都无变更时自动关闭该配置的自动备份。
        /// 例外：任一源文件夹的 level.dat（Minecraft 存档锁文件）仍被锁定时本轮跳过停用
        /// ——游戏仍在运行、变更大概率还会出现，待下一轮再检查。
        /// </summary>
        private static async Task PersistAutomationStateAsync(RoundSnapshot snapshot, BackupOperationResult result)
        {
            var config = snapshot.Config;
            var automation = snapshot.Settings;
            var stopCandidate = await UiDispatcherService.RunOnUiAsync(() => snapshot.MatchesProject()
                && automation.StopAfterNoChangeEnabled && result.CanStopForNoChanges
                && result.NextNoChangeCount(automation.ConsecutiveNoChangeCount) >= automation.StopAfterNoChangeCount)
                .ConfigureAwait(false);
            var locked = stopCandidate && await Task.Run(() =>
                snapshot.Folders.Any(folder => FileLockService.IsFileLocked(Path.Combine(folder.Path, "level.dat"))))
                .ConfigureAwait(false);
            int stoppedAt = 0;
            var save = await ConfigService.UpdateAndSaveAsync((_, edit) =>
            {
                if (!snapshot.MatchesProject()) return;
                edit.Set(() => automation.LastAutoBackupUtc, v => automation.LastAutoBackupUtc = v, _timeProvider.GetUtcNow().UtcDateTime);
                if (!automation.StopAfterNoChangeEnabled) return;
                var next = result.NextNoChangeCount(automation.ConsecutiveNoChangeCount);
                if (stopCandidate && !locked && next >= automation.StopAfterNoChangeCount && automation.AutoBackupEnabled)
                {
                    stoppedAt = next;
                    edit.Set(() => automation.AutoBackupEnabled, v => automation.AutoBackupEnabled = v, false);
                    next = 0;
                }
                edit.Set(() => automation.ConsecutiveNoChangeCount, v => automation.ConsecutiveNoChangeCount = v, next);
            }).ConfigureAwait(false);
            if (!save.Success)
            {
                LogService.LogWarning($"Failed to persist automation state for '{config.Name}': {save.ErrorMessage}", nameof(AutomationService));
                return;
            }
            if (locked) LogService.Log(I18n.Format("AutoBackup_Log_StopSkippedBecauseLocked", config.Name));
            if (stoppedAt == 0) return;
            LogService.Log(I18n.Format(
                "AutoBackup_Log_DisabledNoChanges",
                config.Name,
                stoppedAt));

            try
            {
                NotificationService.ShowNotification(new InAppNotificationRequest
                {
                    Title = I18n.GetString("Notification_Important_Title"),
                    Message = I18n.Format("AutoBackup_StoppedNoChanges", config.Name,
                        stoppedAt.ToString()),
                    Severity = NotificationSeverity.Warning,
                    Target = new(NotificationTargetKind.Configuration, ConfigId: config.Id)
                }, NotificationImportance.Important);
            }
            catch
            {
            }
        }

        private sealed record LoopRequirements(bool NeedsScheduleLoop, bool NeedsConditionLoop);

        private static string GetFolderDisplayName(ManagedFolder folder)
        {
            if (!string.IsNullOrWhiteSpace(folder.DisplayName))
            {
                return folder.DisplayName;
            }

            if (!string.IsNullOrWhiteSpace(folder.Path))
            {
                return Path.GetFileName(folder.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            }

            return string.Empty;
        }
    }
}
