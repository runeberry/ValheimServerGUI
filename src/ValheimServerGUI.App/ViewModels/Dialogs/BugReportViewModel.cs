using System.Collections.Generic;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using ValheimServerGUI.Tools;
using ValheimServerGUI.Tools.Logging;

namespace ValheimServerGUI.App.ViewModels.Dialogs;

/// <summary>Bug Report dialog: a description submitted to the Runeberry backend as source "BugReport".</summary>
public partial class BugReportViewModel : ObservableObject
{
    private readonly IRuneberryApiClient _client;
    private readonly IApplicationLogger _logger;

    public BugReportViewModel(IRuneberryApiClient client, IApplicationLogger logger)
    {
        _client = client;
        _logger = logger;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSubmit))]
    private string _description = string.Empty;

    /// <summary>Optional contact details submitted with the report so we can follow up.</summary>
    [ObservableProperty]
    private string _contactInfo = string.Empty;

    public bool CanSubmit => !string.IsNullOrWhiteSpace(Description);

    public Task SubmitAsync()
    {
        var report = AssemblyHelper.BuildCrashReport();
        report.Source = "BugReport";
        report.AdditionalInfo = new Dictionary<string, string>
        {
            ["Description"] = Description,
            ["ContactInfo"] = ContactInfo,
        };
        report.Logs = _logger.GetReportLogs();
        return _client.SendCrashReportAsync(report);
    }
}
