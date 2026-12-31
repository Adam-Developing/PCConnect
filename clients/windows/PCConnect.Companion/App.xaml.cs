using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PCConnect.Agent.Execution;
using PCConnect.Client;
using PCConnect.Companion.Services;
using PCConnect.Companion.ViewModels;
using PCConnect.Companion.Views;

namespace PCConnect.Companion;

/// <summary>
/// The companion runs in the user's own session. It is the half of the Windows
/// client that a person interacts with: signing in, registering a PC, issuing
/// commands, and seeing reminders (ADR-0012).
///
/// It also serves the two session-bound commands — lock and sign out — that the
/// service in session 0 cannot perform itself.
/// </summary>
public partial class App : Application
{
    private IHost? _host;
    private CancellationTokenSource? _sessionServerCts;
    private Process? _localAgentProcess;
    private IntPtr _agentJobHandle;
    private InstanceCoordinator? _instanceCoordinator;
    private MainWindow? _mainWindow;
    private bool _isExiting;
    private bool _exceptionHandlersRegistered;

    protected override async void OnStartup(StartupEventArgs e)
    {
        RegisterGlobalExceptionHandlers();

        // Keep the companion alive across full-screen reminder popup closes and
        // minimize-to-tray hides; shutdown only happens explicitly (Tray -> Exit
        // or closing the signed-out login window).
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        base.OnStartup(e);

        var isAutomaticStartup = StartupRegistration.IsAutomaticStartupLaunch(e.Args);

        _instanceCoordinator = new InstanceCoordinator();
        if (!await _instanceCoordinator.EnsureSingleInstanceAsync(showExistingWindow: !isAutomaticStartup))
        {
            _instanceCoordinator.Dispose();
            _instanceCoordinator = null;
            Shutdown();
            return;
        }

        var builder = Host.CreateApplicationBuilder();

        builder.Configuration
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: true)
            .AddEnvironmentVariables("PCCONNECT_COMPANION_");

        builder.Services.Configure<CompanionOptions>(builder.Configuration.GetSection("Companion"));

        builder.Services.AddSingleton<ITokenStore>(sp => new DpapiTokenStore(
            sp.GetRequiredService<ILoggerFactory>().CreateLogger<DpapiTokenStore>()));

        builder.Services.AddSingleton(sp =>
        {
            var options = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<CompanionOptions>>().Value;
            return new PcConnectClientOptions
            {
                BaseAddress = options.BaseAddress,
                ClientKind = PCConnect.Core.Domain.ClientKinds.DesktopAgent,
                ClientVersion = options.Version,
            };
        });

        builder.Services.AddHttpClient<PcConnectClient>()
            .ConfigurePrimaryHttpMessageHandler(PcConnectHttpHandler.Create)
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        builder.Services.AddSingleton<PcConnectRealtimeClient>();

        builder.Services.AddSingleton<ProvisioningPipeClient>();
        builder.Services.AddSingleton<CompanionSettings>();
        builder.Services.AddSingleton<StartupRegistration>();
        builder.Services.AddSingleton<ReminderOfflineStore>();
        builder.Services.AddSingleton<DesktopSelfUpdater>();

        builder.Services.AddSingleton<ReminderSnoozeService>();
        builder.Services.AddSingleton<ShellViewModel>();
        builder.Services.AddSingleton<SettingsViewModel>();
        builder.Services.AddSingleton<DevicesViewModel>();
        builder.Services.AddSingleton<RemindersViewModel>();
        builder.Services.AddSingleton<AccountViewModel>();
        builder.Services.AddSingleton<ReminderPresenter>();
        builder.Services.AddSingleton<TrayIcon>();

        _host = builder.Build();
        await _host.StartAsync();

        _host.Services.GetRequiredService<StartupRegistration>().EnsureCurrentCommandIfEnabled();

        StartSessionCommandServer();
        await EnsureLocalAgentRunningAsync();

        _host.Services.GetRequiredService<RemindersViewModel>().Initialise();

        var settings = _host.Services.GetRequiredService<CompanionSettings>();
        var shell = _host.Services.GetRequiredService<ShellViewModel>();

        var appLogger = _host.Services.GetRequiredService<ILoggerFactory>().CreateLogger<App>();
        _instanceCoordinator.StartListening(
            () => Dispatcher.InvokeAsync(ShowMainWindow).Task,
            appLogger);

        shell.ShutdownForUpdateRequested += () => Dispatcher.BeginInvoke(BeginExplicitShutdown);

        try
        {
            await shell.InitialiseAsync();
        }
        catch (Exception ex)
        {
            appLogger.LogError(ex, "Initialisation failed during startup; continuing with tray and UI");
            RecordDiagnosticError("Startup.InitialiseAsync", ex);
        }

        var shouldShowConsole = StartupRegistration.ShouldShowConsoleOnStartup(
            isAutomaticStartup: isAutomaticStartup,
            hasCompletedFirstOpen: settings.HasCompletedFirstOpen,
            isSignedIn: shell.IsSignedIn);

        if (shell.IsSignedIn)
        {
            settings.HasCompletedFirstOpen = true;
        }

        shell.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ShellViewModel.IsSignedIn) && shell.IsSignedIn)
            {
                settings.HasCompletedFirstOpen = true;
            }
        };

        var api = _host.Services.GetRequiredService<PcConnectClient>();
        _ = Task.Run(() => api.RunProactiveRefreshLoopAsync(_sessionServerCts!.Token));
        _ = Task.Run(() => shell.RunOfflineSyncLoopAsync(_sessionServerCts!.Token));
        _ = Task.Run(() => shell.RunRealtimeFallbackLoopAsync(_sessionServerCts!.Token));

        Microsoft.Win32.SystemEvents.SessionSwitch += OnSystemSessionSwitch;
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnSystemPowerModeChanged;

        _host.Services.GetRequiredService<TrayIcon>().Show(
            () => Dispatcher.BeginInvoke(ShowMainWindow),
            () => Dispatcher.BeginInvoke(BeginExplicitShutdown));

        if (shouldShowConsole)
        {
            ShowMainWindow();
        }

        var presenter = _host.Services.GetRequiredService<ReminderPresenter>();
        presenter.Start();
    }

    private void ShowMainWindow()
    {
        if (_host is null)
        {
            return;
        }

        var isCreating = _mainWindow is null;
        if (_mainWindow is null)
        {
            var window = new MainWindow { DataContext = _host.Services.GetRequiredService<ShellViewModel>() };
            window.ApplyWindowPlacement(_host.Services.GetRequiredService<CompanionSettings>());
            window.Closed += (_, _) =>
            {
                if (ReferenceEquals(_mainWindow, window))
                {
                    _mainWindow = null;
                }
            };
            _mainWindow = window;
            MainWindow = window;
        }

        var targetWindow = _mainWindow;
        var wasHidden = isCreating || !targetWindow.IsVisible;
        if (wasHidden)
        {
            _host.Services.GetRequiredService<ShellViewModel>().ResetTransientWindowState();
        }

        targetWindow.Show();
        if (targetWindow.WindowState == WindowState.Minimized)
        {
            targetWindow.WindowState = WindowState.Normal;
        }

        var presenter = _host.Services.GetService<ReminderPresenter>();
        if (presenter is not { HasActiveOverlay: true })
        {
            BringWindowToForeground(targetWindow);
        }
        else
        {
            presenter.NotifyConsoleShownBehindOverlay(targetWindow);
            presenter.BringOverlayToFront();
        }
    }

    private static void BringWindowToForeground(Window window)
    {
        if (!window.Activate())
        {
            window.Topmost = true;
            window.Topmost = false;
            window.Activate();
        }

        window.Focus();
    }

    /// <summary>
    /// Serves lock and sign-out for the service. The verbs are a closed set of
    /// two; nothing from the network reaches this code as data.
    /// </summary>
    private void StartSessionCommandServer()
    {
        _sessionServerCts = new CancellationTokenSource();
        var logger = _host!.Services.GetRequiredService<ILoggerFactory>().CreateLogger<SessionCommandServer>();

        var server = new SessionCommandServer(logger, verb =>
        {
            if (verb == NamedPipeSessionBridge.LockVerb)
            {
                var ok = SessionActions.LockWorkstation();
                var token = _sessionServerCts.Token;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(800, token);
                        await Dispatcher.InvokeAsync(() => _host?.Services.GetService<ShellViewModel>()?.OnSessionResumed());
                    }
                    catch
                    {
                        // Best-effort refresh after local lock command
                    }
                });
                return ok;
            }

            if (verb == NamedPipeSessionBridge.SignOutVerb)
            {
                return SessionActions.SignOut();
            }

            return false;
        });

        _ = Task.Run(() => server.RunAsync(_sessionServerCts.Token));
    }

    private void RegisterGlobalExceptionHandlers()
    {
        if (_exceptionHandlersRegistered)
        {
            return;
        }

        _exceptionHandlersRegistered = true;

        DispatcherUnhandledException += (_, args) =>
        {
            var logger = _host?.Services.GetService<ILoggerFactory>()?.CreateLogger<App>();
            logger?.LogError(args.Exception, "Unhandled UI dispatcher exception");
            RecordDiagnosticError("DispatcherUnhandledException", args.Exception);

            if (args.Exception is OutOfMemoryException or AccessViolationException)
            {
                return;
            }

            try
            {
                if (_host?.Services.GetService<ShellViewModel>() is { } shell)
                {
                    if (shell.IsSignedIn && _host.Services.GetService<RemindersViewModel>() is { } reminders)
                    {
                        reminders.ShowStatus("Something went wrong. Please try again.", isError: true);
                    }
                    else
                    {
                        shell.StatusMessage = "Something went wrong. Please try again.";
                    }
                }
            }
            catch
            {
                // Avoid throwing inside the last-chance UI exception handler.
            }

            args.Handled = true;
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            var logger = _host?.Services.GetService<ILoggerFactory>()?.CreateLogger<App>();
            logger?.LogError(args.Exception, "Unobserved background task exception");
            RecordDiagnosticError("UnobservedTaskException", args.Exception);
            args.SetObserved();
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
            {
                var logger = _host?.Services.GetService<ILoggerFactory>()?.CreateLogger<App>();
                logger?.LogCritical(ex, "Unhandled AppDomain exception (terminating={Terminating})", args.IsTerminating);
                RecordDiagnosticError($"AppDomain.UnhandledException(terminating={args.IsTerminating})", ex);
            }
        };
    }

    private static void RecordDiagnosticError(string source, Exception ex)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PCConnect");
            Directory.CreateDirectory(dir);
            var logPath = Path.Combine(dir, "companion-errors.log");

            if (File.Exists(logPath) && new FileInfo(logPath).Length > 512 * 1024)
            {
                File.WriteAllText(logPath, string.Empty);
            }

            var entry = $"[{DateTimeOffset.Now:O}] {source}{Environment.NewLine}{ex}{Environment.NewLine}{Environment.NewLine}";
            File.AppendAllText(logPath, entry);
        }
        catch
        {
            // Diagnostic logging must never throw.
        }
    }

    /// <summary>
    /// When running as a standalone/portable test build without the Windows
    /// service installed, automatically launches a sibling PCConnect.Agent.exe
    /// in the background and binds it to a Win32 Job Object so it always exits
    /// whenever PCConnect.Companion exits.
    /// </summary>
    private async Task EnsureLocalAgentRunningAsync()
    {
        var pipe = _host!.Services.GetRequiredService<ProvisioningPipeClient>();
        try
        {
            using var probeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(350));
            var existing = await pipe.WhoAmIAsync(probeCts.Token);
            if (existing.IsRunning)
            {
                AttachExistingSessionAgentsToJob();
                return;
            }
        }
        catch (Exception)
        {
            // No reachable Windows service or external agent is listening on the pipe yet.
        }

        var nestedAgent = Path.Combine(AppContext.BaseDirectory, "agent", "PCConnect.Agent.exe");
        var flatAgent = Path.Combine(AppContext.BaseDirectory, "PCConnect.Agent.exe");
        var siblingAgent = File.Exists(nestedAgent) ? nestedAgent : flatAgent;
        if (!File.Exists(siblingAgent))
        {
            return;
        }

        var options = _host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<CompanionOptions>>().Value;
        var logger = _host.Services.GetRequiredService<ILoggerFactory>().CreateLogger<App>();

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = siblingAgent,
                WorkingDirectory = Path.GetDirectoryName(siblingAgent) ?? AppContext.BaseDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.Environment["PCCONNECT_AGENT_AGENT__BASEADDRESS"] = options.BaseAddress;

            _localAgentProcess = Process.Start(psi);
            if (_localAgentProcess is not null)
            {
                BindProcessToKillOnCloseJob(_localAgentProcess);
            }

            for (var attempt = 0; attempt < 8; attempt++)
            {
                await Task.Delay(200);
                try
                {
                    using var waitCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
                    if ((await pipe.WhoAmIAsync(waitCts.Token)).IsRunning)
                    {
                        break;
                    }
                }
                catch (Exception)
                {
                    // Agent still initialising
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not start sibling PCConnect.Agent.exe");
        }
    }

    private void BindProcessToKillOnCloseJob(Process process)
    {
        try
        {
            if (_agentJobHandle == IntPtr.Zero)
            {
                _agentJobHandle = ChildProcessJob.CreateKillOnCloseJob();
            }

            if (_agentJobHandle != IntPtr.Zero)
            {
                ChildProcessJob.AssignProcess(_agentJobHandle, process.Handle);
            }
        }
        catch
        {
            // Best-effort job binding; explicit OnExit cleanup still runs.
        }
    }

    private void AttachExistingSessionAgentsToJob()
    {
        var currentSessionId = Process.GetCurrentProcess().SessionId;
        foreach (var proc in Process.GetProcessesByName("PCConnect.Agent"))
        {
            using (proc)
            {
                try
                {
                    // Never touch a Session 0 Windows Service; only bind user-session test agents.
                    if (proc.SessionId == currentSessionId && currentSessionId != 0)
                    {
                        BindProcessToKillOnCloseJob(proc);
                    }
                }
                catch
                {
                    // Ignore inaccessible processes
                }
            }
        }
    }

    private void StopLocalAgents()
    {
        if (_localAgentProcess is { } agentProc)
        {
            try
            {
                if (!agentProc.HasExited)
                {
                    agentProc.Kill(entireProcessTree: true);
                    agentProc.WaitForExit(1500);
                }
            }
            catch
            {
                // Best-effort cleanup on shutdown
            }
            finally
            {
                agentProc.Dispose();
                _localAgentProcess = null;
            }
        }

        // Also stop any user-session PCConnect.Agent processes (never Session 0 Windows services).
        var currentSessionId = Process.GetCurrentProcess().SessionId;
        if (currentSessionId != 0)
        {
            foreach (var proc in Process.GetProcessesByName("PCConnect.Agent"))
            {
                using (proc)
                {
                    try
                    {
                        if (proc.SessionId == currentSessionId && !proc.HasExited)
                        {
                            proc.Kill(entireProcessTree: true);
                        }
                    }
                    catch
                    {
                        // Ignore processes already exiting or owned by another user/service
                    }
                }
            }
        }

        if (_agentJobHandle != IntPtr.Zero)
        {
            ChildProcessJob.Close(_agentJobHandle);
            _agentJobHandle = IntPtr.Zero;
        }
    }

    private void OnSystemSessionSwitch(object sender, Microsoft.Win32.SessionSwitchEventArgs e)
    {
        if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionUnlock)
        {
            _ = Dispatcher.InvokeAsync(() => _host?.Services.GetService<ShellViewModel>()?.OnSessionResumed());
        }
    }

    private void OnSystemPowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Resume)
        {
            _ = Dispatcher.InvokeAsync(() => _host?.Services.GetService<ShellViewModel>()?.OnSessionResumed());
        }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        FlushUserState();
        base.OnSessionEnding(e);
    }

    private void FlushUserState()
    {
        if (_host is null)
        {
            return;
        }

        try
        {
            var settings = _host.Services.GetService<CompanionSettings>();
            if (settings is not null)
            {
                if (_mainWindow is not null)
                {
                    _mainWindow.SaveWindowPlacement(settings);
                }

                settings.Flush();
            }

            if (_host.Services.GetService<ReminderOfflineStore>() is { } offlineStore)
            {
                offlineStore.FlushPersistenceAsync().GetAwaiter().GetResult();
            }
        }
        catch
        {
            // Best-effort persistence flush on shutdown/logoff.
        }
    }

    private void BeginExplicitShutdown()
    {
        if (_isExiting)
        {
            return;
        }

        _isExiting = true;
        try
        {
            _host?.Services.GetService<TrayIcon>()?.Dispose();
        }
        catch
        {
            // Best-effort early tray icon removal.
        }

        if (_mainWindow is not null)
        {
            _mainWindow.IsApplicationExiting = true;
        }

        Shutdown(0);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _isExiting = true;

        try
        {
            Microsoft.Win32.SystemEvents.SessionSwitch -= OnSystemSessionSwitch;
            Microsoft.Win32.SystemEvents.PowerModeChanged -= OnSystemPowerModeChanged;
        }
        catch
        {
            // Best-effort event unhook during shutdown.
        }

        try
        {
            _sessionServerCts?.Cancel();
        }
        catch
        {
            // Ignore already-disposed cancellation source.
        }

        try
        {
            FlushUserState();
        }
        catch
        {
            // Best-effort persistence flush.
        }

        // Terminate the local user-session agent synchronously BEFORE stopping the host,
        // because WPF does not await async void OnExit methods.
        try
        {
            StopLocalAgents();
        }
        catch
        {
            // Best-effort agent cleanup.
        }

        try
        {
            _instanceCoordinator?.Dispose();
        }
        catch
        {
            // Best-effort mutex/pipe cleanup.
        }
        finally
        {
            _instanceCoordinator = null;
        }

        if (_host is not null)
        {
            var host = _host;
            _host = null;

            try
            {
                host.Services.GetService<TrayIcon>()?.Dispose();
            }
            catch
            {
                // Best-effort tray icon disposal.
            }

            try
            {
                Task.Run(async () =>
                {
                    try
                    {
                        await host.StopAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Best-effort host stop.
                    }

                    try
                    {
                        if (host is IAsyncDisposable asyncDisposable)
                        {
                            await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                        }
                        else
                        {
                            host.Dispose();
                        }
                    }
                    catch
                    {
                        // Best-effort host disposal.
                    }
                }).Wait(TimeSpan.FromSeconds(3));
            }
            catch
            {
                // Do not hang shutdown if a background task does not finish within the timeout.
            }
        }

        base.OnExit(e);
        Environment.Exit(e.ApplicationExitCode);
    }
}

public sealed class CompanionOptions
{
    public string BaseAddress { get; set; } = "https://pcconnect.adamdeveloping.co.uk";

    public string Version { get; set; } =
        typeof(CompanionOptions).Assembly.GetName().Version?.ToString(3) ?? "5.0.0";

    /// <summary>Reminder window colours, carried over from the v1 settings panel.</summary>
    public string ReminderBackground { get; set; } = "#CC10151A";

    public string ReminderForeground { get; set; } = "#E4EAF0";

    public bool Use24HourClock { get; set; } = true;
}

/// <summary>The two session-bound actions, through Win32 and nothing else.</summary>
internal static class SessionActions
{
    private const uint EwxLogoff = 0x00000000;
    private const uint EwxForceIfHung = 0x00000010;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LockWorkStation();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ExitWindowsEx(uint flags, uint reason);

    public static bool LockWorkstation() => LockWorkStation();

    public static bool SignOut() => ExitWindowsEx(EwxLogoff | EwxForceIfHung, 0);
}

/// <summary>
/// Win32 Job Object configured with <c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c> so
/// any companion-managed local agent process is guaranteed by the OS kernel to
/// terminate immediately when PCConnect.Companion exits (gracefully or abruptly).
/// </summary>
internal static class ChildProcessJob
{
    private const int JobObjectExtendedLimitInformationClass = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(
        IntPtr hJob,
        int jobObjectInfoClass,
        ref JobObjectExtendedLimitInformation lpJobObjectInfo,
        uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    public static IntPtr CreateKillOnCloseJob()
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        var info = new JobObjectExtendedLimitInformation
        {
            BasicLimitInformation = new JobObjectBasicLimitInformation
            {
                LimitFlags = JobObjectLimitKillOnJobClose,
            },
        };

        if (!SetInformationJobObject(
                job,
                JobObjectExtendedLimitInformationClass,
                ref info,
                (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>()))
        {
            CloseHandle(job);
            return IntPtr.Zero;
        }

        return job;
    }

    public static bool AssignProcess(IntPtr jobHandle, IntPtr processHandle) =>
        jobHandle != IntPtr.Zero && processHandle != IntPtr.Zero && AssignProcessToJobObject(jobHandle, processHandle);

    public static void Close(IntPtr jobHandle)
    {
        if (jobHandle != IntPtr.Zero)
        {
            CloseHandle(jobHandle);
        }
    }
}
