using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace PCConnect.Companion.Services;

/// <summary>
/// "Start with Windows" for the companion, plus startup launch detection.
///
/// Per-user, under HKCU, so it needs no elevation and affects nobody else who
/// signs in on this PC. It governs the companion only: the agent is a service
/// and starts regardless, which is the whole point of it being one — a command
/// reaches a PC that is on with nobody signed in.
/// </summary>
public sealed class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "PCConnect";
    private const uint StartfTitleIsLinkName = 0x00000800;

    public const string StartupArgument = "--startup";

    private static readonly HashSet<string> AutomaticStartupFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "--startup",
        "-startup",
        "/startup",
        "--autostart",
        "-autostart",
        "/autostart",
        "--background",
        "-background",
        "/background",
        "--minimized",
        "-minimized",
        "/minimized",
        "--silent",
        "-silent",
        "/silent",
    };

    private readonly ILogger<StartupRegistration> _logger;
    private readonly Func<string?> _executablePathProvider;
    private readonly Func<string?> _readRunValue;
    private readonly Action<string?> _writeRunValue;

    public StartupRegistration(ILogger<StartupRegistration> logger)
        : this(
            logger,
            ResolveCompanionExecutablePath,
            ReadRegistryRunValue,
            WriteRegistryRunValue)
    {
    }

    private StartupRegistration(
        ILogger<StartupRegistration> logger,
        Func<string?> executablePathProvider,
        Func<string?> readRunValue,
        Action<string?> writeRunValue)
    {
        _logger = logger;
        _executablePathProvider = executablePathProvider;
        _readRunValue = readRunValue;
        _writeRunValue = writeRunValue;
    }

    public static StartupRegistration CreateForTesting(
        ILogger<StartupRegistration> logger,
        Func<string?> executablePathProvider,
        Func<string?> readRunValue,
        Action<string?> writeRunValue) =>
        new(logger, executablePathProvider, readRunValue, writeRunValue);

    public static string FormatRunCommand(string executablePath) =>
        $"\"{executablePath}\" {StartupArgument}";

    public bool IsEnabled
    {
        get
        {
            try
            {
                return _readRunValue() is { } existing &&
                       existing.Contains("PCConnect.Companion", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                _logger.LogWarning(ex, "Could not read the Run key");
                return false;
            }
        }
    }

    /// <summary>Returns whether the change took, so the UI can show the truth.</summary>
    public bool Set(bool enabled)
    {
        try
        {
            if (enabled)
            {
                var path = _executablePathProvider();
                if (string.IsNullOrWhiteSpace(path) || !IsCompanionExecutablePath(path))
                {
                    return false;
                }

                // Quoted with --startup so Windows launches silently into the system tray.
                _writeRunValue(FormatRunCommand(path));
            }
            else
            {
                _writeRunValue(null);
            }

            return IsEnabled == enabled;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            _logger.LogWarning(ex, "Could not write the Run key");
            return false;
        }
    }

    /// <summary>
    /// Upgrades an existing "Start with Windows" Run entry (for example, an older
    /// unflagged entry without <c>--startup</c> or a moved install path) so the
    /// next Windows logon passes <see cref="StartupArgument"/>.
    /// </summary>
    public void EnsureCurrentCommandIfEnabled()
    {
        try
        {
            if (_readRunValue() is not { } existing ||
                !existing.Contains("PCConnect.Companion", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var path = _executablePathProvider();
            if (string.IsNullOrWhiteSpace(path) || !IsCompanionExecutablePath(path))
            {
                return;
            }

            var expected = FormatRunCommand(path);
            if (!string.Equals(existing.Trim(), expected, StringComparison.Ordinal))
            {
                _writeRunValue(expected);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            _logger.LogWarning(ex, "Could not refresh the Run key command");
        }
    }

    /// <summary>
    /// Determines whether the current companion process was started automatically
    /// at Windows logon (via the Run registry flag or a shortcut inside the Windows
    /// Startup folder) rather than opened manually by the user (double-clicking the
    /// executable, Start Menu shortcut, or Desktop shortcut).
    /// </summary>
    public static bool IsAutomaticStartupLaunch(
        IReadOnlyList<string> args,
        string? startupShortcutPath = null,
        string? userStartupFolder = null,
        string? commonStartupFolder = null)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i]?.Trim();
            if (!string.IsNullOrEmpty(arg) && AutomaticStartupFlags.Contains(arg))
            {
                return true;
            }
        }

        var shortcutPath = startupShortcutPath ?? GetProcessShortcutLinkPath();
        if (string.IsNullOrWhiteSpace(shortcutPath))
        {
            return false;
        }

        var perUserStartup = userStartupFolder ?? SafeGetFolderPath(Environment.SpecialFolder.Startup);
        var allUsersStartup = commonStartupFolder ?? SafeGetFolderPath(Environment.SpecialFolder.CommonStartup);

        return IsPathInsideDirectory(shortcutPath, perUserStartup) ||
               IsPathInsideDirectory(shortcutPath, allUsersStartup);
    }

    /// <summary>
    /// Decides whether the main console window should open during startup.
    /// Manual launches always open the console; automatic Windows startup launches
    /// stay hidden in the system tray once the initial first-open setup has occurred.
    /// </summary>
    public static bool ShouldShowConsoleOnStartup(
        bool isAutomaticStartup,
        bool hasCompletedFirstOpen,
        bool isSignedIn)
    {
        if (!isAutomaticStartup)
        {
            return true;
        }

        return !hasCompletedFirstOpen && !isSignedIn;
    }

    private static bool IsCompanionExecutablePath(string path) =>
        Path.GetFileName(path).Contains("PCConnect.Companion", StringComparison.OrdinalIgnoreCase);

    private static string? ResolveCompanionExecutablePath()
    {
        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath) && IsCompanionExecutablePath(processPath))
        {
            return processPath;
        }

        if (string.Equals(Assembly.GetEntryAssembly()?.GetName().Name, "PCConnect.Companion", StringComparison.OrdinalIgnoreCase))
        {
            var appHostCandidate = Path.Combine(AppContext.BaseDirectory, "PCConnect.Companion.exe");
            if (File.Exists(appHostCandidate))
            {
                return appHostCandidate;
            }
        }

        return null;
    }

    private static string? ReadRegistryRunValue()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) as string;
    }

    private static void WriteRegistryRunValue(string? command)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true)
            ?? Registry.CurrentUser.CreateSubKey(RunKey);

        if (command is not null)
        {
            key.SetValue(ValueName, command);
        }
        else
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }

    private static string? SafeGetFolderPath(Environment.SpecialFolder folder)
    {
        try
        {
            return Environment.GetFolderPath(folder);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsPathInsideDirectory(string filePath, string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || string.IsNullOrWhiteSpace(directoryPath))
        {
            return false;
        }

        try
        {
            var fullFile = Path.GetFullPath(filePath.Trim().Trim('"'));
            var fullDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath.Trim().Trim('"')))
                          + Path.DirectorySeparatorChar;
            return fullFile.StartsWith(fullDir, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string? GetProcessShortcutLinkPath()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            GetStartupInfoW(out var info);
            if ((info.dwFlags & StartfTitleIsLinkName) != 0 && info.lpTitle != IntPtr.Zero)
            {
                return Marshal.PtrToStringUni(info.lpTitle);
            }
        }
        catch
        {
            // Ignore Win32 startup info query errors
        }

        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoW
    {
        public uint cb;
        public IntPtr lpReserved;
        public IntPtr lpDesktop;
        public IntPtr lpTitle;
        public uint dwX;
        public uint dwY;
        public uint dwXSize;
        public uint dwYSize;
        public uint dwXCountChars;
        public uint dwYCountChars;
        public uint dwFillAttribute;
        public uint dwFlags;
        public ushort wShowWindow;
        public ushort cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern void GetStartupInfoW(out StartupInfoW lpStartupInfo);
}
