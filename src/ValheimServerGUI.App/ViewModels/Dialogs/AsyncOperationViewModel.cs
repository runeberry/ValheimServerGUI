using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using ValheimServerGUI.Localization;
using ValheimServerGUI.Tools;

namespace ValheimServerGUI.App.ViewModels.Dialogs;

/// <summary>
/// Generic async-operation dialog VM: runs a <see cref="Task"/> behind a modal with in-progress →
/// success/failure states. Used for report submission.
/// </summary>
public partial class AsyncOperationViewModel : ObservableObject
{
    public enum OpState { Running, Success, Failure }

    private readonly ProgressMessages _messages;

    public AsyncOperationViewModel(ProgressMessages messages)
    {
        _messages = messages;
        _message = messages.Running;
    }

    public string Title => _messages.Title;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRunning), nameof(IsDone))]
    private OpState _state = OpState.Running;

    [ObservableProperty] private string _message;

    public bool IsRunning => State == OpState.Running;
    public bool IsDone => State != OpState.Running;

    public async Task RunAsync(Func<Task> operation)
    {
        try
        {
            await operation();
            State = OpState.Success;
            Message = _messages.Success;
        }
        catch (Exception ex)
        {
            State = OpState.Failure;
            Message = string.Format(Strings.AsyncOperation_Failure, _messages.Failure, ex.Message);
        }
    }
}
