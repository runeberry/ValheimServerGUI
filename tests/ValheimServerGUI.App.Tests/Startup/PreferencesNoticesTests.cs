using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using ValheimServerGUI.App.Startup;
using ValheimServerGUI.App.Tests.Fakes;
using ValheimServerGUI.Game;
using ValheimServerGUI.Localization;
using Xunit;

namespace ValheimServerGUI.App.Tests.Startup;

public class PreferencesNoticesTests
{
    [AvaloniaFact]
    public void Problems_are_held_until_a_window_exists_and_a_later_failed_save_is_reported_again()
    {
        var prefs = new FakeUserPreferencesProvider();
        var notices = new PreferencesNotices(prefs);
        var shown = new List<string>();
        void Raise()
        {
            prefs.RaiseProblem(new PreferencesProblem(PreferencesProblemKind.SaveFailed, "/file", "disk full"));
            Dispatcher.UIThread.RunJobs();
        }

        Raise();
        Raise();
        notices.ShowWith((title, message) =>
        {
            Assert.Equal(string.Format(Strings.Prompt_PreferencesSaveFailed_Message, "/file", "disk full"), message);
            shown.Add(title);
            return Task.CompletedTask;
        });
        Assert.Equal(new[] { Strings.Prompt_PreferencesSaveFailed_Title }, shown);

        Raise();
        Assert.Equal(2, shown.Count);
    }

    [AvaloniaFact]
    public void A_file_that_cannot_be_used_is_reported_once_and_startup_waits_for_that_notice()
    {
        var prefs = new FakeUserPreferencesProvider();
        var notices = new PreferencesNotices(prefs);
        var shown = new List<string>();
        var dismissed = new TaskCompletionSource();
        void Raise(PreferencesProblemKind kind)
        {
            prefs.RaiseProblem(new PreferencesProblem(kind, "/file", "locked"));
            Dispatcher.UIThread.RunJobs();
        }

        Raise(PreferencesProblemKind.Unreadable);
        Raise(PreferencesProblemKind.SaveFailed); // a consequence of the first problem, not news
        notices.ShowWith((title, _) =>
        {
            shown.Add(title);
            return dismissed.Task;
        });
        Raise(PreferencesProblemKind.SaveFailed); // while the notice is open
        Assert.False(notices.StartupNoticesClosed.IsCompleted);

        dismissed.SetResult();
        Dispatcher.UIThread.RunJobs();
        Assert.True(notices.StartupNoticesClosed.IsCompleted);

        Raise(PreferencesProblemKind.Unreadable);
        Assert.Equal(new[] { Strings.Prompt_PreferencesUnreadable_Title }, shown);
    }
}
