using System;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal enum WindowCloseChoice { Cancel, Hide, Exit }
internal sealed record WindowCloseAnswer(WindowCloseChoice Choice, bool Remember);
internal readonly record struct WindowClosePrompt(bool HasActiveBackup, bool CanRemember);

internal sealed class WindowCloseController(
    Func<WindowCloseChoice?> rememberedChoice,
    Func<WindowClosePrompt, Task<WindowCloseAnswer>> ask,
    Func<WindowCloseChoice, Task> save,
    Action hide,
    Action close,
    Action<Exception> reportError,
    Func<bool>? hasActiveBackup = null)
{
    private bool _allowCloseOnce;
    private bool _asking;
    public Task PendingTask { get; private set; } = Task.CompletedTask;

    /// <returns>True when the native closing event must be canceled.</returns>
    public bool HandleClosing(bool forceExit)
    {
        if (forceExit) return false;
        if (_allowCloseOnce) { _allowCloseOnce = false; return false; }
        if (_asking) return true;
        var choice = rememberedChoice();
        if (choice == WindowCloseChoice.Hide) { hide(); return true; }
        var active = hasActiveBackup?.Invoke() == true;
        if (choice == WindowCloseChoice.Exit && !active) return false;
        _asking = true;
        PendingTask = AskAndApplyAsync(new(active, choice is null));
        return true;
    }

    private async Task AskAndApplyAsync(WindowClosePrompt prompt)
    {
        try
        {
            var answer = await ask(prompt);
            if (answer.Choice == WindowCloseChoice.Cancel) return;
            if (prompt.CanRemember && answer.Remember) await save(answer.Choice);
            if (answer.Choice == WindowCloseChoice.Hide) hide();
            else { _allowCloseOnce = true; close(); }
        }
        catch (Exception ex) { reportError(ex); }
        finally { _asking = false; }
    }
}
