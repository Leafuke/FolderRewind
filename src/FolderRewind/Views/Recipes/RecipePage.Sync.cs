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
    private async Task SyncAsync(RecipeInstance instance, CancellationToken token)
    {
        var package = await RecipeLibrary.LoadAsync(instance.PackageDigest, token);
        var model = new RecipeReviewViewModel(package, instance.PackageDigest, instance);
        await model.ResolveAsync(token);
        await model.PreviewAsync(token);
        RequireCurrent(ConfigService.CurrentConfig.Recipes, instance);
        Reset("Sync");
        Body.Children.Add(Label(T("SyncHint")));
        var updates = new List<RecipeProjectUpdate>();
        foreach (var binding in instance.Bindings.Where(b => b.Status == RecipeBindingStatus.Created))
        {
            var project = ConfigService.CurrentConfig.BackupConfigs.FirstOrDefault(p => p.Id == binding.ProjectId);
            var output = package.Recipe!.Outputs.Find(o => o.Id == binding.OutputId);
            var panel = Card(project?.Name ?? binding.Name);
            if (project == null || output == null)
            {
                panel.Children.Add(Label(T("KeepExisting")));
                continue;
            }
            var plan = model.Plans.FirstOrDefault(p => p.Binding.ProjectId == binding.ProjectId);
            if (plan == null || plan.Project == null || model.Errors.ContainsKey(plan))
            {
                panel.Children.Add(Label(plan == null ? T("KeepExisting") :
                    model.Errors.GetValueOrDefault(plan) ?? plan.Problem));
                plan = null;
            }
            var update = new RecipeProjectUpdate(project, binding, RecipeProjectPlanner.Configured(output, instance), plan);
            updates.Add(update);
            foreach (var change in update.Changes)
                Check(panel, ChangeText(change), update.Selected.Contains(change.Field), value =>
                {
                    if (value) update.Selected.Add(change.Field);
                    else update.Selected.Remove(change.Field);
                });
            if (update.ScopeAvailable)
            {
                panel.Children.Add(Label(update.CurrentScope + "\n→ " + update.ProposedScope));
                Check(panel, T("ChangeScope"), false, value => update.ScopeSelected = value);
            }
            else if (update.Changes.Count == 0) panel.Children.Add(Label(T("Unchanged")));
        }
        var actions = Row(Body);
        ActionButton(actions, "SyncSelected", async ct =>
        {
            var count = updates.Count(u => u.HasChanges);
            if (count == 0) { Feedback(T("Unchanged")); return; }
            if (!await Confirm(F("SyncCount", count), ct)) return;
            var prior = instance;
            Reset("SyncResult");
            foreach (var update in updates)
            {
                if (ct.IsCancellationRequested) { Feedback(T("Cancelled")); break; }
                var card = Card(update.Name);
                try
                {
                    var result = await update.ApplyAsync(prior, Confirm, ct);
                    card.Children.Add(Label(T(result == null ? "Unchanged" : "Saved")));
                    prior = result ?? prior;
                }
                catch (Exception error) when (error is not (OperationCanceledException or ConfigEditRollbackException))
                {
                    card.Children.Add(Label(error.Message));
                }
            }
        }, true);
    }
}
