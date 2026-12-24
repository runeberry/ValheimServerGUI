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
    public void Problems_are_held_until_a_window_exists_and_shown_once_until_a_save_succeeds()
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
        Assert.Single(shown);

        prefs.SavePreferences(prefs.LoadPreferences());
        Raise();
        Assert.Equal(2, shown.Count);
    }
}
