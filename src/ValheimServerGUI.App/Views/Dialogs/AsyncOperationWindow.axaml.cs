using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using ValheimServerGUI.App.ViewModels.Dialogs;

namespace ValheimServerGUI.App.Views.Dialogs;

public partial class AsyncOperationWindow : DialogWindow
{
    private Func<Task>? _operation;

    public AsyncOperationWindow()
    {
        InitializeComponent();
        Opened += OnOpened;
    }

    public AsyncOperationWindow(AsyncOperationViewModel viewModel, Func<Task> operation) : this()
    {
        DataContext = viewModel;
        _operation = operation;
    }

    private async void OnOpened(object? sender, EventArgs e)
    {
        if (DataContext is AsyncOperationViewModel vm && _operation is not null)
            await vm.RunAsync(_operation);
    }

    // The result has to be seen, and after a fatal error closing this window ends the process with the report unsent.
    // The operation always ends: its request times out.
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (DataContext is AsyncOperationViewModel { IsRunning: true }
            && e.CloseReason is not (WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown))
        {
            e.Cancel = true;
        }

        base.OnClosing(e);
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
