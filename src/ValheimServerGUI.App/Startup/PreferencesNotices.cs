using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using ValheimServerGUI.App.Views.Dialogs;
using ValheimServerGUI.Game;
using ValheimServerGUI.Localization;

namespace ValheimServerGUI.App.Startup;

/// <summary>
/// Tells the user when their preferences could not be loaded or saved. Problems found before the first window opens are
/// held until <see cref="ShowOver"/>. The app loads often, so a file that cannot be used is reported once. A failed save is
/// reported every time, except while another notice is still waiting or open.
/// </summary>
internal sealed class PreferencesNotices
{
    private readonly object _lock = new();
    private readonly HashSet<PreferencesProblemKind> _reported = new();
    private readonly Queue<PreferencesProblem> _pending = new();
    private Func<string, string, Task>? _show;
    private bool _showing;
    private readonly TaskCompletionSource _startupNoticesClosed = new();

    /// <summary>Completes once the problems found during startup have been shown and closed.</summary>
    public Task StartupNoticesClosed => _startupNoticesClosed.Task;

    public PreferencesNotices(IUserPreferencesProvider userPrefs)
    {
        userPrefs.ProblemOccurred += (_, problem) =>
        {
            lock (_lock)
            {
                var skip = problem.Kind == PreferencesProblemKind.SaveFailed
                    ? _showing || _pending.Count > 0
                    : !_reported.Add(problem.Kind);
                if (skip) return;
                _pending.Enqueue(problem);
            }
            Dispatcher.UIThread.Post(() => _ = ShowPendingAsync());
        };
    }

    public void ShowOver(Func<Window?> owner) => ShowWith((title, message)
        => owner() is { } window ? MessageBox.ShowAsync(window, title, message) : Task.CompletedTask);

    /// <summary>Starts showing problems through <paramref name="show"/> (title, message), beginning with those held so far.</summary>
    internal void ShowWith(Func<string, string, Task> show)
    {
        _show = show;
        _ = ShowStartupNoticesAsync();
    }

    private async Task ShowStartupNoticesAsync()
    {
        try
        {
            await ShowPendingAsync();
        }
        finally
        {
            _startupNoticesClosed.TrySetResult();
        }
    }

    private async Task ShowPendingAsync()
    {
        lock (_lock)
        {
            if (_show is null || _showing) return;
            _showing = true;
        }

        try
        {
            while (true)
            {
                PreferencesProblem? problem;
                lock (_lock)
                {
                    if (!_pending.TryDequeue(out problem)) return;
                }

                var (title, message) = Describe(problem);
                await _show(title, message);
            }
        }
        finally
        {
            lock (_lock) _showing = false;
        }
    }

    private static (string Title, string Message) Describe(PreferencesProblem problem) => problem.Kind switch
    {
        PreferencesProblemKind.Damaged => (Strings.Prompt_PreferencesDamaged_Title,
            string.Format(Strings.Prompt_PreferencesDamaged_Message, problem.Detail)),
        PreferencesProblemKind.Unreadable => (Strings.Prompt_PreferencesUnreadable_Title,
            string.Format(Strings.Prompt_PreferencesUnreadable_Message, problem.FilePath, problem.Detail)),
        _ => (Strings.Prompt_PreferencesSaveFailed_Title,
            string.Format(Strings.Prompt_PreferencesSaveFailed_Message, problem.FilePath, problem.Detail)),
    };
}
