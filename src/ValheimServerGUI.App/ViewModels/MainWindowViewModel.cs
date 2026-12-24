using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Newtonsoft.Json.Linq;
using ValheimServerGUI.App.Converters;
using ValheimServerGUI.App.ViewModels.Dialogs;
using ValheimServerGUI.App.Views.Dialogs;
using ValheimServerGUI.Game;
using ValheimServerGUI.Localization;
using ValheimServerGUI.Tools;
using ValheimServerGUI.Tools.Logging;

namespace ValheimServerGUI.App.ViewModels;

/// <summary>A dialog-opening menu action the window's code-behind routes to the right dialog.</summary>
public enum MenuAction
{
    NewProfile,
    SaveProfile,
    SaveProfileAs,
    RemoveProfile,
    Preferences,
    SetDirectories,
    SetProfileDirectories,
    BugReport,
    About,
    WorldPreferences,
}

/// <summary>The user's answer to the "host a Steam Cloud world?" import prompt.</summary>
public enum CloudImportChoice
{
    Move,
    Copy,
    Cancel,
}

/// <summary>
/// The update-check outcome shown in the status bar. The single source of truth the status text and the
/// status-bar icon both derive from.
/// </summary>
public enum UpdateCheckStatus
{
    None,
    Checking,
    UpToDate,
    Available,
    PreRelease,
    Error,
}

/// <summary>
/// One server window's view-model. Owns a transient <see cref="ValheimServer"/> over the shared
/// singleton providers. Exposes the chrome surface (status + the single Can*/AllowServerChanges gate,
/// update status, profile list, menu/button commands) and the editable form (<see cref="Form"/>) plus the
/// StartServer flow (cloud import → validate → port check → new-world checks → start → save-on-start →
/// reselection). Window/dialog interactions are surfaced as events/delegates the code-behind wires.
/// </summary>
public partial class MainWindowViewModel : ViewModelBase
{
    private readonly IServerManager _serverManager;
    private ValheimServer? _currentServer;
    private readonly IUserPreferencesProvider _userPrefs;
    private readonly IServerPreferencesProvider _serverPrefs;
    private readonly IWorldPreferencesProvider _worldPrefs;
    private readonly ISteamCloudWorldProvider _cloudProvider;
    private readonly IIpAddressProvider _ipProvider;
    private readonly ISoftwareUpdateProvider _updateProvider;
    private readonly IShellLauncher _shell;
    private readonly IValheimPathResolver _pathResolver;
    private readonly IApplicationLogger _logger;
    private readonly IPlayerListImportService _import;

    private string? _startedNewWorld;

    public MainWindowViewModel(
        IServerManager serverManager,
        IUserPreferencesProvider userPrefs,
        IServerPreferencesProvider serverPrefs,
        IWorldPreferencesProvider worldPrefs,
        ISteamCloudWorldProvider cloudProvider,
        IIpAddressProvider ipProvider,
        IPlayerDataRepository playerRepo,
        IApplicationLogger appLogger,
        ISoftwareUpdateProvider updateProvider,
        IShellLauncher shell,
        IValheimPathResolver pathResolver,
        IPlayerListImportService import)
    {
        _serverManager = serverManager;
        _userPrefs = userPrefs;
        _serverPrefs = serverPrefs;
        _worldPrefs = worldPrefs;
        _cloudProvider = cloudProvider;
        _ipProvider = ipProvider;
        _updateProvider = updateProvider;
        _shell = shell;
        _pathResolver = pathResolver;
        _logger = appLogger;
        _import = import;

        // No server is bound until the first LoadProfile → RetargetTo (the window is always loaded with a
        // profile immediately after construction). ServerStatus defaults to Stopped, which the gates expect.
        StartAction = options => _currentServer!.Start(options);

        Details = new ServerDetailsViewModel(ipProvider, () => Form.Port);
        // The Players tab edits the active profile's role overrides/mode, which live on the form, and reads the
        // app-global player defaults from user preferences; the three list files are generated from the resolved
        // roles at server start (in Core), so the tab needs no access-list service here.
        Players = new PlayersViewModel(playerRepo, Form, userPrefs);
        Logs = new LogsViewModel(appLogger, shell, pathResolver);

        _updateProvider.UpdateCheckStarted += OnUpdateCheckStarted;
        _updateProvider.UpdateCheckFinished += OnUpdateCheckFinished;
        _serverPrefs.PreferencesSaved += OnServerPreferencesSaved;

        // Saving the Manage Players defaults re-resolves every running server's roles (live-apply).
        _userPrefs.PreferencesSaved += OnUserPreferencesSaved;

        // A running server adopted list-file changes made during play (in-game bans, hand edits): persist them.
        _serverManager.PlayerRolesAdopted += OnPlayerRolesAdopted;

        // The "choose an existing world" gate depends on the world list being non-empty.
        Form.Worlds.CollectionChanged += (_, _) => OnPropertyChanged(nameof(CanSelectExistingWorld));

        // Player roles are the one carve-out from "changes only while stopped": apply them live to a running
        // server. Only genuine user edits raise this (loads run under RunClean).
        Form.PlayerRolesEdited += OnPlayerRolesEdited;

        // The startup update check runs before this window exists, so its live events are missed. Seed the
        // readout from the provider's last result; a still-running or future check updates it via the events.
        if (_updateProvider.LastResult is { } lastResult)
            ApplyUpdateResult(lastResult);

        RefreshProfiles();
    }

    // --- events / delegates the code-behind routes ---
    public event Action? NewWindowRequested;
    public event Action? CloseRequested;
    public event Action<MenuAction>? MenuActionRequested;   // opens a dialog
    public event Action<string>? RemoveProfileRequested;    // profile name

    /// <summary>Shows the Move/Copy/Cancel cloud-import prompt. Wired by the window; returns Cancel if unset.</summary>
    public Func<string, Task<CloudImportChoice>>? CloudImportPrompt { get; set; }

    /// <summary>Surfaces a start-server error (manual start only). Wired by the window.</summary>
    public Action<string>? ErrorReported { get; set; }

    /// <summary>After a MANUAL update check, asks "…go to the download page?" (returns true for yes). Wired by the window.</summary>
    public Func<string, Task<bool>>? UpdateResultPrompt { get; set; }

    /// <summary>Shows the Save Changes / Discard Changes / Cancel unsaved-changes prompt. Wired by the window.</summary>
    public Func<Task<UnsavedChangesChoice>>? UnsavedChangesPrompt { get; set; }

    /// <summary>Shows a single-OK informational modal (title, body). Wired by the window; no-op if unset.</summary>
    public Func<string, string, Task>? MessagePrompt { get; set; }

    /// <summary>Shows the Continue/Cancel import confirmation (returns true for Continue). Wired by the window.</summary>
    public Func<string, Task<bool>>? ImportConfirmPrompt { get; set; }

    /// <summary>Shows the OK/Cancel prompt listing the world settings a start would change (true = OK). Wired by the window.</summary>
    public Func<string, Task<bool>>? WorldSettingsChangePrompt { get; set; }

    /// <summary>Asks whether to start although another running server shares the save folder with different roles
    /// (true = start). Wired by the window.</summary>
    public Func<string, Task<bool>>? SharedSaveFolderPrompt { get; set; }

    /// <summary>Shows the 3-way role-conflict prompt. Wired by the window; treated as UseServerProfile if unset.</summary>
    public Func<string, Task<RoleConflictChoice>>? ConflictPrompt { get; set; }

    /// <summary>The actual "start the server" step; overridable in tests so the full flow runs without launching.</summary>
    internal Action<IValheimServerOptions> StartAction { get; set; }

    /// <summary>The server currently targeted by this window (the selected profile's server).</summary>
    public ValheimServer? Server => _currentServer;

    public bool AutoStartOnLoad { get; set; }

    /// <summary>The editable Server Controls + Advanced Controls form.</summary>
    public ServerFormViewModel Form { get; } = new();

    /// <summary>Server Details tab.</summary>
    public ServerDetailsViewModel Details { get; }

    /// <summary>Players tab.</summary>
    public PlayersViewModel Players { get; }

    /// <summary>Logs tab.</summary>
    public LogsViewModel Logs { get; }

    // --- profile identity (single CurrentProfile source) ---
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title))]
    private ServerPreferences? _currentProfile;

    public string Title => CurrentProfile is null
        ? AppConstants.ProductName
        : $"{AppConstants.ProductName} - {CurrentProfile.ProfileName}";

    public ObservableCollection<string> Profiles { get; } = new();

    public bool HasProfiles => Profiles.Count > 0;

    /// <summary>The last remaining profile can't be removed: every window always has a profile to show.</summary>
    public bool CanRemoveProfile => Profiles.Count > 1;

    // --- server status + the single gate ---
    // Profile-management commands (New Profile / Load Profile) are intentionally NOT gated by server state —
    // switching profiles is allowed while a server runs. Only Start/Stop/Restart re-raise on status change.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStart), nameof(CanStop), nameof(CanRestart), nameof(AllowServerChanges), nameof(CanSelectExistingWorld), nameof(StatusText))]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(StopCommand), nameof(RestartCommand))]
    private ServerStatus _serverStatus;

    public bool CanStart => ServerStatus == ServerStatus.Stopped;
    /// <summary>Also true while a restart is still shutting the server down: stopping then cancels the relaunch.</summary>
    public bool CanStop => ServerStatus is ServerStatus.Starting or ServerStatus.Running
        || (ServerStatus == ServerStatus.Stopping && _currentServer is { IsRestartPending: true });
    public bool CanRestart => ServerStatus == ServerStatus.Running;

    /// <summary>The single "server changes allowed" gate: fields are editable only while Stopped.</summary>
    public bool AllowServerChanges => ServerStatus == ServerStatus.Stopped;

    /// <summary>The existing-world dropdown is usable only when changes are allowed and worlds exist;
    /// with no worlds it shows a disabled "-- No worlds --" empty state.</summary>
    public bool CanSelectExistingWorld => AllowServerChanges && Form.Worlds.Count > 0;

    public string StatusText => EnumDisplayConverter.ToText(ServerStatus);

    // --- update-check status ---
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UpdateLinkCommand))]
    private string _updateStatusText = string.Empty;

    /// <summary>The release page the update readout links to; null when it is plain text.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UpdateIsLink))]
    [NotifyCanExecuteChangedFor(nameof(UpdateLinkCommand))]
    private string? _updateLinkTarget;

    public bool UpdateIsLink => UpdateLinkTarget is not null;

    /// <summary>The update-check outcome the status-bar icon derives from (see the status text below).</summary>
    [ObservableProperty]
    private UpdateCheckStatus _updateStatus;

    // ===== commands =====

    [RelayCommand(CanExecute = nameof(CanStart))]
    private Task Start() => StartServerAsync(isManual: true);

    [RelayCommand(CanExecute = nameof(CanStop))]
    private void Stop()
    {
        _logger.Information("Stopping server for profile '{profile}'", CurrentProfile?.ProfileName);
        _currentServer?.Stop();

        // Cancelling a restart leaves the status at Stopping, so nothing else re-raises this.
        OnPropertyChanged(nameof(CanStop));
        StopCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanRestart))]
    private void Restart()
    {
        _logger.Information("Restarting server for profile '{profile}'", CurrentProfile?.ProfileName);
        _currentServer?.Restart();
    }

    [RelayCommand]
    private void NewWindow()
    {
        _logger.Information("Opening a new window");
        NewWindowRequested?.Invoke();
    }

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke();

    [RelayCommand]
    private void NewProfile() => MenuActionRequested?.Invoke(MenuAction.NewProfile);

    [RelayCommand]
    private void SaveProfile() => MenuActionRequested?.Invoke(MenuAction.SaveProfile);

    [RelayCommand]
    private void SaveProfileAs() => MenuActionRequested?.Invoke(MenuAction.SaveProfileAs);

    // Ungated: switching profiles is allowed even while a server is running (the switch re-targets the
    // window; the previous profile's server keeps running in the background). Routed through the same
    // unsaved-changes guard as the dropdown so File > Load and the dropdown share one switch plumbing.
    //
    // Parameter is object? (not string): the dynamic Load/Remove Profile submenus bind CommandParameter via
    // {Binding}, which transiently resolves to the inherited (VM) DataContext while a generated item's
    // container is being set up — before its string DataContext lands. RelayCommand<string> throws on that
    // wrong-typed argument in CanExecute and crashes the menu, so the commands accept any parameter and
    // no-op on a non-string.
    [RelayCommand]
    private Task LoadProfile(object? profileName)
        => profileName is string name ? RequestSwitchProfileAsync(name) : Task.CompletedTask;

    [RelayCommand]
    private void RemoveProfile(object? profileName)
    {
        if (profileName is string name && CanRemoveProfile) RemoveProfileRequested?.Invoke(name);
    }

    [RelayCommand]
    private void Preferences() => MenuActionRequested?.Invoke(MenuAction.Preferences);

    [RelayCommand]
    private void SetDirectories() => MenuActionRequested?.Invoke(MenuAction.SetDirectories);

    [RelayCommand]
    private void SetProfileDirectories() => MenuActionRequested?.Invoke(MenuAction.SetProfileDirectories);

    [RelayCommand]
    private void WorldPreferences() => MenuActionRequested?.Invoke(MenuAction.WorldPreferences);

    [RelayCommand]
    private void RefreshWorlds() => RefreshWorldList();

    [RelayCommand]
    private void OpenSaveFolder()
    {
        try
        {
            _shell.OpenDirectory(BuildOptions().GetValidatedSaveDataFolder().FullName);
        }
        catch (Exception ex)
        {
            _ = ShowMessageAsync(Strings.Prompt_OpenSaveFolder_Title, string.Format(Strings.Validation_OpenSaveFolderFailed, ex.Message));
        }
    }


    [RelayCommand]
    private void OpenSettingsDirectory()
    {
        var dir = Path.GetDirectoryName(_pathResolver.UserPrefsFilePath);
        if (!string.IsNullOrEmpty(dir)) _shell.OpenDirectory(dir);
    }

    [RelayCommand]
    private void OnlineManual() => _shell.OpenWebAddress(AppConstants.UrlHelp);

    [RelayCommand]
    private void CharacterNamesHelp() => _shell.OpenWebAddress(AppConstants.UrlHelpCharacterNames);

    // Always enabled (imports touch only roles, which are editable regardless of server state).
    [RelayCommand]
    private Task ImportPlayerLists() => RunImportAsync(interactive: true);

    [RelayCommand]
    private void PortForwarding() => _shell.OpenWebAddress(AppConstants.UrlPortForwarding);

    [RelayCommand]
    private void BugReport() => MenuActionRequested?.Invoke(MenuAction.BugReport);

    [RelayCommand]
    private async Task CheckForUpdates() => await _updateProvider.CheckForUpdatesAsync(isManualCheck: true);

    [RelayCommand]
    private void Discord() => _shell.OpenWebAddress(AppConstants.UrlDiscord);

    [RelayCommand]
    private void About() => MenuActionRequested?.Invoke(MenuAction.About);

    [RelayCommand(CanExecute = nameof(UpdateIsLink))]
    private void UpdateLink()
    {
        if (UpdateLinkTarget is { } url)
            _shell.OpenWebAddress(url);
    }

    // ===== profile / form loading =====

    /// <summary>
    /// Switches this window to <paramref name="name"/>, honouring the unsaved-changes guard. The single switch
    /// plumbing both File &gt; Load and the menu-bar dropdown call. Returns false only when the user cancels
    /// (so the dropdown can revert); a no-op switch to the current profile returns true.
    /// </summary>
    public async Task<bool> RequestSwitchProfileAsync(string name)
    {
        if (string.Equals(name, CurrentProfile?.ProfileName, StringComparison.OrdinalIgnoreCase)) return true;
        if (!await ResolveUnsavedChangesAsync()) return false;

        var prefs = _serverPrefs.LoadPreferences(name);
        if (prefs is not null) LoadProfile(prefs);
        return true;
    }

    /// <summary>The unsaved-changes guard for New Profile / Save As (code-behind). False = the user cancelled.</summary>
    public Task<bool> ConfirmDiscardCurrentAsync() => ResolveUnsavedChangesAsync();

    // Shared guard: when the form is dirty, prompt Save / Discard / Cancel. Save persists the current
    // profile then proceeds; Discard proceeds; Cancel aborts (returns false). No prompt when clean.
    private async Task<bool> ResolveUnsavedChangesAsync()
    {
        if (!HasUnsavedChanges() || UnsavedChangesPrompt is null) return true;

        switch (await UnsavedChangesPrompt())
        {
            case UnsavedChangesChoice.Save:
                _serverPrefs.SavePreferences(BuildPreferences());
                return !HasUnsavedChanges(); // still there: the save failed, so moving on would lose them
            case UnsavedChangesChoice.Discard:
                return true;
            default: // Cancel
                return false;
        }
    }

    // The form was edited, and what it holds really differs from the saved profile. The comparison means every way of
    // saving (the menu, save-on-start, a live role change) counts without having to report back to the form.
    private bool HasUnsavedChanges()
    {
        if (!Form.IsDirty) return false;
        if (CurrentProfile is null || _serverPrefs.LoadPreferences(CurrentProfile.ProfileName) is not { } saved) return true;

        static JObject Comparable(ServerPreferences prefs)
        {
            var file = prefs.ToFile();
            file.LastSaved = null;
            return JObject.FromObject(file);
        }

        // Taken before the form is merged in, which writes to the loaded preferences.
        var savedState = Comparable(saved);
        return !JToken.DeepEquals(savedState, Comparable(BuildPreferences()));
    }

    /// <summary>
    /// Binds a profile to this window: records it as last-active, loads the form fields, and lists
    /// the worlds for its save folder.
    /// </summary>
    public void LoadProfile(ServerPreferences profile)
    {
        _logger.Information("Loading server profile '{profile}'", profile.ProfileName);
        CurrentProfile = profile;

        // Re-target the window's server/status/tabs onto this profile's server before loading form fields.
        RetargetTo(profile.ProfileName);

        var userPrefs = _userPrefs.LoadPreferences();
        if (userPrefs.LastActiveProfile != profile.ProfileName)
        {
            userPrefs.LastActiveProfile = profile.ProfileName;
            _userPrefs.SavePreferences(userPrefs);
        }

        Form.LoadFieldsFrom(profile);

        // First-launch adoption: silently import list files set up outside VSG (no modals, assume Continue, errors
        // only logged) so upgrading users keep their setups. The silent path has no awaited steps, so this completes
        // synchronously before the world refresh below.
        if (ShouldAdoptListFiles(ResolveSaveDataFolder()))
        {
            _logger.Information("Profile '{profile}' has no player roles; attempting first-launch list import.", profile.ProfileName);
            _ = RunImportAsync(interactive: false);
        }

        RefreshWorldList();
        SelectWorld(profile.WorldName);
    }

    /// <summary>
    /// Points this window at the selected profile's server (created on first ask, shared app-wide). Swaps the
    /// event subscriptions, re-seeds every status-derived gate from the new server's status, and re-targets
    /// the Details/Logs tabs. Runs on the UI thread (always called from a UI action via LoadProfile). The
    /// Players tab follows the active profile automatically: its roles/mode live on the form, which
    /// LoadProfile reloads (firing RoleStateChanged) right after this call.
    /// </summary>
    private void RetargetTo(string profileName)
    {
        var next = _serverManager.GetOrCreate(profileName);
        if (ReferenceEquals(next, _currentServer)) return;

        if (_currentServer is not null)
            _currentServer.StatusChanged -= HandleServerStatusChanged;

        _currentServer = next;

        // Cleared before re-seeding the status: it belonged to the previous server's start flow, and the
        // OnServerStatusChanged hook (which fires synchronously below if the new server is already Running)
        // must not act on the stale flag.
        _startedNewWorld = null;

        _currentServer.StatusChanged += HandleServerStatusChanged;

        // Mandatory: re-seed the single status gate from the newly selected server so Can*/AllowServerChanges
        // and the Start/Stop/Restart command CanExecute reflect that server immediately, with no event.
        ServerStatus = _currentServer.Status;

        Details.SetServer(_currentServer);
        Logs.SetServerLog(_serverManager.GetServerLog(profileName));
    }

    // ===== StartServer flow (options build + validation) =====

    public async Task StartServerAsync(bool isManual)
    {
        void Error(string message)
        {
            _logger.Warning("Cannot start server for profile '{profile}': {message}", CurrentProfile?.ProfileName, message);
            if (isManual) ErrorReported?.Invoke(message);
        }

        // A selected cloud world must be imported into the local save folder before it can be hosted; the
        // suffix never reaches options/prefs/validation.
        if (Form.IsSelectedWorldCloud)
        {
            var cloudName = ServerFormViewModel.StripCloudSuffix(Form.ExistingWorld)!;
            var choice = CloudImportPrompt is not null ? await CloudImportPrompt(cloudName) : CloudImportChoice.Cancel;
            if (choice == CloudImportChoice.Cancel) return;

            try
            {
                var cloudSaveFolder = BuildOptions().GetValidatedSaveDataFolder();
                _cloudProvider.ImportCloudWorld(cloudName, cloudSaveFolder, move: choice == CloudImportChoice.Move);
            }
            catch (Exception ex)
            {
                Error(string.Format(Strings.Validation_CloudImportFailed, cloudName, ex.Message));
                return;
            }

            RefreshWorldList();
            Form.UseNewWorld = false;
            Form.ExistingWorld = cloudName;
        }

        var options = BuildOptions();

        try
        {
            options.Validate();
        }
        catch (Exception ex)
        {
            Error(ex.Message);
            return;
        }

        var port = options.Port;
        if (!_ipProvider.IsLocalUdpPortAvailable(port, port + 1))
        {
            Error(string.Format(Strings.Validation_PortInUse, port, port + 1));
            return;
        }

        var worldName = options.WorldName ?? string.Empty;
        var saveFolder = options.GetValidatedSaveDataFolder();
        var newWorld = Form.UseNewWorld;

        if (newWorld)
        {
            if (string.IsNullOrWhiteSpace(worldName))
            {
                Error(Strings.Validation_WorldNameRequired);
                return;
            }
            if (worldName.Length < 5 || worldName.Length > 20)
            {
                Error(Strings.Validation_WorldNameLength);
                return;
            }
            if (!saveFolder.IsWorldNameAvailable(worldName))
            {
                Error(string.Format(Strings.Validation_WorldNameTaken, worldName));
                Form.UseNewWorld = false;
                Form.ExistingWorld = worldName;
                return;
            }
        }
        else if (saveFolder.IsWorldNameAvailable(worldName))
        {
            Error(string.Format(Strings.Validation_WorldNotFound, worldName));
            return;
        }

        // List-file safety runs BEFORE Core writes the files: adopt changes made to them since VSG's last write,
        // resolve conflicts, and guard a stray permitted-list file. It may change the form's roles, so rebuild the
        // options afterwards so both the launch and save-on-start reflect the merged config.
        // Asked before the list-file safety step, which may move files: a Cancel here must leave nothing changed.
        if (!newWorld && !await ConfirmWorldSettingsChangesAsync(options, saveFolder, isManual)) return;

        if (!await ConfirmSharedSaveFolderAsync(options, isManual)) return;

        if (!await ResolveListSafetyBeforeStartAsync(options, isManual)) return;
        options = BuildOptions();

        _logger.Information("Starting {mode} server for profile '{profile}' on port {port} (world: {world})",
            isManual ? "manual" : "auto-start", CurrentProfile?.ProfileName, port, worldName);

        try
        {
            StartAction(options);
        }
        catch (Exception ex)
        {
            _logger.Error("Failed to start server for profile '{profile}': {message}", CurrentProfile?.ProfileName, ex.Message);
            Error(ex.Message);
            return;
        }

        // Remember a just-started new world so we can reselect it as "existing" once it comes up.
        _startedNewWorld = newWorld ? worldName : null;

        if (_userPrefs.LoadPreferences().SaveProfileOnStart)
            _serverPrefs.SavePreferences(BuildPreferences());
    }

    /// <summary>
    /// Valheim reads one set of player lists per save folder. Starting this server would replace the lists of another
    /// server already running from the same folder, so when their roles differ a manual start asks first (false = the
    /// user cancelled). Auto-start only logs it, like the other start-time conflicts.
    /// </summary>
    private async Task<bool> ConfirmSharedSaveFolderAsync(ValheimServerOptions options, bool isManual)
    {
        var folder = options.GetValidatedSaveDataFolder().FullName;
        var entries = PlayerAccessListRules.EntriesFor(options.PlayerRoles, options.UsePermittedList);

        foreach (var name in _serverPrefs.LoadPreferences().Select(p => p.ProfileName).ToList())
        {
            if (!_serverManager.TryGet(name, out var other) || ReferenceEquals(other, _currentServer)) continue;
            if (other.IsAnyStatus(ServerStatus.Stopped) || !IsSameFolder(folder, other.Options.GetValidatedSaveDataFolder().FullName)) continue;
            if (entries.SetEquals(PlayerAccessListRules.EntriesFor(other.Options.PlayerRoles, other.Options.UsePermittedList))) continue;

            _logger.Warning("Starting '{profile}' replaces the player lists of running server '{other}': both use {folder}",
                CurrentProfile?.ProfileName, name, folder);
            if (!isManual || SharedSaveFolderPrompt is null) continue;

            if (!await SharedSaveFolderPrompt(string.Format(Strings.Prompt_SharedSaveFolder_Message, name)))
            {
                _logger.Information("Server start cancelled at the shared save folder prompt.");
                return false;
            }
        }

        return true;
    }

    private static bool IsSameFolder(string a, string b) => string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>
    /// The server is launched to make the world's stored modifiers and keys match World Preferences. When that would
    /// change or remove a setting the world already has (for example one chosen in the game), a manual start asks
    /// first; Cancel aborts the start. Once a start has been saved the world matches, so the next start does not ask.
    /// Auto-start applies the change without asking, like the list files. Stored keys VSG does not own are carried
    /// over, so they are never asked about. An unreadable save never blocks the start (and is left as it is).
    /// </summary>
    private async Task<bool> ConfirmWorldSettingsChangesAsync(ValheimServerOptions options, DirectoryInfo saveFolder, bool isManual)
    {
        var worldName = options.WorldName ?? string.Empty;
        IReadOnlyList<string>? storedKeys;
        try
        {
            // Null: the launch will leave the stored settings as they are, so nothing changes.
            storedKeys = WorldMetadataReader.ReadStoredWorldKeys(saveFolder, worldName);
            if (storedKeys is null) return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            _logger.Warning(e, "Could not read the stored settings of world {world}: {message}", worldName, e.Message);
            return true;
        }

        var changes = new WorldGenSettings(options.WorldModifiers, options.WorldKeys).ChangesFrom(storedKeys);
        if (changes.Count == 0) return true;

        foreach (var change in changes)
            _logger.Information("Starting world {world} changes a stored setting: {change}", worldName, change);

        if (!isManual || WorldSettingsChangePrompt is null) return true;

        var lines = string.Join(Environment.NewLine, changes.Select(WorldGenDisplay.ChangeText));
        if (await WorldSettingsChangePrompt(string.Format(Strings.Prompt_WorldSettingsChange_Message, worldName, lines))) return true;

        _logger.Information("Server start cancelled at the world settings prompt.");
        return false;
    }

    /// <summary>Builds the server launch options from the form, the profile and the app-wide preferences.</summary>
    public ValheimServerOptions BuildOptions()
    {
        var userPrefs = _userPrefs.LoadPreferences();
        var serverPrefs = BuildPreferences();

        var options = new ValheimServerOptions
        {
            Name = serverPrefs.Name,
            Password = serverPrefs.Password,
            PasswordValidation = userPrefs.EnablePasswordValidation,
            WorldName = serverPrefs.WorldName,
            Public = serverPrefs.Public,
            Port = serverPrefs.Port,
            Crossplay = serverPrefs.Crossplay,
            SaveInterval = serverPrefs.SaveInterval,
            Backups = serverPrefs.BackupCount,
            BackupShort = serverPrefs.BackupIntervalShort,
            BackupLong = serverPrefs.BackupIntervalLong,
            AdditionalArgs = serverPrefs.AdditionalArgs,
            EnvironmentVariables = serverPrefs.EnvironmentVariables,
            // Directories: the profile's override (set in the Set Directories dialog), else the app-wide path.
            ServerExePath = OverrideOr(serverPrefs.ServerExePath, userPrefs.ServerExePath),
            SaveDataFolderPath = OverrideOr(serverPrefs.SaveDataFolderPath, userPrefs.SaveDataFolderPath),
            BepInExPreloaderPath = OverrideOr(serverPrefs.BepInExPreloaderPath, userPrefs.BepInExPreloaderPath),
            DoorstopLibraryPath = OverrideOr(serverPrefs.DoorstopLibraryPath, userPrefs.DoorstopLibraryPath),
            LogToFile = serverPrefs.WriteServerLogsToFile,
            // Lines land in the profile's server-owned buffer regardless of which window started the server.
            LogMessageHandler = _serverManager.GetLogAppender(
                CurrentProfile?.ProfileName ?? CoreConstants.DefaultServerProfileName),
            // Access-list inputs: the mode flag, the profile's role overrides, and the global defaults they layer
            // over. Core resolves and writes these to the three gating files.
            UsePermittedList = serverPrefs.UsePermittedList,
            RoleOverrides = new Dictionary<string, PlayerRoleEntry>(serverPrefs.PlayerRoles),
            RoleDefaults = new Dictionary<string, PlayerDefaultEntry>(userPrefs.PlayerDefaults),
        };

        var worldName = serverPrefs.WorldName;
        if (!string.IsNullOrWhiteSpace(worldName))
        {
            var worldPrefs = _worldPrefs.LoadPreferences(worldName);
            if (worldPrefs is not null)
            {
                options.WorldModifiers = worldPrefs.Modifiers;
                options.WorldKeys = worldPrefs.Keys;
            }
        }

        return options;
    }

    private static string OverrideOr(string? profileValue, string appValue)
        => !string.IsNullOrWhiteSpace(profileValue) ? profileValue : appValue;

    private IReadOnlyDictionary<string, PlayerDefaultEntry> LoadPlayerDefaults()
        => _userPrefs.LoadPreferences().PlayerDefaults;

    // ===== Player-list import / startup conflict detection =====

    // The list files are taken over wholesale only while no roles are configured at all (neither here nor as global
    // defaults) and VSG has never written them. Once it has, they hold what VSG generated, possibly for another profile
    // or before the last role was removed, and importing that would bring removed roles back.
    private bool ShouldAdoptListFiles(string? savedir)
        => savedir is not null && Form.PlayerRoles.Count == 0 && LoadPlayerDefaults().Count == 0 && !_import.HasBaseline(savedir);

    // Reuses the save-folder resolution BuildOptions performs (profile SaveDataFolderPath ?? user default).
    // Returns null when no folder is configured/available yet.
    private string? ResolveSaveDataFolder()
    {
        try
        {
            return BuildOptions().GetValidatedSaveDataFolder().FullName;
        }
        catch
        {
            return null;
        }
    }

    private async Task ShowMessageAsync(string title, string body)
    {
        if (MessagePrompt is not null) await MessagePrompt(title, body);
    }

    /// <summary>
    /// Imports the on-disk list files into the profile's roles wholesale (ad-hoc button, first-launch, and the
    /// start-time "no roles yet" adoption). <paramref name="interactive"/> drives the modals: an interactive run
    /// confirms and reports via dialogs; a silent run assumes Continue and only logs (no modals, no error box).
    /// </summary>
    public async Task RunImportAsync(bool interactive = true)
    {
        var savedir = ResolveSaveDataFolder();
        if (savedir is null)
        {
            _logger.Warning("Player-list import skipped for profile '{profile}': no save folder configured.", CurrentProfile?.ProfileName);
            if (interactive) await ShowMessageAsync(Strings.Import_Title, Strings.Import_NoFiles);
            return;
        }

        // Always log which files were examined, so a "no files"/failure result is traceable.
        var dir = new DirectoryInfo(savedir);
        _logger.Information("Player-list import: checking {admin}, {banned}, {permitted}.",
            dir.GetAdminListFile().FullName, dir.GetBannedListFile().FullName, dir.GetPermittedListFile().FullName);

        ImportPlan plan;
        try
        {
            plan = _import.BuildImport(savedir, Form.PlayerRoles, Form.UsePermittedList, LoadPlayerDefaults());
        }
        catch (Exception ex)
        {
            _logger.Error("Player-list import failed: {message}", ex.Message);
            if (interactive) await ShowMessageAsync(Strings.Import_Title, Strings.Import_Failed);
            return;
        }

        foreach (var entry in plan.Unrecognized)
            _logger.Warning("Player-list import: skipped unrecognized entry {entry} (it stays in the file).", entry);

        if (!plan.AnyFilesPresent)
        {
            _logger.Information("Player-list import: no list files present in {folder}.", savedir);
            if (interactive) await ShowMessageAsync(Strings.Import_Title, Strings.Import_NoFiles);
            return;
        }

        if (plan.UpdateCount == 0)
        {
            _logger.Information("Player-list import: files already match the profile; no role changes.");
            if (interactive) await ShowMessageAsync(Strings.Import_Title, Strings.Import_NoRoles);
            return;
        }

        if (interactive)
        {
            var proceed = ImportConfirmPrompt is not null
                && await ImportConfirmPrompt(string.Format(Strings.Import_Confirm, plan.UpdateCount));
            if (!proceed)
            {
                _logger.Information("Player-list import cancelled by user.");
                return;
            }
        }

        Form.ApplyImport(plan.Roles, plan.UsePermittedList);
        _logger.Information("Player-list import applied: {count} role change(s), usePermittedList={mode}.",
            plan.UpdateCount, plan.UsePermittedList);

        // A silent import happens once: from the next start on, the files hold what VSG wrote. Left unsaved, the roles
        // would be gone when the profile is next loaded.
        if (!interactive && CurrentProfile is { } profile && _serverPrefs.LoadPreferences(profile.ProfileName) is { } saved)
        {
            Form.ApplyRolesTo(saved);
            _serverPrefs.SavePreferences(saved);
        }

        if (interactive) await ShowMessageAsync(Strings.Import_Title, string.Format(Strings.Import_Updated, plan.UpdateCount));
    }

    /// <summary>
    /// Reconciles the on-disk list files with the profile before Core writes them at start. Returns false to abort
    /// the start. Three steps: (1) back up a stray non-empty permittedlist.txt in open mode (abort if it can't be
    /// moved); (2) adopt the files wholesale when no roles exist yet and VSG has never written them, else adopt what
    /// changed in them since VSG's last write; (3) when a changed entry disagrees with the profile, or a profile
    /// without any roles would clear the files, let the user keep the profile (Core backs the file up before
    /// overwriting it), keep the files' roles, or cancel. Non-interactive (auto-start or an unwired prompt) keeps the
    /// profile.
    /// </summary>
    private async Task<bool> ResolveListSafetyBeforeStartAsync(ValheimServerOptions options, bool isManual)
    {
        var dir = options.GetValidatedSaveDataFolder();
        var savedir = dir.FullName;

        // (1) Open mode, but a permitted list set up outside VSG would silently gate everyone out — move it aside.
        // Entries VSG wrote itself need no move: the rewrite at start clears them.
        if (!options.UsePermittedList && _import.HasUnmanagedEntries(savedir, PlayerAccessList.Permitted))
        {
            var permittedFile = dir.GetPermittedListFile();
            var backup = ValheimPathExtensions.BackupListFile(permittedFile);
            if (backup is null)
            {
                _logger.Error("Cannot start: permitted list file {file} is present in open mode and could not be moved.", permittedFile.FullName);
                await ShowMessageAsync(Strings.Import_PermittedFileError_Title, string.Format(Strings.Import_PermittedFileError_Message, permittedFile.FullName));
                return false;
            }
            _import.RecordListMovedAside(savedir, PlayerAccessList.Permitted);
            _logger.Warning("Open-mode start: backed up existing permitted list {src} to {dst}.", permittedFile.FullName, backup.FullName);
        }

        // (2) No roles configured at all, and the files are not VSG's → adopt whatever they say (silent).
        var defaults = LoadPlayerDefaults();
        if (ShouldAdoptListFiles(savedir))
        {
            await RunImportAsync(interactive: false);
            return true;
        }

        var hadNoRoles = Form.PlayerRoles.Count == 0 && defaults.Count == 0;
        ReconcileResult report;
        try
        {
            report = _import.Reconcile(savedir, Form.PlayerRoles, defaults, externalWins: false);
        }
        catch (Exception ex)
        {
            _logger.Error("Cannot start: reading the player list files failed: {message}", ex.Message);
            return false;
        }

        foreach (var line in report.LogLines) _logger.Information("{line}", line);
        if (report.Changed) Form.ApplyImport(report.Overrides, Form.UsePermittedList);

        if (hadNoRoles && !await ConfirmClearingListsAsync(savedir, defaults, isManual)) return false;

        if (report.Conflicts.Count == 0) return true;

        switch (await ChooseRolesAsync(report.Conflicts.Count, isManual))
        {
            case RoleConflictChoice.Cancel:
                _logger.Information("Server start cancelled at the role-conflict prompt.");
                return false;

            case RoleConflictChoice.UseRolesFromFile:
                var fromFiles = _import.Reconcile(savedir, Form.PlayerRoles, defaults, externalWins: true);
                foreach (var line in fromFiles.LogLines) _logger.Information("{line}", line);
                Form.ApplyImport(fromFiles.Overrides, Form.UsePermittedList);
                _logger.Information("Role conflict resolved: adopted the list files' roles into the profile.");
                return true;

            default: // UseServerProfile — Core backs up each file before dropping entries VSG didn't write.
                _logger.Information("Role conflict resolved: keeping the profile's roles (conflicting files are backed up).");
                return true;
        }
    }

    // A profile without any roles may have had its last one removed on purpose, or may be new, or replace one that was
    // lost, while VSG's earlier entries are still in the files. Only the user can tell, and the files may be the only
    // copy of those roles, so ask, and back them up if they are to go. False = the user cancelled.
    private async Task<bool> ConfirmClearingListsAsync(
        string savedir, IReadOnlyDictionary<string, PlayerDefaultEntry> defaults, bool isManual)
    {
        var inFiles = _import.BuildImport(savedir, Form.PlayerRoles, Form.UsePermittedList, defaults).Roles;
        var dropped = inFiles.Keys.Count(key => !Form.PlayerRoles.ContainsKey(key));
        if (dropped == 0) return true;

        switch (await ChooseRolesAsync(dropped, isManual))
        {
            case RoleConflictChoice.Cancel:
                _logger.Information("Server start cancelled at the role-conflict prompt.");
                return false;

            case RoleConflictChoice.UseRolesFromFile:
                await RunImportAsync(interactive: false);
                return true;

            default:
                _import.DisownEntries(savedir);
                _logger.Warning("The profile has no player roles; {count} role(s) in the list files will be backed up and cleared.", dropped);
                return true;
        }
    }

    private async Task<RoleConflictChoice> ChooseRolesAsync(int playerCount, bool isManual)
        => isManual && ConflictPrompt is not null
            ? await ConflictPrompt(string.Format(Strings.Import_RoleConflict_Message, playerCount))
            : RoleConflictChoice.UseServerProfile; // non-interactive / unwired: the profile wins

    /// <summary>The form merged onto the current profile's saved prefs (or new prefs if it has none).</summary>
    public ServerPreferences BuildPreferences()
    {
        var profileName = CurrentProfile?.ProfileName ?? CoreConstants.DefaultServerProfileName;
        var prefs = _serverPrefs.LoadPreferences(profileName) ?? new ServerPreferences { ProfileName = profileName };
        return Form.ToPreferences(prefs);
    }

    private void RefreshWorldList()
    {
        // Preserve the current selection across the rebuild (a manual Refresh must not blank the picker).
        var previous = Form.ExistingWorld;

        List<string> local;
        try
        {
            local = BuildOptions().GetValidatedSaveDataFolder().GetWorldNames();
        }
        catch
        {
            // Save folder not configured/available yet — nothing to list. App-driven, so not a user edit.
            Form.RunClean(() =>
            {
                Form.Worlds.Clear();
                Form.ExistingWorld = null;
            });
            return;
        }

        // Also surface Steam Cloud worlds so they can be imported and hosted; local wins on a name clash.
        var cloud = _cloudProvider.GetCloudWorldNames()
            .Where(n => !local.Contains(n, StringComparer.OrdinalIgnoreCase))
            .Select(n => n + AppConstants.CloudWorldSuffix);

        // App-driven list maintenance must not trip the form's dirty flag — only direct user edits do.
        Form.RunClean(() =>
        {
            Form.Worlds.Clear();
            foreach (var world in local.Concat(cloud))
                Form.Worlds.Add(world);

            // Re-select the prior world if it survived the refresh; otherwise fall back to the first one so
            // the dropdown never lands on an empty selection while worlds exist.
            Form.ExistingWorld = previous is not null && Form.Worlds.Contains(previous)
                ? previous
                : Form.Worlds.FirstOrDefault();
        });
    }

    private void SelectWorld(string? worldName) => Form.RunClean(() =>
    {
        if (string.IsNullOrWhiteSpace(worldName))
        {
            Form.UseNewWorld = false;
            Form.ExistingWorld = Form.Worlds.FirstOrDefault();
            return;
        }

        var match = Form.Worlds.FirstOrDefault(w =>
            string.Equals(ServerFormViewModel.StripCloudSuffix(w), worldName, StringComparison.OrdinalIgnoreCase));

        if (match is not null)
        {
            Form.UseNewWorld = false;
            Form.ExistingWorld = match;
        }
        else
        {
            Form.UseNewWorld = true;
            Form.NewWorldName = worldName;
        }
    });

    // Live-apply carve-out: while the server is NOT stopped, a player-role/mode edit is committed immediately
    // (the running server re-reads the list files within seconds) instead of waiting for Save. While stopped,
    // role edits stay in the ordinary dirty/Save flow (Form.IsDirty → Save / save-on-start → generate at Start).
    private void OnPlayerRolesEdited(object? sender, EventArgs e)
    {
        if (ServerStatus == ServerStatus.Stopped) return;

        // Persist ONLY the roles + flag onto the on-disk profile, so any unsaved (stopped-only) field edits
        // stay pending rather than being silently committed by a role change.
        var profileName = CurrentProfile?.ProfileName ?? CoreConstants.DefaultServerProfileName;
        var prefs = _serverPrefs.LoadPreferences(profileName) ?? new ServerPreferences { ProfileName = profileName };
        Form.ApplyRolesTo(prefs);
        _serverPrefs.SavePreferences(prefs);

        // Regenerate the running server's list files now (reusing the start-time generation path), and keep
        // its live options in step so a later restart preserves the change.
        try
        {
            _currentServer?.ApplyPlayerRoles(
                new Dictionary<string, PlayerRoleEntry>(prefs.PlayerRoles),
                new Dictionary<string, PlayerDefaultEntry>(LoadPlayerDefaults()),
                prefs.UsePermittedList);
        }
        catch (Exception ex)
        {
            _logger.Error("Player role saved, but regenerating the running server's access lists failed: {message}", ex.Message);
        }
    }

    // ===== Core event handlers (marshalled + guarded) =====

    private void HandleServerStatusChanged(object? sender, ServerStatus status)
        => RunOnUi(() => ServerStatus = status);

    // A just-started new world now exists; switch the picker back to Existing and select it.
    partial void OnServerStatusChanged(ServerStatus value)
    {
        if (value == ServerStatus.Running && _startedNewWorld is not null)
        {
            RefreshWorldList();
            SelectWorld(_startedNewWorld);
            _startedNewWorld = null;
        }
    }

    private void OnUpdateCheckStarted(object? sender, EventArgs e)
        => RunOnUi(() =>
        {
            UpdateStatusText = Strings.Update_Checking;
            UpdateStatus = UpdateCheckStatus.Checking;
            UpdateLinkTarget = null;
        });

    private void OnUpdateCheckFinished(object? sender, SoftwareUpdateEventArgs e)
        => RunOnUi(() =>
        {
            ApplyUpdateResult(e);
            if (e.IsManualCheck) _ = PromptManualUpdateResultAsync(e);
        });

    // A manual "Check for Updates" reports its result in a dialog, offering to open the release page when the check
    // returned one; otherwise (no release qualifies, or the check failed) it just reports.
    private async Task PromptManualUpdateResultAsync(SoftwareUpdateEventArgs e)
    {
        var message = BuildManualUpdateMessage(e);
        if (e.ReleaseUrl is not { } url)
        {
            await ShowMessageAsync(Strings.Prompt_CheckForUpdates_Title, message);
            return;
        }

        if (UpdateResultPrompt is not null && await UpdateResultPrompt(string.Format(Strings.Update_ManualPrompt, message)))
            _shell.OpenWebAddress(url);
    }

    private static string BuildManualUpdateMessage(SoftwareUpdateEventArgs e)
    {
        if (!e.IsSuccessful)
            return string.Format(Strings.Update_ManualFailed, e.Exception?.GetPrimaryException().Message);

        return AssemblyHelper.CompareVersion(e.LatestVersion!) switch
        {
            > 0 => Strings.Update_ManualAvailable,
            0 => Strings.Update_ManualUpToDate,
            -1 => string.Format(Strings.Update_ManualPreRelease, e.LatestVersion),
            _ => string.Format(Strings.Update_ManualUnparsable, e.LatestVersion),
        };
    }

    /// <summary>Startup check: the validation error if the configured server exe is missing, else null.</summary>
    public string? GetMissingServerExeError()
    {
        try
        {
            BuildOptions().GetValidatedServerExe();
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    // Show the compared version in the status text, and distinguish
    // update-available / up-to-date / pre-release / parse-failure (CompareVersion returns 1 / 0 / -1 / -2).
    private void ApplyUpdateResult(SoftwareUpdateEventArgs e)
    {
        if (!e.IsSuccessful)
        {
            UpdateStatusText = Strings.Update_StatusFailed;
            UpdateStatus = UpdateCheckStatus.Error;
            UpdateLinkTarget = null;
            return;
        }

        switch (AssemblyHelper.CompareVersion(e.LatestVersion!))
        {
            case > 0:
                UpdateStatusText = string.Format(Strings.Update_StatusAvailable, e.LatestVersion);
                UpdateStatus = UpdateCheckStatus.Available;
                UpdateLinkTarget = e.ReleaseUrl;
                break;
            case 0:
                UpdateStatusText = string.Format(Strings.Update_StatusUpToDate, e.LatestVersion);
                UpdateStatus = UpdateCheckStatus.UpToDate;
                UpdateLinkTarget = null;
                break;
            case -1:
                UpdateStatusText = string.Format(Strings.Update_StatusPreRelease, AssemblyHelper.GetApplicationVersion());
                UpdateStatus = UpdateCheckStatus.PreRelease;
                UpdateLinkTarget = null;
                break;
            default:
                UpdateStatusText = string.Format(Strings.Update_StatusUnparsable, e.LatestVersion);
                UpdateStatus = UpdateCheckStatus.Error;
                UpdateLinkTarget = e.ReleaseUrl;
                break;
        }
    }

    private void OnServerPreferencesSaved(object? sender, List<ServerPreferences> profiles)
        => RunOnUi(RefreshProfiles);

    // Global player defaults changed (Manage Players Save): re-resolve every RUNNING server's roles from its own
    // roles + the new defaults and regenerate its list files — but only when the resolved assignments actually
    // differ from what it runs with, so unrelated user-preference saves (e.g. LastActiveProfile) are no-ops and
    // a second window reacting to the same save finds nothing left to do.
    // Changes made to a running server's list files during play win (they are newer than the profile), so the
    // roles the server adopted become the profile's roles: saved to that profile, and shown if it is this window's.
    private void OnPlayerRolesAdopted(object? sender, PlayerRolesAdoptedEventArgs e) => RunOnUi(() =>
    {
        var prefs = _serverPrefs.LoadPreferences(e.ProfileName) ?? new ServerPreferences { ProfileName = e.ProfileName };
        prefs.PlayerRoles.Clear();
        foreach (var (key, entry) in e.Result.Overrides) prefs.PlayerRoles[key] = entry;
        _serverPrefs.SavePreferences(prefs);

        if (string.Equals(CurrentProfile?.ProfileName, e.ProfileName, StringComparison.OrdinalIgnoreCase))
            Form.ReplaceRoles(e.Result.Overrides);

        _logger.Information("Saved {count} player role change(s) made in the list files during play to profile '{profile}'.",
            e.Result.LogLines.Count, e.ProfileName);
    });

    private void OnUserPreferencesSaved(object? sender, UserPreferences userPrefs)
        => RunOnUi(() => ApplyDefaultsToRunningServers(userPrefs));

    private void ApplyDefaultsToRunningServers(UserPreferences userPrefs)
    {
        foreach (var profile in _serverPrefs.LoadPreferences().ToList())
        {
            if (!_serverManager.TryGet(profile.ProfileName, out var server)) continue;
            if (server.Status == ServerStatus.Stopped) continue;

            // The roles it is running with, not the saved profile's: the server may have been started with unsaved ones.
            var overrides = server.Options.RoleOverrides;
            var assignments = PlayerRoleResolver.BuildAssignments(overrides, userPrefs.PlayerDefaults);
            if (assignments.SequenceEqual(server.Options.PlayerRoles)) continue;

            try
            {
                server.ApplyPlayerRoles(
                    new Dictionary<string, PlayerRoleEntry>(overrides),
                    new Dictionary<string, PlayerDefaultEntry>(userPrefs.PlayerDefaults),
                    server.Options.UsePermittedList);
            }
            catch (Exception ex)
            {
                _logger.Error("Player defaults saved, but regenerating access lists for profile '{profile}' failed: {message}",
                    profile.ProfileName, ex.Message);
            }
        }
    }

    private void RefreshProfiles()
    {
        var names = _serverPrefs.LoadPreferences()
            .Select(p => p.ProfileName)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Reconcile in place rather than Clear()+Add(). A profile switch saves LastActiveProfile, which
        // chains UserPrefs-saved → ServerPrefs.PreferencesSaved → here; a Clear() would momentarily drop the
        // menu-bar dropdown's selected item out of the collection, blanking the ComboBox on every switch even
        // though the name set is unchanged. So only remove names that are gone and insert genuinely new ones.
        for (var i = Profiles.Count - 1; i >= 0; i--)
            if (!names.Contains(Profiles[i], StringComparer.OrdinalIgnoreCase))
                Profiles.RemoveAt(i);

        foreach (var name in names)
        {
            if (Profiles.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
            var index = 0;
            while (index < Profiles.Count && StringComparer.OrdinalIgnoreCase.Compare(Profiles[index], name) < 0)
                index++;
            Profiles.Insert(index, name);
        }

        OnPropertyChanged(nameof(HasProfiles));
        OnPropertyChanged(nameof(CanRemoveProfile));

        // This window's profile was removed (from this window or another): move to the fallback profile. The
        // removed profile has nothing left to save, so there is no unsaved-changes prompt.
        if (CurrentProfile is { } current
            && !names.Contains(current.ProfileName, StringComparer.OrdinalIgnoreCase)
            && FallbackProfileName(names) is { } fallback
            && _serverPrefs.LoadPreferences(fallback) is { } fallbackPrefs)
        {
            _logger.Information("Profile '{removed}' was removed; switching to '{fallback}'", current.ProfileName, fallback);
            LoadProfile(fallbackPrefs);
        }
    }

    /// <summary>The profile a window moves to when its own is removed: Default if it exists, else the first.</summary>
    internal static string? FallbackProfileName(IReadOnlyList<string> sortedNames)
        => sortedNames.FirstOrDefault(n => string.Equals(n, CoreConstants.DefaultServerProfileName, StringComparison.OrdinalIgnoreCase))
           ?? sortedNames.FirstOrDefault();

    protected override void DisposeCore()
    {
        // Unsubscribe from the currently-targeted server, but do NOT dispose it — servers are owned by the
        // IServerManager and outlive this window (a missed -= would leak the whole view-model).
        if (_currentServer is not null)
            _currentServer.StatusChanged -= HandleServerStatusChanged;
        Form.PlayerRolesEdited -= OnPlayerRolesEdited;
        _updateProvider.UpdateCheckStarted -= OnUpdateCheckStarted;
        _updateProvider.UpdateCheckFinished -= OnUpdateCheckFinished;
        _serverPrefs.PreferencesSaved -= OnServerPreferencesSaved;
        _userPrefs.PreferencesSaved -= OnUserPreferencesSaved;
        _serverManager.PlayerRolesAdopted -= OnPlayerRolesAdopted;
        Details.Dispose();
        Players.Dispose();
        Logs.Dispose();
    }
}
