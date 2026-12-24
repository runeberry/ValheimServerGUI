using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using ValheimServerGUI.Tools.Processes;

namespace ValheimServerGUI.Core.Tests.Fakes
{
    /// <summary>
    /// A headless process provider: it tracks the Process objects ValheimServer builds but never
    /// actually launches them (StartIO is a no-op). It records SafelyKillProcess calls and can
    /// simulate the OS raising Process.Exited, so the full server state machine is drivable without a
    /// real process.
    /// </summary>
    public class MockProcessProvider : IProcessProvider
    {
        private readonly ConcurrentDictionary<string, Process> Processes = new();

        /// <summary>Keys passed to SafelyKillProcess, in order.</summary>
        public List<string> SafelyKilledKeys { get; } = new();

        /// <summary>The most recently added (launched) process, for inspecting its StartInfo.Arguments.</summary>
        public Process? LastProcess { get; private set; }

        /// <summary>When set, launching fails with it (e.g. the file is not executable).</summary>
        public System.Exception? StartError { get; set; }

        /// <summary>When true, the process has already exited by the time the launch returns.</summary>
        public bool ExitDuringStart { get; set; }

        public void AddProcess(string key, Process process)
        {
            Processes[key] = process;
            LastProcess = process;
        }

        public Process? GetProcess(string key) => Processes.TryGetValue(key, out var p) ? p : null;

        public void StartIO(Process process)
        {
            // Never actually launches anything in tests.
            if (StartError is not null) throw StartError;
            if (ExitDuringStart) SimulateExit();
        }

        public void SafelyKillProcess(string key)
        {
            SafelyKilledKeys.Add(key);
        }

        /// <summary>Test hook: raise Process.Exited on the most recently launched process.</summary>
        public void SimulateExit()
        {
            if (LastProcess == null) return;
            typeof(Process)
                .GetMethod("OnExited", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(LastProcess, null);
        }
    }
}
