using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ValheimServerGUI.Tools.Logging;
using ValheimServerGUI.Tools.Processes;

namespace ValheimServerGUI.Game
{
    public class ValheimServer : IDisposable
    {
        /// <summary>
        /// Options for the currently running server.
        /// </summary>
        public IValheimServerOptions Options { get; private set; } = new ValheimServerOptions();

        /// <summary>
        /// Exposed for testing.
        /// </summary>
        public IValheimServerLogger? Logger => ServerLogger;

        public ServerStatus Status
        {
            get => _status;
            private set
            {
                if (_status == value) return;
                _status = value;
                // Uptime is measured from the server's own start, so every window showing it agrees.
                if (value == ServerStatus.Running) StartedAt = DateTimeOffset.Now;
                else if (value == ServerStatus.Stopped) StartedAt = null;
                StatusChanged?.Invoke(this, value);
            }
        }
        private ServerStatus _status = ServerStatus.Stopped;

        /// <summary>When the server last reached <see cref="ServerStatus.Running"/> (null until then / once Stopped).</summary>
        public DateTimeOffset? StartedAt { get; private set; }

        /// <summary>The crossplay invite code of the current session (null until the server announces one / once Stopped).</summary>
        public string? InviteCode { get; private set; }

        /// <summary>This server's latest completed world saves, oldest first (at most <see cref="MaxRecentWorldSaves"/>).</summary>
        public IReadOnlyList<WorldSaveRecord> RecentWorldSaves { get; private set; } = Array.Empty<WorldSaveRecord>();
        private const int MaxRecentWorldSaves = 10;

        // Start, Stop, Restart and the delayed relaunch of a restart run on different threads. Without one lock, a stop
        // landing during the relaunch would find nothing to stop and leave the relaunched server running unattended.
        private readonly object LifecycleLock = new();
        private string? ProcessKey;
        private bool IsRestarting;
        private bool IsDisposed;

        /// <summary>True from <see cref="Restart"/> until the server relaunches; <see cref="Stop"/> cancels the relaunch.</summary>
        public bool IsRestartPending => IsRestarting;

        public event EventHandler<ServerStatus>? StatusChanged;
        public event EventHandler<decimal>? WorldSaved;
        public event EventHandler<string>? InviteCodeReady;

        /// <summary>
        /// Raised when changes made to the list files during play (the game's in-game ban/permit commands, or a hand
        /// edit) were adopted into this server's role overrides before a restart or live role change rewrote them.
        /// The owner persists <see cref="ReconcileResult.Overrides"/> to the profile. May be raised off the UI thread.
        /// </summary>
        public event EventHandler<ReconcileResult>? PlayerRolesAdopted;

        /// <summary>The variable the server reads its Steam app id from; always set by <see cref="Start"/>.</summary>
        public const string SteamAppIdVariable = "SteamAppId";

        /// <summary>The variables <see cref="Start"/> sets when it enables BepInEx's loader (Linux).</summary>
        public static readonly IReadOnlySet<string> BepInExLoaderVariables =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "DOORSTOP_ENABLED", "DOORSTOP_TARGET_ASSEMBLY" };

        public bool CanStart => IsAnyStatus(ServerStatus.Stopped) && ProcessKey == null;
        public bool CanStop => IsAnyStatus(ServerStatus.Starting, ServerStatus.Running) && ProcessKey != null;
        public bool CanRestart => IsAnyStatus(ServerStatus.Running) && ProcessKey != null;

        private readonly IProcessProvider ProcessProvider;
        private readonly IPlayerDataRepository PlayerDataRepository;
        private readonly IApplicationLogger ApplicationLogger;
        private readonly IValheimPathResolver PathResolver;
        private readonly IPlayerAccessListService AccessLists;
        private readonly IPlayerListImportService ListImport;
        private readonly IPlayerListBaselineStore ListBaselines;
        private readonly ServerLogParser Parser;

        /// <summary>
        /// This logger is instantiated each time a new server is started.
        /// </summary>
        private IValheimServerLogger? ServerLogger;

        public ValheimServer(
            IProcessProvider processProvider,
            IPlayerDataRepository playerDataRepository,
            IApplicationLogger appLogger,
            IValheimPathResolver pathResolver,
            IPlayerAccessListService accessLists,
            IPlayerListImportService listImport,
            IPlayerListBaselineStore listBaselines)
        {
            ProcessProvider = processProvider;
            PlayerDataRepository = playerDataRepository;
            ApplicationLogger = appLogger;
            PathResolver = pathResolver;
            AccessLists = accessLists;
            ListImport = listImport;
            ListBaselines = listBaselines;

            // The parser owns the fragile log->event translation and the player correlation; this
            // class keeps the one piece of state the parser deliberately does not: the stop-during-
            // startup guard applied in OnServerConnected.
            Parser = new ServerLogParser(playerDataRepository, appLogger);
            Parser.ServerConnected += OnServerConnected;
            Parser.WorldSaved += OnWorldSaved;
            Parser.InviteCodeReady += (_, code) =>
            {
                InviteCode = code;
                InviteCodeReady?.Invoke(this, code);
            };

            InitializeStatusBasedActions();
        }

        #region Initialization

        private void InitializeStatusBasedActions()
        {
            StatusChanged += BuildStatusHandler(ServerStatus.Stopped, () =>
            {
                if (IsRestarting)
                {
                    // No server events arrive after a stop, so wait briefly for shutdown actions to finish.
                    Task.Run(async () =>
                    {
                        await Task.Delay(500);

                        lock (LifecycleLock)
                        {
                            if (!IsRestarting) return;

                            IsRestarting = false;
                            try
                            {
                                // A restart is still "during play": adopt list changes made since the last write.
                                StartCore(Options, adoptExternalChanges: true);
                            }
                            catch (Exception ex)
                            {
                                ApplicationLogger.Error(ex, "Failed to restart server: {message}", ex.Message);
                            }
                        }
                    });
                }
            });
        }

        private static EventHandler<ServerStatus> BuildStatusHandler(ServerStatus status, Action action)
        {
            return (obj, s) =>
            {
                if (s == status) action();
            };
        }

        #endregion

        #region Public methods

        /// <summary>
        /// Starts the Valheim server as a background process with the provided options.
        /// </summary>
        public void Start(IValheimServerOptions options)
        {
            lock (LifecycleLock) StartCore(options, adoptExternalChanges: false);
        }

        private void StartCore(IValheimServerOptions options, bool adoptExternalChanges)
        {
            if (IsDisposed || !CanStart) return;

            ApplicationLogger.Information("Starting server: {name}", options.Name);

            var exePath = options.GetValidatedServerExe().FullName;
            var processArgs = GenerateArgs(options, ReadStoredWorldKeys(options));
            // Parsed before anything launches, so malformed input stops the start here.
            var profileEnvironment = EnvironmentVariableParser.Parse(options.EnvironmentVariables);

            // The profile's variables are logged ahead of the command, the way a shell would run it. Only their names:
            // logs are attached to bug reports, and a value may be a token or a key.
            var envPrefix = string.Concat(profileEnvironment.Select(v => $"{v.Key}={Masked} "));
            ApplicationLogger.Information(
                @"Server run command: {envPrefix:l}""{exePath}"" {processArgs}",
                envPrefix,
                exePath,
                CleanArgsForLogging(processArgs, options.AdditionalArgs));

            // Before anything launches: a failed list backup throws here and the server is not started.
            SyncAccessLists(options, adoptExternalChanges);
            RefreshPlayerNamesFromWorldSave(options);

            var processKey = Guid.NewGuid().ToString();
            var process = ProcessProvider.AddBackgroundProcess(processKey, exePath, processArgs);

            // Layering: inherited environment, then the profile's variables (replacing inherited ones of the same
            // name), then what the launch itself requires. Validation rejects profile variables that the last
            // layer would overwrite; the path lists below keep the profile's value and prepend to it.
            // Indexer, not Add: StringDictionary.Add throws on a key the inherited environment already has.
            var envVars = process.StartInfo.EnvironmentVariables;
            foreach (var (name, value) in profileEnvironment) envVars[name] = value;
            envVars[SteamAppIdVariable] = CoreConstants.ValheimSteamAppId;

            // The server binary loads steamclient.so from its own directory (and linux64/ beneath it)
            // and reads steam_appid.txt from the working directory, so both must point at the exe's
            // folder. Windows adds the exe's directory to the DLL search path itself, but on Linux the
            // loader needs LD_LIBRARY_PATH set explicitly or the raw binary fails to start.
            var exeDir = Path.GetDirectoryName(exePath);
            process.StartInfo.WorkingDirectory = exeDir;
            if (!OperatingSystem.IsWindows() && exeDir is not null)
            {
                // Unlike a plain StringDictionary, this one's indexer throws on a missing key, so check first.
                var prior = envVars.ContainsKey("LD_LIBRARY_PATH") ? envVars["LD_LIBRARY_PATH"] : null;
                envVars["LD_LIBRARY_PATH"] =
                    string.Join(':', new[] { exeDir, Path.Combine(exeDir, "linux64"), prior }.Where(s => !string.IsNullOrEmpty(s)));

                EnableBepInExLoader(envVars, options);
            }

            // Windows: BepInEx's console output never reaches stdout there, so its disk log is fed in instead.
            var bepInExLog = OperatingSystem.IsWindows() && exeDir is not null
                ? new BepInExLogTail(Path.Join(exeDir, "BepInEx", "LogOutput.log"), DateTime.UtcNow, line => ServerLogger?.Information(line))
                : null;

            process.OutputDataReceived += Process_OnDataReceived;
            process.ErrorDataReceived += Process_OnErrorReceived;
            process.Exited += (obj, e) =>
            {
                bepInExLog?.Complete();
                // Under the lock, so a stop being requested at this moment cannot put Stopping over the final Stopped.
                lock (LifecycleLock)
                {
                    ProcessKey = null;
                    InviteCode = null;
                    Status = ServerStatus.Stopped;
                }
            };

            ServerLogger = new ValheimServerLogger(options, PathResolver);
            ServerLogger.LogReceived += Logger_OnServerLogReceived;
            if (options.LogMessageHandler != null)
            {
                // Use this to pass messages to a UI component in the MainWindow
                ServerLogger.LogReceived += options.LogMessageHandler;
            }

            // Everything the exit handler resets is set before the launch: a process that ends at once can raise Exited
            // before StartIO returns, and its Stopped must not be overwritten here.
            Options = options;
            IsRestarting = false;
            InviteCode = null;
            ProcessKey = processKey;
            Status = ServerStatus.Starting;

            try
            {
                ProcessProvider.StartIO(process);
            }
            catch
            {
                // Nothing is running, so no exit will ever reset these; left set, they would block every later start.
                ProcessKey = null;
                Status = ServerStatus.Stopped;
                throw;
            }

            bepInExLog?.Start(TimeSpan.FromMilliseconds(500));
        }

        /// <summary>
        /// Gracefully stops the Valheim server process. The server stays <see cref="ServerStatus.Stopping"/> until the
        /// process exits, however long its shutdown takes (it saves the world first); it is never force-killed.
        /// During a restart, this cancels the relaunch: the server stays stopped once it has shut down.
        /// </summary>
        public void Stop()
        {
            lock (LifecycleLock)
            {
                if (IsRestarting)
                {
                    IsRestarting = false;
                    ApplicationLogger.Information("Restart cancelled; server will stay stopped: {name}", Options.Name);
                }

                if (!CanStop) return;

                ApplicationLogger.Information("Stopping server: {name}", Options.Name);
                BeginStopping();
            }
        }

        /// <summary>
        /// Gracefully stops the Valheim server process, then starts it up again.
        /// If no options are provided, then the existing server options will be used.
        /// </summary>
        public void Restart(IValheimServerOptions? options = null)
        {
            lock (LifecycleLock)
            {
                if (IsDisposed || !CanRestart) return;

                ApplicationLogger.Information("Restarting server: {name}", Options.Name);

                Options = options ?? Options;
                IsRestarting = true;
                BeginStopping();
            }
        }

        private void BeginStopping()
        {
            // Stopping is set before the request is sent, so it can never overwrite the Stopped of a quick exit.
            var processKey = ProcessKey!;
            Status = ServerStatus.Stopping;
            ProcessProvider.SafelyKillProcess(processKey);
        }

        public bool IsAnyStatus(params ServerStatus[] statuses)
        {
            return statuses.Any(s => s == Status);
        }

        #endregion

        #region Event handlers

        private void OnServerConnected(object? sender, EventArgs e)
        {
            // The server can reach a running state if you attempt to stop it late in the
            // startup process, so avoid changing status from "Stopping" -> "Running".
            // It will still stop after it fully starts up.
            lock (LifecycleLock)
            {
                if (Status == ServerStatus.Starting) Status = ServerStatus.Running;
            }
        }

        private void OnWorldSaved(object? sender, decimal timeMs)
        {
            // The completion line is logged after the save is committed, so the new history is on disk.
            RefreshPlayerNamesFromWorldSave(Options);
            RecentWorldSaves = RecentWorldSaves.Append(new WorldSaveRecord(DateTime.Now, timeMs)).TakeLast(MaxRecentWorldSaves).ToArray();
            WorldSaved?.Invoke(this, timeMs);
        }

        private void Process_OnDataReceived(object obj, DataReceivedEventArgs e)
        {
            if (e.Data == null) return;
            ServerLogger?.Information(e.Data);
        }

        private void Process_OnErrorReceived(object obj, DataReceivedEventArgs e)
        {
            if (e.Data == null) return;
            ServerLogger?.Error(e.Data);
        }

        private void Logger_OnServerLogReceived(string message)
        {
            Parser.ProcessLine(message);
        }

        #endregion

        #region IDisposable implementation

        public void Dispose()
        {
            lock (LifecycleLock)
            {
                Stop();
                IsDisposed = true;
            }

            GC.SuppressFinalize(this);
        }

        #endregion

        #region Helper methods

        // Writes the profile's effective player roles + usePermittedList flag to the three gating files. Every write
        // path goes through here — start, restart, and live role changes — so the list-file safety rules hold for all
        // of them: the writer never drops an entry VSG didn't write without backing the file up first (and writes
        // nothing if the backup fails), and with adoptExternalChanges the changes made during play (the game's
        // in-game ban/permit commands, or hand edits) are adopted into the overrides first and win. A manual start
        // passes false: MainWindowViewModel has already reconciled the files, asking the user about any conflict.
        private void SyncAccessLists(IValheimServerOptions options, bool adoptExternalChanges)
        {
            var saveDataFolder = options.GetValidatedSaveDataFolder().FullName;
            var baseline = ListBaselines.Get(saveDataFolder);

            if (adoptExternalChanges && options is ValheimServerOptions mutable)
            {
                var adopted = ListImport.Reconcile(
                    saveDataFolder, mutable.RoleOverrides, mutable.RoleDefaults, externalWins: true);
                foreach (var line in adopted.LogLines) ApplicationLogger.Information("{line}", line);
                if (adopted.Changed)
                {
                    mutable.RoleOverrides = adopted.Overrides;
                    PlayerRolesAdopted?.Invoke(this, adopted);
                }
            }

            var players = options.PlayerRoles.Select(a => (
                new PlayerInfo { Platform = a.Platform, PlatformRaw = a.PlatformRaw, PlayerId = a.PlayerId },
                a.Role));
            var result = AccessLists.WriteLists(saveDataFolder, players, options.UsePermittedList, baseline);
            ListBaselines.Save(saveDataFolder, result.Written);

            foreach (var backup in result.Backups)
                ApplicationLogger.Warning("Backed up {file} before rewriting it (it had entries VSG did not write).", backup.FullName);
            ApplicationLogger.Information(
                "Wrote access lists in {folder}: {count} role(s), usePermittedList={mode}",
                saveDataFolder, options.PlayerRoles.Count, options.UsePermittedList);
        }

        /// <summary>
        /// Applies a player-role change to the <b>already-running</b> server (the carve-out from the
        /// "changes only while stopped" rule): updates the live <see cref="Options"/> so a later restart keeps
        /// the change, then rewrites the three list files, which the server re-reads within seconds. Changes made
        /// to the files during play are adopted first (see <see cref="PlayerRolesAdopted"/>). Only the roles + flag
        /// change — every other launch option is left exactly as it was at start.
        /// </summary>
        public void ApplyPlayerRoles(
            IReadOnlyDictionary<string, PlayerRoleEntry> overrides,
            IReadOnlyDictionary<string, PlayerDefaultEntry> defaults,
            bool usePermittedList)
        {
            // Keep the live options in step: Restart reuses Options, so without this a restart would rewrite from
            // the stale start-time roles and revert the change.
            if (Options is ValheimServerOptions options)
            {
                options.RoleOverrides = overrides;
                options.RoleDefaults = defaults;
                options.UsePermittedList = usePermittedList;
            }

            SyncAccessLists(Options, adoptExternalChanges: true);
        }

        // The world save records every player who has joined, with the platform name each client reported for itself
        // (Steam persona, Xbox gamertag, ...). Reading it at start and after each save names known players without
        // an API lookup. A missing or unreadable save is logged and never blocks the server.
        private void RefreshPlayerNamesFromWorldSave(IValheimServerOptions options)
        {
            try
            {
                var worldFolder = options.GetValidatedSaveDataFolder().GetLocalWorldFolder(options.WorldName ?? string.Empty);
                PlayerDataRepository.ApplyWorldPlayerHistory(WorldMetadataReader.ReadFromWorldFolder(worldFolder).PlayerHistory);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
            {
                ApplicationLogger.Warning(e, "Could not read player names from the save of world {world}: {message}",
                    options.WorldName, e.Message);
            }
        }

        /// <summary>
        /// BepInEx loads through Unity Doorstop. On Windows, Doorstop is a winhttp.dll proxy in the server folder that
        /// the game loads by itself. On Linux it is a preload library that only loads when the launch environment
        /// names it, so without these variables a modded server starts unmodded with no sign of why. The two files
        /// come from the configured paths (Set Directories); when either is missing the server starts without mods
        /// and the log says which.
        /// </summary>
        private void EnableBepInExLoader(StringDictionary envVars, IValheimServerOptions options)
        {
            if (!options.LoadsBepInEx())
            {
                var missing = File.Exists(options.BepInExPreloaderPath) ? options.DoorstopLibraryPath : options.BepInExPreloaderPath;
                ApplicationLogger.Information("BepInEx not loaded, starting without mods: {path} not found", missing);
                return;
            }

            ApplicationLogger.Information("Loading BepInEx: {preloader} via {doorstop}", options.BepInExPreloaderPath, options.DoorstopLibraryPath);

            envVars["DOORSTOP_ENABLED"] = "1";
            envVars["DOORSTOP_TARGET_ASSEMBLY"] = options.BepInExPreloaderPath;

            // LD_PRELOAD splits on spaces as well as colons, so it can't hold a path with spaces (like Steam's
            // "Valheim dedicated server" folder). Put Doorstop's folder in LD_LIBRARY_PATH, which splits only on
            // colons, and preload the bare file name; ld.so finds it by searching that path.
            var doorstopDir = Path.GetDirectoryName(options.DoorstopLibraryPath);
            var priorLibraryPath = envVars.ContainsKey("LD_LIBRARY_PATH") ? envVars["LD_LIBRARY_PATH"] : null;
            envVars["LD_LIBRARY_PATH"] = string.Join(':', new[] { doorstopDir, priorLibraryPath }.Where(s => !string.IsNullOrEmpty(s)));

            var priorPreload = envVars.ContainsKey("LD_PRELOAD") ? envVars["LD_PRELOAD"] : null;
            envVars["LD_PRELOAD"] = string.Join(':', new[] { Path.GetFileName(options.DoorstopLibraryPath), priorPreload }.Where(s => !string.IsNullOrEmpty(s)));
        }

        // The world's stored modifier and world keys, or null when they cannot be known; the launch then leaves them
        // as they are rather than risk clearing settings it cannot carry over.
        private IReadOnlyList<string>? ReadStoredWorldKeys(IValheimServerOptions options)
        {
            try
            {
                var keys = WorldMetadataReader.ReadStoredWorldKeys(options.GetValidatedSaveDataFolder(), options.WorldName ?? string.Empty);
                if (keys is null)
                {
                    ApplicationLogger.Warning("World {world} has only a pre-1.0 save; launching without -resetmodifiers.", options.WorldName);
                }
                return keys;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
            {
                ApplicationLogger.Warning(e, "Could not read the stored settings of world {world}; launching without -resetmodifiers: {message}",
                    options.WorldName, e.Message);
                return null;
            }
        }

        private static string GenerateArgs(IValheimServerOptions options, IReadOnlyList<string>? storedWorldKeys)
        {
            var saveDataFolder = options.GetValidatedSaveDataFolder().FullName;
            var publicFlag = options.Public ? 1 : 0;
            var processArgs = @$"-nographics -batchmode -name {Quote(options.Name)} -port {options.Port} -world {Quote(options.WorldName)} -public {publicFlag} -savedir {Quote(saveDataFolder)} -saveinterval {options.SaveInterval} -backups {options.Backups} -backupshort {options.BackupShort} -backuplong {options.BackupLong}";

            if (!string.IsNullOrWhiteSpace(options.Password))
            {
                processArgs += $" -password {Quote(options.Password)}";
            }

            if (options.Crossplay)
            {
                processArgs += " -crossplay";
            }

            // The world stores its modifiers and keys, and -modifier/-setkey only add to them, so a value set back to
            // Normal (omitted) would keep the stored one. Clearing them first makes the world match these options; the
            // stored keys VSG does not own are set again below so the clear never loses them.
            if (storedWorldKeys != null)
            {
                processArgs += " -resetmodifiers";
            }

            if (options.WorldModifiers != null)
            {
                foreach (var (key, value) in options.WorldModifiers)
                {
                    processArgs += $" -modifier {key} {value}";
                }
            }

            if (options.WorldKeys != null)
            {
                foreach (var key in options.WorldKeys)
                {
                    processArgs += $" -setkey {key}";
                }
            }

            if (storedWorldKeys != null)
            {
                foreach (var key in WorldGenSettings.KeysVsgDoesNotOwn(storedWorldKeys))
                {
                    processArgs += $" -setkey {Quote(key)}";
                }
            }

            if (!string.IsNullOrWhiteSpace(options.AdditionalArgs))
            {
                processArgs += $" {options.AdditionalArgs}";
            }

            return processArgs;
        }

        // Quotes one argument the way both platforms split a command line back into arguments: a quote is escaped with a
        // backslash, and backslashes are doubled only where they run up against a quote (including the closing one).
        private static string Quote(string? value)
        {
            var escaped = Regex.Replace(value ?? string.Empty, @"(\\*)""", @"$1$1\""");
            escaped = Regex.Replace(escaped, @"(\\+)\z", "$1$1");
            return $"\"{escaped}\"";
        }

        private const string Masked = "*****";

        private static string CleanArgsForLogging(string processArgs, string? additionalArgs)
        {
            // The user's own arguments come last, exactly as typed. Their values may be secrets, so only the names of
            // options are kept.
            if (!string.IsNullOrWhiteSpace(additionalArgs))
            {
                var masked = Regex.Replace(additionalArgs, @"(?:""[^""]*(?:""|$)|[^\s""])+",
                    arg => Regex.Match(arg.Value, @"^[-+][\w-]+(?==|$)") is { Success: true } option
                        ? option.Value + (option.Length < arg.Length ? "=" + Masked : string.Empty)
                        : Masked);
                processArgs = processArgs[..^additionalArgs.Length] + masked;
            }

            // Don't print server password to logs. A backslash escapes the character after it, so an escaped quote
            // inside the password does not end the match.
            processArgs = Regex.Replace(processArgs, @"-password ""(?:\\.|[^""\\])*""", @"-password ""*****""");

            return processArgs;
        }

        #endregion
    }

    /// <summary>One completed world save: when it finished (local time) and how long it took.</summary>
    public sealed record WorldSaveRecord(DateTime CompletedAt, decimal DurationMs);
}
