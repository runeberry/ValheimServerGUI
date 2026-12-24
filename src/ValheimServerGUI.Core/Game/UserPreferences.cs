using System.Collections.Generic;
using System.Linq;

namespace ValheimServerGUI.Game
{
    public class UserPreferences
    {
        public static UserPreferences GetDefault() => new();

        /// <summary>
        /// True for the stand-in defaults used while the preferences file exists but cannot be read. They must never be
        /// saved: that would replace the user's real profiles with nothing.
        /// </summary>
        internal bool IsStandIn { get; init; }

        // Default paths are OS-specific: UserPreferencesProvider fills these from IValheimPathResolver
        // when a loaded value is blank (see ApplyPathDefaults).
        public string ServerExePath { get; set; } = string.Empty;

        public string SaveDataFolderPath { get; set; } = string.Empty;

        public string BepInExPreloaderPath { get; set; } = string.Empty;

        public string DoorstopLibraryPath { get; set; } = string.Empty;

        public bool CheckForUpdates { get; set; } = true;

        public bool StartMinimized { get; set; }

        public bool SaveProfileOnStart { get; set; } = true;

        public bool WriteApplicationLogsToFile { get; set; } = true;

        public bool EnablePasswordValidation { get; set; } = true;

        /// <summary>
        /// Profile name last loaded/saved in a window. Preferred by the startup profile selection over the
        /// most-recently-saved fallback, so relaunch reopens where the user left off.
        /// </summary>
        public string? LastActiveProfile { get; set; }

        /// <summary>UI theme. Defaults to following the OS.</summary>
        public AppTheme Theme { get; set; } = AppTheme.System;

        public List<ServerPreferences> Servers { get; set; } = new();

        public List<WorldPreferences> Worlds { get; set; } = new();

        /// <summary>
        /// App-global player default roles (set in Manage Players), keyed by <see cref="PlayerInfo.Key"/>. Each
        /// entry's role applies on every server unless the profile overrides it (see
        /// <see cref="PlayerRoleResolver"/>). A player without a default has no entry.
        /// </summary>
        public Dictionary<string, PlayerDefaultEntry> PlayerDefaults { get; set; } = new();

        public static UserPreferences FromFile(UserPreferencesFile? file)
        {
            var prefs = new UserPreferences();

            if (file == null) return prefs;

            prefs.ServerExePath = file.ServerExePath ?? prefs.ServerExePath;
            prefs.SaveDataFolderPath = file.SaveDataFolderPath ?? prefs.SaveDataFolderPath;
            prefs.BepInExPreloaderPath = file.BepInExPreloaderPath ?? prefs.BepInExPreloaderPath;
            prefs.DoorstopLibraryPath = file.DoorstopLibraryPath ?? prefs.DoorstopLibraryPath;
            prefs.CheckForUpdates = file.CheckForUpdates ?? prefs.CheckForUpdates;
            prefs.StartMinimized = file.StartMinimized ?? prefs.StartMinimized;
            prefs.SaveProfileOnStart = file.SaveProfileOnStart ?? prefs.SaveProfileOnStart;
            prefs.WriteApplicationLogsToFile = file.WriteApplicationLogsToFile ?? prefs.WriteApplicationLogsToFile;
            prefs.EnablePasswordValidation = file.EnablePasswordValidation ?? prefs.EnablePasswordValidation;
            prefs.LastActiveProfile = file.LastActiveProfile ?? prefs.LastActiveProfile;
            prefs.Theme = file.Theme ?? prefs.Theme;

            if (file.Servers != null)
            {
                prefs.Servers = file.Servers
                    .Where(f => f != null)
                    .Select(f => ServerPreferences.FromFile(f))
                    .DistinctBy(f => f.ProfileName)
                    .ToList();
            }

            if (file.Worlds != null)
            {
                prefs.Worlds = file.Worlds
                    .Where(f => f != null)
                    .Select(f => WorldPreferences.FromFile(f))
                    .DistinctBy(f => f.WorldName)
                    .ToList();
            }

            if (file.PlayerDefaults != null)
            {
                foreach (var (key, entry) in file.PlayerDefaults)
                {
                    // Unknown tokens (e.g. from a newer version) drop the entry rather than guess; None means
                    // "no default", which is represented by the absence of an entry.
                    if (string.IsNullOrWhiteSpace(key) || entry == null) continue;
                    if (!PlayerRoleTokens.TryParse(entry.DefaultRole, out var role) || role == PlayerRole.None) continue;
                    prefs.PlayerDefaults[key] = new PlayerDefaultEntry(role, entry.PlatformRaw);
                }
            }

            return prefs;
        }

        public UserPreferencesFile ToFile()
        {
            var file = new UserPreferencesFile
            {
                ServerExePath = ServerExePath,
                SaveDataFolderPath = SaveDataFolderPath,
                BepInExPreloaderPath = BepInExPreloaderPath,
                DoorstopLibraryPath = DoorstopLibraryPath,
                CheckForUpdates = CheckForUpdates,
                StartMinimized = StartMinimized,
                SaveProfileOnStart = SaveProfileOnStart,
                WriteApplicationLogsToFile = WriteApplicationLogsToFile,
                EnablePasswordValidation = EnablePasswordValidation,
                LastActiveProfile = LastActiveProfile,
                Theme = Theme,
                Servers = new(),
                Worlds = new(),
            };

            if (Servers != null)
            {
                var servers = Servers
                    .Select(p => p.ToFile())
                    .Where(p => !string.IsNullOrWhiteSpace(p.ProfileName)) // Remove profiles with no name
                    .DistinctBy(p => p.ProfileName); // Remove duplicate entries by profile name

                file.Servers.AddRange(servers);
            }

            if (Worlds != null)
            {
                var worlds = Worlds
                    .Select(p => p.ToFile())
                    .Where(p => !string.IsNullOrWhiteSpace(p.WorldName)) // Remove world settings with no name
                    .DistinctBy(p => p.WorldName); // Remove duplicate entries by world name

                file.Worlds.AddRange(worlds);
            }

            // Written only when there are defaults, so files that never used the feature stay byte-identical.
            var defaults = PlayerDefaults?.Where(kvp => kvp.Value.DefaultRole != PlayerRole.None).ToList();
            if (defaults is { Count: > 0 })
            {
                file.PlayerDefaults = defaults.ToDictionary(
                    kvp => kvp.Key,
                    kvp => new PlayerDefaultFileEntry
                    {
                        DefaultRole = PlayerRoleTokens.ToToken(kvp.Value.DefaultRole),
                        PlatformRaw = kvp.Value.PlatformRaw,
                    });
            }

            return file;
        }
    }
}
