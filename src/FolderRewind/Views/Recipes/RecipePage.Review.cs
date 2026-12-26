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
    private async Task BeginAsync(RecipePackage package, string digest, RecipeInstance? prior, CancellationToken token)
    {
        var model = new RecipeReviewViewModel(package, digest, prior);
        var baseline = prior == null ? null : await RecipeLibrary.LoadAsync(prior.PackageDigest, token);
        await model.ResolveAsync(token);
        if (prior == null && _target != null)
            foreach (var choice in model.Resolution.Choices)
                if (choice.Set != null && choice.Set.Identity.SetId != _target.Identity.SetId)
                    choice.Selected = false;
        Configure(model, baseline);
    }

    private static void Number(Panel row, string key, int? value, int min, int max, Action<int?> set)
    {
        var box = new NumberBox { Header = T(key), Value = value ?? double.NaN, Minimum = min, Maximum = max,
            SmallChange = 1, Width = 180, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        AutomationProperties.SetAutomationId(box, "Recipe" + key);
        box.ValueChanged += (_, e) => set(double.IsFinite(e.NewValue) ? (int)Math.Round(e.NewValue) : null);
        row.Children.Add(box);
    }

    private void Configure(RecipeReviewViewModel model, RecipePackage? baseline)
    {
        Reset("Configure");
        var recipe = model.Package.Recipe!;
        Body.Children.Add(Label(recipe.Name + " · " + recipe.Version, true));
        if (baseline != null)
        {
            Body.Children.Add(Label(T("ExistingHint")));
            foreach (var retired in baseline.Recipe!.Outputs.Where(old => recipe.Outputs.All(o => o.Id != old.Id)))
                Body.Children.Add(Label(retired.Name + " · " + T("KeepExisting")));
            foreach (var def in model.Package.Definitions)
            {
                var old = baseline.Definitions.Find(d => d.Id == def.Id);
                if (old?.Version == def.Version) continue;
                var panel = Card($"{def.Name} · {old?.Version ?? "—"} → {def.Version}");
                foreach (var rule in def.Rules)
                    panel.Children.Add(Label($"{rule.Root} {rule.Hint} / {rule.Path} · {rule.Role} · {string.Join(", ", rule.Include)}"));
            }
        }
        foreach (var diagnostic in model.Resolution.Diagnostics) Body.Children.Add(Label(diagnostic));
        foreach (var output in recipe.Outputs)
        {
            var configured = RecipeProjectPlanner.Configured(output, model.Instance);
            var panel = Card(output.Name, T("Defaults") + " · " + PolicyText(configured));
            void Change(Func<RecipePolicy, RecipePolicy> update) =>
                model.Configure(output.Id, d => d with { Policy = update(d.Policy) });
            var previous = baseline?.Recipe?.Outputs.Find(o => o.Id == output.Id);
            if (previous != null)
            {
                panel.Children.Add(Label(T("Author") + " · " + PolicyText(previous) + "\n→ " + PolicyText(output)));
                foreach (var diff in RecipeSync.Changes(previous.Policy, configured.Policy, output.Policy))
                {
                    var field = diff.Field;
                    panel.Children.Add(Label(ChangeText(diff)));
                    ActionButton(panel, "AdoptField", _ =>
                    {
                        Change(p => RecipeSync.Merge(p, output.Policy, [field]));
                        Configure(model, baseline);
                        return Task.CompletedTask;
                    });
                }
                ActionButton(panel, "UseDefaults", _ =>
                {
                    model.Configure(output.Id, d => d with { Policy = output.Policy, Storage = output.Storage,
                        Organization = output.Organization });
                    Configure(model, baseline);
                    return Task.CompletedTask;
                });
            }
            var modes = Row(panel);
            string[] organizations = ["instance", "resource", "aggregate"];
            Picker(modes, "Organization", organizations, Array.IndexOf(organizations, configured.Organization),
                index => model.Configure(output.Id, d => d with { Organization = organizations[index] }));
            var history = new StackPanel { Spacing = 6 };
            var warning = Label(T("CopyWarning"));
            void SetStorage(string storage)
            {
                history.Visibility = storage == "history" ? Visibility.Visible : Visibility.Collapsed;
                warning.Visibility = storage == "copy" ? Visibility.Visible : Visibility.Collapsed;
                model.Configure(output.Id, d => d with { Storage = storage });
            }
            Picker(modes, "Storage", ["history", "copy"], configured.Storage == "copy" ? 1 : 0,
                i => SetStorage(i == 1 ? "copy" : "history"));
            panel.Children.Add(warning);
            panel.Children.Add(history);
            SetStorage(configured.Storage);
            if (output.OwnerId == "folderrewind.core" && output.KindId == "default")
                Check(history, T("Encrypt"), model.Instance.Defaults.Single(x => x.OutputId == output.Id).RequiresPassword,
                    value => model.Configure(output.Id, d => d with { RequiresPassword = value }));
            var numbers = Row(history);
            var policy = model.Instance.Defaults.Single(x => x.OutputId == output.Id).Policy;
            Number(numbers, "Retention", policy.KeepCount, 0, 100000, v => Change(p => p with { KeepCount = v }));
            Number(numbers, "Compression", policy.CompressionLevel, 0, 9, v => Change(p => p with { CompressionLevel = v }));
            Number(modes, "Interval", policy.IntervalMinutes, 1, 525600, v => Change(p => p with { IntervalMinutes = v }));
            Picker(numbers, "Mode", ["Default", "Smart", "Full"], policy.Smart is null ? 0 : policy.Smart.Value ? 1 : 2,
                i => Change(p => p with { Smart = i == 0 ? null : i == 1 }));
            foreach (var group in output.Groups)
            {
                var choices = model.Resolution.Choices.Where(c => c.Output == output && c.Group == group).ToList();
                panel.Children.Add(Label($"{group.Name} · {T(group.Required ? "Required" : "Optional")} · {ProviderText(group)} {group.DefinitionId} {group.Role}", true));
                if (group.ProviderId != "ludusavi")
                {
                    var key = RecipeResolution.RootKey(output, group);
                    var row = Row(panel);
                    if (model.Instance.ManualRoots.TryGetValue(key, out var selectedRoot))
                        panel.Children.Add(Label(selectedRoot));
                    ActionButton(row, "Root", async ct =>
                    {
                        var path = await MainWindowService.PickFolderPathAsync("FolderRewind.Recipes.Source", MainWindowService.SuggestedPickerLocation.ComputerFolder);
                        if (string.IsNullOrEmpty(path)) return;
                        await model.SetRootAsync(key, path, ct);
                        Configure(model, baseline);
                    });
                    if (model.Instance.ManualRoots.ContainsKey(key))
                        ActionButton(row, "ClearRoot", async ct =>
                        {
                            await model.SetRootAsync(key, null, ct);
                            Configure(model, baseline);
                        });
                }
                if (choices.Count == 0)
                    panel.Children.Add(Label(T(group.ProviderId == "manual" ? "ChooseLocation" : "Missing")));
                foreach (var choice in choices)
                {
                    var match = choice.Match;
                    var label = $"{choice.Set?.DisplayName} {choice.Resource?.AccountId}  {match.Path}\n" +
                        (match.Include.Count == 0 ? T("All") : string.Join(", ", match.Include));
                    if (match.RequiresReview) label += " · " + T("ConfirmSource");
                    Check(panel, label.Trim(), choice.Selected, v => choice.Selected = v);
                }
            }
        }
        var buttons = Row(Body);
        ActionButton(buttons, "Preview", async ct =>
        {
            if (model.Instance.Defaults.Any(d => d.RequiresPassword && d.Storage == "copy"))
            {
                if (!await Confirm(T("DisableEncryption"), ct)) return;
                foreach (var item in model.Instance.Defaults.Where(d => d.Storage == "copy").ToArray())
                    model.Configure(item.OutputId, d => d with { RequiresPassword = false });
            }
            await model.PreviewAsync(ct);
            Preview(model, baseline);
        }, true);
        ActionButton(buttons, "Rescan", async ct => { await model.ResolveAsync(ct); Configure(model, baseline); });
    }

    private void Preview(RecipeReviewViewModel model, RecipePackage? baseline)
    {
        Reset("Preview");
        Body.Children.Add(Label(T("PreviewHint")));
        foreach (var plan in model.Plans)
        {
            var created = plan.Binding.Status == RecipeBindingStatus.Created;
            var status = plan.Selected && !created ? T("Ready") : T(plan.Binding.Status.ToString());
            var panel = Card(plan.Binding.Name + " · " + status, PolicyText(plan.Output));
            if (plan.Project?.IsEncrypted == true) panel.Children.Add(Label(T("Encrypt")));
            if (plan.Problem.Length > 0) panel.Children.Add(Label(plan.Problem + " " + string.Join(", ", plan.Part.Missing)));
            if (model.Errors.TryGetValue(plan, out var error)) panel.Children.Add(Label(error));
            if (model.Previews.TryGetValue(plan, out var preview))
            {
                panel.Children.Add(Label(preview.Summary));
                foreach (var shared in plan.Part.Matches.GroupBy(m => m.Path, StringComparer.OrdinalIgnoreCase)
                    .Where(root => root.Select(m => m.InstanceId).Distinct().Count() > 1))
                    panel.Children.Add(Label(F("Shared", shared.Key, shared.Select(m => m.InstanceId).Distinct().Count()), true));
                if (plan.Output.Storage == "copy") panel.Children.Add(Label(T("CopyWarning")));
            }
            if (created)
            {
                panel.Children.Add(Label(T("SyncLater")));
                continue;
            }
            var ready = plan.Project != null && !model.Errors.ContainsKey(plan);
            var create = Check(panel, T("CreateNow"), plan.Selected, v => plan.Selected = v);
            create.IsEnabled = ready && !plan.Skip;
            Check(panel, T("Skip"), plan.Skip, v =>
            {
                plan.Skip = v;
                if (v) create.IsChecked = plan.Selected = false;
                create.IsEnabled = ready && !v;
            });
        }
        var buttons = Row(Body);
        ActionButton(buttons, "Proceed", async ct =>
        {
            var (commit, projects) = model.PrepareSubmission();
            if (projects.Count != 0)
            {
                NavigationService.NavigateTo("BackupSetup", new BackupSetupNavigationParameter(Drafts: projects) { Recipe = commit });
                return;
            }
            if (!await Confirm(T("SaveOnly"), ct)) return;
            await commit.SaveForLaterAsync();
            Instances();
            Feedback(T("Saved"), InfoBarSeverity.Success);
        }, true);
        ActionButton(buttons, "Back", _ => { Configure(model, baseline); return Task.CompletedTask; });
    }

    private static string ChangeText(PolicyChange diff) =>
        F("Change", T(diff.Field.ToString()), diff.Before, diff.Current, diff.Proposed)
        + (diff.Customized ? " · " + T("Customized") : "")
        + (diff.RequiresConsent ? " · " + T("Review") : "");
}
