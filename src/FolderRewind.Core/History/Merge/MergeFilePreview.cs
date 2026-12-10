using FolderRewind.Plugin.Abstractions;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.History.Merge;

public enum MergePreviewKind { Missing, Text, Empty, Binary, Limited, Unavailable }
public sealed record MergeFilePreview(MergePreviewKind Kind, string Text, long Length, string EncodingName = "")
{
    public FileTextFormat? TextFormat { get; init; }
    public string? ContentDigest { get; init; }
    public bool CanCompare => Kind is MergePreviewKind.Text or MergePreviewKind.Empty;
    public static async Task<MergeFilePreview> ReadAsync(MergeFileValue? file, CancellationToken token = default)
    {
        if (file is null) return new(MergePreviewKind.Missing, "", 0);
        try
        {
            await using var input = new FileStream(file.Handle, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
            return await ReadStreamAsync(input, token).ConfigureAwait(false);
        }
        catch (IOException) { return new(MergePreviewKind.Unavailable, "", file.Length); }
        catch (UnauthorizedAccessException) { return new(MergePreviewKind.Unavailable, "", file.Length); }
    }

    internal static async Task<MergeFilePreview> ReadVerifiedAsync(MergeFileValue? file, string ownedRoot, CancellationToken token, bool forFileUnits = false)
    {
        if (file is null) return new(MergePreviewKind.Missing, "", 0);
        using var view = new SemanticMergeSourceView(MergeTreeManifest.Empty, ownedRoot, token);
        await using var input = await view.OpenVerifiedAsync(file, token).ConfigureAwait(false);
        // A small decision range may lie past the whole-file preview's line limit.
        return (await ReadStreamAsync(input, token, forFileUnits ? 2 * 1024 * 1024 : 512 * 1024,
            forFileUnits ? int.MaxValue : 5000).ConfigureAwait(false)) with { ContentDigest = file.Digest };
    }

    private static async Task<MergeFilePreview> ReadStreamAsync(Stream input, CancellationToken token, int maxBytes = 512 * 1024, int maxLines = 5000)
    {
        if (input.Length == 0) return new(MergePreviewKind.Empty, "", 0, "UTF-8") { TextFormat = new("UTF-8", false, "None", false) };
        var bytes = new byte[(int)Math.Min(input.Length, maxBytes)];
        await input.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        var limited = input.Length > maxBytes;
        Encoding encoding = new UTF8Encoding(false, true); int skip = 0;
        if (bytes.Length >= 4 && ((bytes[0] == 0 && bytes[1] == 0 && bytes[2] == 254 && bytes[3] == 255)
            || (bytes[0] == 255 && bytes[1] == 254 && bytes[2] == 0 && bytes[3] == 0)))
            return new(MergePreviewKind.Binary, "", input.Length);
        if (bytes.Length >= 3 && bytes[0] == 239 && bytes[1] == 187 && bytes[2] == 191) skip = 3;
        else if (bytes.Length >= 2 && bytes[0] == 255 && bytes[1] == 254) { encoding = new UnicodeEncoding(false, true, true); skip = 2; }
        else if (bytes.Length >= 2 && bytes[0] == 254 && bytes[1] == 255) { encoding = new UnicodeEncoding(true, true, true); skip = 2; }
        string text;
        try
        {
            // A truncated multibyte suffix is allowed only in a visibly limited preview.
            var decoder = encoding.GetDecoder(); var chars = new char[encoding.GetMaxCharCount(bytes.Length)];
            var count = decoder.GetChars(bytes, skip, bytes.Length - skip, chars, 0, !limited);
            text = new string(chars, 0, count);
        }
        catch (DecoderFallbackException) { return new(MergePreviewKind.Binary, "", input.Length); }
        if (text.Any(c => c == '\0' || (char.IsControl(c) && c is not ('\r' or '\n' or '\t'))))
            return new(MergePreviewKind.Binary, "", input.Length);
        var decodedFormat = DescribeFormat(text, encoding, skip > 0, maxLines, out var displayEnd);
        var format = limited ? null : decodedFormat;
        if (displayEnd < text.Length) { text = text[..displayEnd]; limited = true; }
        return new(limited ? MergePreviewKind.Limited : text.Length == 0 ? MergePreviewKind.Empty : MergePreviewKind.Text,
            text, input.Length, encoding.WebName) { TextFormat = format };
    }

    private static FileTextFormat DescribeFormat(string text, Encoding encoding, bool bom, int maxLines, out int displayEnd)
    {
        var crlf = false; var cr = false; var lf = false;
        int breaks = 0; displayEnd = text.Length;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n') { crlf = true; i++; }
                else cr = true;
            }
            else if (text[i] == '\n') lf = true;
            else continue;
            if (++breaks == maxLines) displayEnd = i + 1;
        }
        var endings = new List<string>(3);
        if (lf) endings.Add("LF");
        if (cr) endings.Add("CR");
        if (crlf) endings.Add("CRLF");
        return new(encoding.CodePage switch { 1200 => "UTF-16 LE", 1201 => "UTF-16 BE", _ => "UTF-8" },
            bom, endings.Count == 0 ? "None" : string.Join("+", endings),
            text.EndsWith('\r') || text.EndsWith('\n'));
    }
}
