using FolderRewind.History.Merge;
using FolderRewind.Plugin.Abstractions;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace FolderRewind.Services.Plugins.V3;

internal enum TextToolMode { Compare, Folders, Merge, Format }
internal sealed record TextToolTarget(PluginId Owner, string Version, string Digest, string Provider, TextToolMode Mode)
{
    internal string Title => I18n.GetString("TextTools_" + Mode);
    internal string Help => I18n.GetString("TextTools_" + Mode + "Help");
    internal string Icon => Mode switch
    {
        TextToolMode.Compare => "\uE8AB", TextToolMode.Folders => "\uE8B7",
        TextToolMode.Merge => "\uE8B5", _ => "\uE8D2"
    };
}

internal sealed class StandaloneTextTools(TextToolTarget target)
{
    internal static IEnumerable<TextToolTarget> List(PluginId id, PluginManifestContract manifest)
    {
        if (manifest.FileComparisonProviders.Count == 0 ||
            PluginV3PackageService.GetActivePackageSha256(id, manifest.Version) is not { } hash) yield break;
        foreach (var provider in manifest.FileComparisonProviders)
        {
            using var lease = PluginV3RuntimeService.Runtime.TryAcquire<IFileComparisonCapability>(id,
                c => c.ProviderId == provider.ProviderId && c is IStandaloneTextTools, default);
            if (lease is null) continue;
            foreach (var mode in Enum.GetValues<TextToolMode>()) yield return new(id, manifest.Version, hash, provider.ProviderId, mode);
            yield break;
        }
    }

    internal bool Available => PluginV3RuntimeService.Runtime.GetActiveManifest(target.Owner)?.Version == target.Version
        && PluginV3PackageService.GetActivePackageSha256(target.Owner, target.Version) == target.Digest;

    // Invoke and copy the response before releasing the provider. A tool page holds no
    // plugin object while the user is reviewing results or choosing a destination.
    private T Call<T>(Func<IStandaloneTextTools, CancellationToken, T> run, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var lease = PluginV3RuntimeService.Runtime.TryAcquire<IFileComparisonCapability>(target.Owner,
            c => c.ProviderId == target.Provider && c is IStandaloneTextTools, token);
        if (lease?.Capability is not IStandaloneTextTools provider || !Available)
            throw new InvalidOperationException(I18n.GetString("Tools_Unavailable"));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lease.Context.PluginLifetime);
        var result = run(provider, linked.Token);
        linked.Token.ThrowIfCancellationRequested();
        return result;
    }

    internal static string Decode(ReadOnlyMemory<byte> content)
    {
        var data = content.Span;
        Encoding codec = data.StartsWith((ReadOnlySpan<byte>)[0xff, 0xfe]) ? new UnicodeEncoding(false, true, true)
            : data.StartsWith((ReadOnlySpan<byte>)[0xfe, 0xff]) ? new UnicodeEncoding(true, true, true)
            : new UTF8Encoding(true, true);
        var text = codec.GetString(data.StartsWith(codec.Preamble) ? data[codec.Preamble.Length..] : data);
        if (text.Contains('\0')) throw new InvalidDataException();
        return text;
    }

    internal static TextToolFile Paste(string text)
    {
        var bytes = new UTF8Encoding(false, true).GetBytes(text);
        if (bytes.Length > LocalToolFiles.InputLimit) throw new InvalidDataException();
        return new("snippet.txt", bytes);
    }

    private static TextToolFile Snapshot(TextToolFile file) => new(file.Name, file.Content.ToArray());

    internal TextToolComparison Compare(TextToolFile a, TextToolFile b, TextCompareOptions options, CancellationToken token)
        => Call((provider, ct) =>
        {
            var limits = FileComparisonLimits.Default with { MaximumReadBytesPerSide = LocalToolFiles.InputLimit };
            var result = provider.Compare(Snapshot(a), Snapshot(b), options, limits, ct) ?? throw new InvalidDataException();
            if (result.Added < 0 || result.Deleted < 0 || result.Modified < 0) throw new InvalidDataException();
            FileComparisonSide Side(TextToolFile file) => new("", "", MergePathPresence.Present, file.Content.Length, null);
            var frozen = FileComparisonInvocation.Freeze(result.Preview,
                new(new(new("folderrewind.core"), "default"), Guid.Empty, a.Name, Side(a), Side(b), limits));
            return result with { Preview = frozen };
        }, token);

    internal TextToolMerge Merge(TextToolFile b, TextToolFile o, TextToolFile t, IReadOnlyDictionary<string, MergeDecisionKind> choices,
        CancellationToken token) => Call((provider, ct) =>
    {
        var reply = provider.Merge(Snapshot(b), Snapshot(o), Snapshot(t), new Dictionary<string, MergeDecisionKind>(choices), ct)
            ?? throw new InvalidDataException();
        if (reply.Conflicts.Count is < 0 or > 4096 || reply.Candidate is { Length: > 16 << 20 }) throw new InvalidDataException();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var units = new List<TextToolConflict>();
        long length = 0;
        for (int i = 0; i < reply.Conflicts.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var unit = reply.Conflicts[i];
            var label = PluginV3RuntimeService.Resolve(unit.Label);
            length += (long)label.Length + (unit.Base?.Length ?? 0) + (unit.Ours?.Length ?? 0) + (unit.Theirs?.Length ?? 0);
            if (length > 8 << 20 || string.IsNullOrEmpty(unit.Id) || unit.Id.Length > 128 || !ids.Add(unit.Id))
                throw new InvalidDataException();
            units.Add(unit with { Label = new(label, new Dictionary<string, string>()) });
        }
        if (!choices.Keys.All(ids.Contains) || (choices.Count == units.Count) != (reply.Candidate is not null))
            throw new InvalidDataException();
        return new TextToolMerge(units, reply.Candidate?.ToArray());
    }, token);

    internal TextToolInspection? Inspect(TextToolFile file, TextConversion conversion, CancellationToken token)
        => Call((provider, ct) =>
        {
            var reply = provider.Inspect(Snapshot(file), conversion, ct);
            if (reply is null) return null;
            if (reply.Candidate is not { Length: <= 8 << 20 } || reply.Format is null || reply.Format.Encoding.Length > 64 ||
                reply.Format.LineEndings.Length > 64 || reply.Lines < 0 || reply.Characters < 0) throw new InvalidDataException();
            return reply with { Candidate = reply.Candidate.ToArray() };
        }, token);
}
