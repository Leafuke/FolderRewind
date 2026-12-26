using FolderRewind.Services;
using Microsoft.UI.Xaml;
using System;

namespace FolderRewind.Views;

public sealed partial class CloudRecoveryPage
{
    private async void OnBrowseDiscoveredProjectSettings(object sender, RoutedEventArgs e)
    {
        var navigation = _navigation;
        try
        {
            ProjectSettingsCatalogObservation? observation = null;
            await Run(async token => observation = await ViewModel.BrowseProjectSettingsAsync(true, token));
            if (_active && navigation == _navigation && observation is not null)
                await CloudProjectSettingsDialogs.ChooseAsync(observation, XamlRoot, readOnly: true);
        }
        catch (Exception error) { if (_active && navigation == _navigation) ViewModel.ReportProjectSettingsFailure(error); }
    }
}
