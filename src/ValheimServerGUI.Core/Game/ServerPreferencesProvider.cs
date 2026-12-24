using Serilog;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ValheimServerGUI.Game
{
    public interface IServerPreferencesProvider
    {
        event EventHandler<List<ServerPreferences>> PreferencesSaved;

        ServerPreferences? LoadPreferences(string profileName);

        IEnumerable<ServerPreferences> LoadPreferences();

        void SavePreferences(ServerPreferences preferences);

        void RemovePreferences(string profileName);
    }

    public class ServerPreferencesProvider : IServerPreferencesProvider
    {
        private readonly IUserPreferencesProvider UserPreferencesProvider;
        private readonly ILogger Logger;

        public ServerPreferencesProvider(IUserPreferencesProvider userPreferencesProvider, ILogger logger)
        {
            UserPreferencesProvider = userPreferencesProvider;
            Logger = logger;

            UserPreferencesProvider.PreferencesSaved += OnPreferencesSaved;
        }

        #region IServerPreferencesProvider implementation

        public event EventHandler<List<ServerPreferences>>? PreferencesSaved;

        public ServerPreferences? LoadPreferences(string profileName)
        {
            if (string.IsNullOrWhiteSpace(profileName)) throw new ArgumentException($"{nameof(profileName)} must not be null or whitespace");

            var prefs = Named(LoadPreferences(), profileName);

            if (prefs.Count == 0)
            {
                return null;
            }
            else if (prefs.Count > 1)
            {
                Logger.Warning("Multiple configurations found for server '{profileName}'. Returning the most recently updated one.", profileName);
                return prefs.OrderByDescending(p => p.LastSaved).First();
            }

            return prefs.Single();
        }

        public IEnumerable<ServerPreferences> LoadPreferences()
        {
            return UserPreferencesProvider.LoadPreferences().Servers;
        }

        public void SavePreferences(ServerPreferences preferences)
        {
            if (preferences == null) return;

            var userPrefs = UserPreferencesProvider.LoadPreferences();

            // Remove any existing server profiles with this name
            foreach (var existing in Named(userPrefs.Servers, preferences.ProfileName)) userPrefs.Servers.Remove(existing);
            userPrefs.Servers.Add(preferences);

            preferences.LastSaved = DateTime.UtcNow;

            UserPreferencesProvider.SavePreferences(userPrefs);
            Logger.Information("Saved preferences for server profile: {profileName}", preferences.ProfileName);
        }

        public void RemovePreferences(string profileName)
        {
            if (string.IsNullOrWhiteSpace(profileName)) return;

            var userPrefs = UserPreferencesProvider.LoadPreferences();

            var matches = Named(userPrefs.Servers, profileName);
            if (matches.Count > 0)
            {
                // Remove any existing server profiles with this name
                foreach (var match in matches) userPrefs.Servers.Remove(match);

                UserPreferencesProvider.SavePreferences(userPrefs);
                Logger.Information("Removed preferences for server profile: {profileName}", profileName);
            }
        }

        #endregion

        #region Non-public methods

        // Names ignore case. An exact match still comes first, so that if a file already holds two names differing only
        // by case, saving or removing one never touches the other.
        private static List<ServerPreferences> Named(IEnumerable<ServerPreferences> all, string? name)
        {
            var matches = all.Where(p => string.Equals(p.ProfileName, name, StringComparison.OrdinalIgnoreCase)).ToList();
            var exact = matches.Where(p => p.ProfileName == name).ToList();
            return exact.Count > 0 ? exact : matches;
        }

        private void OnPreferencesSaved(object? sender, UserPreferences preferences)
        {
            PreferencesSaved?.Invoke(this, preferences.Servers);
        }

        #endregion
    }
}
