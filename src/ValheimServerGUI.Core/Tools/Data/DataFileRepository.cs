using Serilog;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading.Tasks;

namespace ValheimServerGUI.Tools.Data
{
    public class DataFileRepository<TEntity> : IDataRepository<TEntity>
        where TEntity : IPrimaryKeyEntity
    {
        protected IDataFileRepositoryContext Context { get; }
        protected string FilePath { get; }

        protected IFileProvider DataFileProvider => Context.DataFileProvider;
        protected ILogger Logger => Context.Logger;

        public DataFileRepository(IDataFileRepositoryContext context, string filePath)
        {
            Context = context;
            FilePath = filePath;

            DataFileProvider.DataLoaded += OnDataLoaded;
        }

        // Each running server writes from its own output thread while the UI reads. Events are raised outside the lock.
        private readonly object EntitiesLock = new();
        private Dictionary<string, TEntity> Entities = new();

        // Serializes saves, each taking its copy of the data inside the lock, so the last one written is the newest.
        private readonly object SaveLock = new();

        // Set while the file exists but could not be read: saving would replace its contents with this session's only.
        private volatile bool FileUnreadable;

        public virtual async Task LoadAsync()
        {
            try
            {
                await DataFileProvider.LoadAsync<JsonDataFile<TEntity>>(FilePath);
                FileUnreadable = false;
            }
            catch
            {
                FileUnreadable = true;
                throw;
            }
        }

        /// <summary>Saves in the background. A failure is logged by the provider and does not reach the caller.</summary>
        public virtual void Save() => Task.Run(() =>
        {
            try
            {
                SaveSnapshot();
            }
            catch (Exception e)
            {
                Logger.Warning("Data not saved to {filePath}: {message}", FilePath, e.Message);
            }
        });

        private void SaveSnapshot()
        {
            if (FileUnreadable)
            {
                Logger.Warning("Data not saved: {filePath} could not be read, and saving would overwrite it", FilePath);
                return;
            }

            lock (SaveLock)
            {
                JsonDataFile<TEntity> snapshot;
                lock (EntitiesLock) snapshot = new JsonDataFile<TEntity>(new Dictionary<string, TEntity>(Entities));
                DataFileProvider.SaveAsync(FilePath, snapshot).GetAwaiter().GetResult();
            }
        }

        protected virtual void OnDataLoaded(object? sender, object dataFile)
        {
            if (dataFile is JsonDataFile<TEntity> typed)
            {
                lock (EntitiesLock) Entities = typed.Data;
                DataReady?.Invoke(this, EventArgs.Empty);
            }
        }

        #region IDataRepository<T> implementation

        public event EventHandler? DataReady;

        public event EventHandler? DataUpdated;

        public event EventHandler? DataCleared;

        public event EventHandler<TEntity>? EntityUpdated;

        public event EventHandler<TEntity>? EntityRemoved;

        /// <summary>A copy of the entities at the time of the call, safe to enumerate while others write.</summary>
        public IEnumerable<TEntity> Data
        {
            get { lock (EntitiesLock) return Entities.Values.ToList(); }
        }

        public virtual TEntity? FindById(string id)
        {
            lock (EntitiesLock) return Entities.TryGetValue(id, out var entity) ? entity : default;
        }

        public virtual void Upsert(TEntity entity)
        {
            lock (EntitiesLock) Entities[entity.Key] = entity;
            EntityUpdated?.Invoke(this, entity);

            DataUpdated?.Invoke(this, EventArgs.Empty);
            Save();
        }

        public virtual void UpsertBulk(IEnumerable<TEntity> entities)
        {
            foreach (var entity in entities)
            {
                lock (EntitiesLock) Entities[entity.Key] = entity;
                EntityUpdated?.Invoke(this, entity);
            }

            DataUpdated?.Invoke(this, EventArgs.Empty);
            Save();
        }

        public virtual void Remove(string key)
        {
            if (TryRemove(key, out var entity))
            {
                EntityRemoved?.Invoke(this, entity);

                DataUpdated?.Invoke(this, EventArgs.Empty);
                Save();
            }
        }

        public virtual void Remove(TEntity entity)
        {
            if (TryRemove(entity.Key, out _))
            {
                EntityRemoved?.Invoke(this, entity);

                DataUpdated?.Invoke(this, EventArgs.Empty);
                Save();
            }
        }

        public virtual void RemoveBulk(IEnumerable<string> keys)
        {
            var anyRemoved = false;

            foreach (var key in keys)
            {
                if (TryRemove(key, out var entity))
                {
                    EntityRemoved?.Invoke(this, entity);
                    anyRemoved = true;
                }
            }

            if (anyRemoved)
            {
                DataUpdated?.Invoke(this, EventArgs.Empty);
                Save();
            }
        }

        public virtual void RemoveBulk(IEnumerable<TEntity> entities)
        {
            var anyRemoved = false;

            foreach (var entity in entities)
            {
                if (TryRemove(entity.Key, out _))
                {
                    EntityRemoved?.Invoke(this, entity);
                    anyRemoved = true;
                }
            }

            if (anyRemoved)
            {
                DataUpdated?.Invoke(this, EventArgs.Empty);
                Save();
            }
        }

        public virtual void RemoveAll()
        {
            lock (EntitiesLock)
            {
                if (Entities.Count == 0) return;
                Entities.Clear();
            }

            DataCleared?.Invoke(this, EventArgs.Empty);
            Save();
        }

        #endregion

        private bool TryRemove(string key, [MaybeNullWhen(false)] out TEntity entity)
        {
            lock (EntitiesLock) return Entities.Remove(key, out entity);
        }
    }
}
