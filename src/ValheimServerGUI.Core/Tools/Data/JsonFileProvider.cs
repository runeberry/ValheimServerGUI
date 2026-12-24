using Newtonsoft.Json;
using Serilog;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace ValheimServerGUI.Tools.Data
{
    public class JsonFileProvider : IFileProvider
    {
        private readonly JsonSerializer Serializer = new() { Formatting = Formatting.Indented };
        private readonly object FileLock = new();

        // Another program (antivirus, backup, sync) can hold the file for a moment.
        private const int MaxReadAttempts = 20;
        private static readonly TimeSpan ReadRetryDelay = TimeSpan.FromMilliseconds(50);

        protected readonly ILogger Logger;

        public JsonFileProvider(ILogger logger)
        {
            Logger = logger;
        }

        protected virtual void OnDataLoaded<TFile>(TFile? data) where TFile : class
        {
            if (data == null) return;
            DataLoaded?.Invoke(this, data);
        }

        protected virtual void OnDataSaved<TFile>(TFile data) where TFile : class
        {
            if (data == null) return;
            DataSaved?.Invoke(this, data);
        }

        /// <summary>Called when a file held no usable data and was moved to <paramref name="backupPath"/>.</summary>
        protected virtual void OnCorruptFileBackedUp(string filePath, string backupPath)
        {
        }

        #region ILocalDataProvider implementation

        public event EventHandler<object>? DataLoaded;

        public event EventHandler<object>? DataSaved;

        /// <summary>
        /// Loads the file, or returns null when there is none or it was corrupt (it is moved aside first, so the data
        /// stays recoverable). Throws when the file exists but cannot be read: its contents are unknown and may be fine,
        /// so the caller must not treat it as empty and save over it.
        /// </summary>
        public virtual Task<TFile?> LoadAsync<TFile>(string filePath) where TFile : class
        {
            filePath = Environment.ExpandEnvironmentVariables(filePath);
            TFile? dataFile = default;
            string? backupPath = null;
            Exception? corruption = null;

            // Nothing is logged while the lock is held: the application logger loads the preferences through this class
            // to configure itself, and must be able to take the lock again. The lock is exclusive because a corrupt file
            // is moved, which only one caller may attempt.
            lock (FileLock)
            {
                try
                {
                    if (File.Exists(filePath)) dataFile = ReadFile<TFile>(filePath);
                }
                catch (Exception e) when (!IsAccessError(e))
                {
                    // Without a backup, carrying on with defaults would overwrite the only copy, so a failed move throws.
                    corruption = e;
                    backupPath = $"{filePath}.corrupt-{DateTime.UtcNow:yyyyMMdd-HHmmss}";
                    File.Move(filePath, backupPath, overwrite: true);
                }
            }

            if (corruption != null)
            {
                Logger.Error(corruption, "Error loading JSON data from file: {filePath}", filePath);
                Logger.Warning("Backed up corrupt file {filePath} to {backupPath}", filePath, backupPath);
                OnCorruptFileBackedUp(filePath, backupPath!);
            }

            OnDataLoaded(dataFile);

            return Task.FromResult(dataFile);
        }

        /// <summary>Saves the file atomically. Throws when it could not be written; the previous file is then untouched.</summary>
        public virtual Task SaveAsync<TFile>(string filePath, TFile data) where TFile : class
        {
            filePath = Environment.ExpandEnvironmentVariables(filePath);

            lock (FileLock)
            {
                var directory = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                // Write to a temp file then atomically replace the target, so a crash mid-write
                // never leaves a half-written (corrupt) config behind.
                var tempPath = filePath + ".tmp";
                try
                {
                    using (var streamWriter = File.CreateText(tempPath))
                    using (var jsonWriter = new JsonTextWriter(streamWriter))
                    {
                        Serializer.Serialize(jsonWriter, data);
                    }

                    File.Move(tempPath, filePath, overwrite: true);
                }
                catch
                {
                    // Never leave a stray temp file behind on failure.
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* best effort */ }
                    throw;
                }
            }

            OnDataSaved(data);

            return Task.CompletedTask;
        }

        #endregion

        private static bool IsAccessError(Exception e) => e is IOException or UnauthorizedAccessException;

        private TFile ReadFile<TFile>(string filePath) where TFile : class
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    using var streamReader = File.OpenText(filePath);
                    using var jsonReader = new JsonTextReader(streamReader);

                    return Serializer.Deserialize<TFile>(jsonReader)
                        ?? throw new JsonSerializationException("The file is empty.");
                }
                catch (Exception e) when (IsAccessError(e) && attempt < MaxReadAttempts)
                {
                    Thread.Sleep(ReadRetryDelay);
                }
            }
        }
    }
}
