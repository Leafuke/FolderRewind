using FolderRewind.Models;
using System;
using System.Collections.Generic;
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
        /// 自定义文件类型处理：主压缩完成后，对匹配各规则的文件执行追加压缩（不同压缩等级）。
        /// 按压缩等级分组，每组生成一次 7z 追加命令，减少进程调用次数。
        /// </summary>
        private static async Task<bool> RunFileTypeRulePassesAsync(
            string sourceDir,
            string archivePath,
            ArchiveSettings settings,
            IReadOnlyList<string> capturedPaths,
            string? password = null,
            BackupTask? taskToUpdate = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!settings.FileTypeHandlingEnabled || settings.FileTypeRules == null || settings.FileTypeRules.Count == 0)
                return true;

            string? sevenZipExe = ResolveSevenZipExecutable();
            if (string.IsNullOrEmpty(sevenZipExe)) return false;

            var activeRules = settings.FileTypeRules
                .Where(r => !string.IsNullOrWhiteSpace(r.Pattern))
                .ToList();
            if (activeRules.Count == 0) return true;

            // 按压缩等级分组（相同等级的模式合并处理）
            var levelGroups = activeRules
                .GroupBy(r => r.CompressionLevel)
                .ToList();

            bool allSuccess = true;
            var tempFiles = new List<string>();

            try
            {
                foreach (var group in levelGroups)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int level = group.Key;
                    var patterns = group.Select(r => r.Pattern.Trim()).ToList();
                    var patternMatchers = CompileFileTypeWildcardPatterns(patterns);

                    Log(I18n.Format("BackupService_Log_FileTypeRulePass", level, string.Join(", ", patterns)), LogLevel.Info);

                    // 全量和增量都从同一份已校验过边界的清单筛选，保留不同压缩等级的重叠规则。
                    var matchedFiles = capturedPaths.Where(path => MatchesAnyFileTypePattern(path, patternMatchers)).ToArray();
                    if (matchedFiles.Length == 0) continue;

                    string tmpList = Path.GetTempFileName();
                    tempFiles.Add(tmpList);
                    File.WriteAllLines(tmpList, matchedFiles);

                    var sb = new StringBuilder();
                    sb.Append($"a -t{settings.Format} \"{archivePath}\" @\"{tmpList}\" -scsUTF-8 -spd");
                    sb.Append($" -mx={level} -m0={settings.Method} -ms=off -ssw");
                    int cpuThreads = NormalizeCpuThreadCount(settings.CpuThreads);
                    if (cpuThreads > 0) sb.Append($" -mmt{cpuThreads}"); else sb.Append(" -mmt");
                    if (!string.IsNullOrWhiteSpace(password)) sb.Append($" -p\"{password}\" -mhe=on");
                    sb.Append(" -bsp1");

                    if (!AppendAdditionalBackupArguments(sb, settings, taskToUpdate))
                    {
                        allSuccess = false;
                        continue;
                    }

                    string args = sb.ToString();
                    string safeArgs = string.IsNullOrWhiteSpace(password) ? args : args.Replace(password, "***");

                    bool ok = await RunSevenZipProcessAsync(sevenZipExe, args, sourceDir, safeArgs, taskToUpdate, runAtLowPriority: settings.RunCompressionAtLowPriority, cancellationToken: cancellationToken);
                    if (!ok) allSuccess = false;
                }
            }
            finally
            {
                foreach (var tmp in tempFiles) { try { File.Delete(tmp); } catch { } }
            }

            return allSuccess;
        }

        private static IReadOnlyList<Regex> CompileFileTypeWildcardPatterns(
            IEnumerable<string> patterns)
            => (patterns ?? Array.Empty<string>())
                .Where(pattern => !string.IsNullOrWhiteSpace(pattern))
                .Select(pattern => new Regex(
                    "^" + Regex.Escape(pattern.Trim())
                        .Replace("\\*", ".*", StringComparison.Ordinal)
                        .Replace("\\?", ".", StringComparison.Ordinal) + "$",
                    RegexOptions.IgnoreCase
                        | RegexOptions.CultureInvariant
                        | RegexOptions.Compiled,
                    PathRuleMatcher.RegexTimeout))
                .ToArray();

        private static bool MatchesAnyFileTypePattern(
            string filePath,
            IReadOnlyList<Regex> matchers)
            => matchers.Any(matcher => MatchesFileTypePattern(filePath, matcher));

        private static bool MatchesFileTypePattern(string filePath, Regex matcher)
        {
            string fileName = Path.GetFileName(filePath);
            return (!string.IsNullOrEmpty(fileName) && matcher.IsMatch(fileName))
                || matcher.IsMatch(filePath);
        }

        private static int NormalizeCpuThreadCount(int cpuThreads)
        {
            if (cpuThreads <= 0)
            {
                return 0;
            }

            return Math.Clamp(cpuThreads, 1, Math.Max(Environment.ProcessorCount, 1));
        }

        private static bool AppendAdditionalBackupArguments(StringBuilder builder, ArchiveSettings settings, BackupTask? taskToUpdate)
        {
            if (SevenZipAdditionalArguments.AppendValidated(builder, settings.AdditionalSevenZipArguments, out var errorMessage))
            {
                return true;
            }

            var message = I18n.Format("BackupService_Log_InvalidAdditional7zArgs", errorMessage ?? string.Empty);
            Log(message, LogLevel.Error);
            if (taskToUpdate != null)
            {
                UiDispatcherService.Enqueue(() =>
                {
                    if (string.IsNullOrEmpty(taskToUpdate.ErrorMessage))
                    {
                        taskToUpdate.ErrorMessage = message;
                    }
                });
            }

            return false;
        }

        private static void ApplyLowPriorityIfRequested(Process process, bool runAtLowPriority)
        {
            if (!runAtLowPriority)
            {
                return;
            }

            try
            {
                if (!process.HasExited)
                {
                    process.PriorityClass = ProcessPriorityClass.BelowNormal;
                }
            }
            catch
            {
            }
        }

    }
}
