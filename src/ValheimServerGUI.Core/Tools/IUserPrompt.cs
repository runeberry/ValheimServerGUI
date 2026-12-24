using System;
using System.Threading.Tasks;

namespace ValheimServerGUI.Tools
{
    /// <summary>The text of a progress dialog: its title, and the message for each outcome.</summary>
    public sealed record ProgressMessages(string Title, string Running, string Success, string Failure);

    /// <summary>
    /// Asks the user a question through the UI. The implementation is supplied by the desktop app; tests
    /// inject a recording/no-op prompt.
    /// </summary>
    public interface IUserPrompt
    {
        /// <summary>Asks the user a yes/no question. Returns true if the user chose "yes".</summary>
        bool Confirm(string message, string title);

        /// <summary>
        /// Runs <paramref name="operation"/> behind a progress dialog that then shows how it went, returning once the
        /// user closes it. A failure is shown to the user, never thrown.
        /// </summary>
        void RunWithProgress(Func<Task> operation, ProgressMessages messages);
    }
}
