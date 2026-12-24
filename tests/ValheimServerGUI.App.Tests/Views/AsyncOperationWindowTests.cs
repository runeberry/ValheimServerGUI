using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using ValheimServerGUI.App.ViewModels.Dialogs;
using ValheimServerGUI.App.Views.Dialogs;
using ValheimServerGUI.Tools;
using Xunit;

namespace ValheimServerGUI.App.Tests.Views;

public class AsyncOperationWindowTests
{
    [AvaloniaFact]
    public void The_window_cannot_be_closed_until_the_operation_ends()
    {
        var operation = new TaskCompletionSource();
        var vm = new AsyncOperationViewModel(new ProgressMessages("t", "running", "success", "failure"));
        var window = new AsyncOperationWindow(vm, () => operation.Task);
        window.Show();
        Dispatcher.UIThread.RunJobs();

        window.Close();
        Assert.True(window.IsVisible);

        operation.SetResult();
        Dispatcher.UIThread.RunJobs();
        Assert.True(vm.IsDone);
        window.Close();
        Assert.False(window.IsVisible);
    }

    // The app reports an unobserved task exception as a crash, so showing the progress bar must not leave one behind:
    // sending a report would prompt for another.
    [AvaloniaFact]
    public void Showing_the_window_leaves_no_failed_task_behind()
    {
        var failures = new List<Exception>();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            lock (failures) failures.Add(e.Exception);
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            var vm = new AsyncOperationViewModel(new ProgressMessages("t", "running", "success", "failure"));
            var window = new AsyncOperationWindow(vm, () => Task.CompletedTask);
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.Close();

            GC.Collect();
            GC.WaitForPendingFinalizers();
            lock (failures) Assert.Empty(failures);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }
}
