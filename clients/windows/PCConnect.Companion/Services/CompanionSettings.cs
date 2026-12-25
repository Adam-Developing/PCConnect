using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PCConnect.Core.Domain;

namespace PCConnect.Companion.Services;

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
    public event Action? RecurringFilterChanged;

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

    public bool HideRecurring
    {
        get => _state.HideRecurring;
        set
        {
            if (_state.HideRecurring != value)
            {
                _state = _state with { HideRecurring = value };
                RecurringFilterChanged?.Invoke();
            }
        }
    }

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
                    Use24HourClock = loaded.Use24HourClock,
                    HideRecurring = false,
                    HasCompletedFirstOpen = loaded.HasCompletedFirstOpen || !string.IsNullOrWhiteSpace(loaded.ThisDeviceId),
                };

                if (loaded.HideRecurring)
                {
                    Persist(_state);
                }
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
            var persisted = state with { HideRecurring = false };
            json = JsonSerializer.Serialize(persisted, Json);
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
        a.HasCompletedFirstOpen == b.HasCompletedFirstOpen &&
        ArraysEqual(a.AllowedCommands, b.AllowedCommands, StringComparer.Ordinal) &&
        ArraysEqual(a.PasswordRequiredCommands, b.PasswordRequiredCommands, StringComparer.Ordinal) &&
        ArraysEqual(a.DismissedReminders, b.DismissedReminders, StringComparer.OrdinalIgnoreCase);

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

        public bool Use24HourClock { get; init; } = true;

        public bool HideRecurring { get; init; } = false;

        public bool HasCompletedFirstOpen { get; init; } = false;
    }
}
