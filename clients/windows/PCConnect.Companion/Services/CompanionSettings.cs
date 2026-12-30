using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PCConnect.Core.Domain;

namespace PCConnect.Companion.Services;

public sealed record PersistedSnoozeEntry(
    string ReminderId,
    string Body,
    DateTimeOffset DueAt,
    double DurationMinutes,
    DateTimeOffset SnoozedAt,
    DateTimeOffset SnoozedUntil,
    string? BatchId = null);

/// <summary>
/// The settings a person changes in the app, kept beside the app rather than in
/// its configuration file.
///
/// <see cref="CompanionOptions"/> is deployment configuration — the backend
/// address, the version — and is written by whoever installs the app. This is
/// the other half: the reminder colours, which PC this is, and whether to start
/// with Windows. A settings screen that could only read its values would not be
/// a settings screen.
/// </summary>
public sealed class CompanionSettings
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private static readonly string DefaultPath = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "PCConnect",
        "companion.json");

    private readonly string _filePath;
    private readonly ILogger<CompanionSettings> logger;
    private readonly object _persistGate = new();
    private readonly SemaphoreSlim _writerLock = new(1, 1);
    private string? _pendingJson;
    private Task _activeWriteTask = Task.CompletedTask;
    private State _state = new();

    public event Action? Loaded;
    public event Action? TimeFormatChanged;

    public CompanionSettings(ILogger<CompanionSettings> logger, string? customPath = null)
    {
        this.logger = logger;
        _filePath = customPath ?? DefaultPath;
        Load();
    }

    /// <summary>The v1 client let people pick these to cope with eye strain.</summary>
    public string ReminderBackground
    {
        get => _state.ReminderBackground;
        set => Update(_state with { ReminderBackground = value });
    }

    public string ReminderForeground
    {
        get => _state.ReminderForeground;
        set => Update(_state with { ReminderForeground = value });
    }

    /// <summary>
    /// Device preferences are stored locally as well as on the account. That
    /// makes every control on the desktop settings page usable before the agent
    /// is paired and while the server is unreachable. Pending values are sent
    /// to the account the next time this PC is resolved.
    /// </summary>
    public string PcName => _state.PcName;

    public IReadOnlyList<string> AllowedCommands => _state.AllowedCommands ?? CommandTypes.All.ToArray();

    public IReadOnlyList<string> PasswordRequiredCommands =>
        _state.PasswordRequiredCommands ?? CommandTypes.Destructive.ToArray();

    public bool PcNameNeedsSync => _state.PcNameNeedsSync;

    public bool AllowedCommandsNeedSync => _state.AllowedCommandsNeedSync;

    public bool PasswordRequiredCommandsNeedSync => _state.PasswordRequiredCommandsNeedSync;

    public void SavePcName(string value, bool needsSync) =>
        Update(_state with { PcName = value, PcNameNeedsSync = needsSync });

    public void SaveAllowedCommands(IEnumerable<string> value, bool needsSync) =>
        Update(_state with
        {
            AllowedCommands = value.Where(CommandTypes.All.Contains).Distinct(StringComparer.Ordinal).ToArray(),
            AllowedCommandsNeedSync = needsSync,
        });

    public void SavePasswordRequiredCommands(IEnumerable<string> value, bool needsSync) =>
        Update(_state with
        {
            PasswordRequiredCommands = value.Where(CommandTypes.All.Contains).Distinct(StringComparer.Ordinal).ToArray(),
            PasswordRequiredCommandsNeedSync = needsSync,
        });

    /// <summary>
    /// Which paired device is the machine this is running on.
    ///
    /// The companion holds a user credential, not a device one — the service in
    /// session 0 owns the device identity — so it cannot ask "which am I". It is
    /// resolved by machine name on first run and remembered here, because a
    /// renamed PC must not become a different PC.
    /// </summary>
    public string? ThisDeviceId
    {
        get => _state.ThisDeviceId;
        set => Update(_state with { ThisDeviceId = value });
    }

    public bool Use24HourClock
    {
        get => _state.Use24HourClock;
        set
        {
            if (_state.Use24HourClock != value)
            {
                Update(_state with { Use24HourClock = value });
                TimeFormatChanged?.Invoke();
            }
        }
    }

    public int DefaultSnoozeMinutes
    {
        get => _state.DefaultSnoozeMinutes > 0 ? _state.DefaultSnoozeMinutes : 10;
        set
        {
            var normalized = value > 0 ? value : 10;
            if (_state.DefaultSnoozeMinutes != normalized)
            {
                Update(_state with { DefaultSnoozeMinutes = normalized });
            }
        }
    }

    public bool IsActivityOpen
    {
        get => _state.IsActivityOpen;
        set
        {
            if (_state.IsActivityOpen != value)
            {
                Update(_state with { IsActivityOpen = value });
            }
        }
    }

    public string? SelectedOtherDeviceId
    {
        get => _state.SelectedOtherDeviceId;
        set
        {
            if (!string.Equals(_state.SelectedOtherDeviceId, value, StringComparison.Ordinal))
            {
                Update(_state with { SelectedOtherDeviceId = value });
            }
        }
    }

    public string LastEmail
    {
        get => _state.LastEmail ?? string.Empty;
        set
        {
            var normalized = value ?? string.Empty;
            if (!string.Equals(_state.LastEmail, normalized, StringComparison.Ordinal))
            {
                Update(_state with { LastEmail = normalized });
            }
        }
    }

    public string DismissedUpdateVersion
    {
        get => _state.DismissedUpdateVersion ?? string.Empty;
        set
        {
            var normalized = value?.Trim() ?? string.Empty;
            if (!string.Equals(_state.DismissedUpdateVersion, normalized, StringComparison.Ordinal))
            {
                Update(_state with { DismissedUpdateVersion = normalized });
            }
        }
    }

    public const int CurrentWindowPlacementVersion = 2;

    public double? WindowLeft => _state.WindowLeft;

    public double? WindowTop => _state.WindowTop;

    public double? WindowWidth => _state.WindowWidth;

    public double? WindowHeight => _state.WindowHeight;

    public bool WindowMaximized => _state.WindowMaximized;

    public int WindowPlacementVersion => _state.WindowPlacementVersion;

    public void SaveWindowPlacement(
        double? left,
        double? top,
        double? width,
        double? height,
        bool maximized,
        int placementVersion = CurrentWindowPlacementVersion) =>
        Update(_state with
        {
            WindowLeft = left,
            WindowTop = top,
            WindowWidth = width,
            WindowHeight = height,
            WindowMaximized = maximized,
            WindowPlacementVersion = placementVersion,
        });

    public bool HasCompletedFirstOpen
    {
        get => _state.HasCompletedFirstOpen;
        set
        {
            if (_state.HasCompletedFirstOpen != value)
            {
                Update(_state with { HasCompletedFirstOpen = value });
            }
        }
    }

    public IReadOnlyList<string> DismissedReminders => _state.DismissedReminders ?? Array.Empty<string>();

    public void SaveDismissedReminders(IEnumerable<string> value) =>
        Update(_state with { DismissedReminders = value.Distinct(StringComparer.OrdinalIgnoreCase).ToArray() });

    public IReadOnlyList<PersistedSnoozeEntry> ActiveSnoozes => _state.ActiveSnoozes ?? Array.Empty<PersistedSnoozeEntry>();

    public void SaveActiveSnoozes(IEnumerable<PersistedSnoozeEntry> value) =>
        Update(_state with { ActiveSnoozes = value.ToArray() });

    public void Load()
    {
        try
        {
            if (File.Exists(_filePath))
            {
                var loaded = JsonSerializer.Deserialize<State>(File.ReadAllText(_filePath)) ?? new State();
                _state = loaded with
                {
                    PcName = string.IsNullOrWhiteSpace(loaded.PcName) ? Environment.MachineName : loaded.PcName,
                    AllowedCommands = (loaded.AllowedCommands ?? CommandTypes.All.ToArray())
                        .Where(CommandTypes.All.Contains)
                        .Distinct(StringComparer.Ordinal)
                        .ToArray(),
                    PasswordRequiredCommands = (loaded.PasswordRequiredCommands ?? CommandTypes.Destructive.ToArray())
                        .Where(CommandTypes.All.Contains)
                        .Distinct(StringComparer.Ordinal)
                        .ToArray(),
                    DismissedReminders = (loaded.DismissedReminders ?? Array.Empty<string>())
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray(),
                    ActiveSnoozes = loaded.ActiveSnoozes ?? Array.Empty<PersistedSnoozeEntry>(),
                    Use24HourClock = loaded.Use24HourClock,
                    DefaultSnoozeMinutes = loaded.DefaultSnoozeMinutes > 0 ? loaded.DefaultSnoozeMinutes : 10,
                    IsActivityOpen = loaded.IsActivityOpen,
                    LastEmail = loaded.LastEmail ?? string.Empty,
                    DismissedUpdateVersion = loaded.DismissedUpdateVersion?.Trim() ?? string.Empty,
                    HasCompletedFirstOpen = loaded.HasCompletedFirstOpen || !string.IsNullOrWhiteSpace(loaded.ThisDeviceId),
                };
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // Unreadable settings are defaults, not a crash on startup.
            logger.LogWarning(ex, "Could not read {Path}; using defaults", _filePath);
            _state = new State();
        }
        finally
        {
            Loaded?.Invoke();
        }
    }

    private void Update(State next)
    {
        if (StateEquals(_state, next))
        {
            return;
        }

        _state = next;
        Persist(_state);
    }

    private void Persist(State state)
    {
        string json;
        try
        {
            json = JsonSerializer.Serialize(state, Json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not serialize {Path}", _filePath);
            return;
        }

        // Keep persistence synchronous in headless unit tests so immediate reloads see writes.
        if (System.Windows.Application.Current is null)
        {
            WriteJsonSnapshot(json);
            return;
        }

        lock (_persistGate)
        {
            _pendingJson = json;
            if (_activeWriteTask.IsCompleted)
            {
                _activeWriteTask = Task.Run(DrainPendingWritesAsync);
            }
        }
    }

    private async Task DrainPendingWritesAsync()
    {
        await _writerLock.WaitAsync().ConfigureAwait(false);
        try
        {
            while (true)
            {
                string? snapshot;
                lock (_persistGate)
                {
                    if (_pendingJson is null)
                    {
                        return;
                    }

                    snapshot = _pendingJson;
                    _pendingJson = null;
                }

                WriteJsonSnapshot(snapshot);
            }
        }
        finally
        {
            _writerLock.Release();
        }
    }

    public void Flush()
    {
        string? pendingSnapshot;
        Task activeTask;
        lock (_persistGate)
        {
            pendingSnapshot = _pendingJson;
            _pendingJson = null;
            activeTask = _activeWriteTask;
        }

        try
        {
            activeTask.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // Errors are already logged by WriteJsonSnapshot.
        }

        if (pendingSnapshot is not null)
        {
            WriteJsonSnapshot(pendingSnapshot);
        }
    }

    private void WriteJsonSnapshot(string json)
    {
        try
        {
            var dir = System.IO.Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(_filePath, json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not write {Path}", _filePath);
        }
    }

    private static bool StateEquals(State a, State b) =>
        string.Equals(a.ReminderBackground, b.ReminderBackground, StringComparison.Ordinal) &&
        string.Equals(a.ReminderForeground, b.ReminderForeground, StringComparison.Ordinal) &&
        string.Equals(a.PcName, b.PcName, StringComparison.Ordinal) &&
        a.PcNameNeedsSync == b.PcNameNeedsSync &&
        a.AllowedCommandsNeedSync == b.AllowedCommandsNeedSync &&
        a.PasswordRequiredCommandsNeedSync == b.PasswordRequiredCommandsNeedSync &&
        string.Equals(a.ThisDeviceId, b.ThisDeviceId, StringComparison.Ordinal) &&
        a.Use24HourClock == b.Use24HourClock &&
        a.DefaultSnoozeMinutes == b.DefaultSnoozeMinutes &&
        a.IsActivityOpen == b.IsActivityOpen &&
        string.Equals(a.SelectedOtherDeviceId, b.SelectedOtherDeviceId, StringComparison.Ordinal) &&
        string.Equals(a.LastEmail, b.LastEmail, StringComparison.Ordinal) &&
        string.Equals(a.DismissedUpdateVersion, b.DismissedUpdateVersion, StringComparison.Ordinal) &&
        a.WindowLeft == b.WindowLeft &&
        a.WindowTop == b.WindowTop &&
        a.WindowWidth == b.WindowWidth &&
        a.WindowHeight == b.WindowHeight &&
        a.WindowMaximized == b.WindowMaximized &&
        a.WindowPlacementVersion == b.WindowPlacementVersion &&
        a.HasCompletedFirstOpen == b.HasCompletedFirstOpen &&
        ArraysEqual(a.AllowedCommands, b.AllowedCommands, StringComparer.Ordinal) &&
        ArraysEqual(a.PasswordRequiredCommands, b.PasswordRequiredCommands, StringComparer.Ordinal) &&
        ArraysEqual(a.DismissedReminders, b.DismissedReminders, StringComparer.OrdinalIgnoreCase) &&
        SnoozeArraysEqual(a.ActiveSnoozes, b.ActiveSnoozes);

    private static bool SnoozeArraysEqual(PersistedSnoozeEntry[]? a, PersistedSnoozeEntry[]? b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a is null || b is null || a.Length != b.Length)
        {
            return false;
        }

        for (var i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i])
            {
                return false;
            }
        }

        return true;
    }

    private static bool ArraysEqual(string[]? a, string[]? b, StringComparer comparer)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a is null || b is null || a.Length != b.Length)
        {
            return false;
        }

        for (var i = 0; i < a.Length; i++)
        {
            if (!comparer.Equals(a[i], b[i]))
            {
                return false;
            }
        }

        return true;
    }

    private sealed record State
    {
        public string ReminderBackground { get; init; } = "#0B1120";

        public string ReminderForeground { get; init; } = "#F8FAFC";

        public string PcName { get; init; } = Environment.MachineName;

        public string[]? AllowedCommands { get; init; } = CommandTypes.All.ToArray();

        public string[]? PasswordRequiredCommands { get; init; } = CommandTypes.Destructive.ToArray();

        public bool PcNameNeedsSync { get; init; }

        public bool AllowedCommandsNeedSync { get; init; }

        public bool PasswordRequiredCommandsNeedSync { get; init; }

        public string? ThisDeviceId { get; init; }

        public string[]? DismissedReminders { get; init; } = Array.Empty<string>();

        public PersistedSnoozeEntry[]? ActiveSnoozes { get; init; } = Array.Empty<PersistedSnoozeEntry>();

        public bool Use24HourClock { get; init; } = true;

        public int DefaultSnoozeMinutes { get; init; } = 10;

        public bool IsActivityOpen { get; init; } = false;

        public string? SelectedOtherDeviceId { get; init; }

        public string LastEmail { get; init; } = string.Empty;

        public string DismissedUpdateVersion { get; init; } = string.Empty;

        public double? WindowLeft { get; init; }

        public double? WindowTop { get; init; }

        public double? WindowWidth { get; init; }

        public double? WindowHeight { get; init; }

        public bool WindowMaximized { get; init; } = false;

        public int WindowPlacementVersion { get; init; } = 0;

        public bool HasCompletedFirstOpen { get; init; } = false;
    }
}
