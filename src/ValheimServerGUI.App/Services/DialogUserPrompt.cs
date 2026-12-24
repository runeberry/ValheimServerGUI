using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using ValheimServerGUI.App.Infrastructure;
using ValheimServerGUI.App.ViewModels.Dialogs;
using ValheimServerGUI.App.Views.Dialogs;
using ValheimServerGUI.Localization;
using ValheimServerGUI.Tools;

namespace ValheimServerGUI.App.Services;

/// <summary>
/// Window-backed <see cref="IUserPrompt"/>. The Core seam is synchronous while Avalonia dialogs are async,
/// so this bridges the two: the confirmation is shown
/// on the UI thread and the caller is blocked on a nested dispatcher frame until the user answers. Safe to
/// call from any thread — a background caller is marshalled onto the UI thread first (which is where the
/// exception-handler path usually originates).
/// </summary>
internal sealed class DialogUserPrompt : IUserPrompt
{
    public bool Confirm(string message, string title)
    {
        // A modal confirm needs an interactive desktop to answer it. Under a headless / non-desktop
        // lifetime (unit tests) ShowConfirmSync pushes a nested dispatcher frame for a dialog nobody can
        // close, which deadlocks — so decline instead of prompting. This matters because the global
        // exception handler routes here: a background exception must never hang a headless run.
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime)
            return false;

        if (Dispatcher.UIThread.CheckAccess())
            return ShowConfirmSync(message, title);

        return Dispatcher.UIThread.Invoke(() => ShowConfirmSync(message, title));
    }

    public void RunWithProgress(Func<Task> operation, ProgressMessages messages)
    {
        // Same reason as Confirm: with no desktop, nobody could close the dialog.
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime) return;

        if (Dispatcher.UIThread.CheckAccess())
            ShowProgressSync(operation, messages);
        else
            Dispatcher.UIThread.Invoke(() => ShowProgressSync(operation, messages));
    }

    private static void ShowProgressSync(Func<Task> operation, ProgressMessages messages)
    {
        var dialog = new AsyncOperationWindow(new AsyncOperationViewModel(messages), operation);
        WaitFor(WindowLocator.ActiveWindow is { } owner ? dialog.ShowDialog(owner) : ShowOwnerlessAsync(dialog));
    }

    private static bool ShowConfirmSync(string message, string title)
    {
        var owner = WindowLocator.ActiveWindow;
        var dialog = new MessageBoxWindow(title, message, new[]
        {
            new MessageBoxButton(Strings.Common_Yes, true, isDefault: true),
            new MessageBoxButton(Strings.Common_No, false, isCancel: true),
        });

        WaitFor(owner is not null ? dialog.ShowDialog(owner) : ShowOwnerlessAsync(dialog));
        return dialog.Result is true;
    }

    // Runs on the UI thread. Pumps a nested dispatcher frame so an async dialog becomes a synchronous call without
    // deadlocking the UI thread on itself.
    private static void WaitFor(Task closed)
    {
        var frame = new DispatcherFrame();
        closed.ContinueWith(_ => frame.Continue = false, TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.UIThread.PushFrame(frame);
    }

    // No owner window yet (e.g. a startup crash): show it non-modally and complete when it closes.
    private static Task ShowOwnerlessAsync(Window dialog)
    {
        var tcs = new TaskCompletionSource();
        dialog.Closed += (_, _) => tcs.TrySetResult();
        dialog.Show();
        return tcs.Task;
    }
}
