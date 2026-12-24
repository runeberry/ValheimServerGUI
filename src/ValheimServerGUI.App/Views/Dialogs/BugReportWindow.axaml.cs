using Avalonia.Controls;
using Avalonia.Interactivity;
using ValheimServerGUI.App.ViewModels.Dialogs;
using ValheimServerGUI.Localization;
using ValheimServerGUI.Tools;

namespace ValheimServerGUI.App.Views.Dialogs;

public partial class BugReportWindow : DialogWindow
{
    public BugReportWindow()
    {
        InitializeComponent();
    }

    public BugReportWindow(BugReportViewModel viewModel) : this()
    {
        DataContext = viewModel;
    }

    private BugReportViewModel Vm => (BugReportViewModel)DataContext!;

    private async void OnSubmit(object? sender, RoutedEventArgs e)
    {
        var op = new AsyncOperationViewModel(new ProgressMessages(
            Strings.BugReport_Title, Strings.BugReport_Submitting, Strings.BugReport_Submitted, Strings.BugReport_Failed));
        var dialog = new AsyncOperationWindow(op, Vm.SubmitAsync);
        await dialog.ShowDialog(this);

        // After a failure the form stays open, so what the user typed is not lost and can be sent again.
        if (op.State == AsyncOperationViewModel.OpState.Success) Close();
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close();
}
