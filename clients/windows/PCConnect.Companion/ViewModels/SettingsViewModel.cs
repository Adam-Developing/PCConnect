using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PCConnect.Client;
using PCConnect.Companion.Services;
using PCConnect.Core.Contracts;
using PCConnect.Core.Domain;

namespace PCConnect.Companion.ViewModels;

/// <summary>
/// How reminders look on this screen, what this PC will accept, and what has
/// happened to it.
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly PcConnectClient api;
    private readonly CompanionSettings settings;
    private readonly StartupRegistration startup;
    private readonly DevicesViewModel devices;
    private readonly ILogger<SettingsViewModel> logger;

    public SettingsViewModel(
        PcConnectClient api,
        CompanionSettings settings,
        StartupRegistration startup,
        DevicesViewModel devices,
        ILogger<SettingsViewModel> logger)
    {
        this.api = api;
        this.settings = settings;
        this.startup = startup;
        this.devices = devices;
        this.logger = logger;
        this.devices.Refreshed += () => UiDispatcher.Run(RebuildActivity);
        this.settings.TimeFormatChanged += () => UiDispatcher.Run(() =>
        {
            if (Use24HourClock != this.settings.Use24HourClock)
            {
                Use24HourClock = this.settings.Use24HourClock;
            }
        });
    }

    /// <summary>The presets, taken from the design's reminder-colour swatches.</summary>
    private static readonly string[] TextPresets = ["#F8FAFC", "#94A3B8", "#0F172A", "#2563EB"];

    private static readonly string[] BackgroundPresets = ["#0B1120", "#151E2E", "#EFF6FF", "#FFFFFF"];

    private DeviceItem? _thisPc;
    private GoogleCalendarStatusResponse? _lastGoogleCalendarStatus;

    /// <summary>The last locally saved name, which the box is compared against.</summary>
    private string _savedPcName = string.Empty;
    private bool _isLoading;
    private CancellationTokenSource? _googleAuthPollCts;
    private readonly object _deviceSyncGate = new();
    private readonly SemaphoreSlim _deviceSyncLock = new(1, 1);
    private bool _pendingSyncName;
    private bool _pendingSyncCommands;
    private bool _pendingSyncPasswords;
    private readonly SemaphoreSlim _gcalUpdateLock = new(1, 1);

    public event Func<Task>? RemindersRefreshRequested;
    public event Action<bool>? GoogleCalendarConnectionChanged;
    public event Func<Task<bool>>? UpdateCheckRequested;
    public event Func<Task>? StartUpdateRequested;
    public event Action? CancelUpdateRequested;
    public event Action? OpenUpdateDownloadRequested;

    [ObservableProperty]
    private string _currentVersion = string.Empty;

    [ObservableProperty]
    private string _availableUpdateVersion = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpdateAction))]
    private bool _isUpdateAvailable;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpdateAction))]
    private bool _isUpdateRequired;

    [ObservableProperty]
    private bool _isCheckingForUpdates;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartUpdate))]
    private bool _isDownloadingUpdate;

    [ObservableProperty]
    private int _updateDownloadProgress;

    [ObservableProperty]
    private string _updateStatusSummary = "Checking for updates...";

    public bool HasUpdateAction => IsUpdateAvailable || IsUpdateRequired;

    public bool CanStartUpdate => HasUpdateAction && !IsDownloadingUpdate;

    [ObservableProperty]
    private bool _isGoogleCalendarConfigured;

    [ObservableProperty]
    private bool _isGoogleCalendarConnected;

    [ObservableProperty]
    private bool _isGoogleCalendarBusy;

    [ObservableProperty]
    private string _googleCalendarEmail = string.Empty;

    [ObservableProperty]
    private string _googleCalendarStatusSummary = string.Empty;

    [ObservableProperty]
    private string _googleCalendarError = string.Empty;

    [ObservableProperty]
    private bool _googleCalendarSyncEnabled = true;

    public ObservableCollection<GoogleCalendarRow> GoogleCalendars { get; } = [];

    [ObservableProperty]
    private string _reminderBackground = "#0B1120";

    [ObservableProperty]
    private string _reminderForeground = "#F8FAFC";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPcNameChanged))]
    private string _pcName = Environment.MachineName;

    [ObservableProperty]
    private bool _startWithWindows;

    [ObservableProperty]
    private bool _use24HourClock = true;

    partial void OnUse24HourClockChanged(bool value)
    {
        if (!_isLoading)
        {
            settings.Use24HourClock = value;
        }
    }

    [ObservableProperty]
    private bool _isActivityOpen;

    partial void OnIsActivityOpenChanged(bool value)
    {
        if (!_isLoading)
        {
            settings.IsActivityOpen = value;
        }
    }

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    /// <summary>True once this PC has been recognised among the account's devices.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPcNameChanged))]
    [NotifyPropertyChangedFor(nameof(DeviceSettingsStatus))]
    private bool _hasThisPc;

    /// <summary>
    /// True when the box holds a name worth saving. The save button is only
    /// shown then, so an untouched name offers nothing to press.
    /// </summary>
    public bool IsPcNameChanged =>
        !string.IsNullOrWhiteSpace(PcName) && PcName.Trim() != _savedPcName;

    public string DeviceSettingsStatus =>
        settings.PcNameNeedsSync || settings.AllowedCommandsNeedSync || settings.PasswordRequiredCommandsNeedSync
            ? "Saved on this PC · sync pending"
            : HasThisPc ? "Synced with your account" : "Saved on this PC";

    public ObservableCollection<Swatch> TextSwatches { get; } = [];

    public ObservableCollection<Swatch> BackgroundSwatches { get; } = [];

    public bool IsCustomTextColour =>
        !TextPresets.Any(p => string.Equals(p, ReminderForeground, StringComparison.OrdinalIgnoreCase));

    public bool IsCustomBackgroundColour =>
        !BackgroundPresets.Any(p => string.Equals(p, ReminderBackground, StringComparison.OrdinalIgnoreCase));

    /// <summary>Every command, with whether this PC accepts it.</summary>
    public ObservableCollection<CommandRow> Commands { get; } = [];

    public ObservableCollection<ActivityRow> Activity { get; } = [];

    public string ActivityCount => Activity.Count.ToString();

    public bool HasActivity => Activity.Count > 0;

    public void Load()
    {
        _isLoading = true;
        try
        {
            ReminderBackground = settings.ReminderBackground;
            ReminderForeground = settings.ReminderForeground;
            PcName = settings.PcName;
            _savedPcName = settings.PcName;
            StartWithWindows = startup.IsEnabled;
            Use24HourClock = settings.Use24HourClock;
            IsActivityOpen = settings.IsActivityOpen;
        }
        finally
        {
            _isLoading = false;
        }

        RebuildSwatches();
        RebuildCommands(settings.AllowedCommands, settings.PasswordRequiredCommands);
        RebuildActivity();
        CurrentVersion = api.Options.ClientVersion;
        if (string.IsNullOrWhiteSpace(UpdateStatusSummary) || UpdateStatusSummary == "Checking for updates...")
        {
            UpdateStatusSummary = $"Installed version {CurrentVersion}";
        }
    }

    public void ApplyUpdateStatus(
        string currentVersion,
        bool isRequired,
        bool isAvailable,
        string? recommendedVersion,
        bool checkedNow,
        bool checkFailed = false)
    {
        CurrentVersion = string.IsNullOrWhiteSpace(currentVersion) ? api.Options.ClientVersion : currentVersion;
        IsUpdateRequired = isRequired;
        IsUpdateAvailable = isAvailable;
        AvailableUpdateVersion = recommendedVersion ?? string.Empty;

        if (checkFailed)
        {
            UpdateStatusSummary = $"Installed {CurrentVersion} · Could not check for updates.";
        }
        else if (isRequired)
        {
            var target = string.IsNullOrWhiteSpace(AvailableUpdateVersion) ? "the latest version" : $"v{AvailableUpdateVersion}";
            UpdateStatusSummary = $"Installed {CurrentVersion} · Update required ({target}).";
        }
        else if (isAvailable)
        {
            UpdateStatusSummary = $"Installed {CurrentVersion} · Version {AvailableUpdateVersion} is available.";
        }
        else if (checkedNow)
        {
            UpdateStatusSummary = $"Installed {CurrentVersion} · You are up to date.";
        }
        else
        {
            UpdateStatusSummary = $"Installed version {CurrentVersion}";
        }
    }

    [RelayCommand]
    private async Task CheckForUpdatesAsync()
    {
        if (IsCheckingForUpdates || UpdateCheckRequested is null)
        {
            return;
        }

        IsCheckingForUpdates = true;
        UpdateStatusSummary = $"Installed {CurrentVersion} · Checking for updates...";
        try
        {
            await UpdateCheckRequested();
        }
        finally
        {
            IsCheckingForUpdates = false;
        }
    }

    public void ApplyUpdateDownloadState(bool isDownloading, int progress, string? message = null)
    {
        IsDownloadingUpdate = isDownloading;
        UpdateDownloadProgress = progress;
        if (!string.IsNullOrWhiteSpace(message))
        {
            UpdateStatusSummary = message;
        }
        else if (isDownloading)
        {
            UpdateStatusSummary = $"Downloading PCConnect v{AvailableUpdateVersion}... {progress}%";
        }
    }

    [RelayCommand]
    private async Task DownloadUpdateAsync()
    {
        if (StartUpdateRequested is not null)
        {
            await StartUpdateRequested();
            return;
        }

        OpenUpdateDownloadRequested?.Invoke();
    }

    [RelayCommand]
    private void CancelUpdateDownload() => CancelUpdateRequested?.Invoke();

    /// <summary>Binds the settings page to whichever account device is this machine.</summary>
    public async Task AttachAsync(DeviceItem? thisPc)
    {
        _thisPc = thisPc;
        HasThisPc = thisPc is not null;

        if (thisPc is null)
        {
            PcName = settings.PcName;
            _savedPcName = settings.PcName;
            RebuildCommands(settings.AllowedCommands, settings.PasswordRequiredCommands);
            OnPropertyChanged(nameof(IsPcNameChanged));
            OnPropertyChanged(nameof(DeviceSettingsStatus));
            RebuildActivity();
            return;
        }

        var pendingName = settings.PcNameNeedsSync;
        var pendingCommands = settings.AllowedCommandsNeedSync;
        var pendingPasswords = settings.PasswordRequiredCommandsNeedSync;
        IReadOnlyList<string> serverAllowed = thisPc.AllowedCommands.Count == 0
            ? CommandTypes.All.ToArray()
            : thisPc.AllowedCommands;

        PcName = pendingName ? settings.PcName : thisPc.DisplayName;
        _savedPcName = PcName;
        var serverPasswords = thisPc.PasswordRequiredCommands;
        RebuildCommands(
            pendingCommands ? settings.AllowedCommands : serverAllowed,
            pendingPasswords ? settings.PasswordRequiredCommands : serverPasswords);

        if (!pendingName)
        {
            settings.SavePcName(PcName, needsSync: false);
        }

        if (!pendingCommands)
        {
            settings.SaveAllowedCommands(serverAllowed, needsSync: false);
        }

        if (!pendingPasswords)
        {
            settings.SavePasswordRequiredCommands(serverPasswords, needsSync: false);
        }

        if (pendingName || pendingCommands || pendingPasswords)
        {
            await SyncDeviceSettingsAsync(pendingName, pendingCommands, pendingPasswords);
        }

        OnPropertyChanged(nameof(IsPcNameChanged));
        OnPropertyChanged(nameof(DeviceSettingsStatus));
        RebuildActivity();
    }

    private void RebuildCommands(IReadOnlyList<string> allowed, IReadOnlyList<string> passwordRequired)
    {
        Commands.Clear();

        foreach (var type in CommandTypes.All)
        {
            Commands.Add(new CommandRow
            {
                Type = type,
                Name = ShellViewModel.Describe(type),
                IconKey = ShellViewModel.IconFor(type),
                Accepted = allowed.Contains(type),
                AsksForPassword = passwordRequired.Contains(type),
            });
        }
    }

    public void RebuildActivity()
    {
        Activity.Clear();

        foreach (var command in devices.RecentCommands.Take(50))
        {
            var device = devices.Items.FirstOrDefault(d => d.Id == command.DeviceId);

            Activity.Add(new ActivityRow(
                Event: ShellViewModel.Describe(command.Type),
                Time: ShellViewModel.DescribeMoment(command.IssuedAt, settings.Use24HourClock),
                Source: device?.DisplayName ?? "That PC",
                Outcome: DevicesViewModel.OutcomeOf(command.Status, command.ResultMessage),
                Tone: DevicesViewModel.ToneOf(command.Status)));
        }

        OnPropertyChanged(nameof(ActivityCount));
        OnPropertyChanged(nameof(HasActivity));
    }

    partial void OnReminderBackgroundChanged(string value)
    {
        if (!_isLoading)
        {
            settings.ReminderBackground = value;
        }
        RebuildSwatches();
    }

    partial void OnReminderForegroundChanged(string value)
    {
        if (!_isLoading)
        {
            settings.ReminderForeground = value;
        }
        RebuildSwatches();
    }

    partial void OnStartWithWindowsChanged(bool value)
    {
        if (_isLoading)
        {
            return;
        }

        if (!startup.Set(value))
        {
            // The registry refused. Say so rather than leaving a switch on that
            // did nothing.
            StatusMessage = "Windows would not let PCConnect change its startup setting.";
            logger.LogWarning("Could not set the Run key to {Value}", value);
            var previousLoading = _isLoading;
            _isLoading = true;
            try
            {
                StartWithWindows = startup.IsEnabled;
            }
            finally
            {
                _isLoading = previousLoading;
            }
        }
        else
        {
            StatusMessage = string.Empty;
        }
    }

    private void RebuildSwatches()
    {
        Sync(TextSwatches, TextPresets, ReminderForeground);
        Sync(BackgroundSwatches, BackgroundPresets, ReminderBackground);
        OnPropertyChanged(nameof(IsCustomTextColour));
        OnPropertyChanged(nameof(IsCustomBackgroundColour));
    }

    private static void Sync(ObservableCollection<Swatch> target, IReadOnlyList<string> presets, string selected)
    {
        if (target.Count == 0)
        {
            foreach (var colour in presets)
            {
                target.Add(new Swatch { Colour = colour });
            }
        }

        foreach (var swatch in target)
        {
            swatch.IsSelected = string.Equals(swatch.Colour, selected, StringComparison.OrdinalIgnoreCase);
        }
    }

    [RelayCommand]
    private void PickTextColour(string? colour)
    {
        if (!string.IsNullOrWhiteSpace(colour)) ReminderForeground = colour;
    }

    [RelayCommand]
    private void PickBackgroundColour(string? colour)
    {
        if (!string.IsNullOrWhiteSpace(colour)) ReminderBackground = colour;
    }

    [RelayCommand]
    private void ToggleActivity()
    {
        IsActivityOpen = !IsActivityOpen;
        if (IsActivityOpen)
        {
            _ = devices.RefreshCommandsQuietlyAsync();
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task RenameThisPcAsync()
    {
        if (!IsPcNameChanged)
        {
            return;
        }

        var name = PcName.Trim();
        settings.SavePcName(name, needsSync: true);
        _savedPcName = name;
        OnPropertyChanged(nameof(IsPcNameChanged));
        OnPropertyChanged(nameof(DeviceSettingsStatus));

        if (_thisPc is null)
        {
            StatusMessage = "Saved on this PC. It will sync when this PC is linked to the account.";
            return;
        }

        await SyncDeviceSettingsAsync(syncName: true, syncCommands: false, syncPasswords: false);
    }

    /// <summary>
    /// Turns a command on or off for this PC.
    ///
    /// This is the account's allow-list, sent to the server. The agent keeps its
    /// own, independent of it — a compromised server still cannot make an agent
    /// run something the agent does not allow (ADR-0012).
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ToggleAcceptedAsync(CommandRow? row)
    {
        if (row is null)
        {
            return;
        }

        row.Accepted = !row.Accepted;

        // A command this PC will not accept can never reach a password prompt.
        // Clear the dependent setting as well as disabling its switch in the UI.
        if (!row.Accepted)
        {
            row.AsksForPassword = false;
        }

        var allowed = Commands.Where(c => c.Accepted).Select(c => c.Type).ToList();
        var passwordRequired = Commands.Where(c => c.Accepted && c.AsksForPassword).Select(c => c.Type).ToList();
        settings.SaveAllowedCommands(allowed, needsSync: true);
        settings.SavePasswordRequiredCommands(passwordRequired, needsSync: true);
        OnPropertyChanged(nameof(DeviceSettingsStatus));

        if (_thisPc is null)
        {
            StatusMessage = "Saved on this PC. It will sync when this PC is linked to the account.";
            return;
        }

        await SyncDeviceSettingsAsync(syncName: false, syncCommands: true, syncPasswords: true);
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task TogglePasswordRequiredAsync(CommandRow? row)
    {
        if (row is null || !row.Accepted)
        {
            return;
        }

        row.AsksForPassword = !row.AsksForPassword;

        var passwordRequired = Commands.Where(c => c.AsksForPassword).Select(c => c.Type).ToList();
        settings.SavePasswordRequiredCommands(passwordRequired, needsSync: true);
        OnPropertyChanged(nameof(DeviceSettingsStatus));

        if (_thisPc is null)
        {
            StatusMessage = "Saved on this PC. It will sync when this PC is linked to the account.";
            return;
        }

        await SyncDeviceSettingsAsync(syncName: false, syncCommands: false, syncPasswords: true);
    }

    private async Task SyncDeviceSettingsAsync(bool syncName, bool syncCommands, bool syncPasswords)
    {
        if (_thisPc is null)
        {
            return;
        }

        lock (_deviceSyncGate)
        {
            if (syncName) _pendingSyncName = true;
            if (syncCommands) _pendingSyncCommands = true;
            if (syncPasswords) _pendingSyncPasswords = true;
        }

        // Optimistically update the in-memory device immediately so switching
        // pages or viewing activity reflects changes in 0ms without a reload.
        var optimistic = new DeviceResponse(
            Id: _thisPc.Id,
            DisplayName: settings.PcName,
            Platform: _thisPc.Platform,
            OsVersion: _thisPc.OsVersion,
            AgentVersion: string.Empty,
            Status: "active",
            IsOnline: _thisPc.IsOnline,
            LastSeenAt: _thisPc.LastSeenAt,
            PairedAt: DateTimeOffset.UtcNow,
            AllowedCommands: settings.AllowedCommands,
            PasswordRequiredCommands: settings.PasswordRequiredCommands);
        _thisPc = new DeviceItem(optimistic, settings.Use24HourClock);
        devices.ApplyUpdatedDevice(optimistic);

        if (!await _deviceSyncLock.WaitAsync(0))
        {
            // An in-flight PATCH will drain the newly queued flags right after it finishes.
            return;
        }

        try
        {
            while (true)
            {
                bool sendName;
                bool sendCommands;
                bool sendPasswords;
                string? sentName;
                IReadOnlyList<string>? sentAllowed;
                IReadOnlyList<string>? sentPasswords;

                lock (_deviceSyncGate)
                {
                    sendName = _pendingSyncName;
                    sendCommands = _pendingSyncCommands;
                    sendPasswords = _pendingSyncPasswords;
                    _pendingSyncName = false;
                    _pendingSyncCommands = false;
                    _pendingSyncPasswords = false;
                }

                if (!sendName && !sendCommands && !sendPasswords)
                {
                    break;
                }

                if (_thisPc is null)
                {
                    break;
                }

                sentName = sendName ? settings.PcName : null;
                sentAllowed = sendCommands ? settings.AllowedCommands.ToArray() : null;
                sentPasswords = sendPasswords ? settings.PasswordRequiredCommands.ToArray() : null;

                var updated = await api.UpdateDeviceAsync(_thisPc.Id, new UpdateDeviceRequest(
                    DisplayName: sentName,
                    AllowedCommands: sentAllowed,
                    PasswordRequiredCommands: sentPasswords));

                if (sendName && string.Equals(settings.PcName, sentName, StringComparison.Ordinal))
                {
                    settings.SavePcName(sentName!, needsSync: false);
                }

                if (sendCommands && sentAllowed is not null && settings.AllowedCommands.SequenceEqual(sentAllowed, StringComparer.Ordinal))
                {
                    settings.SaveAllowedCommands(sentAllowed, needsSync: false);
                }

                if (sendPasswords && sentPasswords is not null && settings.PasswordRequiredCommands.SequenceEqual(sentPasswords, StringComparer.Ordinal))
                {
                    settings.SavePasswordRequiredCommands(sentPasswords, needsSync: false);
                }

                if (updated is not null)
                {
                    bool hasNewerPending;
                    lock (_deviceSyncGate)
                    {
                        hasNewerPending = _pendingSyncName || _pendingSyncCommands || _pendingSyncPasswords;
                    }

                    if (!hasNewerPending)
                    {
                        _thisPc = new DeviceItem(updated, settings.Use24HourClock);
                        devices.ApplyUpdatedDevice(updated);
                    }
                }

                StatusMessage = string.Empty;
            }
        }
        catch (Exception ex) when (ex is PcConnectApiException or HttpRequestException or TaskCanceledException)
        {
            // Keep the local value. It remains editable and is retried the next
            // time this PC is resolved instead of snapping the control back.
            StatusMessage = "Saved on this PC. Account sync will retry when the connection returns.";
            logger.LogWarning(ex, "Device settings sync failed");
        }
        finally
        {
            _deviceSyncLock.Release();
        }

        OnPropertyChanged(nameof(DeviceSettingsStatus));
    }

    // ── Google Calendar integration ──────────────────────────────────────────

    public async Task LoadGoogleCalendarAsync(CancellationToken ct = default)
    {
        try
        {
            var status = await api.GetGoogleCalendarStatusAsync(ct);
            if (status is not null)
            {
                ApplyGoogleCalendarStatus(status);
            }
        }
        catch (Exception ex) when (ex is PcConnectApiException or HttpRequestException or TaskCanceledException)
        {
            logger.LogDebug(ex, "Google Calendar status load failed");
        }
    }

    public void ResetGoogleCalendar()
    {
        CancelGoogleCalendarPoll();
        _lastGoogleCalendarStatus = null;
        IsGoogleCalendarConfigured = false;
        IsGoogleCalendarConnected = false;
        IsGoogleCalendarBusy = false;
        GoogleCalendarEmail = string.Empty;
        GoogleCalendarStatusSummary = string.Empty;
        GoogleCalendarError = string.Empty;
        GoogleCalendarSyncEnabled = true;
        GoogleCalendars.Clear();
        GoogleCalendarConnectionChanged?.Invoke(false);
    }

    public void RefreshFormattedTimes()
    {
        RebuildActivity();
        if (_lastGoogleCalendarStatus is { IsConnected: true } gcal)
        {
            ApplyGoogleCalendarStatus(gcal);
        }
    }

    public void ApplyGoogleCalendarStatus(GoogleCalendarStatusResponse status)
    {
        _lastGoogleCalendarStatus = status;
        IsGoogleCalendarConfigured = status.IsConfigured;
        IsGoogleCalendarConnected = status.IsConnected;
        GoogleCalendarEmail = status.GoogleEmail ?? string.Empty;
        GoogleCalendarSyncEnabled = status.SyncEnabled;
        GoogleCalendarError = status.LastSyncError ?? string.Empty;
        GoogleCalendarConnectionChanged?.Invoke(status.IsConnected);

        if (!status.IsConnected)
        {
            GoogleCalendarStatusSummary = string.Empty;
            GoogleCalendars.Clear();
            return;
        }

        var parts = new List<string>();
        if (status.LastSyncedAt is { } synced)
        {
            parts.Add($"Last synced {ShellViewModel.DescribeMoment(synced, settings.Use24HourClock)}");
        }
        else
        {
            parts.Add("Initial sync pending");
        }

        parts.Add(status.ImportedReminderCount == 1
            ? "1 imported reminder"
            : $"{status.ImportedReminderCount} imported reminders");
        GoogleCalendarStatusSummary = string.Join(" · ", parts);

        GoogleCalendars.Clear();
        foreach (var cal in status.Calendars)
        {
            GoogleCalendars.Add(new GoogleCalendarRow(cal.Id, cal.Summary, cal.IsPrimary, cal.IsSelected, cal.ColorHex));
        }
    }

    [RelayCommand]
    private async Task ConnectGoogleCalendarAsync()
    {
        if (IsGoogleCalendarBusy)
        {
            return;
        }

        IsGoogleCalendarBusy = true;
        GoogleCalendarError = string.Empty;

        try
        {
            var connect = await api.ConnectGoogleCalendarAsync("desktop");
            if (connect is null || string.IsNullOrWhiteSpace(connect.AuthorizationUrl))
            {
                GoogleCalendarError = "Could not start Google Calendar sign-in.";
                return;
            }

            Process.Start(new ProcessStartInfo(connect.AuthorizationUrl) { UseShellExecute = true });
            GoogleCalendarStatusSummary = "Complete Google sign-in in your browser...";
            StartGoogleCalendarAuthPolling();
        }
        catch (Exception ex) when (ex is PcConnectApiException or HttpRequestException or TaskCanceledException)
        {
            GoogleCalendarError = ex is PcConnectApiException ? ex.Message : "Could not reach the PCConnect server.";
            logger.LogWarning(ex, "Could not start Google Calendar OAuth");
        }
        catch (Exception ex)
        {
            GoogleCalendarError = "Could not open your browser to connect Google Calendar.";
            logger.LogWarning(ex, "Could not open browser for Google Calendar OAuth");
        }
        finally
        {
            IsGoogleCalendarBusy = false;
        }
    }

    private void StartGoogleCalendarAuthPolling()
    {
        CancelGoogleCalendarPoll();
        var cts = new CancellationTokenSource();
        _googleAuthPollCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                for (var attempt = 0; attempt < 40 && !cts.IsCancellationRequested; attempt++)
                {
                    await Task.Delay(TimeSpan.FromSeconds(3), cts.Token);
                    var status = await api.GetGoogleCalendarStatusAsync(cts.Token);
                    if (status is { IsConnected: true })
                    {
                        UiDispatcher.Run(() => ApplyGoogleCalendarStatus(status));
                        if (RemindersRefreshRequested is { } refresh)
                        {
                            await UiDispatcher.RunAsync(() => refresh());
                        }

                        return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Cancelled by disconnect, sign-out, or a newer connect attempt.
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Google Calendar auth polling ended");
            }
        }, cts.Token);
    }

    private void CancelGoogleCalendarPoll()
    {
        var previous = Interlocked.Exchange(ref _googleAuthPollCts, null);
        if (previous is not null)
        {
            previous.Cancel();
            previous.Dispose();
        }
    }

    [RelayCommand]
    private async Task SyncGoogleCalendarAsync()
    {
        if (IsGoogleCalendarBusy || !IsGoogleCalendarConnected)
        {
            return;
        }

        IsGoogleCalendarBusy = true;
        GoogleCalendarError = string.Empty;

        try
        {
            var result = await api.SyncGoogleCalendarAsync();
            if (result is not null)
            {
                ApplyGoogleCalendarStatus(result.Status);
                GoogleCalendarStatusSummary =
                    $"Synced ({result.Created} added, {result.Updated} updated) · {result.Status.ImportedReminderCount} active";
                if (RemindersRefreshRequested is { } refresh)
                {
                    await refresh();
                }
            }
        }
        catch (Exception ex) when (ex is PcConnectApiException or HttpRequestException or TaskCanceledException)
        {
            GoogleCalendarError = ex is PcConnectApiException ? ex.Message : "Could not reach the PCConnect server.";
            logger.LogWarning(ex, "Google Calendar sync failed");
        }
        finally
        {
            IsGoogleCalendarBusy = false;
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ToggleGoogleCalendarSyncAsync()
    {
        if (!IsGoogleCalendarConnected)
        {
            return;
        }

        var previous = GoogleCalendarSyncEnabled;
        var next = !previous;
        GoogleCalendarSyncEnabled = next;
        GoogleCalendarError = string.Empty;

        await _gcalUpdateLock.WaitAsync();
        try
        {
            var updated = await api.UpdateGoogleCalendarAsync(new UpdateGoogleCalendarRequest(SyncEnabled: next));
            if (updated is not null)
            {
                ApplyGoogleCalendarStatus(updated);
                if (next && RemindersRefreshRequested is { } refresh)
                {
                    await refresh();
                }
            }
        }
        catch (Exception ex) when (ex is PcConnectApiException or HttpRequestException or TaskCanceledException)
        {
            GoogleCalendarSyncEnabled = previous;
            GoogleCalendarError = ex is PcConnectApiException ? ex.Message : "Could not reach the PCConnect server.";
            logger.LogWarning(ex, "Google Calendar sync toggle failed");
        }
        finally
        {
            _gcalUpdateLock.Release();
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ToggleGoogleCalendarItemAsync(GoogleCalendarRow? row)
    {
        if (row is null || !IsGoogleCalendarConnected)
        {
            return;
        }

        var previous = row.IsSelected;
        var nextIds = GoogleCalendars
            .Where(c => ReferenceEquals(c, row) ? !previous : c.IsSelected)
            .Select(c => c.Id)
            .ToList();

        if (nextIds.Count == 0 && GoogleCalendarSyncEnabled)
        {
            GoogleCalendarError = "Select at least one calendar to sync, or turn automatic sync off.";
            return;
        }

        row.IsSelected = !previous;
        GoogleCalendarError = string.Empty;

        await _gcalUpdateLock.WaitAsync();
        try
        {
            var latestIds = GoogleCalendars.Where(c => c.IsSelected).Select(c => c.Id).ToList();
            if (latestIds.Count == 0 && GoogleCalendarSyncEnabled)
            {
                row.IsSelected = previous;
                GoogleCalendarError = "Select at least one calendar to sync, or turn automatic sync off.";
                return;
            }

            var updated = await api.UpdateGoogleCalendarAsync(
                new UpdateGoogleCalendarRequest(SelectedCalendarIds: latestIds));
            if (updated is not null)
            {
                ApplyGoogleCalendarStatus(updated);
                if (RemindersRefreshRequested is { } refresh)
                {
                    await refresh();
                }
            }
        }
        catch (Exception ex) when (ex is PcConnectApiException or HttpRequestException or TaskCanceledException)
        {
            row.IsSelected = previous;
            GoogleCalendarError = ex is PcConnectApiException ? ex.Message : "Could not reach the PCConnect server.";
            logger.LogWarning(ex, "Google Calendar selection update failed");
        }
        finally
        {
            _gcalUpdateLock.Release();
        }
    }

    [RelayCommand]
    private async Task DisconnectGoogleCalendarAsync()
    {
        if (IsGoogleCalendarBusy || !IsGoogleCalendarConnected)
        {
            return;
        }

        IsGoogleCalendarBusy = true;
        GoogleCalendarError = string.Empty;
        CancelGoogleCalendarPoll();

        try
        {
            await api.DisconnectGoogleCalendarAsync(keepImportedReminders: false);
            var isConfigured = IsGoogleCalendarConfigured;
            ResetGoogleCalendar();
            IsGoogleCalendarConfigured = isConfigured;
            if (RemindersRefreshRequested is { } refresh)
            {
                await refresh();
            }
        }
        catch (Exception ex) when (ex is PcConnectApiException or HttpRequestException or TaskCanceledException)
        {
            GoogleCalendarError = ex is PcConnectApiException ? ex.Message : "Could not reach the PCConnect server.";
            logger.LogWarning(ex, "Google Calendar disconnect failed");
        }
        finally
        {
            IsGoogleCalendarBusy = false;
        }
    }
}

public sealed partial class GoogleCalendarRow(string id, string summary, bool isPrimary, bool isSelected, string? colorHex = null) : ObservableObject
{
    public string Id { get; } = id;

    public string Summary { get; } = summary;

    public bool IsPrimary { get; } = isPrimary;

    public string ColorHex { get; } = string.IsNullOrWhiteSpace(colorHex) ? "#4285F4" : colorHex;

    public string DisplayLabel => IsPrimary ? $"{Summary} (Primary)" : Summary;

    [ObservableProperty]
    private bool _isSelected = isSelected;
}
