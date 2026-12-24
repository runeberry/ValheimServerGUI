using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using ValheimServerGUI.Core.Tests.Fakes;
using ValheimServerGUI.Game;
using ValheimServerGUI.Tools;
using Xunit;

namespace ValheimServerGUI.Core.Tests.Game;

/// <summary>
/// The user's profiles are never silently lost: an unreadable file is not saved over, a damaged one is kept aside, and
/// the user is told about both, and about a save that failed.
/// </summary>
public sealed class PreferencesSafetyTests : IDisposable
{
    private readonly string _dir = Path.Join(Path.GetTempPath(), "vsg-prefs-" + Guid.NewGuid().ToString("n"));
    private readonly LinuxValheimPathResolver _paths;
    private readonly UserPreferencesProvider _provider;
    private readonly List<PreferencesProblem> _problems = new();

    public PreferencesSafetyTests()
    {
        _paths = new LinuxValheimPathResolver(_dir, xdgDataHome: null);
        Directory.CreateDirectory(Path.GetDirectoryName(PrefsFile)!);
        _provider = new UserPreferencesProvider(new LoggerConfiguration().CreateLogger(), _paths);
        _provider.ProblemOccurred += (_, problem) => _problems.Add(problem);
    }

    private string PrefsFile => _paths.UserPrefsFilePath;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException) when (OperatingSystem.IsWindows())
        {
            // The application logger keeps its log file open, and Windows won't delete an open file.
        }
    }

    private void SaveProfiles(params string[] names)
    {
        var prefs = _provider.LoadPreferences();
        prefs.Servers.AddRange(names.Select(n => new ServerPreferences { ProfileName = n }));
        _provider.SavePreferences(prefs);
    }

    /// <summary>The preferences as the next run of the app would load them.</summary>
    private UserPreferences LoadAfterRestart()
        => new UserPreferencesProvider(new LoggerConfiguration().CreateLogger(), _paths).LoadPreferences();

    private IEnumerable<string> ProfileNames() => _provider.LoadPreferences().Servers.Select(s => s.ProfileName);

    [Fact]
    public void An_unreadable_file_is_reported_and_never_saved_over()
    {
        SaveProfiles("A", "B");

        UserPreferences standIn;
        using (new FileStream(PrefsFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            standIn = _provider.LoadPreferences();
        Assert.Equal(PreferencesProblemKind.Unreadable, Assert.Single(_problems).Kind);

        // Saving what was loaded while the file was unreadable, as every load-change-save caller does.
        standIn.LastActiveProfile = "A";
        _provider.SavePreferences(standIn);
        Assert.Equal(PreferencesProblemKind.SaveFailed, _problems.Last().Kind);

        Assert.Empty(ProfileNames()); // defaults until the restart, not a mix of both
        Assert.Equal(new[] { "A", "B" }, LoadAfterRestart().Servers.Select(s => s.ProfileName));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(PrefsFile)!)); // nothing was moved aside
    }

    // The app creates a default profile when it finds none, which must not replace the real one of the same name.
    [Fact]
    public void A_file_that_becomes_readable_again_is_still_not_saved_over()
    {
        SaveProfiles("Default");
        var servers = new ServerPreferencesProvider(_provider, new LoggerConfiguration().CreateLogger());
        var real = servers.LoadPreferences("Default")!;
        real.WorldName = "Midgard";
        servers.SavePreferences(real);

        using (new FileStream(PrefsFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Empty(servers.LoadPreferences());
        servers.SavePreferences(ServerPreferences.CreateNew("Default"));

        Assert.Equal("Midgard", Assert.Single(LoadAfterRestart().Servers).WorldName);
    }

    [Theory]
    [InlineData("{ broken ]")]
    [InlineData("")]
    public void A_damaged_file_is_kept_aside_and_reported(string content)
    {
        File.WriteAllText(PrefsFile, content);

        Assert.Empty(ProfileNames());

        var problem = Assert.Single(_problems);
        Assert.Equal(PreferencesProblemKind.Damaged, problem.Kind);
        Assert.Equal(content, File.ReadAllText(problem.Detail));
        SaveProfiles("New"); // the app is usable again
        Assert.Equal(new[] { "New" }, ProfileNames());
    }

    [Fact]
    public void A_failed_save_is_reported_and_does_not_announce_success()
    {
        var saved = false;
        _provider.PreferencesSaved += (_, _) => saved = true;
        Directory.CreateDirectory(PrefsFile); // a folder in the file's place can't be replaced by it

        SaveProfiles("A");

        Assert.False(saved);
        Assert.Equal(PreferencesProblemKind.SaveFailed, Assert.Single(_problems).Kind);
    }

    [Fact]
    public void Migration_keeps_the_old_file_until_the_new_one_is_saved()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_paths.LegacyUserPrefsFilePath)!);
        File.WriteAllText(_paths.LegacyUserPrefsFilePath, "ServerName=Old Server");
        Directory.CreateDirectory(PrefsFile);

        Assert.Equal("Old Server", Assert.Single(_provider.LoadPreferences().Servers).Name);
        Assert.True(File.Exists(_paths.LegacyUserPrefsFilePath));

        Directory.Delete(PrefsFile);
        _provider.LoadPreferences();
        Assert.False(File.Exists(_paths.LegacyUserPrefsFilePath));
        Assert.True(File.Exists(PrefsFile));
    }

    // The application logger reads the preferences to configure itself, so logging about them while they load must not
    // load them again without end.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_bad_file_does_not_send_the_application_logger_into_a_loop(bool damaged)
    {
        SaveProfiles("A");
        if (damaged) File.WriteAllText(PrefsFile, "{ broken ]");
        using var hold = damaged ? null : new FileStream(PrefsFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        using var services = new ServiceCollection()
            .AddValheimCore()
            .AddSingleton<IUserPrompt>(new FakeUserPrompt())
            .AddSingleton<IValheimPathResolver>(_paths)
            .BuildServiceProvider();
        var provider = services.GetRequiredService<IUserPreferencesProvider>();
        provider.ProblemOccurred += (_, problem) => _problems.Add(problem);

        Assert.Empty(provider.LoadPreferences().Servers);

        var expected = damaged ? PreferencesProblemKind.Damaged : PreferencesProblemKind.Unreadable;
        Assert.All(_problems, p => Assert.Equal(expected, p.Kind));
        Assert.NotEmpty(_problems);
    }

    [Fact]
    public void Profile_and_world_names_ignore_case()
    {
        var log = new LoggerConfiguration().CreateLogger();
        var servers = new ServerPreferencesProvider(_provider, log);
        var worlds = new WorldPreferencesProvider(_provider, log);
        servers.SavePreferences(new ServerPreferences { ProfileName = "Default", Name = "one" });
        worlds.SavePreferences(new WorldPreferences { WorldName = "Midgard" });

        Assert.Equal("one", servers.LoadPreferences("default")!.Name);
        Assert.NotNull(worlds.LoadPreferences("MIDGARD"));

        servers.SavePreferences(new ServerPreferences { ProfileName = "DEFAULT", Name = "two" });
        Assert.Equal("two", Assert.Single(servers.LoadPreferences()).Name);
    }

    [Fact]
    public void Profiles_already_differing_only_by_case_are_never_merged()
    {
        SaveProfiles("Default", "default");
        var servers = new ServerPreferencesProvider(_provider, new LoggerConfiguration().CreateLogger());

        servers.SavePreferences(new ServerPreferences { ProfileName = "Default", Name = "changed" });
        Assert.Equal(2, ProfileNames().Count());

        servers.RemovePreferences("default");
        Assert.Equal(new[] { "Default" }, ProfileNames());
    }

    [Fact]
    public async Task The_player_store_can_be_read_while_servers_write_to_it()
    {
        var log = new LoggerConfiguration().CreateLogger();
        var repo = new PlayerDataRepository(
            new ValheimServerGUI.Tools.Data.DataFileRepositoryContext(new MockDataFileProvider(), log), _paths);
        const int perWriter = 1500;

        var writers = Enumerable.Range(0, 2).Select(w => Task.Run(() =>
        {
            for (var i = 0; i < perWriter; i++)
                repo.Upsert(new PlayerInfo { Platform = "Steam", PlayerId = $"{w}-{i}" });
        }, TestContext.Current.CancellationToken)).ToArray();
        while (!writers.All(w => w.IsCompleted)) _ = repo.Data.Count(p => p.PlayerId is not null);

        await Task.WhenAll(writers);
        Assert.Equal(2 * perWriter, repo.Data.Count());
    }
}
