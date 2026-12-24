using System;
using System.Linq;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using ValheimServerGUI.Game;
using ValheimServerGUI.Localization;
using ValheimServerGUI.Tools;

namespace ValheimServerGUI.App.ViewModels;

/// <summary>
/// Server Details tab: connection details (External/Internal/Local IP + a session invite code)
/// and statistics (uptime, last/average world-save). Read-only, refreshed while the tab is visible via a
/// 1s timer plus the live server/IP events. The IP shown appends <c>:port</c> only for a non-default port.
/// </summary>
public partial class ServerDetailsViewModel : ViewModelBase
{
    private ValheimServer? _server;
    private readonly IIpAddressProvider _ip;
    private readonly Func<int> _portProvider;
    private readonly DispatcherTimer _uptimeTimer;

    private string? _rawExternalIp;
    private string? _rawInternalIp;
    private bool _isActive;

    public ServerDetailsViewModel(IIpAddressProvider ip, Func<int> portProvider)
    {
        _ip = ip;
        _portProvider = portProvider;

        _uptimeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _uptimeTimer.Tick += (_, _) => RefreshUptime();

        _rawExternalIp = _ip.ExternalIpAddress;
        _rawInternalIp = _ip.InternalIpAddress;

        // IP subscriptions are on the shared singleton provider — wired once, never re-targeted.
        _ip.ExternalIpChanged += OnExternalIpChanged;
        _ip.InternalIpChanged += OnInternalIpChanged;

        RefreshIpLabels();
    }

    /// <summary>
    /// Re-targets the tab onto <paramref name="next"/> (profile switch): unsubscribes the previous server's
    /// events, subscribes the new one, and refreshes the readouts. Those all derive from state the server itself keeps
    /// (invite code, recent saves, start time), so they are right however long it has been running. The timer and <c>_isActive</c> survive the re-target.
    /// </summary>
    public void SetServer(ValheimServer next)
    {
        if (ReferenceEquals(next, _server)) return;

        if (_server is not null)
        {
            _server.StatusChanged -= OnStatusChanged;
            _server.WorldSaved -= OnWorldSaved;
            _server.InviteCodeReady -= OnInviteCodeReady;
        }

        _server = next;

        _server.StatusChanged += OnStatusChanged;
        _server.WorldSaved += OnWorldSaved;
        _server.InviteCodeReady += OnInviteCodeReady;

        RefreshWorldSaves();
        RefreshInviteCode();
        RefreshUptime();
    }

    [ObservableProperty] private string _externalIp = Strings.Common_Loading;
    [ObservableProperty] private string _internalIp = Strings.Common_Loading;
    [ObservableProperty] private string _localIp = "127.0.0.1";
    [ObservableProperty] private string _inviteCode = Strings.Common_NotAvailable;
    [ObservableProperty] private bool _inviteCodeCopyable;
    [ObservableProperty] private string _uptime = "00:00:00";
    [ObservableProperty] private string _lastWorldSave = Strings.Common_NotAvailable;
    [ObservableProperty] private string _averageWorldSave = Strings.Common_NotAvailable;

    /// <summary>Called by the view when the tab becomes visible/hidden — drives the lazy 1s refresh.</summary>
    public void SetActive(bool active)
    {
        _isActive = active;
        if (active)
        {
            RefreshIpLabels();
            RefreshUptime();
            LoadMissingIps();
            _uptimeTimer.Start();
        }
        else
        {
            _uptimeTimer.Stop();
        }
    }

    private void LoadMissingIps()
    {
        if (_rawExternalIp is null) _ = _ip.LoadExternalIpAddressAsync();
        if (_rawInternalIp is null) _ = _ip.LoadInternalIpAddressAsync();
    }

    private void RefreshUptime()
    {
        var elapsed = _server?.StartedAt is { } startedAt ? DateTimeOffset.Now - startedAt : TimeSpan.Zero;
        var text = elapsed.ToServerElapsedFormat();
        if (elapsed.Days == 1) text = string.Format(Strings.ServerDetails_Uptime_OneDay, text);
        else if (elapsed.Days > 1) text = string.Format(Strings.ServerDetails_Uptime_Days, elapsed.Days, text);
        Uptime = text;
    }

    private void RefreshIpLabels()
    {
        ExternalIp = FormatIp(_rawExternalIp);
        InternalIp = FormatIp(_rawInternalIp);
        LocalIp = FormatIp("127.0.0.1")!;
    }

    private string FormatIp(string? ip)
    {
        if (string.IsNullOrWhiteSpace(ip)) return Strings.Common_Loading;
        var port = _portProvider();
        return port == CoreConstants.DefaultServerPort ? ip : $"{ip}:{port}";
    }

    private void OnStatusChanged(object? sender, ServerStatus status) => RunOnUi(() =>
    {
        RefreshUptime();
        RefreshInviteCode();
    });

    private void OnWorldSaved(object? sender, decimal durationMs) => RunOnUi(RefreshWorldSaves);

    private void RefreshWorldSaves()
    {
        var saves = _server?.RecentWorldSaves ?? Array.Empty<WorldSaveRecord>();
        if (saves.Count == 0)
        {
            LastWorldSave = Strings.Common_NotAvailable;
            AverageWorldSave = Strings.Common_NotAvailable;
            return;
        }

        LastWorldSave = string.Format(Strings.ServerDetails_LastWorldSave_Value, saves[^1].CompletedAt, saves[^1].DurationMs);
        AverageWorldSave = string.Format(Strings.ServerDetails_AvgWorldSave_Value, saves.Average(s => s.DurationMs));
    }

    private void OnInviteCodeReady(object? sender, string code) => RunOnUi(RefreshInviteCode);

    private void OnExternalIpChanged(object? sender, string? ip) => RunOnUi(() =>
    {
        _rawExternalIp = ip;
        ExternalIp = FormatIp(ip);
    });

    private void OnInternalIpChanged(object? sender, string? ip) => RunOnUi(() =>
    {
        _rawInternalIp = ip;
        InternalIp = FormatIp(ip);
    });

    // Only a crossplay server gets an invite code, some time after it starts.
    private void RefreshInviteCode()
    {
        var code = _server?.InviteCode;
        var isExpected = _server is { Status: ServerStatus.Starting or ServerStatus.Running, Options.Crossplay: true };

        InviteCode = code ?? (isExpected ? Strings.Common_Loading : Strings.Common_NotAvailable);
        InviteCodeCopyable = code is not null;
    }

    protected override void DisposeCore()
    {
        _uptimeTimer.Stop();
        if (_server is not null)
        {
            _server.StatusChanged -= OnStatusChanged;
            _server.WorldSaved -= OnWorldSaved;
            _server.InviteCodeReady -= OnInviteCodeReady;
        }
        _ip.ExternalIpChanged -= OnExternalIpChanged;
        _ip.InternalIpChanged -= OnInternalIpChanged;
    }
}
