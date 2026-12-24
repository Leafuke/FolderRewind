#if TEXTREWIND_ACCEPTANCE
using FolderRewind.Plugin.Abstractions;
using FolderRewind.Services.Plugins.V3;
using FolderRewind.ViewModels;
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services.Development;

internal static partial class NativeArtifactAcceptance
{
    private static async Task VerifyStandaloneToolsAsync(string root, CancellationToken token)
    {
        var targets = PluginToolsCatalog.Read().SelectMany(group => group.Entries).Select(entry => entry.Target)
            .OfType<TextToolTarget>().Where(t => t.Owner.Value == TextPluginId).ToDictionary(t => t.Mode);
        if (targets.Count != 4) throw new InvalidDataException("The installed plugin did not offer all four tools.");
        var left = Directory.CreateDirectory(Path.Combine(root, "tools-a")).FullName;
        var right = Directory.CreateDirectory(Path.Combine(root, "tools-b")).FullName;
        var output = Directory.CreateDirectory(Path.Combine(root, "tools-output")).FullName;
        var compare = new TextToolsViewModel(targets[TextToolMode.Compare]);
        var diff = compare.Compare(StandaloneTextTools.Paste("Aa\n\nold"), StandaloneTextTools.Paste("aa\nnew"),
            new(false, true, true), token);
        if (diff.Layout.Compact.Changes.Count != 1 || diff.Layout.Expanded.Rows[1].Line?.LeftNumber != 3)
            throw new InvalidDataException("Filtered text comparison lost the input line numbers.");

        var utf16 = new UnicodeEncoding(false, true, true);
        var path = Path.Combine(left, "note.txt");
        await File.WriteAllTextAsync(path, "示例 \t\r\n", utf16, token);
        await File.WriteAllTextAsync(Path.Combine(right, "note.txt"), "modified", token);
        var nested = Directory.CreateDirectory(Path.Combine(left, "nested")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(nested, "binary.dat"), [0, 0xff, 1], token);
        await File.WriteAllTextAsync(Path.Combine(nested, "b.md"), "b\n", token);
        var folders = new TextToolsViewModel(targets[TextToolMode.Folders]);
        await folders.ScanAsync(left, right, true, token);
        var pair = (await folders.FilterAsync("note", true, false, token)).Single().Pair;
        if (pair.Status != FolderDifference.Modified || (await folders.OpenPairAsync(pair, token)).Layout.Expanded.Changes.Count != 1)
            throw new InvalidDataException("The selected folder pair did not compare.");
        await folders.ExportAsync(output, folders.OutputName, token);

        var merge = new TextToolsViewModel(targets[TextToolMode.Merge]);
        var a = StandaloneTextTools.Paste("a\nanchor\nb");
        var o = StandaloneTextTools.Paste("ours\nanchor\n1");
        var t = StandaloneTextTools.Paste("theirs\nanchor\n2");
        merge.Resolve(a, o, t, null, default, token);
        var conflicts = merge.Merge!.Conflicts;
        merge.Resolve(a, o, t, conflicts[0].Id, MergeDecisionKind.Ours, token);
        if (merge.CanExport) throw new InvalidDataException("An unfinished merge could be saved.");
        merge.Resolve(a, o, t, conflicts[1].Id, MergeDecisionKind.Theirs, token);
        var file = await merge.ExportAsync(output, merge.OutputName, token);
        if (await File.ReadAllTextAsync(file, token) != "ours\nanchor\n2") throw new InvalidDataException("Wrong merge output.");

        var format = new TextToolsViewModel(targets[TextToolMode.Format]);
        var original = await File.ReadAllBytesAsync(path, token);
        await format.ConvertAsync(null, left, new(TextOutputEncoding.Utf8, TextOutputEnding.Lf, true), token);
        var folder = await format.ExportAsync(output, format.OutputName, token);
        if (format.Conversion is not { Skipped: 1, Items.Count: 2 } ||
            !(await File.ReadAllBytesAsync(Path.Combine(folder, "note.txt"), token)).SequenceEqual("示例\n"u8.ToArray()) ||
            await File.ReadAllTextAsync(Path.Combine(folder, "nested", "b.md"), token) != "b\n" ||
            !(await File.ReadAllBytesAsync(path, token)).SequenceEqual(original))
            throw new InvalidDataException("Unexpected converted copies or input changes.");
    }
}
#endif
