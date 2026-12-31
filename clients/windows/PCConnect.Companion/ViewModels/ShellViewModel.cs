using System.Collections.ObjectModel;
using System.Globalization;
using System.Net.Http;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PCConnect.Client;
using PCConnect.Agent.Execution;
using PCConnect.Companion.Services;
using PCConnect.Core.Contracts;
using PCConnect.Core.Domain;

namespace PCConnect.Companion.ViewModels;

public partial class ShellViewModel(
    PcConnectClient api,
    PcConnectRealtimeClient realtime,
    CompanionSettings settings,
    ProvisioningPipeClient provisioning,
    DevicesViewModel devices,
    RemindersViewModel reminders,
    AccountViewModel account,
    SettingsViewModel appSettings,
    ILogger<ShellViewModel> logger,
    ReminderSnoozeService? snoozeService = null,
    ReminderOfflineStore? offlineStore = null,
    DesktopSelfUpdater? selfUpdater = null) : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowFloatingReminderToast))]
    private bool _isSignedIn;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private string _email = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUpdateBannerVisible))]
    private string _updateNotice = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUpdateBannerVisible))]
    private bool _isUpdateRequired;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUpdateBannerVisible))]
    private bool _isUpdateAvailable;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUpdateBannerVisible))]
    private string _availableUpdateVersion = string.Empty;

    [ObservableProperty]
    private string _updateDownloadUrl = DefaultDesktopDownloadUrl;

    [ObservableProperty]
    private bool _isUpdatePromptOpen;

    [ObservableProperty]
    private bool _isDownloadingUpdate;

    [ObservableProperty]
    private int _updateDownloadProgress;

    [ObservableProperty]
    private string _updateDownloadStatus = string.Empty;

    [ObservableProperty]
    private string _updateReleaseNotes = string.Empty;

    public string CurrentVersion => api.Options.ClientVersion;

    public bool IsUpdateBannerVisible =>
        !string.IsNullOrWhiteSpace(UpdateNotice) &&
        (IsUpdateRequired ||
         IsDownloadingUpdate ||
         (IsUpdateAvailable &&
          !string.Equals(settings.DismissedUpdateVersion, AvailableUpdateVersion, StringComparison.OrdinalIgnoreCase)));

    public event Action? ShutdownForUpdateRequested;

    private const string DefaultDesktopDownloadUrl = "https://pcconnect.adamdeveloping.co.uk/download";
    private readonly SemaphoreSlim _updateCheckLock = new(1, 1);
    private DateTimeOffset _lastUpdateCheckUtc = DateTimeOffset.MinValue;
    private DesktopReleaseInfo? _latestDesktopRelease;
    private CancellationTokenSource? _updateDownloadCts;
    private string _promptedUpdateVersion = string.Empty;

    [ObservableProperty]
    private bool _isRealtimeConnected;

    /// <summary>Which of the four sidebar pages is showing.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowFloatingReminderToast))]
    private CompanionPage _page = CompanionPage.ThisPc;

    public void ResetTransientWindowState()
    {
        IsAccountMenuOpen = false;
        IsEventDetailOpen = false;
        devices.IsLogOpen = false;
        reminders.ExitSelectionMode();
        reminders.ShowCompletedReminders = false;
        reminders.RefreshUntouchedDefaultScheduleIfPast();
        Page = CompanionPage.ThisPc;
    }

    /// <summary>The PC this app is running on, once it has been recognised.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ThisPcName))]
    [NotifyPropertyChangedFor(nameof(HasThisPc))]
    private DeviceItem? _thisPc;

    [ObservableProperty]
    private string _weekSummary = string.Empty;

    [ObservableProperty]
    private DayColumn _todayColumn = new(DateTime.Today.ToString("ddd", CultureInfo.CurrentCulture), "", true, []);

    [ObservableProperty]
    private string _lastCommandSummary = "Nothing yet";

    [ObservableProperty]
    private bool _isAccountMenuOpen;

    [ObservableProperty]
    private EventDetailModalViewModel? _activeEventDetail;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowFloatingReminderToast))]
    private bool _isEventDetailOpen;

    public bool ShowFloatingReminderToast =>
        IsSignedIn &&
        !string.IsNullOrEmpty(reminders.StatusMessage) &&
        (Page != CompanionPage.Reminders || IsEventDetailOpen);

    public event Action? EventDetailOpenRequested;
    public event Action? EventDetailCloseRequested;
    public event Action? StartupHydrated;

    /// <summary>
    /// Becomes true once the initial signed-in startup load (reminders, current-week
    /// recurring occurrences, and this PC's device identity) has completed so
    /// missed-reminder catch-up evaluates with complete device & occurrence state.
    /// </summary>
    public bool IsStartupHydrated { get; private set; }

    public DevicesViewModel Devices => devices;

    public RemindersViewModel Reminders => reminders;

    public AccountViewModel Account => account;

    public SettingsViewModel AppSettings => appSettings;

    /// <summary>The seven days of reminders that will show on this screen.</summary>
    public ObservableCollection<DayColumn> Week { get; } = [];

    public string ThisPcName => ThisPc?.DisplayName ?? (!string.IsNullOrWhiteSpace(settings.PcName) ? settings.PcName : Environment.MachineName);

    public bool HasThisPc => ThisPc is not null;

    public string Today => $"{DateTime.Now.ToString("dddd d MMMM", CultureInfo.CurrentCulture)} · {TimeFormatting.FormatTime(DateTime.Now, settings.Use24HourClock)}";

    private DispatcherTimer? _clockTimer;
    private string _lastFormattedToday = string.Empty;
    private DateOnly _lastDate = DateOnly.FromDateTime(DateTime.Today);
    private bool _isRemindersHooked;
    private bool _isSnoozeHooked;
    private bool _isDevicesHooked;
    private bool _isSettingsHooked;
    private bool _isRealtimeSubscribed;
    private bool _isInitialisingSignIn;
    private bool _weekRebuildPending;
    private volatile bool _hasAttemptedInitialRealtimeConnect;
    private DateTimeOffset _lastQuietCommandRefreshUtc = DateTimeOffset.MinValue;
    private readonly Dictionary<string, (string? Rrule, DateTimeOffset DueAt, string? Timezone, DateTimeOffset? RecurrenceUntil)> _syncedRecurringSchedules =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _inFlightDetailMutations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _lastDetailMutationUtc = new(StringComparer.Ordinal);

    public void WarmSession()
    {
        if (!IsSignedIn)
        {
            return;
        }

        _ = api.WarmAccessTokenAsync();
        if (DateTimeOffset.UtcNow - _lastQuietCommandRefreshUtc >= TimeSpan.FromSeconds(5))
        {
            _lastQuietCommandRefreshUtc = DateTimeOffset.UtcNow;
            _ = devices.RefreshCommandsQuietlyAsync();
        }
        if (!realtime.IsConnected && _hasAttemptedInitialRealtimeConnect)
        {
            _ = realtime.PollIfUnhealthyAsync();
        }
    }

    public void OnSessionResumed()
    {
        if (!IsSignedIn)
        {
            return;
        }

        _lastQuietCommandRefreshUtc = DateTimeOffset.UtcNow;
        _ = api.WarmAccessTokenAsync();
        _ = devices.RefreshCommandsQuietlyAsync(queueIfBusy: true);
        if (!realtime.IsConnected && _hasAttemptedInitialRealtimeConnect)
        {
            _ = realtime.PollIfUnhealthyAsync();
        }
    }

    private void EnsureRemindersHooked()
    {
        if (_isRemindersHooked)
        {
            return;
        }

        _isRemindersHooked = true;
        reminders.ItemsChanged += () =>
        {
            RequestRebuildWeek();
            if (IsSignedIn && !_isInitialisingSignIn)
            {
                _ = RefreshChangedRecurringOccurrencesAsync();
            }
        };
        reminders.OccurrencesChanged += RequestRebuildWeek;
        reminders.LocalIdMapped += (localId, created) => UiDispatcher.Run(() =>
        {
            if (ActiveEventDetail is not null && string.Equals(ActiveEventDetail.Id, localId, StringComparison.Ordinal))
            {
                ActiveEventDetail.Id = created.Id;
            }

            RequestRebuildWeek();
            if (!string.IsNullOrEmpty(created.Rrule))
            {
                _ = RefreshChangedRecurringOccurrencesAsync();
            }
        });
        if (snoozeService is not null && !_isSnoozeHooked)
        {
            _isSnoozeHooked = true;
            snoozeService.ReminderSnoozed += _ =>
            {
                if (snoozeService.IsBatchUpdating)
                {
                    return;
                }

                RequestRebuildWeek();
                UiDispatcher.Run(RefreshActiveEventDetailSnoozeState);
            };
            snoozeService.ReminderBatchSnoozed += _ =>
            {
                RequestRebuildWeek();
                UiDispatcher.Run(RefreshActiveEventDetailSnoozeState);
            };
            snoozeService.ReminderUnsnoozed += _ =>
            {
                if (snoozeService.IsBatchUpdating)
                {
                    return;
                }

                RequestRebuildWeek();
                UiDispatcher.Run(RefreshActiveEventDetailSnoozeState);
            };
            snoozeService.ReminderBatchUnsnoozed += () =>
            {
                RequestRebuildWeek();
                UiDispatcher.Run(RefreshActiveEventDetailSnoozeState);
            };
        }
        reminders.SelectedRangeChanged += (fromUtc, toUtc) =>
        {
            if (IsSignedIn && !_isInitialisingSignIn)
            {
                _ = FetchOccurrencesRangeAsync(fromUtc, toUtc);
            }
        };
        reminders.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(RemindersViewModel.StatusMessage))
            {
                UiDispatcher.Run(() => OnPropertyChanged(nameof(ShowFloatingReminderToast)));
            }
        };
        reminders.ManualRefreshRequested += () =>
        {
            if (DateTimeOffset.UtcNow - _lastUpdateCheckUtc >= TimeSpan.FromMinutes(15))
            {
                _ = CheckForUpdatesAsync(manual: false);
            }
        };
    }

    public void StartClock()
    {
        if (_clockTimer is not null) return;

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null) return;

        _clockTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Normal, (_, _) => OnClockTick(), dispatcher);
        _clockTimer.Start();
    }

    public void StopClock()
    {
        _clockTimer?.Stop();
        _clockTimer = null;
    }

    public void OnClockTick()
    {
        var currentFormatted = Today;
        if (currentFormatted != _lastFormattedToday)
        {
            _lastFormattedToday = currentFormatted;
            OnPropertyChanged(nameof(Today));
        }

        var currentDate = DateOnly.FromDateTime(DateTime.Today);
        if (currentDate != _lastDate)
        {
            _lastDate = currentDate;
            RebuildWeek();
            RefreshLastCommand();
            devices.RefreshFormattedTimes();
            appSettings.RefreshFormattedTimes();
        }
    }

    /// <summary>
    /// Startup: resolve the backend, check whether this build is still
    /// supported, and restore the session if there is one (06 §1).
    /// </summary>
    public async Task InitialiseAsync()
    {
        EnsureRemindersHooked();
        settings.Load();
        appSettings.Load();
        if (string.IsNullOrWhiteSpace(Email) && !string.IsNullOrWhiteSpace(settings.LastEmail))
        {
            Email = settings.LastEmail;
        }
        StartClock();

        if (!_isSettingsHooked)
        {
            _isSettingsHooked = true;
            appSettings.RemindersRefreshRequested += () => reminders.LoadAsync();
            appSettings.GoogleCalendarConnectionChanged += connected => reminders.NotifyGoogleCalendarConnected(connected);
            appSettings.UpdateCheckRequested += () => CheckForUpdatesAsync(manual: true);
            appSettings.StartUpdateRequested += StartUpdateAsync;
            appSettings.CancelUpdateRequested += CancelUpdateDownload;
            appSettings.OpenUpdateDownloadRequested += OpenUpdateDownload;
            reminders.GoogleCalendarStatusUpdated += status => UiDispatcher.Run(() => appSettings.ApplyGoogleCalendarStatus(status));
            settings.TimeFormatChanged += () => UiDispatcher.Run(() =>
            {
                OnPropertyChanged(nameof(Today));
                RefreshLastCommand();
                RebuildWeek();
                devices.RefreshFormattedTimes();
                appSettings.RefreshFormattedTimes();
            });

            api.SignedOut += () => _ = UiDispatcher.RunAsync(async () =>
            {
                IsStartupHydrated = false;
                IsSignedIn = false;
                IsAccountMenuOpen = false;
                _hasAttemptedInitialRealtimeConnect = false;
                IsRealtimeConnected = false;
                appSettings.ResetGoogleCalendar();
                StatusMessage = "Your session has ended. Sign in again.";

                try { await realtime.DisposeAsync(); }
                catch { /* best-effort */ }
            });
        }

        await CheckForUpdatesAsync(manual: false);

        try
        {
            // Restoring a session needs the network, so it fails the same way
            // discovery does when the server is unreachable. When offline with a
            // saved DPAPI refresh token, open into offline mode using cached data
            // and auto-sync when internet returns.
            if (await api.GetAccessTokenAsync() is not null)
            {
                StatusMessage = string.Empty;
                await OnSignedInAsync();
            }
            else if (offlineStore is not null && await api.HasStoredSessionAsync())
            {
                StatusMessage = "Offline — reminders remain available and will sync when connected.";
                await OnSignedInAsync();
            }
        }
        catch (Exception ex) when (ex is PcConnectApiException or HttpRequestException or TaskCanceledException)
        {
            if (offlineStore is not null &&
                ReminderOfflineStore.IsTransientOffline(ex) &&
                await api.HasStoredSessionAsync())
            {
                logger.LogInformation("Starting companion in offline mode from cached session");
                StatusMessage = "Offline — reminders remain available and will sync when connected.";
                await OnSignedInAsync();
            }
            else
            {
                StatusMessage = "Could not reach the PCConnect server.";
                logger.LogWarning(ex, "Could not restore the session at startup");
            }
        }
    }

    [RelayCommand]
    private void Navigate(CompanionPage page)
    {
        Page = page;
        IsAccountMenuOpen = false;
        if (!IsSignedIn)
        {
            return;
        }

        if (page == CompanionPage.Settings)
        {
            _ = appSettings.LoadGoogleCalendarAsync();
            _ = devices.RefreshCommandsQuietlyAsync();
        }
        else if (page == CompanionPage.OtherPcs)
        {
            _ = devices.RefreshCommandsQuietlyAsync();
        }
    }

    [RelayCommand]
    private void ToggleAccountMenu() => IsAccountMenuOpen = !IsAccountMenuOpen;

    [RelayCommand]
    private async Task SignInAsync(object? parameter)
    {
        var password = parameter as string ?? string.Empty;

        if (string.IsNullOrWhiteSpace(Email) || password.Length == 0)
        {
            StatusMessage = "Enter your email address and password.";
            return;
        }

        IsBusy = true;
        StatusMessage = string.Empty;

        try
        {
            // The plaintext goes over TLS. This client does not hash it: while a
            // client hashes, the hash is the password (S1-03).
            await api.LoginAsync(Email.Trim(), password);
            settings.LastEmail = Email.Trim();
            await OnSignedInAsync();
        }
        catch (PcConnectApiException ex)
        {
            StatusMessage = ex.Message;
            logger.LogInformation("Sign-in failed: {Code}", ex.Code);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            StatusMessage = "Could not reach the PCConnect server.";
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Sign-in failed unexpectedly");
            StatusMessage = "Could not complete sign-in.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void OpenSignUp()
    {
        var baseUrl = api.Options.BaseAddress.TrimEnd('/');
        var signUpUrl = $"{baseUrl}/v2/site/sign-up";

        if (!Uri.TryCreate(signUpUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            StatusMessage = "Could not open the sign-up page.";
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = uri.AbsoluteUri,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not open browser for sign-up URL");
            StatusMessage = "Could not open your web browser.";
        }
    }

    private string BuildDefaultDownloadUrl()
    {
        var baseUrl = api.Options.BaseAddress?.Trim().TrimEnd('/');
        if (!string.IsNullOrWhiteSpace(baseUrl) &&
            Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps)
        {
            return $"{uri.GetLeftPart(UriPartial.Authority)}/download";
        }

        return DefaultDesktopDownloadUrl;
    }

    public async Task<bool> CheckForUpdatesAsync(bool manual = false)
    {
        if (!await _updateCheckLock.WaitAsync(0))
        {
            return false;
        }

        try
        {
            var discovery = await api.GetDiscoveryAsync();
            _lastUpdateCheckUtc = DateTimeOffset.UtcNow;

            if (discovery is null)
            {
                UiDispatcher.Run(() => appSettings.ApplyUpdateStatus(
                    api.Options.ClientVersion,
                    IsUpdateRequired,
                    IsUpdateAvailable,
                    AvailableUpdateVersion,
                    checkedNow: false,
                    checkFailed: true));
                return false;
            }

            var targetable = discovery.Capabilities.Contains("reminders.targets");
            var required = PcConnectClient.IsBelowMinimum(discovery, "desktop", api.Options.ClientVersion);
            var available = !required && PcConnectClient.IsUpdateAvailable(discovery, "desktop", api.Options.ClientVersion);
            var recommended = discovery.DesktopRelease?.Version ?? PcConnectClient.GetRecommendedVersion(discovery, "desktop") ?? string.Empty;
            var downloadUrl = PcConnectClient.GetSafeDownloadUrl(
                discovery,
                "desktop",
                discovery.DesktopRelease?.DownloadUrl ?? BuildDefaultDownloadUrl());
            var releaseNotes = discovery.DesktopRelease?.Notes?.Trim() ?? string.Empty;
            var desktopRelease = discovery.DesktopRelease;

            UiDispatcher.Run(() =>
            {
                reminders.IsTargetable = targetable;
                _latestDesktopRelease = desktopRelease;
                IsUpdateRequired = required;
                IsUpdateAvailable = available;
                AvailableUpdateVersion = recommended;
                UpdateDownloadUrl = downloadUrl;
                UpdateReleaseNotes = releaseNotes;

                if (manual && available)
                {
                    settings.DismissedUpdateVersion = string.Empty;
                    _promptedUpdateVersion = string.Empty;
                }

                if (required)
                {
                    var target = string.IsNullOrWhiteSpace(recommended) ? "the latest version" : recommended;
                    UpdateNotice =
                        $"This version of PCConnect ({api.Options.ClientVersion}) is no longer supported. " +
                        $"Update to {target} to keep using it.";
                }
                else if (available)
                {
                    UpdateNotice =
                        $"A new version of PCConnect (v{recommended}) is available. Would you like to update?";
                    var notDismissed = !string.Equals(settings.DismissedUpdateVersion, recommended, StringComparison.OrdinalIgnoreCase);
                    if (notDismissed && (manual || !string.Equals(_promptedUpdateVersion, recommended, StringComparison.OrdinalIgnoreCase)))
                    {
                        _promptedUpdateVersion = recommended;
                        IsUpdatePromptOpen = true;
                    }
                }
                else
                {
                    UpdateNotice = string.Empty;
                    IsUpdatePromptOpen = false;
                }

                OnPropertyChanged(nameof(IsUpdateBannerVisible));
                appSettings.ApplyUpdateStatus(
                    api.Options.ClientVersion,
                    required,
                    available,
                    recommended,
                    checkedNow: true);
            });

            return true;
        }
        catch (Exception ex) when (ex is PcConnectApiException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Discovery failed while checking for updates");
            UiDispatcher.Run(() =>
            {
                if (!IsSignedIn && string.IsNullOrWhiteSpace(StatusMessage))
                {
                    StatusMessage = "Could not reach the PCConnect server.";
                }

                appSettings.ApplyUpdateStatus(
                    api.Options.ClientVersion,
                    IsUpdateRequired,
                    IsUpdateAvailable,
                    AvailableUpdateVersion,
                    checkedNow: false,
                    checkFailed: true);
            });
            return false;
        }
        finally
        {
            _updateCheckLock.Release();
        }
    }

    [RelayCommand]
    private async Task StartUpdateAsync()
    {
        if (IsDownloadingUpdate)
        {
            return;
        }

        var release = _latestDesktopRelease;
        if (release is null && DesktopSelfUpdater.IsDirectExeRelease(null, UpdateDownloadUrl))
        {
            release = new DesktopReleaseInfo(
                Version: string.IsNullOrWhiteSpace(AvailableUpdateVersion) ? "latest" : AvailableUpdateVersion,
                DownloadUrl: UpdateDownloadUrl);
        }

        if (release is null || !DesktopSelfUpdater.IsDirectExeRelease(release, UpdateDownloadUrl))
        {
            IsUpdatePromptOpen = false;
            OpenUpdateDownload();
            return;
        }

        var updater = selfUpdater ?? new DesktopSelfUpdater();
        _updateDownloadCts?.Cancel();
        _updateDownloadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _updateDownloadCts = cts;

        IsDownloadingUpdate = true;
        UpdateDownloadProgress = 0;
        UpdateDownloadStatus = $"Downloading PCConnect v{release.Version}...";
        OnPropertyChanged(nameof(IsUpdateBannerVisible));
        appSettings.ApplyUpdateDownloadState(isDownloading: true, progress: 0, UpdateDownloadStatus);

        try
        {
            var progress = new Progress<int>(pct => UiDispatcher.Run(() =>
            {
                UpdateDownloadProgress = pct;
                UpdateDownloadStatus = $"Downloading PCConnect v{release.Version}... {pct}%";
                appSettings.ApplyUpdateDownloadState(isDownloading: true, progress: pct, UpdateDownloadStatus);
            }));

            var installerPath = await updater.DownloadAndVerifyInstallerAsync(release, progress, cts.Token);
            UpdateDownloadStatus = "Starting installer...";
            appSettings.ApplyUpdateDownloadState(isDownloading: true, progress: 100, UpdateDownloadStatus);
            DesktopSelfUpdater.LaunchInstaller(installerPath);
            IsUpdatePromptOpen = false;
            ShutdownForUpdateRequested?.Invoke();
        }
        catch (OperationCanceledException)
        {
            UpdateDownloadStatus = "Update download cancelled.";
            appSettings.ApplyUpdateDownloadState(isDownloading: false, progress: 0, UpdateDownloadStatus);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Direct desktop update failed");
            UpdateDownloadStatus = $"Could not download update: {ex.Message}";
            appSettings.ApplyUpdateDownloadState(isDownloading: false, progress: 0, UpdateDownloadStatus);
            IsUpdatePromptOpen = true;
        }
        finally
        {
            IsDownloadingUpdate = false;
            OnPropertyChanged(nameof(IsUpdateBannerVisible));
            if (ReferenceEquals(_updateDownloadCts, cts))
            {
                _updateDownloadCts = null;
            }
            cts.Dispose();
        }
    }

    [RelayCommand]
    private void CancelUpdateDownload() => _updateDownloadCts?.Cancel();

    [RelayCommand]
    private void OpenUpdateDownload()
    {
        var candidate = UpdateDownloadUrl;
        if (!PcConnectClient.IsSafeHttpsUrl(candidate))
        {
            candidate = BuildDefaultDownloadUrl();
        }

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            StatusMessage = "Could not open the update download page.";
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = uri.AbsoluteUri,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not open browser for update download URL");
            StatusMessage = "Could not open your web browser.";
        }
    }

    [RelayCommand]
    private void DismissUpdateBanner()
    {
        if (IsDownloadingUpdate)
        {
            CancelUpdateDownload();
            return;
        }

        IsUpdatePromptOpen = false;
        if (IsUpdateRequired || string.IsNullOrWhiteSpace(AvailableUpdateVersion))
        {
            return;
        }

        settings.DismissedUpdateVersion = AvailableUpdateVersion;
        OnPropertyChanged(nameof(IsUpdateBannerVisible));
    }

    [RelayCommand]
    private void OpenPasswordReset()
    {
        var baseUrl = api.Options.BaseAddress.TrimEnd('/');
        var resetUrl = $"{baseUrl}/v2/site/password-reset";

        if (!Uri.TryCreate(resetUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            StatusMessage = "Could not open the password reset page.";
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = uri.AbsoluteUri,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not open browser for password reset URL");
            StatusMessage = "Could not open your web browser.";
        }
    }

    [RelayCommand]
    private async Task SignOutAsync()
    {
        try
        {
            await api.LogoutAsync();
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Server logout request did not complete");
        }

        offlineStore?.Clear();
        IsStartupHydrated = false;
        IsSignedIn = false;
        IsAccountMenuOpen = false;
        _hasAttemptedInitialRealtimeConnect = false;
        IsRealtimeConnected = false;
        Page = CompanionPage.ThisPc;
        appSettings.ResetGoogleCalendar();
        StatusMessage = "Signed out.";

        try { await realtime.DisposeAsync(); }
        catch { /* best-effort */ }
    }

    public async Task RunOfflineSyncLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
                if (!IsSignedIn || offlineStore is not { HasPendingMutations: true })
                {
                    continue;
                }

                if (await reminders.FlushOfflineAsync(ct).ConfigureAwait(false))
                {
                    await UiDispatcher.RunAsync(async () =>
                    {
                        if (StatusMessage.StartsWith("Offline", StringComparison.OrdinalIgnoreCase))
                        {
                            StatusMessage = string.Empty;
                        }
                        await reminders.LoadAsync();
                        await RefreshWeekOccurrencesAsync();
                        RebuildWeek();
                    });
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Periodic offline sync attempt did not complete");
            }
        }
    }

    private async Task OnSignedInAsync()
    {
        EnsureRemindersHooked();
        IsSignedIn = true;
        _isInitialisingSignIn = true;

        try
        {
            await Task.WhenAll(
                account.LoadAsync(),
                devices.LoadAsync(),
                reminders.LoadAsync(),
                appSettings.LoadGoogleCalendarAsync());
            if (DateTimeOffset.UtcNow - _lastUpdateCheckUtc >= TimeSpan.FromMinutes(5))
            {
                await CheckForUpdatesAsync(manual: false);
            }
            await RefreshWeekOccurrencesAsync();

            await ResolveThisPcAsync();
            RebuildWeek();
            reminders.RefreshTargets();
        }
        finally
        {
            _isInitialisingSignIn = false;
        }

        IsStartupHydrated = true;
        StartupHydrated?.Invoke();

        if (!_isDevicesHooked)
        {
            _isDevicesHooked = true;
            devices.Refreshed += () => UiDispatcher.Run(() =>
            {
                if (!string.IsNullOrEmpty(settings.ThisDeviceId))
                {
                    ThisPc = devices.Items.FirstOrDefault(d => d.Id == settings.ThisDeviceId) ?? ThisPc;
                }
                OnPropertyChanged(nameof(ThisPcName));
                RefreshLastCommand();
                reminders.RefreshTargets();
            });
        }

        if (!_isRealtimeSubscribed)
        {
            _isRealtimeSubscribed = true;

            // Subscribed before connecting, so the first transition is not missed.
            realtime.ConnectionStateChanged += connected =>
                UiDispatcher.RunAsync(async () =>
                {
                    try
                    {
                        IsRealtimeConnected = connected;
                        if (connected)
                        {
                            if (StatusMessage.StartsWith("Offline", StringComparison.OrdinalIgnoreCase))
                            {
                                StatusMessage = string.Empty;
                            }
                            if (offlineStore is { HasPendingMutations: true })
                            {
                                await reminders.FlushOfflineAsync();
                                await reminders.LoadAsync();
                                await RefreshWeekOccurrencesAsync();
                                RebuildWeek();
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Error handling realtime connection state change");
                    }
                });

            realtime.DevicePresenceChanged += presence =>
                UiDispatcher.RunAsync(() =>
                {
                    devices.ApplyPresence(presence);
                    reminders.ApplyPresence(presence);
                });

            realtime.CommandStatusChanged += status =>
                UiDispatcher.RunAsync(async () =>
                {
                    var matched = devices.ApplyCommandStatus(status);
                    if (!matched)
                    {
                        await devices.RefreshCommandsQuietlyAsync(queueIfBusy: true);
                        if (devices.Items.All(d => !string.Equals(d.Id, status.DeviceId, StringComparison.Ordinal)))
                        {
                            await devices.LoadAsync();
                        }
                    }
                    RefreshLastCommand();
                    appSettings.RebuildActivity();
                });

            realtime.ReminderChanged += change =>
                UiDispatcher.RunAsync(async () =>
                {
                    var isDelete = string.Equals(change.Type, "deleted", StringComparison.OrdinalIgnoreCase);
                    var contentUnchanged = false;
                    if (!isDelete && change.Reminder is { } incoming && !string.IsNullOrEmpty(change.ReminderId))
                    {
                        var existing = reminders.Items.FirstOrDefault(r => string.Equals(r.Id, change.ReminderId, StringComparison.Ordinal));
                        contentUnchanged = existing is not null && ReminderContentMatches(existing, incoming);
                    }

                    await reminders.ApplyReminderChangedAsync(change);

                    if (!isDelete && !string.IsNullOrEmpty(change.ReminderId))
                    {
                        if (contentUnchanged && IsRecentLocalOccurrenceMutation(change.ReminderId))
                        {
                            return;
                        }

                        await RefreshReminderOccurrencesAsync(change.ReminderId);
                        if (IsEventDetailOpen &&
                            ActiveEventDetail is { IsRecurring: true } detail &&
                            string.Equals(detail.Id, change.ReminderId, StringComparison.Ordinal))
                        {
                            var rem = reminders.Items.FirstOrDefault(r => r.Id == change.ReminderId);
                            await LoadOccurrencesForActiveDetailAsync(
                                detail,
                                change.ReminderId,
                                rem?.Rrule,
                                rem?.DueAt,
                                rem?.Body ?? detail.Title,
                                rem?.RecurrenceUntil);
                        }
                    }
                });
        }

        RefreshLastCommand();

        // Connect SignalR in the background so opening the console window never
        // blocks on socket negotiation or offline timeouts, and attach
        // RecoverState after the initial connect so startup state isn't loaded twice.
        _ = ConnectRealtimeAsync();
    }

    private async Task ConnectRealtimeAsync()
    {
        try
        {
            await realtime.StartAsync();
            await UiDispatcher.RunAsync(() => IsRealtimeConnected = realtime.IsConnected);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TimeoutException or TaskCanceledException)
        {
            // Not fatal: everything the window shows also works over HTTP.
            logger.LogWarning(ex, "Realtime connection failed; the companion will still work over HTTP");
        }
        finally
        {
            // This host holds a user credential, not a device one, so recovering
            // on future reconnects means re-reading what the window shows.
            realtime.RecoverState = _ => UiDispatcher.RunAsync(async () =>
            {
                try
                {
                    await devices.LoadAsync();
                    await reminders.LoadAsync();
                    await RefreshWeekOccurrencesAsync();
                    await ResolveThisPcAsync();
                    RebuildWeek();
                    reminders.RefreshTargets();
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "State recovery after realtime reconnect failed");
                }
            });
            _hasAttemptedInitialRealtimeConnect = true;
        }
    }

    public async Task RunRealtimeFallbackLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                TimeSpan wait;
                if (IsSignedIn && _hasAttemptedInitialRealtimeConnect)
                {
                    wait = await realtime.PollIfUnhealthyAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    wait = TimeSpan.FromSeconds(5);
                }

                if (DateTimeOffset.UtcNow - _lastUpdateCheckUtc >= TimeSpan.FromMinutes(15))
                {
                    _ = CheckForUpdatesAsync(manual: false);
                }

                await Task.Delay(wait, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Realtime fallback loop iteration did not complete");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Works out which device this machine is, and adds it to the account if it
    /// is not on one yet.
    ///
    /// The agent is asked rather than guessed at: it is the process that holds
    /// the device credential, so it is the only thing that actually knows. If it
    /// is running and unclaimed, signing in here proves ownership and adds the
    /// PC now (ADR-0013). A PC can only be added by signing in on that PC.
    /// </summary>
    public async Task ResolveThisPcAsync()
    {
        try
        {
            var agent = await provisioning.WhoAmIAsync();

            if (agent.NeedsProvisioning)
            {
                await ProvisionThisPcAsync();
                agent = await provisioning.WhoAmIAsync();
            }
            else if (agent.DeviceId is { Length: > 0 } foreignId && !devices.Items.Any(d => d.Id == foreignId))
            {
                // The agent on this PC holds credentials for a device not in the signed-in user's account
                // (e.g. from a previous test user or wiped DB). Since the user is interactively logged in,
                // re-provision for this account.
                logger.LogInformation("Agent has device {DeviceId} which does not belong to signed-in account. Re-provisioning.", foreignId);
                if (await provisioning.UnregisterAsync())
                {
                    await ProvisionThisPcAsync();
                    agent = await provisioning.WhoAmIAsync();
                }
            }

            if (agent.DeviceId is { Length: > 0 } identified)
            {
                settings.ThisDeviceId = identified;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not query local agent during device resolution; using cached device identity");
        }

        ThisPc = devices.Items.FirstOrDefault(d => d.Id == settings.ThisDeviceId)
            // Only as a fallback for a PC registered before provisioning
            // existed: a name is a label, never an identity (S1-08).
            ?? devices.Items.FirstOrDefault(d =>
                string.Equals(d.DisplayName, Environment.MachineName, StringComparison.OrdinalIgnoreCase));

        if (ThisPc is not null)
        {
            settings.ThisDeviceId = ThisPc.Id;
        }

        devices.SetThisPc(ThisPc?.Id);
        await appSettings.AttachAsync(ThisPc);
        OnPropertyChanged(nameof(ThisPcName));
        OnPropertyChanged(nameof(HasThisPc));
    }

    [RelayCommand]
    public async Task JoinThisPcAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await provisioning.UnregisterAsync();
            await ProvisionThisPcAsync();
            await ResolveThisPcAsync();
            reminders.RefreshTargets();
            StatusMessage = HasThisPc ? "This PC was joined to your account." : "Could not join this PC.";
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to join this PC");
            StatusMessage = "Failed to join this PC.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ProvisionThisPcAsync()
    {
        try
        {
            var provisioned = await api.ProvisionDeviceAsync(Environment.MachineName, api.Options.ClientVersion);
            if (provisioned is null)
            {
                return;
            }

            // The ticket is all the companion ever holds. The agent redeems it
            // and keeps the device secret, which this process must never see.
            var deviceId = await provisioning.ProvisionAsync(provisioned.ProvisioningTicket);

            if (deviceId is null)
            {
                logger.LogWarning("This PC was registered but the agent did not collect its credential");
                return;
            }

            logger.LogInformation("This PC was added to the account as {DisplayName}", provisioned.DisplayName);
            StatusMessage = $"This PC was added as {provisioned.DisplayName}.";

            await devices.LoadAsync();
        }
        catch (Exception ex) when (ex is PcConnectApiException or HttpRequestException)
        {
            logger.LogWarning(ex, "Could not add this PC automatically");
        }
    }

    /// <summary>The Monday–Sunday week strip on "This PC": what will appear on this screen.</summary>
    public void RebuildWeek()
    {
        Week.Clear();

        var today = DateOnly.FromDateTime(DateTime.Today);
        var daysFromMonday = ((int)today.DayOfWeek + 6) % 7;
        var monday = today.AddDays(-daysFromMonday);
        var total = 0;

        var deviceLookup = reminders.BuildDeviceLookup();
        var projected = new List<(
            ReminderResponse Reminder,
            DateTimeOffset Local,
            string RecurrenceText,
            string TargetText,
            bool IsRecurring,
            bool IsSnoozed,
            string? SnoozeLabel,
            string? SnoozeToolTip,
            bool IsDismissed)>(reminders.Items.Count);

        foreach (var r in reminders.Items)
        {
            var local = r.DueAt.ToLocalTime();
            var isRecurring = !string.IsNullOrEmpty(r.Rrule);
            ReminderSnoozeInfo? sInfo = null;
            var isSnoozed = snoozeService is not null && snoozeService.IsSnoozed(r.Id, out sInfo);

            projected.Add((
                Reminder: r,
                Local: local,
                RecurrenceText: isRecurring
                    ? Recurrence.Describe(r.Rrule, local, settings.Use24HourClock)
                    : string.Empty,
                TargetText: reminders.DescribeTargets(r.DeviceIds, deviceLookup),
                IsRecurring: isRecurring,
                IsSnoozed: isSnoozed,
                SnoozeLabel: isSnoozed && sInfo is not null ? sInfo.FormatSnoozedUntilBadge(settings.Use24HourClock) : null,
                SnoozeToolTip: isSnoozed && sInfo is not null ? sInfo.FormatSnoozeToolTip(settings.Use24HourClock) : null,
                IsDismissed: false));
        }

        for (var offset = 0; offset < 7; offset++)
        {
            var day = monday.AddDays(offset);
            var isToday = day == today;
            var shortDay = day.ToString("ddd", CultureInfo.CurrentCulture);
            var fullDate = day.ToString("dddd d MMMM yyyy", CultureInfo.CurrentCulture);
            var dayOccurrences = new List<(TimeSpan SortTime, WeekItem Item)>();

            foreach (var entry in projected)
            {
                var instants = Recurrence.OccurrencesOn(
                    entry.Reminder.Rrule,
                    entry.Reminder.DueAt,
                    day,
                    entry.Reminder.RecurrenceUntil,
                    entry.Reminder.Timezone);

                foreach (var occLocal in instants)
                {
                    var body = entry.Reminder.Body;
                    bool isCompleted;

                    if (entry.IsRecurring)
                    {
                        if (reminders.TryGetOccurrence(entry.Reminder.Id, occLocal, out var cachedOcc) && cachedOcc is not null)
                        {
                            if (string.Equals(cachedOcc.Status, "skipped", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            isCompleted = string.Equals(cachedOcc.Status, "completed", StringComparison.OrdinalIgnoreCase);
                            if (!string.IsNullOrWhiteSpace(cachedOcc.EffectiveBody))
                            {
                                body = cachedOcc.EffectiveBody;
                            }
                        }
                        else
                        {
                            isCompleted = false;
                        }
                    }
                    else
                    {
                        isCompleted = entry.Reminder.IsCompleted;
                    }

                    bool itemIsSnoozed;
                    string? itemSnoozeLabel;
                    string? itemSnoozeToolTip;
                    if (entry.IsRecurring)
                    {
                        ReminderSnoozeInfo? occSInfo = null;
                        itemIsSnoozed = !isCompleted && snoozeService is not null &&
                                        snoozeService.IsOccurrenceSnoozed(entry.Reminder.Id, occLocal, out occSInfo);
                        itemSnoozeLabel = itemIsSnoozed && occSInfo is not null
                            ? occSInfo.FormatSnoozedUntilBadge(settings.Use24HourClock)
                            : null;
                        itemSnoozeToolTip = itemIsSnoozed && occSInfo is not null
                            ? occSInfo.FormatSnoozeToolTip(settings.Use24HourClock)
                            : null;
                    }
                    else
                    {
                        itemIsSnoozed = !isCompleted && entry.IsSnoozed;
                        itemSnoozeLabel = itemIsSnoozed ? entry.SnoozeLabel : null;
                        itemSnoozeToolTip = itemIsSnoozed ? entry.SnoozeToolTip : null;
                    }

                    var isGcal = string.Equals(entry.Reminder.Source, "google_calendar", StringComparison.OrdinalIgnoreCase);
                    dayOccurrences.Add((
                        occLocal.TimeOfDay,
                        new WeekItem(
                            Time: TimeFormatting.FormatTime(occLocal, settings.Use24HourClock),
                            Body: body,
                            Id: entry.Reminder.Id,
                            DayLabel: shortDay,
                            FullDate: fullDate,
                            RecurrenceText: entry.RecurrenceText,
                            TargetText: entry.TargetText,
                            IsCompleted: isCompleted,
                            IsSnoozed: itemIsSnoozed,
                            SnoozeLabel: itemSnoozeLabel,
                            IsDismissed: entry.IsDismissed,
                            SnoozeToolTip: itemSnoozeToolTip,
                            IsFromGoogleCalendar: isGcal,
                            GoogleCalendarUrl: isGcal ? entry.Reminder.ExternalUrl : null,
                            GoogleCalendarColorHex: isGcal ? (string.IsNullOrWhiteSpace(entry.Reminder.ColorHex) ? "#4285F4" : entry.Reminder.ColorHex) : null)));
                }
            }

            dayOccurrences.Sort((a, b) => a.SortTime.CompareTo(b.SortTime));
            var items = dayOccurrences.Select(static x => x.Item).ToList();

            total += items.Count;

            Week.Add(new DayColumn(
                Label: shortDay,
                Number: day.ToString("d MMM", CultureInfo.CurrentCulture),
                IsToday: isToday,
                Items: items));
        }

        WeekSummary = total == 1 ? "1 reminder this week" : $"{total} reminders this week";
        TodayColumn = Week.FirstOrDefault(d => d.IsToday) ?? new DayColumn(DateTime.Today.ToString("ddd", CultureInfo.CurrentCulture), "", true, []);
    }

    private void RequestRebuildWeek()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            RebuildWeek();
            return;
        }

        if (_weekRebuildPending)
        {
            return;
        }

        _weekRebuildPending = true;
        _ = dispatcher.InvokeAsync(() =>
        {
            _weekRebuildPending = false;
            RebuildWeek();
        }, DispatcherPriority.Background);
    }

    public async Task RefreshWeekOccurrencesAsync()
    {
        var recurringItems = reminders.Items
            .Where(static r => !string.IsNullOrEmpty(r.Rrule))
            .ToList();

        _syncedRecurringSchedules.Clear();
        if (recurringItems.Count == 0)
        {
            return;
        }

        foreach (var r in recurringItems)
        {
            _syncedRecurringSchedules[r.Id] = (r.Rrule, r.DueAt, r.Timezone, r.RecurrenceUntil);
        }

        var (weekStartUtc, weekEndUtc) = CurrentWeekBoundsUtc();
        var lookbackStartUtc = DateTimeOffset.UtcNow.AddHours(-26);
        var fromUtc = lookbackStartUtc < weekStartUtc ? lookbackStartUtc : weekStartUtc;
        await Task.WhenAll(recurringItems.Select(r => FetchAndCacheOccurrencesAsync(r.Id, fromUtc, weekEndUtc)));
    }

    private async Task RefreshChangedRecurringOccurrencesAsync()
    {
        var activeRecurring = reminders.Items
            .Where(static r => !string.IsNullOrEmpty(r.Rrule))
            .ToList();

        var activeIds = activeRecurring.Select(static r => r.Id).ToHashSet(StringComparer.Ordinal);
        var removedIds = _syncedRecurringSchedules.Keys.Where(id => !activeIds.Contains(id)).ToList();
        foreach (var id in removedIds)
        {
            _syncedRecurringSchedules.Remove(id);
        }

        var toFetch = new List<string>();
        foreach (var r in activeRecurring)
        {
            var signature = (r.Rrule, r.DueAt, r.Timezone, r.RecurrenceUntil);
            if (!_syncedRecurringSchedules.TryGetValue(r.Id, out var previous) || previous != signature)
            {
                _syncedRecurringSchedules[r.Id] = signature;
                toFetch.Add(r.Id);
            }
        }

        if (toFetch.Count == 0)
        {
            return;
        }

        var (weekStartUtc, weekEndUtc) = CurrentWeekBoundsUtc();
        var lookbackStartUtc = DateTimeOffset.UtcNow.AddHours(-26);
        var fromUtc = lookbackStartUtc < weekStartUtc ? lookbackStartUtc : weekStartUtc;
        await Task.WhenAll(toFetch.Select(id => FetchAndCacheOccurrencesAsync(id, fromUtc, weekEndUtc)));
    }

    private async Task FetchOccurrencesRangeAsync(DateTimeOffset fromUtc, DateTimeOffset toUtc)
    {
        var recurringIds = reminders.Items
            .Where(static r => !string.IsNullOrEmpty(r.Rrule))
            .Select(static r => r.Id)
            .ToList();

        if (recurringIds.Count == 0 || fromUtc > toUtc)
        {
            return;
        }

        // Chunk in 7-day windows so hourly series (168 occurrences/week) stay inside the 200-item API cap
        var windowSpan = TimeSpan.FromDays(7);
        var cursor = fromUtc;
        while (cursor <= toUtc)
        {
            var chunkEnd = cursor + windowSpan;
            if (chunkEnd > toUtc)
            {
                chunkEnd = toUtc;
            }

            var start = cursor;
            var end = chunkEnd;
            await Task.WhenAll(recurringIds.Select(id => FetchAndCacheOccurrencesAsync(id, start, end)));
            cursor = chunkEnd.AddSeconds(1);
        }
    }

    private async Task RefreshReminderOccurrencesAsync(string reminderId)
    {
        var rem = reminders.Items.FirstOrDefault(r => r.Id == reminderId);
        if (rem is null || string.IsNullOrEmpty(rem.Rrule))
        {
            return;
        }

        var (weekStartUtc, weekEndUtc) = CurrentWeekBoundsUtc();
        var lookbackStartUtc = DateTimeOffset.UtcNow.AddHours(-26);
        var fromUtc = lookbackStartUtc < weekStartUtc ? lookbackStartUtc : weekStartUtc;
        await FetchAndCacheOccurrencesAsync(reminderId, fromUtc, weekEndUtc);
    }

    private async Task FetchAndCacheOccurrencesAsync(string reminderId, DateTimeOffset fromUtc, DateTimeOffset toUtc)
    {
        try
        {
            var items = await api.GetReminderOccurrencesAsync(reminderId, from: fromUtc, to: toUtc, limit: 200);
            if (items is { Count: > 0 })
            {
                UiDispatcher.Run(() => reminders.SetOccurrences(reminderId, items));
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not fetch week occurrences for {ReminderId}", reminderId);
        }
    }

    private static (DateTimeOffset StartUtc, DateTimeOffset EndUtc) CurrentWeekBoundsUtc()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var daysFromMonday = ((int)today.DayOfWeek + 6) % 7;
        var monday = today.AddDays(-daysFromMonday);
        var sunday = monday.AddDays(6);
        var startLocal = RemindersViewModel.SafeLocalToDateTimeOffset(monday.ToDateTime(TimeOnly.MinValue));
        var endLocal = RemindersViewModel.SafeLocalToDateTimeOffset(sunday.ToDateTime(new TimeOnly(23, 59, 59)));
        return (startLocal.ToUniversalTime(), endLocal.ToUniversalTime());
    }

    internal static bool HasRecurringSeriesEnded(ReminderResponse? reminder) =>
        reminder?.RecurrenceUntil is { } until &&
        (until <= DateTimeOffset.UtcNow || DateOnly.FromDateTime(until.ToLocalTime().Date) < DateOnly.FromDateTime(DateTime.Today));

    private void RefreshLastCommand()
    {
        var last = devices.RecentCommands.FirstOrDefault();

        LastCommandSummary = last is null
            ? "Nothing yet"
            : $"{Describe(last.Type)} · {DescribeMoment(last.IssuedAt, settings.Use24HourClock)}";
    }

    [RelayCommand]
    public void ShowEventDetail(object? item)
    {
        switch (item)
        {
            case WeekItem wi:
            {
                var reminder = reminders.Items.FirstOrDefault(r => r.Id == wi.Id);
                var isRecurring = !string.IsNullOrWhiteSpace(wi.RecurrenceText) || !string.IsNullOrEmpty(reminder?.Rrule);
                var recurrence = isRecurring
                    ? (!string.IsNullOrWhiteSpace(wi.RecurrenceText) ? wi.RecurrenceText : (reminder is not null
                        ? Recurrence.Describe(reminder.Rrule, reminder.DueAt.ToLocalTime(), settings.Use24HourClock)
                        : "Does not repeat"))
                    : "Does not repeat";

                var (heroTimeAndDate, heroSubtitle) = FormatDetailSchedule(
                    reminder, isRecurring, recurrence, $"{wi.FullDate} · {wi.Time}", settings.Use24HourClock);

                OpenEventDetail(
                    id: wi.Id,
                    title: isRecurring && reminder is not null ? reminder.Body : wi.Body,
                    timeAndDate: heroTimeAndDate,
                    recurrence: heroSubtitle,
                    targets: string.IsNullOrWhiteSpace(wi.TargetText)
                        ? (reminder is not null ? reminders.DescribeTargets(reminder.DeviceIds) : "All PCs")
                        : wi.TargetText,
                    isCompleted: isRecurring ? HasRecurringSeriesEnded(reminder) : wi.IsCompleted,
                    isSnoozed: wi.IsSnoozed,
                    snoozeLabel: wi.SnoozeLabel,
                    isDismissed: wi.IsDismissed,
                    isRecurring: isRecurring,
                    reminder: reminder);
                break;
            }
            case ReminderRow rr:
            {
                var reminder = reminders.Items.FirstOrDefault(r => r.Id == rr.Id);
                var isRecurring = !string.IsNullOrEmpty(reminder?.Rrule) || rr.IsRecurring;
                var recurrenceDesc = isRecurring && reminder is not null
                    ? Recurrence.Describe(reminder.Rrule, reminder.DueAt.ToLocalTime(), settings.Use24HourClock)
                    : (reminder is not null ? Recurrence.Describe(reminder.Rrule) : "Does not repeat");
                var fullDate = reminder is not null
                    ? reminder.DueAt.ToLocalTime().ToString("dddd d MMMM yyyy", CultureInfo.CurrentCulture)
                    : rr.DayLabel;

                var (heroTimeAndDate, heroSubtitle) = FormatDetailSchedule(
                    reminder, isRecurring, recurrenceDesc, $"{fullDate} · {rr.Time}", settings.Use24HourClock);

                OpenEventDetail(
                    id: rr.Id,
                    title: isRecurring && reminder is not null ? reminder.Body : rr.Body,
                    timeAndDate: heroTimeAndDate,
                    recurrence: heroSubtitle,
                    targets: reminder is not null ? reminders.DescribeTargets(reminder.DeviceIds) : "All PCs",
                    isCompleted: isRecurring ? HasRecurringSeriesEnded(reminder) : rr.IsCompleted,
                    isSnoozed: rr.IsSnoozed,
                    snoozeLabel: rr.SnoozeLabel,
                    isDismissed: rr.IsDismissed,
                    isRecurring: isRecurring,
                    reminder: reminder,
                    focusOccurrenceAt: rr.OccurrenceAt);
                break;
            }
        }
    }

    private void OpenEventDetail(
        string id,
        string title,
        string timeAndDate,
        string recurrence,
        string targets,
        bool isCompleted,
        bool isSnoozed,
        string? snoozeLabel,
        bool isDismissed,
        bool isRecurring,
        ReminderResponse? reminder,
        DateTimeOffset? focusOccurrenceAt = null)
    {
        ReminderSnoozeInfo? activeSnooze = null;
        if (snoozeService is not null && (!isCompleted || isRecurring))
        {
            if (focusOccurrenceAt is { } foc &&
                snoozeService.IsOccurrenceSnoozed(id, foc, out var occSnooze))
            {
                activeSnooze = occSnooze;
            }
            else
            {
                foreach (var s in snoozeService.GetSnoozesForReminder(id))
                {
                    if (reminders.TryGetOccurrence(id, s.DueAt, out var cached) &&
                        cached is not null &&
                        (string.Equals(cached.Status, "completed", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(cached.Status, "skipped", StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    if (activeSnooze is null || s.SnoozedUntil < activeSnooze.SnoozedUntil)
                    {
                        activeSnooze = s;
                    }
                }
            }
        }

        var effectiveSnoozed = activeSnooze is not null || isSnoozed;
        var effectiveSnoozeBadge = activeSnooze is not null
            ? activeSnooze.FormatSnoozedUntilBadge(settings.Use24HourClock)
            : snoozeLabel;
        var (statusText, statusTone) = DescribeEventStatus(isCompleted, effectiveSnoozed, effectiveSnoozeBadge, isDismissed);
        var isFromGoogleCalendar = string.Equals(reminder?.Source, "google_calendar", StringComparison.OrdinalIgnoreCase);

        ActiveEventDetail = new EventDetailModalViewModel
        {
            Id = id,
            Title = title,
            TimeAndDate = timeAndDate,
            Recurrence = recurrence,
            Targets = targets,
            StatusText = statusText,
            StatusTone = statusTone,
            IsCompleted = isCompleted,
            IsSnoozed = effectiveSnoozed,
            IsDismissed = isDismissed,
            IsRecurring = isRecurring,
            SnoozedUntilText = activeSnooze is not null ? activeSnooze.FormatSnoozedUntilFull(settings.Use24HourClock) : string.Empty,
            SnoozedAtText = activeSnooze is not null ? activeSnooze.FormatSnoozedAtSummary(settings.Use24HourClock) : string.Empty,
            FocusedSnoozeDueAt = activeSnooze?.DueAt,
            IsFromGoogleCalendar = isFromGoogleCalendar,
            GoogleCalendarUrl = isFromGoogleCalendar ? reminder?.ExternalUrl : null,
            GoogleCalendarColorHex = isFromGoogleCalendar && !string.IsNullOrWhiteSpace(reminder?.ColorHex)
                ? reminder.ColorHex
                : "#4285F4",
        };

        if (isRecurring)
        {
            _ = LoadOccurrencesForActiveDetailAsync(
                ActiveEventDetail,
                id,
                reminder?.Rrule,
                reminder?.DueAt,
                title,
                reminder?.RecurrenceUntil,
                focusOccurrenceAt);
        }

        IsEventDetailOpen = true;
        EventDetailOpenRequested?.Invoke();
    }

    private static (string TimeAndDate, string Subtitle) FormatDetailSchedule(
        ReminderResponse? reminder,
        bool isRecurring,
        string recurrenceDesc,
        string fallbackOneTime,
        bool use24HourClock)
    {
        var isFromGoogleCalendar = string.Equals(reminder?.Source, "google_calendar", StringComparison.OrdinalIgnoreCase);
        if (reminder is not null && isFromGoogleCalendar && reminder.EventOffsetMinutes is > 0)
        {
            var offset = reminder.EventOffsetMinutes.Value;
            var dueLocal = reminder.DueAt.ToLocalTime();
            var eventStartLocal = reminder.DueAt.AddMinutes(offset).ToLocalTime();
            var offsetLabel = RemindersViewModel.FormatOffsetLabel(offset);

            if (isRecurring && !string.IsNullOrWhiteSpace(reminder.Rrule))
            {
                if (eventStartLocal.Date == dueLocal.Date)
                {
                    var eventDesc = Recurrence.Describe(reminder.Rrule, eventStartLocal, use24HourClock);
                    var alertTime = TimeFormatting.FormatTime(dueLocal.DateTime, use24HourClock);
                    return (eventDesc, $"Alert: {alertTime} ({offsetLabel} before)");
                }

                var eventTime = TimeFormatting.FormatTime(eventStartLocal.DateTime, use24HourClock);
                return ($"Event at {eventTime}", $"Alert: {recurrenceDesc} ({offsetLabel} before)");
            }

            var eventFull = $"{eventStartLocal.ToString("dddd d MMMM yyyy", CultureInfo.CurrentCulture)} · {TimeFormatting.FormatTime(eventStartLocal.DateTime, use24HourClock)}";
            var alertStr = dueLocal.Date == eventStartLocal.Date
                ? TimeFormatting.FormatTime(dueLocal.DateTime, use24HourClock)
                : $"{dueLocal.ToString("ddd d MMM", CultureInfo.CurrentCulture)} · {TimeFormatting.FormatTime(dueLocal.DateTime, use24HourClock)}";
            return (eventFull, $"Alert: {alertStr} ({offsetLabel} before)");
        }

        if (isRecurring)
        {
            var subtitle = reminder is not null
                ? $"Starts {reminder.DueAt.ToLocalTime().ToString("dddd d MMMM yyyy", CultureInfo.CurrentCulture)}"
                : "Recurring series";
            return (recurrenceDesc, subtitle);
        }

        return (fallbackOneTime, recurrenceDesc);
    }

    private static (string Text, string Tone) DescribeEventStatus(
        bool isCompleted,
        bool isSnoozed,
        string? snoozeLabel,
        bool isDismissed) =>
        isCompleted ? ("Completed", "Online")
        : isSnoozed ? (snoozeLabel ?? "Snoozed", "Warn")
        : ("Scheduled", "Offline");

    private static bool ReminderContentMatches(ReminderResponse a, ReminderResponse b) =>
        a.Id == b.Id &&
        a.Body == b.Body &&
        a.DueAt == b.DueAt &&
        a.DueLocalTime == b.DueLocalTime &&
        a.Timezone == b.Timezone &&
        a.Rrule == b.Rrule &&
        a.RecurrenceUntil == b.RecurrenceUntil &&
        a.IsCompleted == b.IsCompleted &&
        a.CompletedAt == b.CompletedAt &&
        string.Equals(a.Source, b.Source, StringComparison.Ordinal) &&
        string.Equals(a.ExternalUrl, b.ExternalUrl, StringComparison.Ordinal) &&
        string.Equals(a.ColorHex, b.ColorHex, StringComparison.Ordinal) &&
        a.EventOffsetMinutes == b.EventOffsetMinutes &&
        ((a.DeviceIds is null && b.DeviceIds is null) ||
         (a.DeviceIds is not null && b.DeviceIds is not null && a.DeviceIds.SequenceEqual(b.DeviceIds)));

    private void BeginLocalOccurrenceMutation(string reminderId)
    {
        _inFlightDetailMutations[reminderId] = _inFlightDetailMutations.GetValueOrDefault(reminderId) + 1;
        _lastDetailMutationUtc[reminderId] = DateTimeOffset.UtcNow;
    }

    private void EndLocalOccurrenceMutation(string reminderId)
    {
        if (_inFlightDetailMutations.TryGetValue(reminderId, out var count))
        {
            if (count <= 1)
            {
                _inFlightDetailMutations.Remove(reminderId);
            }
            else
            {
                _inFlightDetailMutations[reminderId] = count - 1;
            }
        }

        _lastDetailMutationUtc[reminderId] = DateTimeOffset.UtcNow;
    }

    private bool IsRecentLocalOccurrenceMutation(string reminderId)
    {
        if (_inFlightDetailMutations.GetValueOrDefault(reminderId) > 0)
        {
            return true;
        }

        return _lastDetailMutationUtc.TryGetValue(reminderId, out var last) &&
               DateTimeOffset.UtcNow - last < TimeSpan.FromSeconds(2.5);
    }

    private void RefreshActiveEventDetailSnoozeState()
    {
        if (ActiveEventDetail is not { } detail || string.IsNullOrEmpty(detail.Id))
        {
            return;
        }

        foreach (var occVm in detail.Occurrences)
        {
            if (snoozeService is not null &&
                !occVm.IsCompleted &&
                !occVm.IsSkipped &&
                snoozeService.IsOccurrenceSnoozed(detail.Id, occVm.OccursAt, out var occSnooze))
            {
                occVm.IsSnoozed = true;
                occVm.SnoozeLabel = occSnooze.FormatSnoozedUntilBadge(settings.Use24HourClock);
                occVm.SnoozeToolTip = occSnooze.FormatSnoozeToolTip(settings.Use24HourClock);
            }
            else
            {
                occVm.IsSnoozed = false;
                occVm.SnoozeLabel = null;
                occVm.SnoozeToolTip = null;
            }
        }

        ReminderSnoozeInfo? earliest = null;
        if (snoozeService is not null && (!detail.IsCompleted || detail.IsRecurring))
        {
            foreach (var s in snoozeService.GetSnoozesForReminder(detail.Id))
            {
                if (reminders.TryGetOccurrence(detail.Id, s.DueAt, out var cached) &&
                    cached is not null &&
                    (string.Equals(cached.Status, "completed", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(cached.Status, "skipped", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (earliest is null || s.SnoozedUntil < earliest.SnoozedUntil)
                {
                    earliest = s;
                }
            }
        }

        var isSnoozed = earliest is not null;
        var snoozeLabel = earliest is not null ? earliest.FormatSnoozedUntilBadge(settings.Use24HourClock) : null;
        detail.IsSnoozed = isSnoozed;
        detail.SnoozedUntilText = earliest is not null ? earliest.FormatSnoozedUntilFull(settings.Use24HourClock) : string.Empty;
        detail.SnoozedAtText = earliest is not null ? earliest.FormatSnoozedAtSummary(settings.Use24HourClock) : string.Empty;
        detail.FocusedSnoozeDueAt = earliest?.DueAt;
        var (statusText, statusTone) = DescribeEventStatus(detail.IsCompleted, isSnoozed, snoozeLabel, detail.IsDismissed);
        detail.StatusText = statusText;
        detail.StatusTone = statusTone;
    }

    private async Task LoadOccurrencesForActiveDetailAsync(
        EventDetailModalViewModel detail,
        string reminderId,
        string? rrule,
        DateTimeOffset? dueAt,
        string body,
        DateTimeOffset? recurrenceUntil,
        DateTimeOffset? focusOccurrenceAt = null)
    {
        OccurrenceItemViewModel CreateOccurrenceItem(
            DateTimeOffset occursAt,
            string effectiveBody,
            string? customBody,
            string status)
        {
            var localTime = occursAt.ToLocalTime();
            var timeStr = TimeFormatting.FormatTime(localTime.DateTime, settings.Use24HourClock);
            var parentReminder = reminders.Items.FirstOrDefault(r => r.Id == reminderId);
            var occOffset = string.Equals(parentReminder?.Source, "google_calendar", StringComparison.OrdinalIgnoreCase) &&
                            parentReminder?.EventOffsetMinutes is > 0
                ? parentReminder.EventOffsetMinutes
                : null;
            var dateLabel = occOffset is { } om
                ? $"{localTime.ToString("ddd d MMM", CultureInfo.CurrentCulture)} · Alert {timeStr} (Event {TimeFormatting.FormatTime(occursAt.AddMinutes(om).ToLocalTime().DateTime, settings.Use24HourClock)})"
                : $"{localTime.ToString("ddd d MMM", CultureInfo.CurrentCulture)} · {timeStr}";
            var isTerminal = string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(status, "skipped", StringComparison.OrdinalIgnoreCase);
            ReminderSnoozeInfo? snoozeInfo = null;
            var isSnoozed = !isTerminal &&
                            snoozeService is not null &&
                            snoozeService.IsOccurrenceSnoozed(reminderId, occursAt, out snoozeInfo);

            return new OccurrenceItemViewModel
            {
                ReminderId = reminderId,
                OccursAt = occursAt,
                SeriesBody = body,
                Body = effectiveBody,
                CustomBody = customBody,
                Status = status,
                DateLabel = dateLabel,
                IsSnoozed = isSnoozed,
                SnoozeLabel = isSnoozed && snoozeInfo is not null ? snoozeInfo.FormatSnoozedUntilBadge(settings.Use24HourClock) : null,
                SnoozeToolTip = isSnoozed && snoozeInfo is not null ? snoozeInfo.FormatSnoozeToolTip(settings.Use24HourClock) : null,
                EditText = effectiveBody,
            };
        }

        if (detail.Occurrences.Count == 0)
        {
            detail.IsLoadingOccurrences = true;
        }

        var nowUtc = DateTimeOffset.UtcNow;
        var isEnded = recurrenceUntil is { } untilVal && untilVal < nowUtc;
        var snoozedOccurrences = snoozeService?.GetSnoozesForReminder(reminderId)
            .Select(s => new ReminderOccurrenceResponse(0, reminderId, s.DueAt, "pending", null, null, body))
            .ToList();

        if (offlineStore is null || !ReminderOfflineStore.IsLocalId(reminderId))
        {
            try
            {
                Task<IReadOnlyList<ReminderOccurrenceResponse>?> defaultTask = api.GetReminderOccurrencesAsync(reminderId);
                Task<IReadOnlyList<ReminderOccurrenceResponse>?>? rangeTask = null;
                Task<IReadOnlyList<ReminderOccurrenceResponse>?>? focusTask = null;

                if (isEnded && recurrenceUntil is { } endedUntil)
                {
                    var lookback = OccurrenceLookbackSpan(rrule, isEnded: true);
                    var candidateFrom = endedUntil - lookback;
                    var fromBound = dueAt is { } d && d > candidateFrom && d <= endedUntil ? d : candidateFrom;
                    rangeTask = api.GetReminderOccurrencesAsync(reminderId, from: fromBound, to: endedUntil, limit: 200);
                }
                else if (dueAt is { } startUtc && startUtc < nowUtc)
                {
                    var lookback = OccurrenceLookbackSpan(rrule, isEnded: false);
                    var candidateFrom = nowUtc - lookback;
                    var fromBound = startUtc > candidateFrom ? startUtc : candidateFrom;
                    rangeTask = api.GetReminderOccurrencesAsync(reminderId, from: fromBound, to: nowUtc, limit: 200);

                    if (focusOccurrenceAt is { } focusUtc && (focusUtc < fromBound || focusUtc > nowUtc))
                    {
                        focusTask = api.GetReminderOccurrencesAsync(
                            reminderId,
                            from: focusUtc.AddHours(-12),
                            to: focusUtc.AddHours(12),
                            limit: 50);
                    }
                }

                var defaultList = await defaultTask;
                IReadOnlyList<ReminderOccurrenceResponse>? rangeList = rangeTask is not null ? await rangeTask : null;
                IReadOnlyList<ReminderOccurrenceResponse>? focusList = focusTask is not null ? await focusTask : null;

                var mergedServer = MergeOccurrencesForDetail(
                    rrule: rrule,
                    recurrenceUntil: recurrenceUntil,
                    defaultServerList: defaultList,
                    pastRangeServerList: rangeList,
                    focusRangeServerList: focusList,
                    focusOccurrenceAt: focusOccurrenceAt,
                    nowUtc: nowUtc,
                    snoozedOccurrences: snoozedOccurrences);

                if (mergedServer.Count > 0)
                {
                    reminders.SetOccurrences(reminderId, mergedServer);
                    var desired = new List<OccurrenceItemViewModel>(mergedServer.Count);
                    foreach (var occ in mergedServer)
                    {
                        if (reminders.TryGetOccurrence(reminderId, occ.OccursAt, out var cached) && cached is not null)
                        {
                            desired.Add(CreateOccurrenceItem(occ.OccursAt, cached.EffectiveBody, cached.CustomBody, cached.Status));
                        }
                        else
                        {
                            desired.Add(CreateOccurrenceItem(occ.OccursAt, occ.EffectiveBody, occ.CustomBody, occ.Status));
                        }
                    }

                    SyncDetailOccurrencesInPlace(detail.Occurrences, desired);
                    RefreshActiveEventDetailSnoozeState();
                    detail.IsLoadingOccurrences = false;
                    return;
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not fetch occurrences from API for {ReminderId}, generating locally", reminderId);
            }
        }

        // Local fallback expansion if offline or no server response
        var fallbackDesired = new List<OccurrenceItemViewModel>();
        if (!string.IsNullOrEmpty(rrule) && dueAt.HasValue)
        {
            void AddFallbackOccurrence(DateTimeOffset dto)
            {
                if (reminders.TryGetOccurrence(reminderId, dto, out var cached) && cached is not null)
                {
                    fallbackDesired.Add(CreateOccurrenceItem(dto, cached.EffectiveBody, cached.CustomBody, cached.Status));
                }
                else
                {
                    fallbackDesired.Add(CreateOccurrenceItem(dto, body, null, "pending"));
                }
            }

            var localDue = dueAt.Value.ToLocalTime();
            var startDate = DateOnly.FromDateTime(localDue.Date);
            var today = DateOnly.FromDateTime(DateTime.Today);
            var targetCount = Recurrence.TargetOccurrenceCount(rrule);

            var maxYears = rrule.Contains("FREQ=YEARLY", StringComparison.OrdinalIgnoreCase) ? 6 : 2;
            var maxDays = rrule.Contains("FREQ=HOURLY", StringComparison.OrdinalIgnoreCase) ? 30 : (maxYears * 365);
            var horizon = today.AddDays(maxDays);
            var untilDate = recurrenceUntil.HasValue ? DateOnly.FromDateTime(recurrenceUntil.Value.ToLocalTime().Date) : horizon;

            var timeOfDay = TimeOnly.FromTimeSpan(localDue.TimeOfDay);
            var isHourly = rrule.Contains("FREQ=HOURLY", StringComparison.OrdinalIgnoreCase);

            if (isHourly)
            {
                var intervalHours = ParseHourlyInterval(rrule);
                var curDt = localDue.DateTime;
                var cutoffDt = DateTime.Now.AddMinutes(-5);
                var untilLocal = recurrenceUntil?.ToLocalTime().DateTime;

                if (isEnded && untilLocal.HasValue)
                {
                    var totalHours = (untilLocal.Value - curDt).TotalHours;
                    if (totalHours >= 0)
                    {
                        var totalSteps = (long)Math.Floor(totalHours / intervalHours);
                        var skipSteps = Math.Max(0, totalSteps - (targetCount - 1));
                        if (skipSteps > 0)
                        {
                            curDt = curDt.AddHours(skipSteps * intervalHours);
                        }
                    }
                }
                else if (curDt < cutoffDt)
                {
                    var elapsedHours = (cutoffDt - curDt).TotalHours;
                    var steps = (long)Math.Ceiling(elapsedHours / intervalHours);
                    if (steps > 0)
                    {
                        curDt = curDt.AddHours(steps * intervalHours);
                    }
                }

                var count = 0;
                while (count < targetCount && count < 50 && (!untilLocal.HasValue || curDt <= untilLocal.Value))
                {
                    var dto = RemindersViewModel.SafeLocalToDateTimeOffset(curDt);
                    AddFallbackOccurrence(dto);
                    count++;
                    curDt = curDt.AddHours(intervalHours);
                }
            }
            else if (isEnded && recurrenceUntil.HasValue)
            {
                var lookbackDays = (int)Math.Ceiling(OccurrenceLookbackSpan(rrule, isEnded: true).TotalDays);
                var candidateStart = untilDate.AddDays(-lookbackDays);
                var cur = startDate > candidateStart ? startDate : candidateStart;
                var candidates = new List<DateTimeOffset>();
                while (cur <= untilDate)
                {
                    if (Recurrence.OccursOn(rrule, startDate, cur))
                    {
                        var dto = RemindersViewModel.SafeLocalToDateTimeOffset(cur.ToDateTime(timeOfDay));
                        if (dto <= recurrenceUntil.Value)
                        {
                            candidates.Add(dto);
                        }
                    }
                    cur = cur.AddDays(1);
                }

                foreach (var dto in candidates.TakeLast(targetCount))
                {
                    AddFallbackOccurrence(dto);
                }
            }
            else
            {
                var fromDate = startDate > today ? startDate : today;
                var toDate = untilDate < horizon ? untilDate : horizon;
                var cur = fromDate;
                var count = 0;
                while (cur <= toDate && count < targetCount)
                {
                    if (Recurrence.OccursOn(rrule, startDate, cur))
                    {
                        var dto = RemindersViewModel.SafeLocalToDateTimeOffset(cur.ToDateTime(timeOfDay));
                        AddFallbackOccurrence(dto);
                        count++;
                    }
                    cur = cur.AddDays(1);
                }
            }
        }

        if (snoozedOccurrences is { Count: > 0 })
        {
            var presentMinutes = fallbackDesired
                .Select(static o => o.OccursAt.ToUniversalTime().ToUnixTimeSeconds() / 60)
                .ToHashSet();
            foreach (var snoozed in snoozedOccurrences)
            {
                var minute = snoozed.OccursAt.ToUniversalTime().ToUnixTimeSeconds() / 60;
                if (presentMinutes.Add(minute))
                {
                    if (reminders.TryGetOccurrence(reminderId, snoozed.OccursAt, out var cached) && cached is not null)
                    {
                        fallbackDesired.Add(CreateOccurrenceItem(snoozed.OccursAt, cached.EffectiveBody, cached.CustomBody, cached.Status));
                    }
                    else
                    {
                        fallbackDesired.Add(CreateOccurrenceItem(snoozed.OccursAt, body, null, "pending"));
                    }
                }
            }

            fallbackDesired.Sort(static (a, b) => a.OccursAt.ToUniversalTime().CompareTo(b.OccursAt.ToUniversalTime()));
        }

        SyncDetailOccurrencesInPlace(detail.Occurrences, fallbackDesired);
        RefreshActiveEventDetailSnoozeState();
        detail.IsLoadingOccurrences = false;
    }

    private static void SyncDetailOccurrencesInPlace(
        ObservableCollection<OccurrenceItemViewModel> target,
        IReadOnlyList<OccurrenceItemViewModel> desired)
    {
        static long MinuteKey(DateTimeOffset dt) => dt.ToUniversalTime().ToUnixTimeSeconds() / 60;

        for (var i = 0; i < desired.Count; i++)
        {
            var next = desired[i];
            var nextKey = MinuteKey(next.OccursAt);

            var existingIndex = -1;
            for (var j = i; j < target.Count; j++)
            {
                if (MinuteKey(target[j].OccursAt) == nextKey)
                {
                    existingIndex = j;
                    break;
                }
            }

            if (existingIndex >= 0)
            {
                while (existingIndex > i)
                {
                    target.RemoveAt(i);
                    existingIndex--;
                }

                var existing = target[i];
                existing.Status = next.Status;
                existing.CustomBody = next.CustomBody;
                existing.DateLabel = next.DateLabel;
                existing.IsSnoozed = next.IsSnoozed;
                existing.SnoozeLabel = next.SnoozeLabel;
                existing.SnoozeToolTip = next.SnoozeToolTip;
                if (!existing.IsEditing)
                {
                    existing.Body = next.Body;
                    existing.EditText = next.EditText;
                }
            }
            else
            {
                target.Insert(i, next);
            }
        }

        while (target.Count > desired.Count)
        {
            target.RemoveAt(target.Count - 1);
        }
    }

    internal static TimeSpan OccurrenceLookbackSpan(string? rrule, bool isEnded)
    {
        var rule = rrule ?? string.Empty;
        var interval = ParseHourlyInterval(rrule);
        if (rule.Contains("FREQ=HOURLY", StringComparison.OrdinalIgnoreCase))
        {
            var hours = isEnded ? 168 : 120;
            return TimeSpan.FromHours(Math.Min(interval * hours, Math.Max(hours, interval * 24)));
        }
        if (rule.Contains("FREQ=DAILY", StringComparison.OrdinalIgnoreCase))
        {
            var days = isEnded ? 60 : 30;
            return TimeSpan.FromDays(Math.Min(180 * interval, Math.Max(days, interval * 14)));
        }
        if (rule.Contains("FREQ=WEEKLY", StringComparison.OrdinalIgnoreCase))
        {
            return TimeSpan.FromDays(Math.Max(120, interval * 70));
        }
        if (rule.Contains("FREQ=MONTHLY", StringComparison.OrdinalIgnoreCase))
        {
            return TimeSpan.FromDays(730);
        }
        if (rule.Contains("FREQ=YEARLY", StringComparison.OrdinalIgnoreCase))
        {
            return TimeSpan.FromDays(3650);
        }
        return TimeSpan.FromDays(30);
    }

    public static IReadOnlyList<ReminderOccurrenceResponse> MergeOccurrencesForDetail(
        string? rrule,
        DateTimeOffset? recurrenceUntil,
        IReadOnlyList<ReminderOccurrenceResponse>? defaultServerList,
        IReadOnlyList<ReminderOccurrenceResponse>? pastRangeServerList,
        IReadOnlyList<ReminderOccurrenceResponse>? focusRangeServerList = null,
        DateTimeOffset? focusOccurrenceAt = null,
        DateTimeOffset? nowUtc = null,
        IReadOnlyList<ReminderOccurrenceResponse>? snoozedOccurrences = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var targetCount = Recurrence.TargetOccurrenceCount(rrule);
        var isEnded = recurrenceUntil is { } until && until < now;
        var focusSec = focusOccurrenceAt?.ToUniversalTime().ToUnixTimeSeconds();

        static long KeyOf(ReminderOccurrenceResponse o) =>
            o.OccursAt.ToUniversalTime().ToUnixTimeSeconds();

        static ReminderOccurrenceResponse Prefer(ReminderOccurrenceResponse? existing, ReminderOccurrenceResponse candidate)
        {
            if (existing is null) return candidate;
            if (candidate.Id > 0 && existing.Id == 0) return candidate;
            if (existing.Id > 0 && candidate.Id == 0) return existing;
            if (!string.Equals(candidate.Status, "pending", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(existing.Status, "pending", StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
            return candidate;
        }

        if (isEnded)
        {
            var combined = new Dictionary<long, ReminderOccurrenceResponse>();
            foreach (var occ in defaultServerList ?? [])
            {
                var k = KeyOf(occ);
                combined[k] = Prefer(combined.GetValueOrDefault(k), occ);
            }
            foreach (var occ in pastRangeServerList ?? [])
            {
                var k = KeyOf(occ);
                combined[k] = Prefer(combined.GetValueOrDefault(k), occ);
            }
            foreach (var occ in focusRangeServerList ?? [])
            {
                var k = KeyOf(occ);
                combined[k] = Prefer(combined.GetValueOrDefault(k), occ);
            }
            foreach (var occ in snoozedOccurrences ?? [])
            {
                var k = KeyOf(occ);
                combined[k] = Prefer(combined.GetValueOrDefault(k), occ);
            }

            var sorted = SortOccurrencesOldestToNewest(combined.Values);
            var maxKeep = Math.Max(targetCount, 10);
            if (sorted.Count <= maxKeep)
            {
                return sorted;
            }

            var tail = sorted.TakeLast(maxKeep).ToList();
            if (focusSec.HasValue && tail.All(o => KeyOf(o) != focusSec.Value))
            {
                var focused = sorted.FirstOrDefault(o => KeyOf(o) == focusSec.Value);
                if (focused is not null)
                {
                    return SortOccurrencesOldestToNewest(tail.Append(focused));
                }
            }
            return tail;
        }

        var merged = new Dictionary<long, ReminderOccurrenceResponse>();
        foreach (var occ in defaultServerList ?? [])
        {
            var k = KeyOf(occ);
            merged[k] = Prefer(merged.GetValueOrDefault(k), occ);
        }

        var pastInteracted = SortOccurrencesOldestToNewest(
            (pastRangeServerList ?? []).Where(occ =>
                occ.Id > 0 ||
                !string.Equals(occ.Status, "pending", StringComparison.OrdinalIgnoreCase) ||
                !string.IsNullOrWhiteSpace(occ.CustomBody) ||
                (focusSec.HasValue && KeyOf(occ) == focusSec.Value)))
            .TakeLast(Math.Max(5, targetCount));

        foreach (var occ in pastInteracted)
        {
            var k = KeyOf(occ);
            merged[k] = Prefer(merged.GetValueOrDefault(k), occ);
        }

        if (snoozedOccurrences is { Count: > 0 })
        {
            foreach (var snoozed in snoozedOccurrences)
            {
                var k = KeyOf(snoozed);
                var match = (pastRangeServerList ?? [])
                    .Concat(focusRangeServerList ?? [])
                    .FirstOrDefault(o => KeyOf(o) == k);
                merged[k] = Prefer(merged.GetValueOrDefault(k), match ?? snoozed);
            }
        }

        if (focusSec.HasValue)
        {
            var focusMatch = (focusRangeServerList ?? [])
                .Concat(pastRangeServerList ?? [])
                .FirstOrDefault(o => KeyOf(o) == focusSec.Value);
            if (focusMatch is not null)
            {
                var k = KeyOf(focusMatch);
                merged[k] = Prefer(merged.GetValueOrDefault(k), focusMatch);
            }
        }

        return SortOccurrencesOldestToNewest(merged.Values);
    }

    private void SyncCachedOccurrence(OccurrenceItemViewModel item) =>
        reminders.UpsertOccurrence(new ReminderOccurrenceResponse(
            Id: 0,
            ReminderId: item.ReminderId,
            OccursAt: item.OccursAt,
            Status: item.Status,
            CompletedAt: item.IsCompleted ? DateTimeOffset.UtcNow : null,
            CustomBody: item.CustomBody,
            EffectiveBody: item.Body));

    public static IReadOnlyList<ReminderOccurrenceResponse> SortOccurrencesOldestToNewest(
        IEnumerable<ReminderOccurrenceResponse> items) =>
        items.OrderBy(static o => o.OccursAt.ToUniversalTime()).ToList();

    public static int ParseHourlyInterval(string? rrule)
    {
        if (string.IsNullOrWhiteSpace(rrule))
        {
            return 1;
        }

        foreach (var part in rrule.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.StartsWith("INTERVAL=", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(part["INTERVAL=".Length..], CultureInfo.InvariantCulture, out var parsed) &&
                parsed >= 1)
            {
                return parsed;
            }
        }

        return 1;
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    public async Task ToggleOccurrenceCompleteAsync(OccurrenceItemViewModel? item)
    {
        if (item is null) return;
        EnsureRemindersHooked();
        var nextStatus = item.IsCompleted ? "pending" : "completed";
        if (nextStatus == "completed")
        {
            snoozeService?.CancelOccurrenceSnooze(item.ReminderId, item.OccursAt);
            item.IsSnoozed = false;
            item.SnoozeLabel = null;
        }

        item.Status = nextStatus;
        SyncCachedOccurrence(item);
        RefreshActiveEventDetailSnoozeState();

        var request = new UpdateReminderOccurrenceRequest(item.OccursAt, Status: nextStatus);
        if (offlineStore is not null && ReminderOfflineStore.IsLocalId(item.ReminderId))
        {
            offlineStore.EnqueueUpdateOccurrence(item.ReminderId, request);
            return;
        }

        BeginLocalOccurrenceMutation(item.ReminderId);
        try
        {
            var updated = await api.UpdateReminderOccurrenceAsync(item.ReminderId, request);
            if (updated is not null)
            {
                reminders.UpsertOccurrence(updated);
            }
        }
        catch (Exception ex) when (offlineStore is not null && ReminderOfflineStore.IsTransientOffline(ex))
        {
            offlineStore.EnqueueUpdateOccurrence(item.ReminderId, request);
            reminders.ShowStatus("Occurrence updated offline · will sync when connected.", false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to toggle occurrence complete for {ReminderId}", item.ReminderId);
        }
        finally
        {
            EndLocalOccurrenceMutation(item.ReminderId);
        }
    }

    [RelayCommand]
    public void StartEditOccurrence(OccurrenceItemViewModel? item)
    {
        if (item is null) return;
        item.EditText = item.Body;
        item.IsEditing = true;
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    public async Task SaveEditOccurrenceAsync(OccurrenceItemViewModel? item)
    {
        if (item is null) return;
        var newText = item.EditText.Trim();
        if (string.IsNullOrEmpty(newText)) return;

        var previousBody = item.Body;
        var previousCustomBody = item.CustomBody;
        if (string.Equals(newText, previousBody, StringComparison.Ordinal))
        {
            item.IsEditing = false;
            return;
        }

        EnsureRemindersHooked();
        item.Body = newText;
        item.CustomBody = newText;
        item.IsEditing = false;
        SyncCachedOccurrence(item);

        var editRequest = new UpdateReminderOccurrenceRequest(item.OccursAt, CustomBody: newText);
        if (offlineStore is not null && ReminderOfflineStore.IsLocalId(item.ReminderId))
        {
            offlineStore.EnqueueUpdateOccurrence(item.ReminderId, editRequest);
            reminders.ShowStatus("Occurrence updated offline · will sync when connected.", false);
            return;
        }

        BeginLocalOccurrenceMutation(item.ReminderId);
        try
        {
            var saved = await api.UpdateReminderOccurrenceAsync(item.ReminderId, editRequest);
            if (saved is not null)
            {
                reminders.UpsertOccurrence(saved);
            }
            reminders.ShowStatus("Occurrence updated.", false, async () =>
            {
                var reverted = await api.UpdateReminderOccurrenceAsync(
                    item.ReminderId,
                    new UpdateReminderOccurrenceRequest(
                        item.OccursAt,
                        CustomBody: previousCustomBody,
                        ClearCustomBody: previousCustomBody is null));
                item.CustomBody = reverted?.CustomBody ?? previousCustomBody;
                item.Body = reverted?.EffectiveBody ?? previousBody;
                item.EditText = item.Body;
                if (reverted is not null)
                {
                    reminders.UpsertOccurrence(reverted);
                }
                else
                {
                    SyncCachedOccurrence(item);
                }
                reminders.ShowStatus("Changes undone.", false);
            });
        }
        catch (Exception ex) when (offlineStore is not null && ReminderOfflineStore.IsTransientOffline(ex))
        {
            offlineStore.EnqueueUpdateOccurrence(item.ReminderId, editRequest);
            reminders.ShowStatus("Occurrence updated offline · will sync when connected.", false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to save occurrence text for {ReminderId}", item.ReminderId);
        }
        finally
        {
            EndLocalOccurrenceMutation(item.ReminderId);
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    public async Task ResetOccurrenceTextAsync(OccurrenceItemViewModel? item)
    {
        if (item is null || !item.HasCustomText) return;
        var previousCustomBody = item.CustomBody;
        var previousBody = item.Body;

        EnsureRemindersHooked();
        item.CustomBody = null;
        if (!string.IsNullOrEmpty(item.SeriesBody))
        {
            item.Body = item.SeriesBody;
            item.EditText = item.SeriesBody;
        }
        item.IsEditing = false;
        SyncCachedOccurrence(item);

        var resetRequest = new UpdateReminderOccurrenceRequest(item.OccursAt, ClearCustomBody: true);
        if (offlineStore is not null && ReminderOfflineStore.IsLocalId(item.ReminderId))
        {
            offlineStore.EnqueueUpdateOccurrence(item.ReminderId, resetRequest);
            reminders.ShowStatus("Occurrence reset offline · will sync when connected.", false);
            return;
        }

        BeginLocalOccurrenceMutation(item.ReminderId);
        try
        {
            var reset = await api.UpdateReminderOccurrenceAsync(item.ReminderId, resetRequest);
            if (reset is not null)
            {
                item.Body = reset.EffectiveBody;
                item.EditText = reset.EffectiveBody;
                reminders.UpsertOccurrence(reset);
            }
            reminders.ShowStatus("Occurrence reset to series text.", false, async () =>
            {
                var reverted = await api.UpdateReminderOccurrenceAsync(
                    item.ReminderId,
                    new UpdateReminderOccurrenceRequest(item.OccursAt, CustomBody: previousCustomBody));
                item.CustomBody = reverted?.CustomBody ?? previousCustomBody;
                item.Body = reverted?.EffectiveBody ?? previousBody;
                item.EditText = item.Body;
                if (reverted is not null)
                {
                    reminders.UpsertOccurrence(reverted);
                }
                else
                {
                    SyncCachedOccurrence(item);
                }
                reminders.ShowStatus("Changes undone.", false);
            });
        }
        catch (Exception ex) when (offlineStore is not null && ReminderOfflineStore.IsTransientOffline(ex))
        {
            offlineStore.EnqueueUpdateOccurrence(item.ReminderId, resetRequest);
            reminders.ShowStatus("Occurrence reset offline · will sync when connected.", false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to reset occurrence text for {ReminderId}", item.ReminderId);
        }
        finally
        {
            EndLocalOccurrenceMutation(item.ReminderId);
        }
    }

    [RelayCommand]
    public void CancelEditOccurrence(OccurrenceItemViewModel? item)
    {
        if (item is null) return;
        item.IsEditing = false;
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    public async Task StopOccurrenceAsync(OccurrenceItemViewModel? item)
    {
        if (item is null) return;
        var previousStatus = item.Status;
        EnsureRemindersHooked();
        snoozeService?.CancelOccurrenceSnooze(item.ReminderId, item.OccursAt);
        item.IsSnoozed = false;
        item.SnoozeLabel = null;
        item.Status = "skipped";
        SyncCachedOccurrence(item);
        RefreshActiveEventDetailSnoozeState();

        if (offlineStore is not null && ReminderOfflineStore.IsLocalId(item.ReminderId))
        {
            offlineStore.EnqueueDeleteOccurrence(item.ReminderId, item.OccursAt);
            reminders.ShowStatus("Occurrence stopped offline · will sync when connected.", false);
            return;
        }

        BeginLocalOccurrenceMutation(item.ReminderId);
        try
        {
            await api.DeleteReminderOccurrenceAsync(item.ReminderId, item.OccursAt);
            reminders.ShowStatus("Occurrence stopped.", false, async () =>
            {
                var restoreStatus = string.Equals(previousStatus, "skipped", StringComparison.OrdinalIgnoreCase)
                    ? "pending"
                    : previousStatus;
                var restored = await api.UpdateReminderOccurrenceAsync(
                    item.ReminderId,
                    new UpdateReminderOccurrenceRequest(item.OccursAt, Status: restoreStatus));
                item.Status = restored?.Status ?? restoreStatus;
                if (restored is not null)
                {
                    reminders.UpsertOccurrence(restored);
                }
                else
                {
                    SyncCachedOccurrence(item);
                }
                reminders.ShowStatus("Occurrence restored.", false);
            });
        }
        catch (Exception ex) when (offlineStore is not null && ReminderOfflineStore.IsTransientOffline(ex))
        {
            offlineStore.EnqueueDeleteOccurrence(item.ReminderId, item.OccursAt);
            reminders.ShowStatus("Occurrence stopped offline · will sync when connected.", false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to stop occurrence for {ReminderId}", item.ReminderId);
        }
        finally
        {
            EndLocalOccurrenceMutation(item.ReminderId);
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    public async Task RestoreOccurrenceAsync(OccurrenceItemViewModel? item)
    {
        if (item is null) return;
        EnsureRemindersHooked();
        item.Status = "pending";
        SyncCachedOccurrence(item);

        var restoreRequest = new UpdateReminderOccurrenceRequest(item.OccursAt, Status: "pending");
        if (offlineStore is not null && ReminderOfflineStore.IsLocalId(item.ReminderId))
        {
            offlineStore.EnqueueUpdateOccurrence(item.ReminderId, restoreRequest);
            return;
        }

        BeginLocalOccurrenceMutation(item.ReminderId);
        try
        {
            var restored = await api.UpdateReminderOccurrenceAsync(item.ReminderId, restoreRequest);
            if (restored is not null)
            {
                reminders.UpsertOccurrence(restored);
            }
        }
        catch (Exception ex) when (offlineStore is not null && ReminderOfflineStore.IsTransientOffline(ex))
        {
            offlineStore.EnqueueUpdateOccurrence(item.ReminderId, restoreRequest);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to restore occurrence for {ReminderId}", item.ReminderId);
        }
        finally
        {
            EndLocalOccurrenceMutation(item.ReminderId);
        }
    }

    [RelayCommand]
    public void OpenActiveEventInGoogleCalendar()
    {
        var url = ActiveEventDetail?.GoogleCalendarUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri)
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not open Google Calendar event URL");
            reminders.ShowStatus("Could not open Google Calendar in your browser.", true);
        }
    }

    [RelayCommand]
    public void CancelActiveEventSnooze()
    {
        if (snoozeService is null || ActiveEventDetail is not { } detail || string.IsNullOrEmpty(detail.Id))
        {
            return;
        }

        if (detail.FocusedSnoozeDueAt is { } focusedDue && detail.IsRecurring)
        {
            snoozeService.CancelOccurrenceSnooze(detail.Id, focusedDue);
        }
        else
        {
            snoozeService.CancelSnooze(detail.Id);
        }

        RefreshActiveEventDetailSnoozeState();
        reminders.ShowStatus("Snooze cancelled.", false);
    }

    [RelayCommand]
    public void UnsnoozeOccurrence(OccurrenceItemViewModel? item)
    {
        if (snoozeService is null || item is null)
        {
            return;
        }

        snoozeService.CancelOccurrenceSnooze(item.ReminderId, item.OccursAt);
        item.IsSnoozed = false;
        item.SnoozeLabel = null;
        item.SnoozeToolTip = null;
        RefreshActiveEventDetailSnoozeState();
        reminders.ShowStatus("Snooze cancelled.", false);
    }

    [RelayCommand]
    public void CloseEventDetail()
    {
        if (EventDetailCloseRequested is not null)
        {
            EventDetailCloseRequested.Invoke();
        }
        else
        {
            IsEventDetailOpen = false;
        }
    }

    [RelayCommand]
    public async Task ToggleActiveEventCompleteAsync()
    {
        if (ActiveEventDetail is null || string.IsNullOrEmpty(ActiveEventDetail.Id)) return;
        var id = ActiveEventDetail.Id;
        EnsureRemindersHooked();
        CloseEventDetail();
        await reminders.CompleteCommand.ExecuteAsync(id);
    }

    [RelayCommand]
    public void EditActiveEvent()
    {
        if (ActiveEventDetail is null || string.IsNullOrEmpty(ActiveEventDetail.Id)) return;
        var row = reminders.Rows.FirstOrDefault(r => r.Id == ActiveEventDetail.Id)
            ?? new ReminderRow(ActiveEventDetail.Id, "", "", ActiveEventDetail.Title, "", ActiveEventDetail.IsCompleted, false);

        CloseEventDetail();
        Page = CompanionPage.Reminders;
        reminders.StartEdit(row);
    }

    [RelayCommand]
    public async Task CancelFutureActiveEventAsync()
    {
        if (ActiveEventDetail is null || string.IsNullOrEmpty(ActiveEventDetail.Id)) return;
        var id = ActiveEventDetail.Id;
        EnsureRemindersHooked();
        CloseEventDetail();
        await reminders.CancelFutureOccurrencesCommand.ExecuteAsync(id);
    }

    [RelayCommand]
    public async Task DeleteActiveEventAsync()
    {
        if (ActiveEventDetail is null || string.IsNullOrEmpty(ActiveEventDetail.Id)) return;
        var id = ActiveEventDetail.Id;
        EnsureRemindersHooked();
        CloseEventDetail();
        await reminders.DeleteCommand.ExecuteAsync(id);
    }

    internal static string Describe(string commandType) => commandType switch
    {
        CommandTypes.Shutdown => "Shut down",
        CommandTypes.Restart => "Restart",
        CommandTypes.SignOut => "Sign out",
        CommandTypes.Lock => "Lock",
        CommandTypes.Sleep => "Sleep",
        CommandTypes.Hibernate => "Hibernate",
        _ => commandType,
    };

    internal static string IconFor(string commandType) => commandType switch
    {
        CommandTypes.Shutdown => "Icon.PowerSettingsNew",
        CommandTypes.Restart => "Icon.RestartAlt",
        CommandTypes.SignOut => "Icon.Logout",
        CommandTypes.Lock => "Icon.Lock",
        CommandTypes.Sleep => "Icon.Bedtime",
        CommandTypes.Hibernate => "Icon.NightsStay",
        _ => "Icon.Computer",
    };

    /// <summary>"Today 09:14", "Yesterday 23:10", or "Wed 23 Dec 01:16".</summary>
    public static string DescribeMoment(DateTimeOffset moment, bool use24Hour = true, DateOnly? todayOverride = null)
    {
        var local = moment.ToLocalTime();
        var day = DateOnly.FromDateTime(local.Date);
        var today = todayOverride ?? DateOnly.FromDateTime(DateTime.Today);

        var prefix = day == today ? "Today "
            : day == today.AddDays(-1) ? "Yesterday "
            : local.ToString("ddd d MMM ", CultureInfo.CurrentCulture);

        return prefix + TimeFormatting.FormatTime(local, use24Hour);
    }
}

public partial class DevicesViewModel(
    PcConnectClient api,
    ILogger<DevicesViewModel> logger,
    ReminderOfflineStore? offlineStore = null,
    CompanionSettings? settings = null) : ObservableObject
{
    private string? _thisPcId;
    private Task? _loadTask;
    private Task? _commandsRefreshTask;
    private bool _commandsRefreshQueued;
    private readonly Dictionary<string, (string Status, string? ResultMessage)> _statusOverrides = new(StringComparer.Ordinal);
    private readonly Queue<string> _statusOverrideOrder = new();

    private bool Use24HourClock => settings?.Use24HourClock ?? true;

    public string? ThisPcId => _thisPcId;

    private static int StatusRank(string? status) => status switch
    {
        "succeeded" or "failed" or "expired" or "cancelled" or "rejected" => 3,
        "delivered" => 2,
        "issued" or "pending" => 1,
        _ => 0,
    };

    private void RecordStatusOverride(string id, string status, string? resultMessage)
    {
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(status))
        {
            return;
        }

        if (_statusOverrides.TryGetValue(id, out var existing))
        {
            if (StatusRank(status) >= StatusRank(existing.Status))
            {
                var mergedMessage = !string.IsNullOrEmpty(resultMessage) ? resultMessage : existing.ResultMessage;
                _statusOverrides[id] = (status, mergedMessage);
            }
            return;
        }

        _statusOverrides[id] = (status, resultMessage);
        _statusOverrideOrder.Enqueue(id);
        while (_statusOverrideOrder.Count > 200)
        {
            var evicted = _statusOverrideOrder.Dequeue();
            _statusOverrides.Remove(evicted);
        }
    }

    private CommandItem CreateCommandItem(CommandResponse command)
    {
        if (_statusOverrides.TryGetValue(command.Id, out var ov) &&
            StatusRank(ov.Status) >= StatusRank(command.Status))
        {
            command = command with
            {
                Status = ov.Status,
                ResultMessage = !string.IsNullOrEmpty(ov.ResultMessage) ? ov.ResultMessage : command.ResultMessage,
            };
        }

        return new CommandItem(command);
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    [NotifyPropertyChangedFor(nameof(SelectedDeviceStatus))]
    [NotifyPropertyChangedFor(nameof(IsRenameChanged))]
    private DeviceItem? _selectedDevice;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private bool _isBusy;

    /// <summary>The activity log for the selected PC, shown over the page.</summary>
    [ObservableProperty]
    private bool _isLogOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRenameChanged))]
    private string _renameTo = string.Empty;

    public bool IsRenameChanged =>
        SelectedDevice is not null &&
        !string.IsNullOrWhiteSpace(RenameTo) &&
        !string.Equals(RenameTo.Trim(), SelectedDevice.DisplayName, StringComparison.Ordinal);

    /// <summary>Every PC registered to the account, including this one.</summary>
    public ObservableCollection<DeviceItem> Items { get; } = [];

    /// <summary>Every PC but the one being sat at — this PC cannot control itself.</summary>
    public ObservableCollection<DeviceItem> Others { get; } = [];

    public ObservableCollection<CommandItem> RecentCommands { get; } = [];

    /// <summary>The commands the selected PC accepts, as buttons.</summary>
    public ObservableCollection<CommandRow> SelectedCommands { get; } = [];

    /// <summary>The selected PC's own log.</summary>
    public ObservableCollection<ActivityRow> SelectedActivity { get; } = [];

    public string SelectedDeviceStatus => SelectedDevice?.LastSeenDescription ?? string.Empty;

    /// <summary>
    /// Asks the user to confirm a destructive command. Set by the view, because
    /// the prompt is a window and the view model must not create one.
    /// </summary>
    public Func<string, string, string?, Task<string?>>? RequestStepUpPassword { get; set; }

    public event Action? Refreshed;

    public void SetThisPc(string? deviceId)
    {
        _thisPcId = deviceId;
        RebuildOthers();
    }

    public Task LoadAsync()
    {
        if (_loadTask is { IsCompleted: false } inflight)
        {
            return inflight;
        }

        _loadTask = LoadCoreAsync();
        return _loadTask;
    }

    public Task RefreshCommandsQuietlyAsync(bool queueIfBusy = false)
    {
        if (_commandsRefreshTask is { IsCompleted: false } inflight)
        {
            if (queueIfBusy)
            {
                _commandsRefreshQueued = true;
            }
            return inflight;
        }

        _commandsRefreshTask = RefreshCommandsCoreAsync();
        return _commandsRefreshTask;
    }

    private async Task RefreshCommandsCoreAsync()
    {
        do
        {
            _commandsRefreshQueued = false;
            try
            {
                var commands = await api.ListCommandsAsync(50);
                UiDispatcher.Run(() => ApplyFetchedCommands(commands));
            }
            catch (Exception ex) when (ex is PcConnectApiException or HttpRequestException or TaskCanceledException)
            {
                logger.LogDebug(ex, "Quiet command refresh failed");
                break;
            }
        }
        while (_commandsRefreshQueued);
    }

    private void ApplyFetchedCommands(IReadOnlyList<CommandResponse> commands)
    {
        RecentCommands.Clear();
        foreach (var command in commands)
        {
            RecentCommands.Add(CreateCommandItem(command));
        }

        RebuildSelectedDetail();
        Refreshed?.Invoke();
    }

    public void RefreshFormattedTimes()
    {
        var use24Hour = Use24HourClock;
        foreach (var item in Items)
        {
            item.RefreshTimeFormat(use24Hour);
        }

        OnPropertyChanged(nameof(SelectedDeviceStatus));
        RebuildSelectedDetail();
    }

    private async Task LoadCoreAsync()
    {
        if (Items.Count == 0 && offlineStore?.GetDevices() is { Count: > 0 } cachedDevices)
        {
            foreach (var device in cachedDevices)
            {
                Items.Add(new DeviceItem(device, Use24HourClock));
            }
            RebuildOthers();
            RebuildSelectedDetail();
        }

        try
        {
            var devicesTask = api.ListDevicesAsync();
            var commandsTask = api.ListCommandsAsync(50);
            await Task.WhenAll(devicesTask, commandsTask);

            var list = devicesTask.Result;
            var commands = commandsTask.Result;
            offlineStore?.SaveDevices(list);

            // Remember which PC was chosen, not which object represented it.
            // Rebuilding the collection leaves SelectedDevice pointing at an item
            // that is no longer in it: the list shows nothing selected while the
            // command buttons stay enabled, which is exactly the state a reload
            // on reconnect used to produce.
            var previous = SelectedDevice?.Id ?? settings?.SelectedOtherDeviceId;

            Items.Clear();

            foreach (var device in list)
            {
                Items.Add(new DeviceItem(device, Use24HourClock));
            }

            RebuildOthers();

            SelectedDevice = Others.FirstOrDefault(item => item.Id == previous) ?? Others.FirstOrDefault();

            RecentCommands.Clear();
            foreach (var command in commands)
            {
                RecentCommands.Add(CreateCommandItem(command));
            }

            RebuildSelectedDetail();
            Refreshed?.Invoke();
        }
        catch (Exception ex) when (ex is PcConnectApiException or HttpRequestException or TaskCanceledException)
        {
            if (offlineStore is null)
            {
                StatusMessage = "Could not load your PCs.";
            }
            logger.LogWarning(ex, "Device list failed");
        }
    }

    public void ApplyUpdatedDevice(DeviceResponse updated)
    {
        var previousSelectedId = SelectedDevice?.Id;
        var replacement = new DeviceItem(updated, Use24HourClock);
        var existingIndex = -1;
        for (var i = 0; i < Items.Count; i++)
        {
            if (string.Equals(Items[i].Id, updated.Id, StringComparison.Ordinal))
            {
                existingIndex = i;
                break;
            }
        }

        if (existingIndex >= 0)
        {
            Items[existingIndex] = replacement;
        }
        else
        {
            Items.Add(replacement);
        }

        if (offlineStore is not null)
        {
            var snapshot = Items
                .Select(d => new DeviceResponse(
                    d.Id,
                    d.DisplayName,
                    d.Platform,
                    d.OsVersion,
                    string.Empty,
                    "active",
                    d.IsOnline,
                    d.LastSeenAt,
                    DateTimeOffset.UtcNow,
                    d.AllowedCommands,
                    d.PasswordRequiredCommands))
                .ToList();
            offlineStore.SaveDevices(snapshot);
        }

        RebuildOthers();
        if (string.Equals(previousSelectedId, updated.Id, StringComparison.Ordinal))
        {
            SelectedDevice = Others.FirstOrDefault(item => item.Id == updated.Id) ?? Others.FirstOrDefault();
            RenameTo = SelectedDevice?.DisplayName ?? string.Empty;
        }

        OnPropertyChanged(nameof(IsRenameChanged));
        RebuildSelectedDetail();
        Refreshed?.Invoke();
    }

    private void RebuildOthers()
    {
        var preferredId = SelectedDevice?.Id ?? settings?.SelectedOtherDeviceId;
        Others.Clear();

        foreach (var device in Items.Where(d => d.Id != _thisPcId))
        {
            Others.Add(device);
        }

        if (SelectedDevice is null || Others.All(d => d.Id != SelectedDevice.Id))
        {
            SelectedDevice = (preferredId is not null
                ? Others.FirstOrDefault(d => d.Id == preferredId)
                : null) ?? Others.FirstOrDefault();
        }
    }

    partial void OnSelectedDeviceChanged(DeviceItem? value)
    {
        if (value is not null && settings is not null)
        {
            settings.SelectedOtherDeviceId = value.Id;
        }
        RenameTo = value?.DisplayName ?? string.Empty;
        IsLogOpen = false;
        RebuildSelectedDetail();
    }

    public static bool IsCommandAllowed(DeviceItem device, string type) =>
        device.AllowedCommands.Count == 0 || device.AllowedCommands.Contains(type, StringComparer.Ordinal);

    public static bool IsCommandProtected(DeviceItem device, string type) =>
        IsCommandAllowed(device, type) && device.PasswordRequiredCommands.Contains(type, StringComparer.Ordinal);

    private void RebuildSelectedDetail()
    {
        SelectedCommands.Clear();
        SelectedActivity.Clear();

        if (SelectedDevice is null)
        {
            return;
        }

        foreach (var type in CommandTypes.All)
        {
            if (!IsCommandAllowed(SelectedDevice, type))
            {
                continue;
            }

            SelectedCommands.Add(new CommandRow
            {
                Type = type,
                Name = ShellViewModel.Describe(type),
                IconKey = ShellViewModel.IconFor(type),
                Accepted = true,
                AsksForPassword = IsCommandProtected(SelectedDevice, type),
            });
        }

        foreach (var command in RecentCommands.Where(c => c.DeviceId == SelectedDevice.Id).Take(20))
        {
            SelectedActivity.Add(new ActivityRow(
                Event: ShellViewModel.Describe(command.Type),
                Time: ShellViewModel.DescribeMoment(command.IssuedAt, Use24HourClock),
                Source: "from this PC",
                Outcome: OutcomeOf(command.Status, command.ResultMessage),
                Tone: ToneOf(command.Status)));
        }
    }

    internal static string OutcomeOf(string status, string? resultMessage) => status switch
    {
        null or "" => "Unknown",
        "succeeded" => "Done",
        "expired" => "Expired · offline",
        "failed" => string.IsNullOrWhiteSpace(resultMessage) ? "Failed" : resultMessage,
        "pending" => "Sending",
        "delivered" => "Delivered",
        _ => char.ToUpperInvariant(status[0]) + status[1..],
    };

    internal static Tone ToneOf(string status) => status switch
    {
        "succeeded" => Tone.Good,
        "expired" or "failed" or "rejected" => Tone.Bad,
        _ => Tone.Neutral,
    };

    /// <summary>
    /// No PC selected, no command. The guard inside <see cref="SendAsync"/>
    /// already stopped anything being sent, but it did so silently: the buttons
    /// looked usable, and pressing "Shut down" with an empty list did nothing at
    /// all, which reads as a broken application rather than as a precondition.
    /// </summary>
    private bool CanSend(string? commandType) =>
        SelectedDevice is not null && !string.IsNullOrWhiteSpace(commandType);

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task SendAsync(string? commandType)
    {
        if (SelectedDevice is null || string.IsNullOrWhiteSpace(commandType))
        {
            return;
        }

        if (!CommandTypes.TryNormalise(commandType, out var normalised))
        {
            return;
        }

        if (!IsCommandAllowed(SelectedDevice, normalised))
        {
            StatusMessage = $"{ShellViewModel.Describe(normalised)} is disabled in {SelectedDevice.DisplayName}'s desktop preferences.";
            return;
        }

        var targetDeviceId = SelectedDevice.Id;
        var targetDisplayName = SelectedDevice.DisplayName;
        var requiresStepUpLocally = IsCommandProtected(SelectedDevice, normalised);

        IsBusy = true;
        StatusMessage = string.Empty;

        try
        {
            string? stepUpToken = null;

            // The target PC decides which commands need fresh confirmation.
            // Prompt before sending so the user sees one dialog rather than a
            // rejected request followed by a dialog.
            if (requiresStepUpLocally && RequestStepUpPassword is not null)
            {
                stepUpToken = await AcquireStepUpTokenAsync(normalised, targetDisplayName);
                if (stepUpToken is null)
                {
                    StatusMessage = "Cancelled.";
                    return;
                }
            }

            CommandResponse? command;
            try
            {
                command = await api.IssueCommandAsync(new IssueCommandRequest(
                    Guid.CreateVersion7().ToString(),
                    targetDeviceId,
                    normalised,
                    null,
                    null,
                    stepUpToken));
            }
            catch (PcConnectApiException ex) when (ex.IsStepUpRequired && stepUpToken is null && RequestStepUpPassword is not null)
            {
                // Desktop command policy changed after this client last loaded devices.
                // Launch the step-up prompt immediately instead of surfacing a raw error.
                logger.LogInformation("Server required step-up for {Command} on {Device}; prompting user", normalised, targetDisplayName);
                stepUpToken = await AcquireStepUpTokenAsync(normalised, targetDisplayName);
                if (stepUpToken is null)
                {
                    StatusMessage = "Cancelled.";
                    _ = LoadAsync();
                    return;
                }

                command = await api.IssueCommandAsync(new IssueCommandRequest(
                    Guid.CreateVersion7().ToString(),
                    targetDeviceId,
                    normalised,
                    null,
                    null,
                    stepUpToken));
            }

            if (command is not null)
            {
                RecentCommands.Insert(0, CreateCommandItem(command));
                while (RecentCommands.Count > 50)
                {
                    RecentCommands.RemoveAt(RecentCommands.Count - 1);
                }

                RebuildSelectedDetail();
                StatusMessage = $"{ShellViewModel.Describe(normalised)} sent to {targetDisplayName}.";
                Refreshed?.Invoke();
            }
        }
        catch (PcConnectApiException ex)
        {
            StatusMessage = ex.Message;
            logger.LogInformation("Command failed: {Code}", ex.Code);
            if (ex.Code == PCConnect.Core.ErrorCodes.CommandTypeNotAllowed)
            {
                _ = LoadAsync();
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            StatusMessage = "Could not reach the PCConnect server.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task<string?> AcquireStepUpTokenAsync(string commandType, string deviceName)
    {
        string? errorMessage = null;

        while (true)
        {
            // Pre-start the step-up challenge while the user types their password
            // so verification only waits on a single HTTP round-trip.
            var challengeTask = api.StartStepUpAsync();
            var password = await RequestStepUpPassword!(commandType, deviceName, errorMessage);
            if (password is null)
            {
                _ = challengeTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                return null;
            }

            try
            {
                var challenge = await challengeTask;
                if (challenge is null)
                {
                    errorMessage = "Could not reach the PCConnect server.";
                    continue;
                }

                var verified = await api.VerifyStepUpWithPasswordAsync(challenge.ChallengeId, password);
                return verified?.StepUpToken;
            }
            catch (PcConnectApiException ex) when (ex.Code == PCConnect.Core.ErrorCodes.AuthStepUpInvalid)
            {
                errorMessage = ex.Message;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or PcConnectApiException)
            {
                errorMessage = ex is PcConnectApiException apiEx
                    ? apiEx.Message
                    : "Could not reach the PCConnect server.";
            }
        }
    }

    [RelayCommand]
    private async Task RenameAsync()
    {
        if (SelectedDevice is null || string.IsNullOrWhiteSpace(RenameTo) || RenameTo == SelectedDevice.DisplayName)
        {
            return;
        }

        try
        {
            var trimmed = RenameTo.Trim();
            var updated = await api.UpdateDeviceAsync(SelectedDevice.Id, new UpdateDeviceRequest(DisplayName: trimmed));
            if (updated is not null)
            {
                ApplyUpdatedDevice(updated);
            }
            StatusMessage = $"Renamed to {trimmed}.";
        }
        catch (Exception ex) when (ex is PcConnectApiException or HttpRequestException or TaskCanceledException)
        {
            StatusMessage = "Could not rename that PC.";
            logger.LogWarning(ex, "Rename failed");
        }
    }

    [RelayCommand]
    private void ShowLog()
    {
        IsLogOpen = true;
        _ = RefreshCommandsQuietlyAsync();
    }

    [RelayCommand]
    private void CloseLog() => IsLogOpen = false;

    public void ApplyPresence(DevicePresenceEvent presence)
    {
        foreach (var item in Items.Where(i => i.Id == presence.DeviceId))
        {
            item.IsOnline = presence.IsOnline;
        }

        OnPropertyChanged(nameof(SelectedDeviceStatus));
    }

    public bool ApplyCommandStatus(CommandStatusEvent status)
    {
        RecordStatusOverride(status.Id, status.Status, status.ResultMessage);

        var matched = false;
        foreach (var item in RecentCommands.Where(c => c.Id == status.Id))
        {
            if (StatusRank(status.Status) >= StatusRank(item.Status))
            {
                item.Status = status.Status;
            }
            if (!string.IsNullOrEmpty(status.ResultMessage))
            {
                item.ResultMessage = status.ResultMessage;
            }
            matched = true;
        }

        StatusMessage = status.Status switch
        {
            "succeeded" => "Done.",
            "expired" => "Not delivered — that PC was offline.",
            "failed" => $"The PC could not do that{(status.ResultMessage is null ? "." : $": {status.ResultMessage}")}",
            _ => StatusMessage,
        };

        RebuildSelectedDetail();
        if (matched)
        {
            Refreshed?.Invoke();
        }
        return matched;
    }
}

public partial class DeviceItem(DeviceResponse device, bool use24Hour = true) : ObservableObject
{
    private bool _use24Hour = use24Hour;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LastSeenDescription))]
    [NotifyPropertyChangedFor(nameof(Summary))]
    private bool _isOnline = device.IsOnline;

    public string Id { get; } = device.Id;

    public string DisplayName { get; } = device.DisplayName;

    public string Platform { get; } = device.Platform;

    public string OsVersion { get; } = device.OsVersion;

    public IReadOnlyList<string> AllowedCommands { get; } = device.AllowedCommands;

    public IReadOnlyList<string> PasswordRequiredCommands { get; } = device.PasswordRequiredCommands;

    public DateTimeOffset? LastSeenAt { get; } = device.LastSeenAt;

    public string LastSeenDescription => IsOnline
        ? "Online"
        : LastSeenAt is { } seen
            ? $"Last seen {ShellViewModel.DescribeMoment(seen, _use24Hour)}"
            : "Never seen";

    /// <summary>"Online · Windows 11" — the line under a PC's name.</summary>
    public string Summary => string.IsNullOrWhiteSpace(OsVersion)
        ? LastSeenDescription
        : $"{LastSeenDescription} · {OsVersion}";

    internal void RefreshTimeFormat(bool use24Hour)
    {
        _use24Hour = use24Hour;
        OnPropertyChanged(nameof(LastSeenDescription));
        OnPropertyChanged(nameof(Summary));
    }
}

public partial class CommandItem(CommandResponse command) : ObservableObject
{
    [ObservableProperty]
    private string _status = command.Status;

    public string Id { get; } = command.Id;

    public string DeviceId { get; } = command.DeviceId;

    public string Type { get; } = command.Type;

    public string? ResultMessage { get; set; } = command.ResultMessage;

    public DateTimeOffset IssuedAt { get; } = command.IssuedAt;

    public string Summary => $"{ShellViewModel.Describe(Type)} · {IssuedAt.ToLocalTime():HH:mm:ss}";
}
