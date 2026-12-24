using Serilog;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ValheimServerGUI.Tools.Data;

namespace ValheimServerGUI.Game
{
    public interface IUserPreferencesProvider
    {
        event EventHandler<UserPreferences> PreferencesSaved;

        /// <summary>
        /// The preferences file could not be read or written, or was damaged and set aside. The user has to be told,
        /// since the app otherwise carries on as if nothing happened. May be raised off the UI thread.
        /// </summary>
        event EventHandler<PreferencesProblem> ProblemOccurred;

        UserPreferences LoadPreferences();

        void SavePreferences(UserPreferences preferences);
    }

    public enum PreferencesProblemKind
    {
        /// <summary>The file was damaged; it was moved to <see cref="PreferencesProblem.Detail"/> and defaults are in use.</summary>
        Damaged,

        /// <summary>The file cannot be read (<see cref="PreferencesProblem.Detail"/> says why). Nothing is saved until the app is restarted.</summary>
        Unreadable,

        /// <summary>The file could not be written (<see cref="PreferencesProblem.Detail"/> says why).</summary>
        SaveFailed,
    }

    public sealed record PreferencesProblem(PreferencesProblemKind Kind, string FilePath, string Detail);

    public class UserPreferencesProvider : JsonFileProvider, IUserPreferencesProvider
    {
        private readonly IValheimPathResolver PathResolver;
        private readonly string UserPrefsFilePath;
        private readonly string LegacyPath;

        // Why the file could not be read, once that has happened. From then on the app runs on defaults and saves nothing:
        // a save made after the file became readable would replace the real profiles with the defaults. The file is not
        // read again either, which would mix real and default settings, and wait out the read retries every time.
        private volatile string? UnreadableReason;

        public UserPreferencesProvider(ILogger logger, IValheimPathResolver pathResolver) : base(logger)
        {
            PathResolver = pathResolver;
            UserPrefsFilePath = pathResolver.UserPrefsFilePath;
            LegacyPath = pathResolver.LegacyUserPrefsFilePath;
        }

        #region IUserPreferencesProvider implementation

        public event EventHandler<UserPreferences>? PreferencesSaved;

        public event EventHandler<PreferencesProblem>? ProblemOccurred;

        public UserPreferences LoadPreferences()
        {
            return LoadInternal();
        }

        public void SavePreferences(UserPreferences preferences)
        {
            SaveInternal(preferences);
        }

        #endregion

        #region System Events

        private void OnFileChanged(object? sender, FileSystemEventArgs e)
        {
            if (e.FullPath != UserPrefsFilePath) return;

            var prefs = LoadInternal();
            PreferencesSaved?.Invoke(this, prefs);
        }

        #endregion

        #region Non-public methods

        protected override void OnCorruptFileBackedUp(string filePath, string backupPath)
            => ReportProblem(PreferencesProblemKind.Damaged, backupPath);

        private void ReportProblem(PreferencesProblemKind kind, string detail)
            => ProblemOccurred?.Invoke(this, new PreferencesProblem(kind, UserPrefsFilePath, detail));

        private bool SaveInternal(UserPreferences preferences)
        {
            if (UnreadableReason is { } reason)
            {
                Logger.Warning("User preferences not saved: {filePath} could not be read earlier, and saving could overwrite it", UserPrefsFilePath);
                ReportProblem(PreferencesProblemKind.SaveFailed, reason);
                return false;
            }

            try
            {
                var file = preferences.ToFile();
                SaveAsync(UserPrefsFilePath, file).GetAwaiter().GetResult();
                Logger.Information("User preferences saved");
            }
            catch (Exception e)
            {
                Logger.Error(e, "Failed to save user preferences");
                ReportProblem(PreferencesProblemKind.SaveFailed, e.Message);
                return false;
            }

            PreferencesSaved?.Invoke(this, preferences);
            return true;
        }

        private UserPreferences LoadInternal()
        {
            var prefs = LoadInternalCore();
            ApplyPathDefaults(prefs);
            return prefs;
        }

        private UserPreferences LoadInternalCore()
        {
            if (UnreadableReason is not null) return new UserPreferences();

            try
            {
                if (!File.Exists(UserPrefsFilePath))
                {
                    if (TryMigrateLegacyPrefs(out var legacyPrefs))
                    {
                        return legacyPrefs!;
                    }
                    else
                    {
                        return UserPreferences.GetDefault();
                    }
                }

                var file = LoadAsync<UserPreferencesFile>(UserPrefsFilePath).GetAwaiter().GetResult();
                return UserPreferences.FromFile(file);
            }
            catch (Exception e)
            {
                // Set first: the application logger loads the preferences to configure itself.
                UnreadableReason = e.Message;
                Logger.Error(e, "Failed to load user preferences");
                ReportProblem(PreferencesProblemKind.Unreadable, e.Message);
                return new UserPreferences();
            }
        }

        /// <summary>
        /// Fill in the OS-specific default paths whenever the loaded value is blank, so a fresh install or a
        /// file missing those keys still points at sensible per-OS locations.
        /// </summary>
        private void ApplyPathDefaults(UserPreferences prefs)
        {
            if (string.IsNullOrWhiteSpace(prefs.ServerExePath)) prefs.ServerExePath = PathResolver.DefaultServerPath;
            if (string.IsNullOrWhiteSpace(prefs.SaveDataFolderPath)) prefs.SaveDataFolderPath = PathResolver.DefaultSaveDataFolder;
            if (string.IsNullOrWhiteSpace(prefs.BepInExPreloaderPath)) prefs.BepInExPreloaderPath = PathResolver.DefaultBepInExPreloaderPath;
            if (string.IsNullOrWhiteSpace(prefs.DoorstopLibraryPath)) prefs.DoorstopLibraryPath = PathResolver.DefaultDoorstopLibraryPath;
        }

        private static readonly Dictionary<string, Action<UserPreferences, string>> MigrationActions = new()
        {
            //{ "ValheimGamePath", (p, v) => p.ValheimGamePath = v },
            { "ValheimServerPath", (p, v) => p.ServerExePath = v },
            { "ServerName", (p, v) => p.Servers[0].Name = v },
            { "ServerPassword", (p, v) => p.Servers[0].Password = v },
            { "ServerWorldName", (p, v) => p.Servers[0].WorldName = v },
            { "ServerPublic", (p, v) => p.Servers[0].Public = bool.TryParse(v, out var v2) ? v2 : false },
            { "ServerPort", (p, v) => p.Servers[0].Port = int.TryParse(v, out var v2) ? v2 : CoreConstants.DefaultServerPort },
        };

        private bool TryMigrateLegacyPrefs(out UserPreferences? prefs)
        {
            if (!File.Exists(LegacyPath))
            {
                prefs = null;
                return false;
            }

            try
            {
                Logger.Information("Migrating userprefs.txt to userprefs.json...");

                prefs = new UserPreferences();

                foreach (var line in File.ReadAllLines(LegacyPath))
                {
                    var parts = line.Split("=");
                    if (parts.Length < 2) continue; // Ignore invalid lines

                    var key = parts[0].Trim();
                    var value = string.Join("=", parts.Skip(1)).Trim();

                    if (MigrationActions.TryGetValue(key, out var action))
                    {
                        if (prefs.Servers.Count == 0)
                        {
                            prefs.Servers.Add(new ServerPreferences());
                        }

                        action(prefs, value);
                    }
                }

                if (SaveInternal(prefs))
                {
                    File.Delete(LegacyPath);
                    Logger.Information("Migration OK!");
                }
                else
                {
                    Logger.Warning("Keeping userprefs.txt: the migrated preferences could not be saved.");
                }

                return true;
            }
            catch (Exception e)
            {
                Logger.Error(e, "Migration failed");
                prefs = null;
                return false;
            }
        }

        #endregion
    }
}
