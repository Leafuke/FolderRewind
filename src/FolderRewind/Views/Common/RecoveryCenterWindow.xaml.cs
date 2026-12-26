using FolderRewind.Services;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace FolderRewind.Views;

public sealed partial class RecoveryCenterWindow : Window
{
    public RecoveryCenterWindow()
    {
        InitializeComponent();
        WindowIconHelper.ApplyBeforeShow(this);
        ApplyLocalizedText();
        LoadDiagnostic();
        RefreshRecoveryCopies();
    }

    internal void ApplyInitialBounds()
    {
        var scale = MainWindowService.GetWindowScale(this);
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var width = Math.Min(area.Width, (int)Math.Round(900 * scale));
        var height = Math.Min(area.Height, (int)Math.Round(680 * scale));
        if (width <= 0 || height <= 0) return;
        AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height));
    }

    private void ApplyLocalizedText()
    {
        TitleText.Text = I18n.GetString("RecoveryCenter_Title");
        RestrictedText.Text = I18n.GetString("RecoveryCenter_Restricted");
        DiagnosticExpander.Header = I18n.GetString("RecoveryCenter_DiagnosticHeader");
        NoCopiesText.Text = I18n.GetString("RecoveryCenter_NoCopies");
        RestartButton.Content = I18n.GetString("RecoveryCenter_Restart");
        ConfigPathHeaderText.Text = I18n.GetString("RecoveryCenter_ConfigPathHeader");
        OpenFolderButton.Content = I18n.GetString("RecoveryCenter_OpenFolder");
        RecoveryCopiesHeaderText.Text = I18n.GetString("RecoveryCenter_RecoveryCopiesHeader");
        RecoveryCopiesDescriptionText.Text = I18n.GetString("RecoveryCenter_RecoveryCopiesDescription");
        RestoreCopyButton.Content = I18n.GetString("RecoveryCenter_RestoreCopy");
        RefreshCopiesButton.Content = I18n.GetString("RecoveryCenter_RefreshCopies");
        RetryButton.Content = I18n.GetString("RecoveryCenter_Retry");
        ExportButton.Content = I18n.GetString("RecoveryCenter_ExportOriginal");
        ResetButton.Content = I18n.GetString("RecoveryCenter_Reset");
        CloseButton.Content = I18n.GetString("Common_Close");
    }

    private void LoadDiagnostic()
    {
        var diagnostic = ConfigService.RecoveryDiagnostic;
        ConfigPathText.Text = diagnostic?.ConfigPath ?? ConfigService.ConfigFilePath;
        DiagnosticText.Text = I18n.Format(
            "RecoveryCenter_DiagnosticFormat",
            diagnostic?.Code ?? "config_recovery_required",
            diagnostic?.Message ?? I18n.GetString("RecoveryCenter_UnknownDiagnostic"));
    }

    private void RefreshRecoveryCopies()
    {
        var selected = RecoveryCopyComboBox.SelectedItem as string;
        var copies = ConfigService.GetRecoveryCopies();
        RecoveryCopyComboBox.ItemsSource = copies;
        RecoveryCopyComboBox.SelectedItem = copies.FirstOrDefault(path =>
            string.Equals(path, selected, StringComparison.OrdinalIgnoreCase)) ?? copies.FirstOrDefault();
        var found = copies.Count > 0;
        RestoreCopyButton.Visibility = RecoveryCopyComboBox.Visibility =
            RecoveryCopiesDescriptionText.Visibility = found ? Visibility.Visible : Visibility.Collapsed;
        NoCopiesText.Visibility = found ? Visibility.Collapsed : Visibility.Visible;
        RetryButton.Style = found ? null : (Style)Application.Current.Resources["AccentButtonStyle"];
    }

    private void OnOpenFolderClick(object sender, RoutedEventArgs e)
        => ConfigService.OpenConfigFolder();

    private void OnRefreshCopiesClick(object sender, RoutedEventArgs e)
        => RefreshRecoveryCopies();

    private void OnRetryClick(object sender, RoutedEventArgs e)
        => CompleteRecoveryAction(ConfigService.RetryRecovery());

    private void OnRestoreCopyClick(object sender, RoutedEventArgs e)
    {
        if (RecoveryCopyComboBox.SelectedItem is not string selected) return;
        CompleteRecoveryAction(ConfigService.RestoreRecoveryCopy(selected));
    }

    private async void OnExportClick(object sender, RoutedEventArgs e)
    {
        var path = await MainWindowService.PickSaveFilePathAsync(
            "RecoveryCenterExport",
            new Dictionary<string, IReadOnlyList<string>>
            {
                [I18n.GetString("RecoveryCenter_JsonFiles")] = new[] { ".json" }
            },
            FormattableString.Invariant($"folderrewind-config-recovery-{DateTime.Now:yyyyMMdd-HHmmss}.json"));
        if (string.IsNullOrWhiteSpace(path)) return;

        ShowStatus(
            ConfigService.ExportRecoverySource(path),
            "RecoveryCenter_ExportSuccess",
            "RecoveryCenter_ExportFailed");
    }

    private async void OnResetClick(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmAsync(
                "RecoveryCenter_ResetConfirmTitle",
                "RecoveryCenter_ResetConfirmContent",
                "RecoveryCenter_ResetConfirmButton"))
        {
            return;
        }

        if (!await ConfirmAsync(
                "RecoveryCenter_ResetFinalTitle",
                "RecoveryCenter_ResetFinalContent",
                "RecoveryCenter_ResetFinalButton"))
        {
            return;
        }

        CompleteRecoveryAction(ConfigService.ResetFromRecovery(), reset: true);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private async Task<bool> ConfirmAsync(string titleKey, string contentKey, string buttonKey)
    {
        return await AppDialogService.Default.ConfirmAsync(
            I18n.GetString(titleKey),
            I18n.GetString(contentKey),
            I18n.GetString(buttonKey),
            RootGrid.XamlRoot,
            isDestructive: true);
    }

    private void CompleteRecoveryAction(bool success, bool reset = false)
    {
        if (success)
        {
            TitleText.Text = I18n.GetString(reset ? "RecoveryCenter_ResetRestartTitle" : "RecoveryCenter_RestartTitle");
            RestrictedText.Text = I18n.GetString("RecoveryCenter_RestartRestricted");
            RecoveryIcon.Visibility = Visibility.Collapsed;
            RecoveredIcon.Visibility = Visibility.Visible;
            CopiesCard.Visibility = RecoveryActions.Visibility = ResetButton.Visibility = Visibility.Collapsed;
            DiagnosticExpander.IsExpanded = false;
            StatusInfoBar.IsOpen = false;
            RestartButton.Visibility = Visibility.Visible;
            RestartButton.Focus(FocusState.Programmatic);
        }
        else
        {
            LoadDiagnostic();
            RefreshRecoveryCopies();
            ShowStatus(false, "RecoveryCenter_ActionSuccessRestart", "RecoveryCenter_ActionFailed");
        }
    }

    private async void OnRestartClick(object sender, RoutedEventArgs e)
    {
        RestartButton.IsEnabled = false;
        Program.RestartOnExit = true;
        try { await App.ExitApplicationAsync(); }
        catch (Exception)
        {
            Program.RestartOnExit = false;
            RestartButton.IsEnabled = true;
            ShowStatus(false, "RecoveryCenter_ActionSuccessRestart", "RecoveryCenter_RestartFailed");
        }
    }

    private void ShowStatus(bool success, string successKey, string failureKey)
    {
        StatusInfoBar.Severity = success ? InfoBarSeverity.Success : InfoBarSeverity.Error;
        StatusInfoBar.Message = I18n.GetString(success ? successKey : failureKey);
        StatusInfoBar.IsOpen = true;
    }
}
