using FolderRewind.Models;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Threading;

namespace FolderRewind.Services
{
    public static partial class BackupService
    {
        /// <summary>
        /// 解析 7z 可执行文件路径（用户配置优先，找不到记录错误日志）。
        /// </summary>
        private static string? ResolveSevenZipExecutable()
        {
            var configPath = ConfigService.CurrentConfig.GlobalSettings?.SevenZipPath;
            var executable = SevenZipExecutableLocator.Resolve(configPath);
            if (string.IsNullOrWhiteSpace(executable))
            {
                Log(I18n.Format("BackupService_Log_SevenZipNotFound"), LogLevel.Error);
            }

            return executable;
        }

        /// <summary>
        /// 匹配 7z 输出中的百分比进度（如 " 42%" 或 "100%"）
        /// </summary>
        private static readonly Regex _progressRegex = new(@"^\s*(\d{1,3})%", RegexOptions.Compiled);

        // 200ms 固定刷新：避免每个 stdout 行都向 UI 线程排队，减轻 DispatcherQueue 压力。
        private static long _lastProgressUpdateTimestamp;
        private const long ProgressUpdateIntervalMs = 200;

        private static bool ShouldUpdateProgress()
        {
            var now = Stopwatch.GetTimestamp();
            var elapsedMs = (now - _lastProgressUpdateTimestamp) * 1000.0 / Stopwatch.Frequency;
            if (elapsedMs < ProgressUpdateIntervalMs && _lastProgressUpdateTimestamp != 0)
                return false;
            _lastProgressUpdateTimestamp = now;
            return true;
        }

        /// <summary>
        /// 运行一次 7z 进程并等待退出：stdout 逐行解析百分比进度（经 200ms 节流向 UI 报告，
        /// 进度可由 progressBase/progressRange 映射到总任务的某一段），stderr 保留最后一行
        /// 供任务错误显示。命令行强制附加 -ssw（允许读取被共享写入的文件），
        /// 日志参数可传脱敏版本。退出码非 0 即失败。
        /// </summary>
        private static async Task<bool> RunSevenZipProcessAsync(
            string sevenZipExe, string arguments,
            string? workingDirectory = null, string? logArguments = null,
            BackupTask? taskToUpdate = null,
            double progressBase = 0, double progressRange = 100,
            bool runAtLowPriority = false, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            arguments = EnsureSswArgument(arguments);
            logArguments = EnsureSswArgument(logArguments ?? arguments);

            var pInfo = new ProcessStartInfo
            {
                FileName = sevenZipExe,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            if (!string.IsNullOrWhiteSpace(workingDirectory))
            {
                pInfo.WorkingDirectory = workingDirectory;
            }

            Log($"[CMD] {Path.GetFileName(sevenZipExe)} {logArguments}", LogLevel.Debug);

            var errors = new Queue<string>();

            try
            {
                using var p = new Process { StartInfo = pInfo };
                p.OutputDataReceived += (s, e) =>
                {
                    if (string.IsNullOrWhiteSpace(e.Data)) return;
                    Log($"[7z] {e.Data}");

                    // 解析 7z 的百分比进度输出（如 " 42%" 或 " 15% 3 + file.txt"）
                    if (taskToUpdate != null)
                    {
                        var match = _progressRegex.Match(e.Data);
                        if (match.Success && int.TryParse(match.Groups[1].Value, out int percent) && percent >= 0 && percent <= 100)
                        {
                            double mapped = progressBase + (double)percent / 100.0 * progressRange;
                            // 每次 stdout 行都计算进度值，但每 200ms 才向 UI 线程排队一次，避免
                            // 大量 Enqueue 调用造成 DispatcherQueue 积压。
                            if (ShouldUpdateProgress())
                            {
                                UiDispatcherService.Enqueue(() =>
                                {
                                    if (taskToUpdate.IsIndeterminate) taskToUpdate.IsIndeterminate = false;
                                    taskToUpdate.Progress = Math.Min(mapped, 100);
                                });
                            }
                        }
                    }
                };
                p.ErrorDataReceived += (s, e) =>
                {
                    if (string.IsNullOrWhiteSpace(e.Data)) return;
                    Log($"[7z Err] {e.Data}", LogLevel.Error);
                    if (errors.Count == 12) errors.Dequeue();
                    errors.Enqueue(e.Data.Length <= 512 ? e.Data : e.Data[..512]);
                };

                p.Start();
                var processHandle = p.Handle;
                var operation = arguments.Split(' ', 2)[0];
                using var phase = HistoryOperationDiagnostics.Current?.Measure("archive-" + operation);
                HistoryOperationDiagnostics.Current?.Count("7z-" + operation);
                using var observation = FolderRewind.Plugin.Runtime.Artifacts.ArtifactDiagnostics.ObserveProcess(p, "core");
                ApplyLowPriorityIfRequested(p, runAtLowPriority);
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                await ProcessWaitService.WaitAsync(p, Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                HistoryOperationDiagnostics.ObserveNativeProcess(processHandle);

                // 7z 返回非零退出码且有 stderr 输出时，将错误信息写入任务
                if (p.ExitCode != 0 && taskToUpdate is not null && errors.Count > 0)
                {
                    var diagnostic = string.Join(Environment.NewLine, errors);
                    bool ReportsWindowsError(int code) => diagnostic.Contains(new System.ComponentModel.Win32Exception(code).Message.TrimEnd('.'),
                        StringComparison.CurrentCultureIgnoreCase);
                    var key = ReportsWindowsError(32) || ReportsWindowsError(33) ? "BackupReceipt_Locked"
                        : ReportsWindowsError(5) ? "BackupReceipt_Access" : "BackupReceipt_ArchiveRead";
                    var message = I18n.GetString(key) + Environment.NewLine + diagnostic;
                    await RunOnUIAsync(() => { if (string.IsNullOrWhiteSpace(taskToUpdate.ErrorMessage)) taskToUpdate.ErrorMessage = message; });
                }

                return p.ExitCode == 0;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                Log(I18n.Format("BackupService_Log_SystemError", ex.Message), LogLevel.Error);
                if (taskToUpdate != null)
                {
                    UiDispatcherService.Enqueue(() =>
                    {
                        if (string.IsNullOrEmpty(taskToUpdate.ErrorMessage))
                            taskToUpdate.ErrorMessage = ex.Message;
                    });
                }
                return false;
            }
        }

        /// <summary>
        /// 确保命令行包含 -ssw 参数（已存在则原样返回），保证备份运行中的游戏文件也能读取。
        /// </summary>
        private static string EnsureSswArgument(string? arguments)
        {
            if (string.IsNullOrWhiteSpace(arguments))
                return "-ssw";

            if (Regex.IsMatch(arguments, @"(?:^|\s)-ssw(?:\s|$)", RegexOptions.IgnoreCase))
                return arguments;

            return arguments + " -ssw";
        }
    }
}
