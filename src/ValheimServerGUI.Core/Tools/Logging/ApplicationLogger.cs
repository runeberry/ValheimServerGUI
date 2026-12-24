using Microsoft.Extensions.DependencyInjection;
using Serilog;
using System;
using ValheimServerGUI.Game;
using ValheimServerGUI.Tools.Logging.Components;

namespace ValheimServerGUI.Tools.Logging
{
    public interface IApplicationLogger : IBaseLogger
    {
    }

    public class ApplicationLogger : BaseLogger, IApplicationLogger
    {
        private readonly IServiceProvider ServiceProvider;
        private IUserPreferencesProvider? UserPrefsProvider;

        // Loading the preferences can itself log (a damaged or unreadable file), which would come back here to build the
        // logger, and load them again, without end.
        [ThreadStatic] private static bool IsLoadingPreferences;

        public ApplicationLogger(IServiceProvider services, IValheimPathResolver pathResolver) : base(pathResolver)
        {
            // Dependencies are injected late to avoid creating a circular dependency
            ServiceProvider = services;

            AddRule(LogLevelTransformer.Default);
            AddRule(TimestampTransformer.Default);
        }

        private void OnUserPreferencesSaved(object? sender, UserPreferences prefs)
        {
            RebuildLogger();
        }

        #region BaseLogger overrides

        protected override void ConfigureLogger(LoggerConfiguration config)
        {
            // Logged while loading: goes to the in-memory log only. The logger being built below replaces this one.
            if (IsLoadingPreferences) return;

            if (UserPrefsProvider == null)
            {
                UserPrefsProvider = ServiceProvider.GetRequiredService<IUserPreferencesProvider>();
                UserPrefsProvider.PreferencesSaved += OnUserPreferencesSaved;
            }

            IsLoadingPreferences = true;
            try
            {
                var prefs = UserPrefsProvider.LoadPreferences();
                if (prefs.WriteApplicationLogsToFile) AddFileLogging(config, "ApplicationLogs");
            }
            finally
            {
                IsLoadingPreferences = false;
            }
        }

        #endregion
    }
}
