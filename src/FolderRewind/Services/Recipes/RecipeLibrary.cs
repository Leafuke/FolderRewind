using FolderRewind.Models;
using FolderRewind.Recipes;
using FolderRewind.Services.Discovery;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal static class RecipeLibrary
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static string ObjectFile(string digest)
    {
        if (digest.Length != 64 || !digest.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("SHA-256");
        return Path.Combine(ConfigService.ConfigDirectory, "recipes", "objects", digest + RecipeCodec.Extension);
    }

    public static async Task<byte[]> ReadBytesAsync(string path, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 8192, true);
        if (stream.Length is 0 or > RecipeCodec.MaxBytes) throw new InvalidDataException("size");
        var data = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(data, token);
        return data;
    }

    public static async Task<RecipePackage> LoadAsync(string digest, CancellationToken token)
    {
        var data = await ReadBytesAsync(ObjectFile(digest), token).ConfigureAwait(false);
        if (RecipeCodec.Digest(data) != digest) throw new InvalidDataException("SHA-256");
        return RecipeCodec.Read(data);
    }

    public static async Task<string> StoreAsync(RecipePackage package, CancellationToken token)
    {
        if (ConfigService.IsRecoveryMode) throw new InvalidOperationException(I18n.GetString("Config_MutationDisabledInRecovery"));
        var data = RecipeCodec.Write(package);
        var digest = RecipeCodec.Digest(data);
        var path = ObjectFile(digest);
        if (File.Exists(path))
        {
            try
            {
                if (RecipeCodec.Digest(await ReadBytesAsync(path, token)) == digest) return digest;
            }
            catch (InvalidDataException) { /* Replace a corrupt local copy with validated bytes. */ }
        }
        await AtomicFileService.WriteAsync(path, (stream, ct) => stream.WriteAsync(data.AsMemory(), ct).AsTask(), token);
        return digest;
    }

    public static async Task<RecipeEntry> AddAsync(RecipePackage package, CancellationToken token, RecipeCatalogItem? official = null)
    {
        var digest = await StoreAsync(package, token);
        var recipe = package.Recipe;
        var entry = new RecipeEntry(recipe?.Id ?? package.Definitions.Single().Id,
            recipe?.Version ?? package.Definitions.Single().Version, recipe?.Name ?? package.Definitions.Single().Name,
            digest, recipe == null, false, official?.ShareCode ?? "", official?.IsRecommended == true);
        var entries = new List<RecipeEntry> { entry };
        if (recipe != null)
            foreach (var definition in package.Definitions)
                entries.Add(new(definition.Id, definition.Version, definition.Name,
                    await StoreAsync(RecipeCodec.DefinitionPackage(definition), token), true));

        await EditAsync(state =>
        {
            foreach (var add in entries)
            {
                var current = state.Library.FirstOrDefault(x => x.IsDefinition == add.IsDefinition
                    && x.Id == add.Id && x.Version == add.Version);
                if (current != null && current.Digest != add.Digest)
                    throw new InvalidOperationException(I18n.Format("Recipes_Collision", add.Name, add.Version));
                if (current == null) state.Library.Add(add);
                else if (add.Code.Length != 0)
                    state.Library[state.Library.IndexOf(current)] = add with { Enabled = current.Enabled };
            }
        }, token);
        return entry;
    }

    public static async Task<IReadOnlyList<DiscoveryDefinition>> EnabledDefinitionsAsync(CancellationToken token)
    {
        var enabled = ConfigService.CurrentConfig.Recipes.Library.Where(item => item.IsDefinition && item.Enabled).ToArray();
        var result = new List<DiscoveryDefinition>();
        foreach (var entry in enabled)
        {
            try { result.Add((await LoadAsync(entry.Digest, token).ConfigureAwait(false)).Definitions.Single()); }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                LogService.LogWarning($"Unavailable definition {entry.Id} {entry.Version}", nameof(RecipeLibrary));
            }
        }
        return result;
    }

    public static async Task EditAsync(Action<RecipeState> edit, CancellationToken token)
    {
        await Gate.WaitAsync(token);
        try
        {
            if (ConfigService.IsRecoveryMode) throw new InvalidOperationException(I18n.GetString("Config_MutationDisabledInRecovery"));
            var app = ConfigService.CurrentConfig;
            var old = app.Recipes;
            var next = old.Copy();
            edit(next);
            await ConfigEditTransaction.ApplyAsync(() => app.Recipes = next,
                () => { if (app.Recipes == next) app.Recipes = old; },
                () => ConfigService.SaveAsync(), I18n.GetString("Common_Failed"), token);
        }
        finally { Gate.Release(); }
    }

    public static RecipeInstance? Find(string instanceId) =>
        ConfigService.CurrentConfig.Recipes.Instances.FirstOrDefault(i => i.Id == instanceId);

    public static void Replace(RecipeState state, RecipeInstance? prior, RecipeInstance instance)
    {
        var index = state.Instances.FindIndex(i => i.Id == instance.Id);
        if (prior == null ? index != -1 : index == -1 || state.Instances[index].Revision != prior.Revision)
            throw new InvalidOperationException(I18n.GetString("SettingsProject_Stale"));
        var updated = instance with { Revision = Guid.NewGuid().ToString("N") };
        if (index < 0) state.Instances.Add(updated);
        else state.Instances[index] = updated;
    }

    public static Task SaveAsync(RecipeInstance? prior, RecipeInstance instance, CancellationToken token)
        => EditAsync(state => Replace(state, prior, instance), token);
}
