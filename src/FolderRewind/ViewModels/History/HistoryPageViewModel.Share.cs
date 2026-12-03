using FolderRewind.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;

namespace FolderRewind.ViewModels;

public sealed partial class HistoryPageViewModel
{
    private Task ShareProjectCommandAsync(CancellationToken token)
        => ExecuteOperationAsync("share project", async ct =>
        {
            if (_currentConfig is not { } config) return;
            CloudProjectShareScope scope;
            try { scope = await CloudSyncService.PreviewProjectShareAsync(config, ct); }
            catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                _interactions.Notify(HistoryNotificationKind.Warning, CloudFailurePresentation.Message(CloudFailurePresentation.Kind(error)));
                return;
            }

            var available = scope.CanProvideInstructions;
            var message = available ? I18n.GetString("HistoryShare_Intro") : ShareScopeFailure(scope);
            if (available && (scope.OtherProjects.Count > 0 || scope.Sources.Count > 1 || scope.ProjectSettings.Count > 0
                || scope.RootEntries.Any(entry => entry is not ("_folderrewind/history/" or "_folderrewind/replicas/" or "_folderrewind/artifact-objects/"))))
                message += "\n\n" + I18n.GetString("HistoryShare_Exposure");
            ShareReviewSection[] sections =
            [
                new("projects", I18n.GetString("HistoryShare_OtherProjects"), scope.OtherProjects.Select(project =>
                    string.IsNullOrWhiteSpace(project.DisplayName) ? project.ConfigId.Value : project.DisplayName + " · " + project.ConfigId.Value).ToArray()),
                new("sources", I18n.GetString("HistoryShare_Sources"), scope.Sources.Select(source => source.Name + " · " + source.Id).ToArray()),
                new("paths", I18n.GetString("HistoryShare_PathHints"), scope.Sources.SelectMany(source => source.PathHints).Distinct(StringComparer.Ordinal).ToArray()),
                new("root", I18n.GetString("HistoryShare_RootItems"), scope.RootEntries),
                new("settings", I18n.GetString("HistoryShare_Settings"), scope.ProjectSettings)
            ];
            HistoryReviewField[] fields =
            [
                new(I18n.GetString("HistoryShare_ProjectIdentity"), config.Name + " · " + scope.ProjectId.Value),
                new(I18n.GetString("HistoryShare_Connection"), scope.LocalBinding),
                .. sections.Select(section => new HistoryReviewField(section.Title, ShareItems(section.Items, available)))
            ];
            var options = sections.Where(section => section.Items.Count > 0).Select(section => new HistoryChoiceOption(section.Id, section.Title)).ToArray();
            string? selectedSection = null;
            HistoryInteractionResult decision;
            while (true)
            {
                decision = await _interactions.ChooseAsync(new(I18n.GetString("HistoryShare_Title"), message, options,
                    I18n.GetString(available ? "HistoryShare_Copy" : "Common_Ok"),
                    options.Length == 0 ? null : I18n.GetString("HistoryShare_Browse"), selectedSection, Fields: fields, ScrollContent: true), ct);
                if (decision.Outcome != HistoryInteractionOutcome.Secondary || decision.Value is null) break;
                selectedSection = decision.Value;
                var section = sections.Single(item => item.Id == selectedSection);
                await ReviewShareSectionAsync(section, ct);
            }
            if (!available || decision.Outcome != HistoryInteractionOutcome.Primary) return;
            var data = new DataPackage();
            data.SetText(I18n.Format("HistoryShare_Recipient", scope.ProjectId.Value));
            Clipboard.SetContent(data);
            _interactions.Notify(HistoryNotificationKind.Info, I18n.GetString("HistoryShare_Copied"));
        }, token);

    private sealed record ShareReviewSection(string Id, string Title, IReadOnlyList<string> Items);

    private async Task ReviewShareSectionAsync(ShareReviewSection section, CancellationToken token)
    {
        const int perPage = 12;
        var pages = (section.Items.Count + perPage - 1) / perPage;
        var page = 0;
        while (true)
        {
            var hasNext = page + 1 < pages;
            var choices = await _interactions.ChooseAsync(new(section.Title, I18n.Format("HistoryShare_Page", page + 1, pages), [],
                I18n.GetString(hasNext ? "HistoryShare_NextPage" : "HistoryShare_Back"),
                page == 0 ? null : I18n.GetString("HistoryShare_PreviousPage"),
                Fields: [new(section.Title, string.Join("\n", section.Items.Skip(page * perPage).Take(perPage)))], ScrollContent: true), token);
            if (choices.Outcome == HistoryInteractionOutcome.Primary && hasNext) { page++; continue; }
            if (choices.Outcome == HistoryInteractionOutcome.Secondary) { page--; continue; }
            return;
        }
    }

    private static string ShareScopeFailure(CloudProjectShareScope scope) => scope.Failure switch
    {
        CloudDiscoveryFailure.Authentication => CloudFailurePresentation.Message("Authentication"),
        CloudDiscoveryFailure.Permission => CloudFailurePresentation.Message("Permission"),
        CloudDiscoveryFailure.Offline => CloudFailurePresentation.Message("Offline"),
        CloudDiscoveryFailure.Timeout => CloudFailurePresentation.Message("Timeout"),
        CloudDiscoveryFailure.None when !scope.ProjectFound => I18n.GetString("HistoryShare_ProjectMissing"),
        _ => I18n.GetString("HistoryShare_Incomplete")
    };

    private static string ShareItems(IEnumerable<string> items, bool complete)
    {
        var names = items.Where(item => !string.IsNullOrWhiteSpace(item)).ToArray();
        if (names.Length == 0) return I18n.GetString(complete ? "HistoryShare_NoneObserved" : "HistoryShare_Unknown");
        return string.Join("\n", names.Take(3).Concat(names.Length > 3 ? [I18n.Format("HistoryShare_More", names.Length - 3)] : []));
    }
}
