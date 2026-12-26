using FolderRewind.Models;
using FolderRewind.Recipes;
using FolderRewind.Services;
using FolderRewind.Services.Discovery;
using FolderRewind.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Views;

public sealed partial class RecipePage
{
    private void Instances()
    {
        Reset("Applied");
        var instances = ConfigService.CurrentConfig.Recipes.Instances;
        if (instances.Count == 0) Body.Children.Add(Label(T("EmptyInstances")));
        foreach (var instance in instances)
        {
            var panel = Card(instance.Name, string.Join(" · ", instance.Bindings.GroupBy(b => b.Status)
                .Select(group => $"{T(group.Key.ToString())} {group.Count()}")));
            foreach (var binding in instance.Bindings)
            {
                var project = ConfigService.CurrentConfig.BackupConfigs.FirstOrDefault(p => p.Id == binding.ProjectId);
                var line = Row(panel);
                line.Children.Add(Label($"{project?.Name ?? binding.Name} · {T(binding.Status.ToString())}"));
                if (binding.Status == RecipeBindingStatus.Created)
                    ActionButton(line, "Detach", async ct =>
                    {
                        if (!await Confirm(T("DetachHint"), ct)) return;
                        await RecipeLibrary.EditAsync(state =>
                        {
                            RequireCurrent(state, instance);
                            state.Instances = RecipeTrackingService.Detach(state, binding.ProjectId).Instances;
                        }, ct);
                        Instances();
                    });
            }
            var buttons = Row(panel);
            ActionButton(buttons, "Continue", async ct =>
                await BeginAsync(await RecipeLibrary.LoadAsync(instance.PackageDigest, ct), instance.PackageDigest, instance, ct), true);
            if (instance.Bindings.Any(b => b.Status == RecipeBindingStatus.Created))
                ActionButton(buttons, "Sync", ct => SyncAsync(instance, ct));
            ActionButton(buttons, "Versions", ct => VersionsAsync(instance, ct));
            ActionButton(buttons, "Forget", async ct =>
            {
                if (!await Confirm(T("ForgetHint"), ct)) return;
                await RecipeLibrary.EditAsync(state =>
                {
                    RequireCurrent(state, instance);
                    state.Instances.RemoveAll(i => i.Id == instance.Id);
                }, ct);
                Instances();
            });
        }
    }

    private static void RequireCurrent(RecipeState state, RecipeInstance instance)
    {
        if (state.Instances.Find(i => i.Id == instance.Id)?.Revision != instance.Revision)
            throw new InvalidOperationException(I18n.GetString("SettingsProject_Stale"));
    }

    private async Task VersionsAsync(RecipeInstance instance, CancellationToken token)
    {
        var current = await RecipeLibrary.LoadAsync(instance.PackageDigest, token);
        Reset("Versions");
        var recipe = current.Recipe!;
        var panel = Card($"{recipe.Name} · {recipe.Version}", T("VersionsHint"));
        foreach (var definition in current.Definitions) panel.Children.Add(Label($"{definition.Name} · {definition.Version}"));
        foreach (var entry in ConfigService.CurrentConfig.Recipes.Library)
        {
            if (entry.IsDefinition
                ? !current.Definitions.Any(d => d.Id == entry.Id && d.Version != entry.Version)
                : recipe.Id != entry.Id || entry.Digest == instance.PackageDigest) continue;
            var card = Card(EntryName(entry));
            ActionButton(card, "Compare", async ct =>
            {
                var next = await RecipeLibrary.LoadAsync(entry.Digest, ct);
                if (entry.IsDefinition)
                    next = RecipeReviewViewModel.SubstituteDefinition(current, next.Definitions.Single());
                var digest = entry.IsDefinition ? await RecipeLibrary.StoreAsync(next, ct) : entry.Digest;
                await BeginAsync(next, digest, instance, ct);
            });
        }
        ActionButton(Body, "SearchOfficial", OfficialAsync);
    }

    private void Tracking()
    {
        Reset("Track");
        var app = ConfigService.CurrentConfig;
        var before = app.DiscoveryTracking;
        var draft = before.Copy();
        var panel = Card(T("Modes"), T("TrackHint"));
        string[] modes = ["Fixed", "Notify", "Automatic"];
        var row = Row(panel);
        Picker(row, "Existing", modes, (int)draft.ExistingResources, i => draft.ExistingResources = (DiscoveryTrackingMode)i);
        Picker(row, "NewInstances", modes, (int)draft.NewInstances, i => draft.NewInstances = (DiscoveryTrackingMode)i);
        foreach (var project in app.BackupConfigs)
        {
            var index = draft.ProjectModes.TryGetValue(project.Id, out var saved) ? 1 + (int)saved : 0;
            var box = Picker(panel, "Existing", ["Default", .. modes], index, value =>
            {
                if (value == 0) draft.ProjectModes.Remove(project.Id);
                else draft.ProjectModes[project.Id] = (DiscoveryTrackingMode)(value - 1);
            });
            box.Header = project.Name;
        }
        ActionButton(panel, "SaveTracking", async ct =>
        {
            if ((draft.ExistingResources == DiscoveryTrackingMode.Automatic || draft.NewInstances == DiscoveryTrackingMode.Automatic
                || draft.ProjectModes.Values.Contains(DiscoveryTrackingMode.Automatic)) && !await Confirm(T("AutoHint"), ct)) return;
            if (!ReferenceEquals(before, app.DiscoveryTracking) || ConfigService.IsRecoveryMode)
                throw new InvalidOperationException(I18n.GetString("SettingsProject_Stale"));
            var next = before.Copy();
            next.ProjectModes = new(draft.ProjectModes);
            next.NewInstances = draft.NewInstances;
            next.ExistingResources = draft.ExistingResources;
            await ConfigEditTransaction.ApplyAsync(() => app.DiscoveryTracking = next, () => app.DiscoveryTracking = before,
                () => ConfigService.SaveAsync(), I18n.GetString("Common_Failed"), ct);
            Tracking();
            Feedback(T("Saved"), InfoBarSeverity.Success);
        }, true);

        var official = Card(T("OfficialData"), T("OfficialHint"));
        var enabled = app.Recipes.OfficialDefinitionsEnabled;
        var actions = Row(official);
        ActionButton(actions, enabled ? "Disable" : "Enable", async ct =>
        {
            if (!enabled)
            {
                if (!await Confirm(T("OfficialHint"), ct)) return;
                var snapshot = await OfficialRecipeCatalog.RefreshDefinitionsAsync(ct);
                if (snapshot.UsedCache) Feedback(T("Cached"), InfoBarSeverity.Warning);
            }
            await RecipeLibrary.EditAsync(state => state.OfficialDefinitionsEnabled = !enabled, ct);
            Tracking();
        });
        if (enabled)
            ActionButton(actions, "Reload", async ct =>
            {
                var snapshot = await OfficialRecipeCatalog.RefreshDefinitionsAsync(ct);
                Feedback(snapshot.UsedCache ? T("Cached") : F("Loaded", snapshot.Definitions.Count),
                    snapshot.UsedCache ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
            });
        var auth = Card(T("Auth"), T("AuthHint"));
        if (GitHubSecretStoreService.Exists)
            ActionButton(auth, "RevokeLocal", async ct =>
            {
                if (!await Confirm(T("AuthHint"), ct)) return;
                await Task.Run(GitHubSecretStoreService.ClearAuthorization, ct);
                Tracking();
            });
        ActionButton(auth, "GitHub", async _ =>
            await Windows.System.Launcher.LaunchUriAsync(new Uri("https://github.com/settings/applications")));
    }
}
