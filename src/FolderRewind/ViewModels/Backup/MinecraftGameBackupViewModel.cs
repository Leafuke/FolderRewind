using FolderRewind.Services;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.ViewModels;

internal sealed class MinecraftGameBackupViewModel : ViewModelBase
{
    private bool _isBusy;
    private bool _isConnected;
    private string _message = string.Empty;
    private InfoBarSeverity _severity;

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value)) OnPropertyChanged(nameof(CanConfigure));
        }
    }

    public bool CanConfigure => !IsBusy;

    public bool IsConnected
    {
        get => _isConnected;
        private set
        {
            if (SetProperty(ref _isConnected, value)) OnPropertyChanged(nameof(ResultActionText));
        }
    }

    public string ResultActionText => I18n.GetString(IsConnected ? "MinecraftCheck_Open.Text" : "MinecraftGameBackup_Setup.Content");

    public string Message
    {
        get => _message;
        private set
        {
            if (SetProperty(ref _message, value)) OnPropertyChanged(nameof(HasMessage));
        }
    }

    public bool HasMessage => Message.Length != 0;

    public InfoBarSeverity Severity
    {
        get => _severity;
        private set => SetProperty(ref _severity, value);
    }

    public void Reset()
    {
        Message = string.Empty;
        RefreshConnection();
    }

    public void RefreshConnection() => IsConnected = MinecraftOnboardingService.IsKnotLinkConnected;

    public async Task ConfigureAsync(Func<CancellationToken, Task<bool>> confirm, Action verifyProject, CancellationToken token)
    {
        if (IsBusy) return;
        IsBusy = true;
        bool showProgress = false;

        try
        {
            token.ThrowIfCancellationRequested();
            verifyProject();
            if (!await confirm(token)) return;
            token.ThrowIfCancellationRequested();
            verifyProject();

            Severity = InfoBarSeverity.Informational;
            Message = I18n.GetString("MinecraftOnboarding_Status_Start");
            showProgress = true;
            var progress = new Progress<string>(message =>
            {
                if (showProgress && !token.IsCancellationRequested) Message = message;
            });

            var result = await MinecraftOnboardingService.ConfigureGameBackupAsync(progress, token);
            showProgress = false;
            token.ThrowIfCancellationRequested();
            Severity = result.Success ? InfoBarSeverity.Success : InfoBarSeverity.Warning;
            Message = result.Message;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                Severity = InfoBarSeverity.Warning;
                Message = ex.Message;
                LogService.LogError(ex.Message, nameof(MinecraftGameBackupViewModel), ex);
            }
        }
        finally
        {
            showProgress = false;
            if (!token.IsCancellationRequested) RefreshConnection();
            IsBusy = false;
        }
    }
}
