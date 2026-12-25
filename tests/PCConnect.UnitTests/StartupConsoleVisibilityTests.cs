using Microsoft.Extensions.Logging.Abstractions;
using PCConnect.Client;
using PCConnect.Companion.Services;
using PCConnect.Companion.ViewModels;
using Shouldly;

namespace PCConnect.UnitTests;

public sealed class StartupConsoleVisibilityTests : IDisposable
{
    private readonly List<string> _tempFiles = [];

    [Theory]
    [InlineData("--startup")]
    [InlineData("-startup")]
    [InlineData("/startup")]
    [InlineData("--STARTUP")]
    [InlineData("--autostart")]
    [InlineData("--background")]
    [InlineData("--minimized")]
    [InlineData("--silent")]
    public void IsAutomaticStartupLaunch_recognises_automatic_startup_flags(string flag)
    {
        StartupRegistration.IsAutomaticStartupLaunch([flag], startupShortcutPath: "")
            .ShouldBeTrue();
    }

    [Fact]
    public void IsAutomaticStartupLaunch_is_false_for_manual_exe_start_menu_and_desktop_launches()
    {
        const string userStartup = @"C:\Users\Adam\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup";
        const string commonStartup = @"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\StartUp";

        // Direct double-click on PCConnect.Companion.exe (no arguments, no shortcut link)
        StartupRegistration.IsAutomaticStartupLaunch([], startupShortcutPath: "", userStartup, commonStartup)
            .ShouldBeFalse();
        StartupRegistration.IsAutomaticStartupLaunch([])
            .ShouldBeFalse();

        // Clicking PCConnect from the Start Menu Programs folder (NOT Startup)
        StartupRegistration.IsAutomaticStartupLaunch(
                [],
                startupShortcutPath: @"C:\Users\Adam\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\PCConnect (Test)\PCConnect.lnk",
                userStartupFolder: userStartup,
                commonStartupFolder: commonStartup)
            .ShouldBeFalse();

        // Sibling folder starting with "Startup" prefix must not false-match
        StartupRegistration.IsAutomaticStartupLaunch(
                [],
                startupShortcutPath: @"C:\Users\Adam\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\StartupTools\PCConnect.lnk",
                userStartupFolder: userStartup,
                commonStartupFolder: commonStartup)
            .ShouldBeFalse();

        // Clicking PCConnect from the Desktop shortcut
        StartupRegistration.IsAutomaticStartupLaunch(
                [],
                startupShortcutPath: @"C:\Users\Adam\Desktop\PCConnect (Test).lnk",
                userStartupFolder: userStartup,
                commonStartupFolder: commonStartup)
            .ShouldBeFalse();
    }

    [Fact]
    public void IsAutomaticStartupLaunch_is_true_when_launched_from_Windows_Startup_folder_shortcut()
    {
        const string userStartup = @"C:\Users\Adam\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup";
        const string commonStartup = @"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\StartUp";

        StartupRegistration.IsAutomaticStartupLaunch(
                [],
                startupShortcutPath: @"C:\Users\Adam\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup\PCConnect.lnk",
                userStartupFolder: userStartup,
                commonStartupFolder: commonStartup)
            .ShouldBeTrue();

        StartupRegistration.IsAutomaticStartupLaunch(
                [],
                startupShortcutPath: @"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\StartUp\PCConnect.lnk",
                userStartupFolder: userStartup,
                commonStartupFolder: commonStartup)
            .ShouldBeTrue();
    }

    [Theory]
    // Manual opens (double-clicking exe or Start Menu) must ALWAYS show the console
    [InlineData(false, false, false, true)]
    [InlineData(false, false, true, true)]
    [InlineData(false, true, false, true)]
    [InlineData(false, true, true, true)]
    // Automatic startup on an unconfigured fresh install shows the console once for initial sign-in
    [InlineData(true, false, false, true)]
    // Automatic startup after first opening / once signed in must NOT show the console
    [InlineData(true, false, true, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, true, true, false)]
    public void ShouldShowConsoleOnStartup_respects_manual_vs_automatic_launch_and_first_open_state(
        bool isAutomaticStartup,
        bool hasCompletedFirstOpen,
        bool isSignedIn,
        bool expectedShowConsole)
    {
        StartupRegistration.ShouldShowConsoleOnStartup(
                isAutomaticStartup,
                hasCompletedFirstOpen,
                isSignedIn)
            .ShouldBe(expectedShowConsole);
    }

    [Fact]
    public void StartupRegistration_Set_writes_quoted_exe_with_startup_flag_and_migrates_legacy_entry()
    {
        const string companionExe = @"C:\Users\Adam\AppData\Local\Programs\PCConnect Test\PCConnect.Companion.exe";
        string? storedRunValue = null;

        var startup = StartupRegistration.CreateForTesting(
            NullLogger<StartupRegistration>.Instance,
            executablePathProvider: () => companionExe,
            readRunValue: () => storedRunValue,
            writeRunValue: val => storedRunValue = val);

        startup.IsEnabled.ShouldBeFalse();

        startup.Set(true).ShouldBeTrue();
        startup.IsEnabled.ShouldBeTrue();
        storedRunValue.ShouldBe($"\"{companionExe}\" --startup");

        // Simulate an older installation's Run value that lacked --startup
        storedRunValue = $"\"{companionExe}\"";
        startup.IsEnabled.ShouldBeTrue();

        startup.EnsureCurrentCommandIfEnabled();
        storedRunValue.ShouldBe($"\"{companionExe}\" --startup");

        startup.Set(false).ShouldBeTrue();
        startup.IsEnabled.ShouldBeFalse();
        storedRunValue.ShouldBeNull();
    }

    [Fact]
    public void StartupRegistration_refuses_to_overwrite_registry_with_non_companion_host_process()
    {
        string? storedRunValue = "\"C:\\Program Files\\PCConnect\\PCConnect.Companion.exe\"";
        var writeCalls = 0;

        var startup = StartupRegistration.CreateForTesting(
            NullLogger<StartupRegistration>.Instance,
            executablePathProvider: () => @"C:\Program Files\dotnet\testhost.exe",
            readRunValue: () => storedRunValue,
            writeRunValue: val =>
            {
                writeCalls++;
                storedRunValue = val;
            });

        startup.Set(true).ShouldBeFalse();
        startup.EnsureCurrentCommandIfEnabled();
        writeCalls.ShouldBe(0);
    }

    [Fact]
    public void SettingsViewModel_Load_does_not_write_to_Run_registry_until_user_toggles_switch()
    {
        const string companionExe = @"C:\Program Files\PCConnect\PCConnect.Companion.exe";
        string? storedRunValue = $"\"{companionExe}\" --startup";
        var writeCalls = 0;

        var startup = StartupRegistration.CreateForTesting(
            NullLogger<StartupRegistration>.Instance,
            executablePathProvider: () => companionExe,
            readRunValue: () => storedRunValue,
            writeRunValue: val =>
            {
                writeCalls++;
                storedRunValue = val;
            });

        var settingsPath = CreateTempSettingsPath();
        var companionSettings = new CompanionSettings(NullLogger<CompanionSettings>.Instance, settingsPath);
        using var http = new HttpClient();
        var api = new PcConnectClient(http, new PcConnectClientOptions { BaseAddress = "http://localhost" }, new EmptyTokenStore());
        var devices = new DevicesViewModel(api, NullLogger<DevicesViewModel>.Instance);
        var vm = new SettingsViewModel(api, companionSettings, startup, devices, NullLogger<SettingsViewModel>.Instance);

        vm.Load();

        vm.StartWithWindows.ShouldBeTrue();
        writeCalls.ShouldBe(0);

        vm.StartWithWindows = false;
        writeCalls.ShouldBe(1);
        storedRunValue.ShouldBeNull();

        vm.StartWithWindows = true;
        writeCalls.ShouldBe(2);
        storedRunValue.ShouldBe($"\"{companionExe}\" --startup");
    }

    [Fact]
    public void CompanionSettings_persists_HasCompletedFirstOpen_and_infers_it_for_already_paired_installs()
    {
        var freshPath = CreateTempSettingsPath();
        var fresh = new CompanionSettings(NullLogger<CompanionSettings>.Instance, freshPath);
        fresh.HasCompletedFirstOpen.ShouldBeFalse();

        fresh.HasCompletedFirstOpen = true;

        var reloaded = new CompanionSettings(NullLogger<CompanionSettings>.Instance, freshPath);
        reloaded.HasCompletedFirstOpen.ShouldBeTrue();

        // Upgraded installation that already has ThisDeviceId from an older build without hasCompletedFirstOpen
        var upgradedPath = CreateTempSettingsPath();
        File.WriteAllText(upgradedPath, """{"ThisDeviceId":"device-123"}""");

        var upgraded = new CompanionSettings(NullLogger<CompanionSettings>.Instance, upgradedPath);
        upgraded.HasCompletedFirstOpen.ShouldBeTrue();
    }

    [Fact]
    public void ResolvePostAlertFocusTarget_restores_external_window_when_console_is_visible_in_background()
    {
        var console = new IntPtr(0x100);
        var externalApp = new IntPtr(0x200);
        var overlay = new IntPtr(0x900);

        var target = ReminderPresenter.ResolvePostAlertFocusTarget(
            preAlertForegroundHwnd: externalApp,
            overlayHwnd: overlay,
            mainConsoleHwnd: console,
            isMainConsoleVisibleAndUnminimized: true,
            isEligibleWindow: hwnd => hwnd == externalApp || hwnd == console,
            findNextExternalVisibleWindow: () => new IntPtr(0x300));

        target.ShouldBe(externalApp);
    }

    [Fact]
    public void ResolvePostAlertFocusTarget_skips_console_when_previous_external_window_closed()
    {
        var console = new IntPtr(0x100);
        var closedExternalApp = new IntPtr(0x200);
        var fallbackExternal = new IntPtr(0x300);
        var overlay = new IntPtr(0x900);

        var target = ReminderPresenter.ResolvePostAlertFocusTarget(
            preAlertForegroundHwnd: closedExternalApp,
            overlayHwnd: overlay,
            mainConsoleHwnd: console,
            isMainConsoleVisibleAndUnminimized: true,
            isEligibleWindow: hwnd => hwnd == console,
            findNextExternalVisibleWindow: () => fallbackExternal);

        target.ShouldBe(fallbackExternal);
    }

    [Fact]
    public void ResolvePostAlertFocusTarget_never_activates_hidden_or_minimized_console()
    {
        var console = new IntPtr(0x100);
        var fallbackExternal = new IntPtr(0x300);
        var overlay = new IntPtr(0x900);

        var target = ReminderPresenter.ResolvePostAlertFocusTarget(
            preAlertForegroundHwnd: console,
            overlayHwnd: overlay,
            mainConsoleHwnd: console,
            isMainConsoleVisibleAndUnminimized: false,
            isEligibleWindow: hwnd => hwnd == console,
            findNextExternalVisibleWindow: () => fallbackExternal);

        target.ShouldBe(fallbackExternal);
    }

    [Fact]
    public void ResolvePostAlertFocusTarget_returns_console_only_when_it_was_previously_foreground_and_visible()
    {
        var console = new IntPtr(0x100);
        var overlay = new IntPtr(0x900);

        var target = ReminderPresenter.ResolvePostAlertFocusTarget(
            preAlertForegroundHwnd: console,
            overlayHwnd: overlay,
            mainConsoleHwnd: console,
            isMainConsoleVisibleAndUnminimized: true,
            isEligibleWindow: hwnd => hwnd == console,
            findNextExternalVisibleWindow: () => new IntPtr(0x300));

        target.ShouldBe(console);
    }

    private string CreateTempSettingsPath()
    {
        var path = Path.Combine(Path.GetTempPath(), $"pcconnect_startup_test_{Guid.NewGuid():N}.json");
        _tempFiles.Add(path);
        return path;
    }

    public void Dispose()
    {
        foreach (var file in _tempFiles)
        {
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
    }

    private sealed class EmptyTokenStore : ITokenStore
    {
        public Task<StoredTokens?> ReadAsync(CancellationToken ct = default) => Task.FromResult<StoredTokens?>(null);
        public Task WriteAsync(StoredTokens tokens, CancellationToken ct = default) => Task.CompletedTask;
        public Task ClearAsync(CancellationToken ct = default) => Task.CompletedTask;
    }
}
