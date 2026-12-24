using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.DependencyInjection;
using ValheimServerGUI.App.Services;
using ValheimServerGUI.App.Tests.Fakes;
using ValheimServerGUI.App.ViewModels;
using ValheimServerGUI.App.Views.Dialogs;
using ValheimServerGUI.Game;
using ValheimServerGUI.Localization;
using ValheimServerGUI.Tools;
using ValheimServerGUI.Tools.Logging;
using Xunit;

namespace ValheimServerGUI.App.Tests.ViewModels;

/// <summary>
/// Profile re-targeting: switching a window onto a different profile's server swaps the event wiring, re-seeds
/// the status gates from the selected server (no event needed), and re-points the Logs buffer — while a
/// background server keeps running and no longer drives the window it was switched away from.
/// </summary>
public sealed class MainWindowViewModelRetargetTests : IDisposable
{
    private static readonly IServiceProvider Core =
        new ServiceCollection().AddValheimCore().BuildServiceProvider();

    private readonly string _dir;
    private readonly string _exe;
    private readonly string _saveDir;
    private readonly FakeUserPreferencesProvider _userPrefs = new();

    public MainWindowViewModelRetargetTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "vsg-retarget-" + Guid.NewGuid().ToString("N"));
        _saveDir = Path.Combine(_dir, "save");
        Directory.CreateDirectory(Path.Combine(_saveDir, "worlds"));
        _exe = Path.Combine(_dir, "valheim_server.x86_64");
        File.WriteAllText(_exe, "");
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private ValheimServerOptions Options() => new()
    {
        Name = "Srv",
        WorldName = "Worldxx",
        Password = "hunter2",
        Port = 2456,
        SaveInterval = 30,
        Backups = 1,
        BackupShort = 60,
        BackupLong = 120,
        ServerExePath = _exe,
        SaveDataFolderPath = _saveDir,
        LogToFile = false,
    };

    private (MainWindowViewModel Vm, ServerManager Manager, FakeServerPreferencesProvider ServerPrefs) Build(
        params string[] profiles)
    {
        var serverPrefs = new FakeServerPreferencesProvider(
            profiles.Select(p => new ServerPreferences { ProfileName = p }));
        var shell = new ShellLauncher(new Services.RecordingSystemShell(), TestLog.Silent);
        var baselines = new InMemoryBaselineStore();
        var accessLists = Core.GetRequiredService<IPlayerAccessListService>();
        var import = new PlayerListImportService(accessLists, baselines);

        // Each server is built over its own headless process provider so it can be driven to Running.
        var manager = new ServerManager(
            () => new ValheimServer(
                new FakeProcessProvider(),
                Core.GetRequiredService<IPlayerDataRepository>(),
                Core.GetRequiredService<IApplicationLogger>(),
                Core.GetRequiredService<IValheimPathResolver>(),
                accessLists, import, baselines),
            Core.GetRequiredService<Serilog.ILogger>());

        var vm = new MainWindowViewModel(
            manager,
            _userPrefs,
            serverPrefs,
            Core.GetRequiredService<IWorldPreferencesProvider>(),
            new FakeSteamCloudWorldProvider(),
            Core.GetRequiredService<IIpAddressProvider>(),
            Core.GetRequiredService<IPlayerDataRepository>(),
            Core.GetRequiredService<IApplicationLogger>(),
            new FakeSoftwareUpdateProvider(),
            shell,
            Core.GetRequiredService<IValheimPathResolver>(),
            import);

        return (vm, manager, serverPrefs);
    }

    private static void RunToRunning(ValheimServer server, ValheimServerOptions options)
    {
        server.Start(options);
        server.Logger!.Information("Game server connected"); // parser promotes Starting → Running
    }

    [AvaloniaFact]
    public void Switching_targets_an_independent_server_per_profile()
    {
        var (vm, mgr, _) = Build("A", "B");

        vm.LoadProfile(new ServerPreferences { ProfileName = "A" });
        var serverA = vm.Server;

        vm.LoadProfile(new ServerPreferences { ProfileName = "B" });
        var serverB = vm.Server;

        Assert.NotNull(serverA);
        Assert.NotNull(serverB);
        Assert.NotSame(serverA, serverB);
        Assert.Equal(2, mgr.All.Count);
    }

    [AvaloniaFact]
    public void Switching_to_a_running_profile_seeds_the_stop_gates_with_no_event()
    {
        var (vm, mgr, _) = Build("A", "B");
        vm.LoadProfile(new ServerPreferences { ProfileName = "A" });

        // Drive B to Running in the background, then switch the window onto it.
        RunToRunning(mgr.GetOrCreate("B"), Options());
        vm.LoadProfile(new ServerPreferences { ProfileName = "B" });

        Assert.Equal(ServerStatus.Running, vm.ServerStatus);
        Assert.True(vm.CanStop);
        Assert.True(vm.CanRestart);
        Assert.False(vm.AllowServerChanges); // fields locked while the selected server runs
    }

    [AvaloniaFact]
    public void A_background_servers_status_change_does_not_drive_the_switched_away_window()
    {
        var (vm, mgr, _) = Build("A", "B");
        vm.LoadProfile(new ServerPreferences { ProfileName = "A" });
        var serverA = mgr.GetOrCreate("A");

        vm.LoadProfile(new ServerPreferences { ProfileName = "B" }); // switch away from A
        Assert.Equal(ServerStatus.Stopped, vm.ServerStatus);

        RunToRunning(serverA, Options()); // A now Running in the background
        Assert.Equal(ServerStatus.Running, serverA.Status);

        // The window still reflects B (stopped), not A — A's StatusChanged was unsubscribed on the switch.
        Assert.Equal(ServerStatus.Stopped, vm.ServerStatus);
        Assert.True(vm.CanStart);
    }

    // A role change while the server runs is committed immediately — persisted to the profile
    // and projected onto the running server's list files (which it re-reads within seconds).
    [AvaloniaFact]
    public void Role_change_while_running_saves_immediately_and_regenerates_files()
    {
        var (vm, mgr, serverPrefs) = Build("A");
        RunToRunning(mgr.GetOrCreate("A"), Options()); // Options() savedir = _saveDir
        vm.LoadProfile(new ServerPreferences { ProfileName = "A" });
        Assert.Equal(ServerStatus.Running, vm.ServerStatus);

        vm.Form.SetRole(new PlayerInfo { Platform = "Steam", PlatformRaw = "Steam", PlayerId = "500" }, PlayerRole.Admin);

        // Persisted to the profile immediately (not left to Save).
        Assert.Equal(PlayerRole.Admin, serverPrefs.LoadPreferences("A")!.PlayerRoles["Steam:500"].Role);
        // And regenerated into the running server's savedir.
        Assert.Contains("Steam_500", File.ReadAllLines(Path.Combine(_saveDir, "adminlist.txt")));
    }

    // Saving the global player defaults (Manage Players) re-resolves a RUNNING server's roles and regenerates its
    // list files, with no profile edit involved.
    [AvaloniaFact]
    public void Saving_player_defaults_live_applies_to_a_running_server()
    {
        var (vm, mgr, _) = Build("A");
        var server = mgr.GetOrCreate("A");
        RunToRunning(server, Options());
        vm.LoadProfile(new ServerPreferences { ProfileName = "A" });

        SaveDefaults(("Steam:600", PlayerRole.Admin));

        Assert.Contains("Steam_600", File.ReadAllLines(Path.Combine(_saveDir, "adminlist.txt")));
        Assert.Contains(server.Options.PlayerRoles, a => a.PlayerId == "600" && a.Role == PlayerRole.Admin);
    }

    // The override still wins on the running server: a permitted override beats an admin default.
    [AvaloniaFact]
    public void Live_applied_defaults_respect_the_profile_overrides()
    {
        var (vm, mgr, serverPrefs) = Build("A");
        var profile = new ServerPreferences { ProfileName = "A" };
        profile.PlayerRoles["Steam:600"] = new PlayerRoleEntry(PlayerRole.Permitted, "Steam");
        serverPrefs.SavePreferences(profile);
        var options = Options();
        options.RoleOverrides = new Dictionary<string, PlayerRoleEntry>(profile.PlayerRoles);
        RunToRunning(mgr.GetOrCreate("A"), options);
        vm.LoadProfile(profile);

        SaveDefaults(("Steam:600", PlayerRole.Admin));

        Assert.DoesNotContain("Steam_600", File.ReadAllLines(Path.Combine(_saveDir, "adminlist.txt")));
    }

    // Unrelated user-preference saves (e.g. LastActiveProfile) must not regenerate a running server's files.
    [AvaloniaFact]
    public void Unchanged_defaults_do_not_regenerate_the_files()
    {
        var (vm, mgr, _) = Build("A");
        RunToRunning(mgr.GetOrCreate("A"), Options());
        vm.LoadProfile(new ServerPreferences { ProfileName = "A" });
        SaveDefaults(("Steam:600", PlayerRole.Admin));
        var adminList = Path.Combine(_saveDir, "adminlist.txt");
        File.Delete(adminList);

        SaveDefaults(("Steam:600", PlayerRole.Admin)); // same resolved roles

        Assert.False(File.Exists(adminList));
    }

    private void SaveDefaults(params (string key, PlayerRole role)[] entries)
    {
        var prefs = _userPrefs.LoadPreferences();
        prefs.PlayerDefaults.Clear();
        foreach (var (key, role) in entries)
            prefs.PlayerDefaults[key] = new PlayerDefaultEntry(role, "Steam");
        _userPrefs.SavePreferences(prefs);
    }

    // While stopped, a role change stays in the ordinary dirty/Save flow — no immediate persist.
    [AvaloniaFact]
    public void Role_change_while_stopped_is_deferred_to_save()
    {
        var (vm, _, serverPrefs) = Build("A");
        vm.LoadProfile(new ServerPreferences { ProfileName = "A" });
        Assert.Equal(ServerStatus.Stopped, vm.ServerStatus);

        vm.Form.SetRole(new PlayerInfo { Platform = "Steam", PlatformRaw = "Steam", PlayerId = "500" }, PlayerRole.Admin);

        Assert.True(vm.Form.IsDirty);                                          // pending, awaiting Save
        Assert.Empty(serverPrefs.LoadPreferences("A")!.PlayerRoles);           // not persisted yet
    }

    [AvaloniaFact]
    public void Switching_repoints_the_logs_buffer()
    {
        var (vm, mgr, _) = Build("A", "B");

        vm.LoadProfile(new ServerPreferences { ProfileName = "A" });
        mgr.GetLogAppender("A")("hello-A");
        Assert.Contains("hello-A", vm.Logs.CurrentLines);

        vm.LoadProfile(new ServerPreferences { ProfileName = "B" });
        Assert.DoesNotContain("hello-A", vm.Logs.CurrentLines); // now B's (empty) buffer
        mgr.GetLogAppender("B")("hello-B");
        Assert.Contains("hello-B", vm.Logs.CurrentLines);

        vm.LoadProfile(new ServerPreferences { ProfileName = "A" }); // back to A — its buffer survived
        Assert.Contains("hello-A", vm.Logs.CurrentLines);
    }

    [AvaloniaFact]
    public async Task Clean_switch_does_not_prompt()
    {
        var (vm, _, _) = Build("A", "B");
        vm.LoadProfile(new ServerPreferences { ProfileName = "A" }); // load leaves the form clean

        var prompted = false;
        vm.UnsavedChangesPrompt = () => { prompted = true; return Task.FromResult(UnsavedChangesChoice.Cancel); };

        var ok = await vm.RequestSwitchProfileAsync("B");

        Assert.True(ok);
        Assert.False(prompted);
        Assert.Equal("B", vm.CurrentProfile?.ProfileName);
    }

    [AvaloniaFact]
    public async Task Dirty_switch_cancel_aborts_and_keeps_the_current_profile()
    {
        var (vm, _, _) = Build("A", "B");
        vm.LoadProfile(new ServerPreferences { ProfileName = "A" });
        vm.Form.Name = "edited"; // dirty

        var prompted = 0;
        vm.UnsavedChangesPrompt = () => { prompted++; return Task.FromResult(UnsavedChangesChoice.Cancel); };

        var ok = await vm.RequestSwitchProfileAsync("B");

        Assert.False(ok);
        Assert.Equal(1, prompted);
        Assert.Equal("A", vm.CurrentProfile?.ProfileName); // stayed on A
    }

    [AvaloniaFact]
    public async Task Dirty_switch_save_persists_then_switches()
    {
        var (vm, _, serverPrefs) = Build("A", "B");
        vm.LoadProfile(new ServerPreferences { ProfileName = "A" });
        vm.Form.Name = "editedA"; // dirty

        vm.UnsavedChangesPrompt = () => Task.FromResult(UnsavedChangesChoice.Save);

        var ok = await vm.RequestSwitchProfileAsync("B");

        Assert.True(ok);
        Assert.Equal("B", vm.CurrentProfile?.ProfileName);
        Assert.Equal("editedA", serverPrefs.LoadPreferences("A")?.Name); // A was saved before switching
    }

    [AvaloniaFact]
    public void Refreshing_profiles_with_an_unchanged_name_set_reconciles_in_place()
    {
        var (vm, _, serverPrefs) = Build("A", "B");
        vm.LoadProfile(new ServerPreferences { ProfileName = "A" });

        var resets = 0;
        vm.Profiles.CollectionChanged += (_, e) =>
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) resets++;
        };

        // The real switch chain fires ServerPrefs.PreferencesSaved (saving LastActiveProfile → UserPrefs →
        // ServerPrefs). With an unchanged name set, RefreshProfiles must NOT Clear()+rebuild — a reset drops
        // the menu-bar dropdown's selected item out of the collection and blanks it on every switch.
        serverPrefs.SavePreferences(new ServerPreferences { ProfileName = "A" });

        Assert.Equal(0, resets);
        Assert.Equal(new[] { "A", "B" }, vm.Profiles);
    }

    [AvaloniaFact]
    public void Refreshing_profiles_inserts_a_new_name_in_sorted_order_without_a_reset()
    {
        var (vm, _, serverPrefs) = Build("A", "C");
        vm.LoadProfile(new ServerPreferences { ProfileName = "A" });

        var resets = 0;
        vm.Profiles.CollectionChanged += (_, e) =>
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) resets++;
        };

        serverPrefs.SavePreferences(new ServerPreferences { ProfileName = "B" });

        Assert.Equal(0, resets);
        Assert.Equal(new[] { "A", "B", "C" }, vm.Profiles); // inserted between A and C
    }

    [AvaloniaFact]
    public async Task Switch_to_the_current_profile_is_a_no_op_without_prompting()
    {
        var (vm, _, _) = Build("A");
        vm.LoadProfile(new ServerPreferences { ProfileName = "A" });
        vm.Form.Name = "edited"; // dirty, but we're not actually switching

        var prompted = false;
        vm.UnsavedChangesPrompt = () => { prompted = true; return Task.FromResult(UnsavedChangesChoice.Cancel); };

        var ok = await vm.RequestSwitchProfileAsync("A");

        Assert.True(ok);
        Assert.False(prompted);
    }

    [AvaloniaFact]
    public async Task Saved_changes_do_not_prompt_but_later_ones_do()
    {
        var (vm, _, serverPrefs) = Build("A", "B");
        vm.LoadProfile(serverPrefs.LoadPreferences("A")!);
        var prompted = 0;
        vm.UnsavedChangesPrompt = () => { prompted++; return Task.FromResult(UnsavedChangesChoice.Discard); };

        vm.Form.Name = "edited";
        serverPrefs.SavePreferences(vm.BuildPreferences()); // File > Save Profile
        Assert.True(await vm.RequestSwitchProfileAsync("B"));
        Assert.Equal(0, prompted);

        vm.Form.Name = "edited again";
        Assert.True(await vm.RequestSwitchProfileAsync("A"));
        Assert.Equal(1, prompted);
    }

    [AvaloniaFact]
    public async Task Details_follow_the_server_across_profile_switches()
    {
        var (vm, mgr, _) = Build("A", "B");
        vm.LoadProfile(new ServerPreferences { ProfileName = "A" });
        var server = mgr.GetOrCreate("A");
        var options = Options();
        options.Crossplay = true;
        RunToRunning(server, options);
        Assert.Equal(Strings.Common_Loading, vm.Details.InviteCode);
        server.Logger!.Information("Session \"Srv\" with join code 123456 and IP 1.2.3.4:2456 is active with 0 player(s)");
        server.Logger!.Information("World saved ( 12.5ms )");
        var lastSave = vm.Details.LastWorldSave;
        await Task.Delay(1100, TestContext.Current.CancellationToken); // the uptime counts whole seconds
        vm.Details.SetActive(true);
        Assert.NotEqual("00:00:00", vm.Details.Uptime);

        vm.LoadProfile(new ServerPreferences { ProfileName = "B" });
        Assert.Equal("00:00:00", vm.Details.Uptime);
        Assert.Equal(Strings.Common_NotAvailable, vm.Details.InviteCode);
        Assert.Equal(Strings.Common_NotAvailable, vm.Details.LastWorldSave);

        vm.LoadProfile(new ServerPreferences { ProfileName = "A" });
        Assert.NotEqual("00:00:00", vm.Details.Uptime);
        Assert.Equal("123456", vm.Details.InviteCode);
        Assert.True(vm.Details.InviteCodeCopyable);
        Assert.Equal(lastSave, vm.Details.LastWorldSave);
        vm.Details.SetActive(false);
    }

    [AvaloniaFact]
    public void Stop_is_offered_during_a_restart_and_cancels_the_relaunch()
    {
        var (vm, mgr, _) = Build("A");
        vm.LoadProfile(new ServerPreferences { ProfileName = "A" });
        var server = mgr.GetOrCreate("A");
        RunToRunning(server, Options());
        Assert.True(vm.CanStop);

        server.Restart();
        Assert.True(vm.CanStop);
        vm.StopCommand.Execute(null);

        Assert.False(server.IsRestartPending);
        Assert.False(vm.CanStop);
    }
}
