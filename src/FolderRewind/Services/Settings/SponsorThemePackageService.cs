using FolderRewind.Models;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;

namespace FolderRewind.Services;

// The portable contract deliberately has no paths, scheme IDs, settings or entitlement fields.
internal sealed record SponsorThemeManifest(
    int Version, string Name, string Author, string Description,
    string ThemeId, int AccentIndex, SponsorAccentPalette? Palette, int Backdrop,
    string? Title, string? Icon, SponsorBackgroundKind Background,
    bool Enabled, int Stretch, double Opacity, double Overlay, SponsorNavigationAnimationKind Animation);

[JsonSerializable(typeof(SponsorThemeManifest))]
[JsonSourceGenerationOptions(WriteIndented = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal partial class SponsorThemeJsonContext : JsonSerializerContext;

internal sealed record SponsorThemeExport(string Name, string Author, string Description, bool Image, bool Title, bool Icon);

// Keep the validated pixels for committing. The temporary file is used only by the shell image loader.
internal sealed record SponsorThemePreview(SponsorAppearanceScheme Scheme, byte[]? Image);

internal static class SponsorThemePackageService
{
    private const int MaxImage = 24 * 1024 * 1024;
    private const int MaxManifest = 32 * 1024;
    private const int MaxPackage = MaxImage + 128 * 1024;
    private const string ManifestEntry = "theme.json";
    private const string ImageEntry = "assets/background.png";

    internal static bool HasImage(SponsorAppearanceSnapshot value) =>
        value.BackgroundEnabled && value.BackgroundKind == SponsorBackgroundKind.Image
        && !string.IsNullOrWhiteSpace(value.BackgroundImagePath);

    internal static Task ExportAsync(string path, SponsorAppearanceSnapshot value, SponsorThemeExport options)
    {
        if (!SponsorService.IsUnlocked) throw new SponsorAppearanceException(SponsorAppearanceError.Locked);
        return Task.Run(async () =>
        {
            CheckPath(path);
            var includeImage = options.Image && HasImage(value);
            var manifest = new SponsorThemeManifest(1, options.Name.Trim(), options.Author.Trim(), options.Description.Trim(),
                value.ThemeId, value.AccentColorIndex, value.AccentColorIndex == SponsorAppearancePolicy.CustomAccentIndex ? value.AccentPalette : null,
                value.BackdropIndex, options.Title ? value.TitleText : null, options.Icon ? value.TitleIconGlyph : null,
                value.BackgroundKind, includeImage || (value.BackgroundKind == SponsorBackgroundKind.ThemeGradient && value.BackgroundEnabled),
                value.BackgroundStretchIndex, value.BackgroundOpacity, value.BackgroundOverlayOpacity, value.NavigationAnimation);
            Validate(manifest, includeImage);
            var json = JsonSerializer.SerializeToUtf8Bytes(manifest, SponsorThemeJsonContext.Default.SponsorThemeManifest);
            if (json.Length > MaxManifest) throw Invalid();

            byte[]? image = null;
            if (includeImage)
            {
                var source = Path.GetFullPath(value.BackgroundImagePath);
                var directory = Path.Combine(ConfigService.ConfigDirectory, "SponsorBackground");
                if (!string.Equals(Path.GetDirectoryName(source), Path.GetFullPath(directory), StringComparison.OrdinalIgnoreCase)
                    || File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)
                    || File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint)
                    || !SponsorPersonalizationService.IsSupportedBackgroundExtension(Path.GetExtension(source))) throw Invalid();
                using var file = File.OpenRead(source);
                image = await ToPngAsync(ReadBounded(file, file.Length, MaxImage), requirePng: false);
            }

            AtomicFileService.Write(path, output =>
            {
                using var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
                using (var entry = archive.CreateEntry(ManifestEntry).Open()) entry.Write(json);
                if (image is null) return;
                using var asset = archive.CreateEntry(ImageEntry, CompressionLevel.NoCompression).Open();
                asset.Write(image);
            });
        });
    }

    // Only the manifest and optional image entry are allowed. Neither archive paths nor user-supplied names
    // are ever used to construct a local destination.
    internal static Task<SponsorThemePreview> ReadPreviewAsync(string path, SponsorAppearanceSnapshot local)
        => Task.Run(async () =>
        {
            CheckPath(path);
            using var stream = File.OpenRead(path);
            if (stream.Length > MaxPackage) throw Invalid();
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
            if (archive.Entries.Count is < 1 or > 2 || archive.GetEntry(ManifestEntry) is not { } metadata) throw Invalid();
            var asset = archive.GetEntry(ImageEntry);
            if (archive.Entries.Count != (asset is null ? 1 : 2)) throw Invalid();
            SponsorThemeManifest manifest;
            using (var content = metadata.Open())
                manifest = JsonSerializer.Deserialize(ReadBounded(content, metadata.Length, MaxManifest),
                    SponsorThemeJsonContext.Default.SponsorThemeManifest) ?? throw Invalid();
            Validate(manifest, asset != null);
            byte[]? image = null;
            var previewPath = "";
            if (asset != null)
            {
                using var content = asset.Open();
                image = await ToPngAsync(ReadBounded(content, asset.Length, MaxImage), requirePng: true);
                previewPath = Path.Combine(Path.GetTempPath(), $"FolderRewind-preview-{Guid.NewGuid():N}.png");
                AtomicFileService.Write(previewPath, output => output.Write(image));
            }

            var scheme = new SponsorAppearanceScheme
            {
                Name = manifest.Name.Trim(), Author = manifest.Author.Trim(), Description = manifest.Description.Trim(),
                Appearance = new(manifest.ThemeId, manifest.AccentIndex, manifest.Backdrop,
                    manifest.Title ?? local.TitleText, manifest.Icon ?? local.TitleIconGlyph,
                    manifest.Background, manifest.Enabled, previewPath, manifest.Stretch,
                    manifest.Opacity, manifest.Overlay, manifest.Animation, manifest.Palette)
            };
            return new SponsorThemePreview(scheme, image);
        });

    internal static Task DiscardPreviewAsync(SponsorThemePreview preview) => Task.Run(async () =>
    {
        if (preview.Image is null) return;
        var path = preview.Scheme.Appearance.BackgroundImagePath;
        // The shell may still be finishing an asynchronous image read after a quick cancel.
        for (var attempt = 0; ; attempt++)
        {
            try { File.Delete(path); return; }
            catch (IOException) when (attempt < 2) { await Task.Delay(150); }
        }
    });

    internal static async Task ImportAsync(SponsorThemePreview preview)
    {
        if (!SponsorService.IsUnlocked) throw new SponsorAppearanceException(SponsorAppearanceError.Locked);
        var destination = "";
        if (preview.Image is { } image)
        {
            destination = Path.Combine(ConfigService.ConfigDirectory, "SponsorBackground", $"background-{Guid.NewGuid():N}.png");
            await Task.Run(() => AtomicFileService.Write(destination, output => output.Write(image)));
        }
        try
        {
            await SponsorAppearanceService.Controller.ImportAsync(preview.Scheme with
            {
                Appearance = preview.Scheme.Appearance with { BackgroundImagePath = destination }
            });
        }
        catch (ConfigEditRollbackException) { throw; } // A queued snapshot may still reference the image.
        catch
        {
            if (destination.Length > 0) await Task.Run(() => File.Delete(destination));
            throw;
        }
    }

    private static void CheckPath(string path)
    {
        if (!string.Equals(Path.GetExtension(path), ".frtheme", StringComparison.OrdinalIgnoreCase)) throw Invalid();
    }

    private static void Validate(SponsorThemeManifest m, bool hasImage)
    {
        static bool Text(string? text, int limit) => text != null && text.Length <= limit
            && !text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'));
        static bool SingleLine(string? text, int limit) => Text(text, limit) && !text!.Any(char.IsControl);
        if (m.Version != 1 || !SingleLine(m.Name, 100) || string.IsNullOrWhiteSpace(m.Name)
            || !SingleLine(m.Author, 100) || !Text(m.Description, 1000)
            || m.Title != null && !SingleLine(m.Title, 256)
            || m.Icon != null && !IconCatalog.TitleIconGlyphs.Contains(m.Icon)
            || m.ThemeId is null || m.ThemeId != "" && !SponsorAppearancePolicy.Themes.Any(t => t.Id == m.ThemeId)
            || m.AccentIndex is < 0 or > SponsorAppearancePolicy.CustomAccentIndex
            || (m.AccentIndex == SponsorAppearancePolicy.CustomAccentIndex) != (m.Palette != null)
            || m.Palette is { } p && (!SponsorAppearancePolicy.ValidColor(p.Base)
                || p.Light != null && !SponsorAppearancePolicy.ValidColor(p.Light)
                || p.Dark != null && !SponsorAppearancePolicy.ValidColor(p.Dark))
            || m.Backdrop is < 0 or > 1 || m.Stretch is < 0 or > 2
            || !double.IsFinite(m.Opacity) || !double.IsFinite(m.Overlay)
            || m.Opacity is < 0 or > 1 || m.Overlay is < 0 or > 1
            || !Enum.IsDefined(m.Animation) || !Enum.IsDefined(m.Background)
            || m.Background == SponsorBackgroundKind.ThemeGradient && m.ThemeId.Length == 0
            || hasImage != (m.Enabled && m.Background == SponsorBackgroundKind.Image)) throw Invalid();
    }

    private static byte[] ReadBounded(Stream input, long declared, int limit)
    {
        if (declared < 1 || declared > limit) throw Invalid();
        var bytes = new byte[(int)declared];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1) throw Invalid();
        return bytes;
    }

    // Re-encode a single frame to discard the original metadata and any unrelated file payload.
    private static async Task<byte[]> ToPngAsync(byte[] bytes, bool requirePng)
    {
        using var source = new MemoryStream(bytes, writable: false);
        using var input = source.AsRandomAccessStream();
        var decoder = requirePng ? await BitmapDecoder.CreateAsync(BitmapDecoder.PngDecoderId, input)
            : await BitmapDecoder.CreateAsync(input);
        if (decoder.PixelWidth is 0 or > 8192 || decoder.PixelHeight is 0 or > 8192
            || (long)decoder.PixelWidth * decoder.PixelHeight > 16_777_216) throw Invalid();

        using var pixels = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
        using var target = new MemoryStream();
        using var output = target.AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
        encoder.SetSoftwareBitmap(pixels);
        await encoder.FlushAsync();
        if (target.Length > MaxImage) throw Invalid();
        return target.ToArray();
    }

    private static InvalidDataException Invalid() => new(I18n.GetString("Appearance_InvalidPackage"));
}
