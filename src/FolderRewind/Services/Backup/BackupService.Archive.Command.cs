using FolderRewind.Models;
using FolderRewind.Plugin.Runtime.Artifacts;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Threading;

namespace FolderRewind.Services
{
    public static partial class BackupService
    {
        private static async Task<bool> Run7zCommandAsync(
            string sourceDir,
            string archivePath,
            ArchiveSettings settings,
            string? password = null,
            string? listFile = null,
            IReadOnlyList<FileTypeRule>? fileTypeExclusions = null,
            BackupTask? taskToUpdate = null,
            bool applyAdditionalArguments = false,
            IReadOnlyList<string>? capturedPaths = null,
            IReadOnlyList<string>? capturedDirectories = null, CancellationToken cancellationToken = default,
            ICollection<string>? archivedDirectories = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? sevenZipExe = ResolveSevenZipExecutable();
            if (string.IsNullOrEmpty(sevenZipExe)) return false;

            string? generatedListFile = null;

            try
            {
                if (listFile is null && capturedPaths is not null)
                {
                    generatedListFile = Path.GetTempFileName();
                    // Directory arguments recurse in 7z. Include only genuinely empty captured directories;
                    // parent entries are emitted by the selected files without widening the boundary.
                    var nonempty = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var file in capturedPaths)
                    {
                        var parent = file;
                        while (parent.LastIndexOf('/') is var separator && separator >= 0)
                        { parent = parent[..separator]; nonempty.Add(parent); }
                    }
                    // Captured paths use '/'; physical volume paths require native separators for filesystem access.
                    var empty = (capturedDirectories ?? Array.Empty<string>()).Where(directory =>
                        !nonempty.Contains(directory)
                        && !Directory.EnumerateFileSystemEntries(ArtifactPathRules.ResolveUnderRoot(sourceDir, directory)).Any()).ToArray();
                    if (archivedDirectories is not null)
                        foreach (var directory in empty) archivedDirectories.Add(directory);
                    var special = CompileFileTypeWildcardPatterns((fileTypeExclusions ?? Array.Empty<FileTypeRule>()).Select(rule => rule.Pattern));
                    File.WriteAllLines(generatedListFile,
                        capturedPaths.Where(path => !MatchesAnyFileTypePattern(path, special)).Concat(empty), new UTF8Encoding(false));
                    listFile = generatedListFile;
                }

                // 构建参数
                // -mx: 压缩等级
                // -ssw: 即使打开也压缩
                // -m0: 算法
                var sb = new StringBuilder();
                sb.Append($"a -t{settings.Format} \"{archivePath}\"");

                if (listFile != null)
                {
                    // 使用文件列表
                    sb.Append($" @\"{listFile}\" -scsUTF-8");
                }
                else
                {
                    // 只有仅删除增量会传入仅含内部标记的临时目录。
                    sb.Append($" \"{sourceDir}\\*\"");
                }

                sb.Append($" -mx={settings.CompressionLevel} -m0={settings.Method} -ssw");
                if (listFile is not null) sb.Append(" -spd"); // List entries are literal paths, never wildcards.

                int cpuThreads = NormalizeCpuThreadCount(settings.CpuThreads);
                if (cpuThreads > 0)
                {
                    sb.Append($" -mmt{cpuThreads}");
                }
                else
                {
                    sb.Append(" -mmt"); // 默认自动线程数
                }

                if (!string.IsNullOrWhiteSpace(password))
                {
                    sb.Append($" -p\"{password}\" -mhe=on");
                }
                sb.Append(" -bsp1"); // 开启进度输出到 stderr/stdout

                // 自定义文件类型处理：关闭固实压缩，排除待特殊处理的文件模式
                if (fileTypeExclusions != null && fileTypeExclusions.Count > 0)
                {
                    sb.Append(" -ms=off");
                    foreach (var rule in fileTypeExclusions.Where(r => capturedPaths is null && !string.IsNullOrWhiteSpace(r.Pattern)))
                    {
                        sb.Append($" -xr!\"{rule.Pattern.Trim()}\"");
                    }
                }

                if (applyAdditionalArguments && !AppendAdditionalBackupArguments(sb, settings, taskToUpdate))
                {
                    return false;
                }

                string args = sb.ToString();
                string safeArgs = string.IsNullOrWhiteSpace(password) ? args : args.Replace(password, "***");

                return await RunSevenZipProcessAsync(sevenZipExe, args, sourceDir, safeArgs, taskToUpdate, runAtLowPriority: settings.RunCompressionAtLowPriority, cancellationToken: cancellationToken);
            }
            finally
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(generatedListFile))
                    {
                        File.Delete(generatedListFile);
                    }
                }
                catch
                {
                }
            }
        }
    }
}
