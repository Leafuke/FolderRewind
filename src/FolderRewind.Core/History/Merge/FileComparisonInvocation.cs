using FolderRewind.Plugin.Abstractions;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.History.Merge;

internal sealed record ComparisonInputFile(string Version, string Representation, MergePathPresence Presence, string OwnedRoot, MergeFileValue? Value);

internal static class FileComparisonInvocation
{
    internal static async Task<FileComparisonResult?> RunAsync(IFileComparisonCapability provider, PluginInvocationContext context, IDisposable lease,
        ConfigKindRef kind, Guid source, string path, ComparisonInputFile left, ComparisonInputFile right, CancellationToken token)
    {
        Task<FileComparisonResult?>? running = null;
        try
        {
            var limits = FileComparisonLimits.Default;
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, context.PluginLifetime);
            lifetime.CancelAfter(TimeSpan.FromSeconds(15));
            var callToken = lifetime.Token;
            await using var a = Grant(left); await using var b = Grant(right);
            var request = new FileComparisonRequest(kind, source, path, a.Side, b.Side, limits);
            running = Task.Run(async () =>
            {
                try
                {
                    callToken.ThrowIfCancellationRequested();
                    var reply = await provider.CompareAsync(request, context with { OperationCancellation = callToken }).ConfigureAwait(false);
                    callToken.ThrowIfCancellationRequested();
                    return reply is null ? null : Freeze(reply, request);
                }
                finally { lease.Dispose(); }
            });
            try { return await running.WaitAsync(callToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (callToken.IsCancellationRequested && !token.IsCancellationRequested && !context.PluginLifetime.IsCancellationRequested)
            { throw new TimeoutException("File comparison exceeded its time budget."); }
            finally
            {
                // Navigation can finish even if the provider is still leaving its callback. Revoke
                // the input immediately; the callback itself owns the runtime lease until it exits.
                _ = running.ContinueWith(static failed => { _ = failed.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            ComparisonFileAccess Grant(ComparisonInputFile side) => new(side.Version, side.Representation, side.Presence, side.OwnedRoot, side.Value,
                limits.MaximumReadBytesPerSide, callToken);
        }
        finally { if (running is null) lease.Dispose(); }
    }

    internal static FileComparisonResult Freeze(FileComparisonResult result, FileComparisonRequest request)
    {
        var limits = request.Limits;
        if (result.SchemaVersion != 1 || result.Lines is null || result.Fields is null)
            throw new InvalidDataException("Invalid file comparison result.");
        var lineCount = result.Lines.Count; var fieldCount = result.Fields.Count;
        if (lineCount < 0 || lineCount > limits.MaximumLines || fieldCount < 0 || fieldCount > limits.MaximumFields)
            throw new InvalidDataException("File comparison exceeds its record budget.");
        var lines = new FileDiffLine[lineCount]; var fields = new FileFieldChange[fieldCount];
        long bytes = 0;
        void Charge(string? value)
        {
            if (value is null) return;
            if (value.Length > limits.MaximumResultBytes - bytes || (bytes += Encoding.UTF8.GetByteCount(value)) > limits.MaximumResultBytes)
                throw new InvalidDataException("File comparison exceeds the result budget.");
        }
        for (int i = 0; i < lines.Length; i++)
        {
            var line = result.Lines[i];
            if (line is null || !Enum.IsDefined(line.Kind) || line.LeftNumber is <= 0 || line.RightNumber is <= 0)
                throw new InvalidDataException("Invalid file comparison line.");
            Charge(line.LeftText); Charge(line.RightText); lines[i] = line;
        }
        for (int i = 0; i < fields.Length; i++)
        {
            var field = result.Fields[i];
            if (field is null || field.Pointer is null || field.LeftLine is <= 0 || field.RightLine is <= 0)
                throw new InvalidDataException("Invalid file comparison field.");
            Charge(field.Pointer); fields[i] = field;
        }
        foreach (var format in new[] { result.LeftFormat, result.RightFormat })
        { Charge(format?.Encoding); Charge(format?.LineEndings); }
        var frozen = result with
        {
            Lines = Array.AsReadOnly(lines), Fields = Array.AsReadOnly(fields),
            IsTruncated = result.IsTruncated || request.Left.Length > limits.MaximumReadBytesPerSide || request.Right.Length > limits.MaximumReadBytesPerSide
        };
        if (JsonSerializer.SerializeToUtf8Bytes(frozen).Length > limits.MaximumResultBytes)
            throw new InvalidDataException("File comparison exceeds the result budget.");
        return frozen;
    }
}
