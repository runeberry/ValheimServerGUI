using System.Collections.Generic;
using ValheimServerGUI.Game;

namespace ValheimServerGUI.App.Tests.Fakes
{
    /// <summary>A per-test <see cref="IPlayerListBaselineStore"/> with no file behind it.</summary>
    public class InMemoryBaselineStore : IPlayerListBaselineStore
    {
        private readonly Dictionary<string, PlayerListBaseline> _baselines = new();

        public PlayerListBaseline? Get(string saveDataFolder)
            => _baselines.TryGetValue(Key(saveDataFolder), out var baseline) ? baseline : null;

        public void Save(string saveDataFolder, PlayerListBaseline baseline) => _baselines[Key(saveDataFolder)] = baseline;

        // One record per folder however its path is spelled, like the real store.
        private static string Key(string folder)
            => System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(folder));
    }
}
