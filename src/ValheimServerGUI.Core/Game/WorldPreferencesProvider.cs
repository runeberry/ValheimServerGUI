using Serilog;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ValheimServerGUI.Game
{
    public interface IWorldPreferencesProvider
    {
        event EventHandler<List<WorldPreferences>> PreferencesSaved;

        WorldPreferences? LoadPreferences(string worldName);

        IEnumerable<WorldPreferences> LoadPreferences();

        void SavePreferences(WorldPreferences preferences);

        void RemovePreferences(string worldName);
    }

    public class WorldPreferencesProvider : IWorldPreferencesProvider
    {
        private readonly IUserPreferencesProvider UserPreferencesProvider;
        private readonly ILogger Logger;

        public WorldPreferencesProvider(IUserPreferencesProvider userPreferencesProvider, ILogger logger)
        {
            UserPreferencesProvider = userPreferencesProvider;
            Logger = logger;

            UserPreferencesProvider.PreferencesSaved += OnPreferencesSaved;
        }

        #region IWorldPreferencesProvider implementation

        public event EventHandler<List<WorldPreferences>>? PreferencesSaved;

        public WorldPreferences? LoadPreferences(string worldName)
        {
            if (string.IsNullOrWhiteSpace(worldName)) throw new ArgumentException($"{nameof(worldName)} must not be null or whitespace");

            var prefs = Named(LoadPreferences(), worldName);

            if (prefs.Count == 0)
            {
                return null;
            }
            else if (prefs.Count > 1)
            {
                Logger.Warning("Multiple configurations found for world '{worldName}'. Returning the most recently updated one.", worldName);
                return prefs.OrderByDescending(p => p.LastSaved).First();
            }

            return prefs.Single();
        }

        public IEnumerable<WorldPreferences> LoadPreferences()
        {
            return UserPreferencesProvider.LoadPreferences().Worlds;
        }

        public void SavePreferences(WorldPreferences preferences)
        {
            if (preferences == null) return;

            var userPrefs = UserPreferencesProvider.LoadPreferences();

            // Remove any existing world preferences with this name
            foreach (var existing in Named(userPrefs.Worlds, preferences.WorldName)) userPrefs.Worlds.Remove(existing);
            userPrefs.Worlds.Add(preferences);

            preferences.LastSaved = DateTime.UtcNow;

            UserPreferencesProvider.SavePreferences(userPrefs);
            Logger.Information("Saved preferences for world: {worldName}", preferences.WorldName);
        }

        public void RemovePreferences(string worldName)
        {
            if (string.IsNullOrWhiteSpace(worldName)) return;

            var userPrefs = UserPreferencesProvider.LoadPreferences();

            var matches = Named(userPrefs.Worlds, worldName);
            if (matches.Count > 0)
            {
                // Remove any existing world preferences with this name
                foreach (var match in matches) userPrefs.Worlds.Remove(match);

                UserPreferencesProvider.SavePreferences(userPrefs);
                Logger.Information("Removed preferences for world: {worldName}", worldName);
            }
        }

        #endregion

        #region Non-public methods

        // Names ignore case. An exact match still comes first, so that if a file already holds two names differing only
        // by case, saving or removing one never touches the other.
        private static List<WorldPreferences> Named(IEnumerable<WorldPreferences> all, string? name)
        {
            var matches = all.Where(p => string.Equals(p.WorldName, name, StringComparison.OrdinalIgnoreCase)).ToList();
            var exact = matches.Where(p => p.WorldName == name).ToList();
            return exact.Count > 0 ? exact : matches;
        }

        private void OnPreferencesSaved(object? sender, UserPreferences preferences)
        {
            PreferencesSaved?.Invoke(this, preferences.Worlds);
        }

        #endregion
    }
}
