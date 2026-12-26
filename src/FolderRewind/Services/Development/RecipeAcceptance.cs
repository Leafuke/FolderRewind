#if NATIVE_ARTIFACT_ACCEPTANCE
using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.Models;
using FolderRewind.Recipes;
using FolderRewind.ViewModels;
using FolderRewind.Plugin.Runtime.Loading;
using FolderRewind.Plugin.Runtime.Packaging;
using FolderRewind.Services.Plugins.V3;
using System.Collections.Generic;
using System.Text.Json;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FolderRewind.Services.Development;

// Two launches against a synthetic profile. No command entry in production builds.
internal static class RecipeAcceptance
{
    public static async Task<int> RunAsync(string root)
    {
        if (!AppRuntimeInfo.IsMsiDistribution || !Path.IsPathFullyQualified(root)
            || !File.Exists(Path.Combine(root, "recipe-acceptance.owner"))) return 2;
        root = Path.GetFullPath(root);
        Environment.SetEnvironmentVariable("FOLDERREWIND_TEST_DATA_ROOT", Path.Combine(root, "appdata"));
        var log = Path.Combine(root, "recipe-checks.log");
        void Require(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
            File.AppendAllText(log, "PASS " + message + Environment.NewLine);
        }
        try
        {
            ConfigService.Initialize();
            var app = ConfigService.CurrentConfig;
            Require(ConfigService.ConfigDirectory.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                && !ConfigService.IsRecoveryMode, "isolated configuration");
            string accounts = Path.Combine(root, "accounts"), a = Path.Combine(accounts, "A"), b = Path.Combine(accounts, "B");
            if (app.BackupConfigs.Count == 0)
            {
                if (Directory.Exists(accounts)) return 2;
                await ConfigService.UpdateAndSaveAsync(c =>
                {
                    c.GlobalSettings.SevenZipPath = Path.GetFullPath("7za.exe");
                    c.GlobalSettings.EnableNotifications = false;
                    c.GlobalSettings.Plugins.AutoCheckUpdates = false;
                });
                foreach (var path in new[] { a, b })
                {
                    Directory.CreateDirectory(path);
                    await File.WriteAllTextAsync(Path.Combine(path, "game.sav"), Path.GetFileName(path));
                    await File.WriteAllTextAsync(Path.Combine(path, "settings.ini"), "private");
                    await File.WriteAllTextAsync(Path.Combine(path, "other.tmp"), "out of scope");
                }
                var package = RecipePolicyMapper.Empty();
                var recipe = package.Recipe!;
                recipe.Name = "Acceptance";
                var main = recipe.Outputs.Single();
                main.Name = "Account A";
                main.Groups[0].Include = ["*.sav"];
                main.Policy.KeepCount = 20;
                recipe.Outputs.Add(main with { Id = "second", Name = "Copy B", Storage = "copy", Policy = new() });
                var entry = await RecipeLibrary.AddAsync(RecipeCodec.Read(RecipeCodec.Write(package)), default);
                var vm = new RecipeReviewViewModel(await RecipeLibrary.LoadAsync(entry.Digest, default), entry.Digest, null);
                await vm.SetRootAsync("main/data", b, default);
                await vm.SetRootAsync("main/data", a, default);
                await vm.PreviewAsync(default);
                Require(vm.Previews.Values.Single().Summary.Contains("game.sav"), "preview after replacing account B with A");
                var (deferred, drafts) = vm.PrepareSubmission();
                Require(drafts.Count == 1, "missing external target does not block A");
                drafts[0].DestinationPath = Path.Combine(root, "history");
                await deferred.SaveForLaterAsync();
                var instance = app.Recipes.Instances.Single();
                vm = new(await RecipeLibrary.LoadAsync(entry.Digest, default), entry.Digest, instance);
                await vm.ResolveAsync(default);
                await vm.PreviewAsync(default);
                var (commit, projects) = vm.PrepareSubmission();
                Require(projects.Single().DestinationPath == drafts[0].DestinationPath, "deferred target");
                await BackupSetupCoordinator.CommitAsync(projects, recipe: commit);
                var config = app.BackupConfigs.Single();
                Require(app.Recipes.Instances.Single().Bindings.Count == 2, "project and pending binding committed together");
                var backup = await BackupService.BackupConfigAsync(config);
                Require(backup.CreatedNewArchive, "real archive capture");
                var history = await NativeHistoryCoreGateway.EnsureReadyAsync(config);
                var graph = await history.Query.GetAllRepresentationsAsync();
                var restore = Path.Combine(root, "restored");
                await HistoryRepresentationRuntimeFactory.Create(config, history).MaterializeAsync(graph.Single().RepresentationId,
                    graph, await NativeHistoryApplicationService.BuildEnvironmentAsync(history, default), MaterializationFidelity.Exact, restore);
                Require(Directory.GetFiles(restore, "*", SearchOption.AllDirectories).Single() == Path.Combine(restore, "game.sav")
                    && File.ReadAllText(Path.Combine(restore, "game.sav")) == "A", "exact restore includes only A/game.sav");
                return 0;
            }
            var first = app.BackupConfigs.Single();
            var prior = app.Recipes.Instances.Single();
            var stored = await RecipeLibrary.LoadAsync(prior.PackageDigest, default);
            var review = new RecipeReviewViewModel(stored, prior.PackageDigest, prior);
            await review.SetRootAsync("second/data", b, default);
            await review.PreviewAsync(default);
            var (resume, batch) = review.PrepareSubmission();
            var copy = batch.Single();
            Require(copy.StorageMode == BackupStorageMode.FolderCopy, "only copy project resumes");
            copy.DestinationPath = Path.Combine(root, "copies");
            await BackupSetupCoordinator.CommitAsync(batch, recipe: resume);
            Require((await BackupService.BackupConfigAsync(copy)).CopyChanged, "real folder copy");
            Require(File.ReadAllText(Directory.GetFiles(Path.Combine(copy.DestinationPath, "B"), "*", SearchOption.AllDirectories).Single()) == "B",
                "copy scope contains only B/game.sav");
            prior = app.Recipes.Instances.Single();
            review = new(stored, prior.PackageDigest, prior);
            await review.ResolveAsync(default);
            await review.PreviewAsync(default);
            Require(review.PrepareSubmission().Projects.Count == 0, "repeat confirmation creates nothing");
            var binding = prior.Bindings.Single(x => x.ProjectId == first.Id);
            var author = stored.Recipe!.Outputs.First();
            author.Policy.KeepCount = 10;
            var change = new RecipeProjectUpdate(first, binding, author, null);
            Require(!change.Selected.Contains(PolicyField.Retention), "retention reduction requires consent");
            change.Selected.Add(PolicyField.Retention);
            Require(await change.ApplyAsync(prior, (_, _) => Task.FromResult(false), default) == null
                && first.Archive.KeepCount == 20, "reject reduction");
            var customized = new ConfigSettingsDraftService(first);
            customized.Draft.Archive.KeepCount = 50;
            Require((await customized.CommitAsync()).Success, "save custom retention");
            change = new(app.BackupConfigs.First(x => x.Id == first.Id), binding, author, null);
            Require(change.Changes.Single(c => c.Field == PolicyField.Retention).Customized, "local override detected");
            change.Selected.Add(PolicyField.Retention);
            var accepted = await change.ApplyAsync(prior, (_, _) => Task.FromResult(true), default);
            Require(accepted?.Bindings.Single(x => x.ProjectId == first.Id).Applied?.KeepCount == 10
                && app.BackupConfigs.Single(x => x.Id == first.Id).Archive.KeepCount == 10, "apply and record selected field");
            var originalId = first.SourceFolders.Single().Id;
            var active = app.BackupConfigs.Single(x => x.Id == first.Id);
            var stale = new RecipeProjectUpdate(active, accepted!.Bindings.Single(x => x.ProjectId == first.Id),
                author with { Policy = new RecipePolicy { KeepCount = 25 } }, null);
            var concurrent = new ConfigSettingsDraftService(active);
            concurrent.Draft.Archive.KeepCount = 30;
            Require((await concurrent.CommitAsync()).Success, "concurrent edit");
            var refused = false;
            try { await stale.ApplyAsync(accepted, (_, _) => Task.FromResult(true), default); }
            catch (InvalidOperationException) { refused = true; }
            active = app.BackupConfigs.Single(x => x.Id == first.Id);
            Require(refused && active.Archive.KeepCount == 30, "stale update leaves a concurrent edit intact");
            author.Groups[0].Include = ["settings.ini"];
            var proposed = new RecipeReviewViewModel(stored, accepted.PackageDigest, accepted);
            await proposed.ResolveAsync(default);
            await proposed.PreviewAsync(default);
            var scope = new RecipeProjectUpdate(active, accepted.Bindings.Single(x => x.ProjectId == first.Id),
                author, proposed.Plans.Single(p => p.Binding.ProjectId == first.Id)) { ScopeSelected = true };
            Require(scope.ScopeAvailable, "scope change recognized");
            scope.Selected.Clear();
            await scope.ApplyAsync(accepted, (_, _) => Task.FromResult(true), default);
            active = app.BackupConfigs.Single(x => x.Id == first.Id);
            Require(active.SourceFolders.Single().Id == originalId && active.Archive.KeepCount == 30
                && active.SourceFolders.Single().SourceScope.IncludePatterns.SequenceEqual(["settings.ini"]),
                "selective scope update preserves source identity and custom retention");
            var oldHistory = await NativeHistoryCoreGateway.EnsureReadyAsync(active);
            var oldGraph = await oldHistory.Query.GetAllRepresentationsAsync();
            var oldRestore = Path.Combine(root, "restore-after-sync");
            await HistoryRepresentationRuntimeFactory.Create(active, oldHistory).MaterializeAsync(oldGraph.Single().RepresentationId,
                oldGraph, await NativeHistoryApplicationService.BuildEnvironmentAsync(oldHistory, default), MaterializationFidelity.Exact, oldRestore);
            Require(Directory.GetFiles(oldRestore).Single() == Path.Combine(oldRestore, "game.sav"), "old history retains its captured scope");
            if (File.Exists(Path.Combine(root, "minecraft.frplugin")))
                await MinecraftAsync(root, Require);
            return 0;
        }
        catch (Exception ex)
        {
            File.AppendAllText(log, ex.ToString());
            return 1;
        }
    }

    private static async Task MinecraftAsync(string root, Action<bool, string> check)
    {
        var package = RecipeCodec.Read(await File.ReadAllBytesAsync(Path.Combine(root, "minecraft.frrecipe.json")));
        var entry = await RecipeLibrary.AddAsync(package, default);
        var worldOutput = package.Recipe!.Outputs.Single(o => o.Id == "worlds");
        var key = RecipeResolution.RootKey(worldOutput, worldOutput.Groups.Single());
        var fixture = Path.Combine(root, "games");
        foreach (var game in new[] { "GameA", "GameB" })
        {
            var world = Directory.CreateDirectory(Path.Combine(fixture, "profiles", game, "saves", "World"));
            await File.WriteAllTextAsync(Path.Combine(world.FullName, "level.dat"), "fixture");
        }
        var mods = Directory.CreateDirectory(Path.Combine(fixture, "profiles", "GameA", "mods"));
        await File.WriteAllTextAsync(Path.Combine(mods.FullName, "example.txt"), "mod");
        var vm = new RecipeReviewViewModel(package, entry.Digest, null);
        await vm.SetRootAsync(key, fixture, default);
        await vm.PreviewAsync(default);
        check(vm.Plans.All(p => p.Project == null), "missing plug-in remains pending");
        var mixed = RecipeCodec.Read(RecipeCodec.Write(package));
        var local = RecipePolicyMapper.Empty().Recipe!.Outputs.Single();
        mixed.Recipe!.Outputs.Add(local);
        var test = new RecipeReviewViewModel(mixed, RecipeCodec.Digest(RecipeCodec.Write(mixed)), null);
        test.Instance.ManualRoots[key] = fixture;
        await test.SetRootAsync("main/data", mods.FullName, default);
        await test.PreviewAsync(default);
        check(test.PrepareSubmission().Projects.Single().Kind.OwnerId == local.OwnerId,
            "missing plug-in does not block a separate manual output");
        if (!PluginV3PackageService.PluginsRoot.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Non-isolated plug-in root");
        var install = await new PluginPackageInstaller(PluginV3PackageService.PluginsRoot)
            .InstallAsync(Path.Combine(root, "minecraft.frplugin"), PluginInstallProvenance.Manual,
                File.ReadAllText(Path.Combine(root, "minecraft.sha256")).Trim());
        var manifest = install.Manifest.Contract;
        using var loaded = PluginAssemblyLoader.Load(new(manifest.PluginId, install.InstalledPath,
            manifest.EntryAssembly, manifest.EntryType, manifest.RequiredApi));
        var services = new PluginV3HostServices(manifest.PluginId, Path.Combine(root, "plugin-data"), Path.Combine(root, "plugin-temp"));
        var activation = await PluginV3RuntimeService.ActivateAsync(new(manifest.PluginId, () => loaded.Instance,
            new(manifest.PluginId, new Dictionary<string, JsonElement>()), [], services, new PluginV3ActivationStore(), manifest));
        check(activation.Success, "activate installed MineRewind package");
        await vm.ResolveAsync(default);
        foreach (var candidate in vm.Resolution.Choices) candidate.Selected = true;
        await vm.PreviewAsync(default);
        var (_, all) = vm.PrepareSubmission();
        if (all.Count != 3)
            throw new InvalidOperationException("Expected three projects: " + string.Join(", ", vm.Resolution.Diagnostics.Concat(
                vm.Plans.Select(p => p.Problem)).Concat(vm.Errors.Values)));
        check(all.Count(p => p.StorageMode == BackupStorageMode.FolderCopy) == 1, "two independent worlds and one mods copy");
        foreach (var project in all) project.DestinationPath = Path.Combine(root, "minecraft-backups", project.Id);
        vm.Plans.Single(p => p.Output.Storage == "copy").Selected = false;
        var (batch, worlds) = vm.PrepareSubmission();
        await BackupSetupCoordinator.CommitAsync(worlds, recipe: batch);
        check(worlds.Count == 2, "two worlds committed, copy pending");
        var prior = ConfigService.CurrentConfig.Recipes.Instances.Single(i => i.PackageDigest == entry.Digest);
        var resume = new RecipeReviewViewModel(package, entry.Digest, prior);
        await resume.ResolveAsync(default);
        await resume.PreviewAsync(default);
        var (change, copies) = resume.PrepareSubmission();
        var copy = copies.Single();
        check(copy.SourceFolders.Single().Path == mods.FullName, "only pending mods project resumes");
        copy.DestinationPath = Path.Combine(root, "minecraft-copy");
        await BackupSetupCoordinator.CommitAsync(copies, recipe: change);
        check((await BackupService.BackupConfigAsync(copy)).CopyChanged, "MineRewind copy runs");
    }
}
#endif
