using FolderRewind.History.LocalState;
using FolderRewind.Services;
using FolderRewind.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;

namespace FolderRewind.Controls;

public sealed partial class MergeFileReview : UserControl
{
    private MergePageViewModel Model => (MergePageViewModel)DataContext;
    public MergeFileReview() => InitializeComponent();
    private void OnReviewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (OursPanel is null) return;
        var narrow = e.NewSize.Width < 600;
        OursColumn.Width = TheirsColumn.Width = narrow ? new(0) : new(1, GridUnitType.Star);
        Grid.SetRow(OursPanel, narrow ? 1 : 0); Grid.SetColumn(OursPanel, narrow ? 0 : 1);
        Grid.SetRow(TheirsPanel, narrow ? 2 : 0); Grid.SetColumn(TheirsPanel, narrow ? 0 : 2);
    }
    private async void AllOurs(object sender, RoutedEventArgs e) => await Model.AdoptAsync(MergeResolutionChoice.Ours);
    private async void AllTheirs(object sender, RoutedEventArgs e) => await Model.AdoptAsync(MergeResolutionChoice.Theirs);
    private async void AllBase(object sender, RoutedEventArgs e) => await Model.AdoptAsync(MergeResolutionChoice.Base);
    private async void UseOurs(object sender, RoutedEventArgs e) => await Model.ResolveUnitAsync(MergeResolutionChoice.Ours);
    private async void UseTheirs(object sender, RoutedEventArgs e) => await Model.ResolveUnitAsync(MergeResolutionChoice.Theirs);
    private async void UseBase(object sender, RoutedEventArgs e) => await Model.ResolveUnitAsync(MergeResolutionChoice.Base);
    private async void ClearUnit(object sender, RoutedEventArgs e) => await Model.ClearUnitAsync();
    private async void RevokeFile(object sender, RoutedEventArgs e) => await Model.RevokeFileAsync();
    private async void ExportCandidate(object sender, RoutedEventArgs e) => await Model.ExportCandidateAsync();
    private async void ImportFile(object sender, RoutedEventArgs e)
    {
        if (!Model.CanImport || Model.SelectedChange is not { } row || Model.State.Session is not { } original) return;
        await Model.ExecuteAsync(async () =>
        {
            var path = await MainWindowService.PickFilePathAsync("merge-manual", ["*"]);
            if (path is null) return;
            if (original.Id != Model.State.Session?.Id || original.Revision != Model.State.Session.Revision || Model.SelectedChange?.Id != row.Id)
                throw new InvalidOperationException(I18n.GetString("Merge_Diagnostic_Stale"));
            await Model.ImportSelectedAsync(row, path);
        });
    }
}
