using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PCConnect.Client;
using PCConnect.Core.Contracts;

namespace PCConnect.Companion.Services;

/// <summary>
/// Local DPAPI-encrypted cache and offline mutation outbox for reminders,
/// profile, and paired PCs on Windows.
///
/// Allows the desktop companion to open while offline, display and trigger
/// scheduled reminders locally, accept new/edited/completed/deleted reminders
/// without internet, and flush queued mutations in order as soon as connectivity
/// returns.
/// </summary>
public sealed class ReminderOfflineStore
{
    public const string LocalIdPrefix = "local-";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
    };

    private static readonly string DefaultPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "PCConnect",
        "offline-state.bin");

    private readonly string _filePath;
    private readonly ILogger<ReminderOfflineStore> _logger;
    private readonly object _gate = new();
    private readonly object _persistGate = new();
    private readonly SemaphoreSlim _flushLock = new(1, 1);
    private readonly SemaphoreSlim _writerLock = new(1, 1);
    private StoreState _state = new();
    private byte[]? _pendingSnapshot;
    private long _pendingVersion;
    private long _clearedVersion;
    private Task _activeWriteTask = Task.CompletedTask;

    public event Action? Flushed;

    public ReminderOfflineStore(ILogger<ReminderOfflineStore> logger, string? customPath = null)
    {
        _logger = logger;
        _filePath = customPath ?? DefaultPath;
        LoadFromDisk();
    }

    public static string CreateLocalId() => LocalIdPrefix + Guid.NewGuid().ToString("N");

    public static bool IsLocalId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id.StartsWith(LocalIdPrefix, StringComparison.OrdinalIgnoreCase);

    public bool HasPendingMutations
    {
        get
        {
            lock (_gate)
            {
                return _state.Outbox.Count > 0;
            }
        }
    }

    public int PendingMutationCount
    {
        get
        {
            lock (_gate)
            {
                return _state.Outbox.Count;
            }
        }
    }

    public IReadOnlyList<ReminderResponse> GetReminders()
    {
        lock (_gate)
        {
            return _state.Reminders.OrderBy(r => r.DueAt).ToList();
        }
    }

    public IReadOnlyList<DeviceResponse> GetDevices()
    {
        lock (_gate)
        {
            return _state.Devices.ToList();
        }
    }

    public IReadOnlyList<ReminderOccurrenceResponse> GetOccurrences()
    {
        lock (_gate)
        {
            return _state.Occurrences.ToList();
        }
    }

    public void UpsertOccurrences(string reminderId, IEnumerable<ReminderOccurrenceResponse> items)
    {
        lock (_gate)
        {
            var changed = false;
            foreach (var item in items)
            {
                var normalized = string.Equals(item.ReminderId, reminderId, StringComparison.Ordinal)
                    ? item
                    : item with { ReminderId = reminderId };
                if (UpsertOccurrenceLocked(normalized))
                {
                    changed = true;
                }
            }

            if (changed)
            {
                PersistLocked();
            }
        }
    }

    public void UpsertOccurrencesBatch(IReadOnlyList<ReminderOccurrenceResponse> items)
    {
        if (items.Count == 0)
        {
            return;
        }

        lock (_gate)
        {
            var changed = false;
            foreach (var item in items)
            {
                if (UpsertOccurrenceLocked(item))
                {
                    changed = true;
                }
            }

            if (changed)
            {
                PersistLocked();
            }
        }
    }

    private bool UpsertOccurrenceLocked(ReminderOccurrenceResponse normalized)
    {
        var minute = normalized.OccursAt.ToUniversalTime().ToUnixTimeSeconds() / 60;
        var existingIndex = _state.Occurrences.FindIndex(o =>
            string.Equals(o.ReminderId, normalized.ReminderId, StringComparison.Ordinal) &&
            o.OccursAt.ToUniversalTime().ToUnixTimeSeconds() / 60 == minute);

        if (existingIndex >= 0)
        {
            var existing = _state.Occurrences[existingIndex];
            if (string.Equals(existing.Status, normalized.Status, StringComparison.OrdinalIgnoreCase) &&
                existing.CompletedAt == normalized.CompletedAt &&
                string.Equals(existing.CustomBody, normalized.CustomBody, StringComparison.Ordinal) &&
                string.Equals(existing.EffectiveBody, normalized.EffectiveBody, StringComparison.Ordinal))
            {
                return false;
            }

            _state.Occurrences[existingIndex] = normalized;
            return true;
        }

        _state.Occurrences.Add(normalized);
        return true;
    }

    public void RemoveOccurrencesForReminder(string reminderId)
    {
        lock (_gate)
        {
            if (_state.Occurrences.RemoveAll(o => string.Equals(o.ReminderId, reminderId, StringComparison.Ordinal)) > 0)
            {
                PersistLocked();
            }
        }
    }

    public ProfileResponse? GetProfile()
    {
        lock (_gate)
        {
            return _state.Profile;
        }
    }

    public void SaveDevices(IReadOnlyList<DeviceResponse> devices)
    {
        lock (_gate)
        {
            _state.Devices = devices.ToList();
            PersistLocked();
        }
    }

    public void SaveProfile(ProfileResponse? profile)
    {
        lock (_gate)
        {
            _state.Profile = profile;
            PersistLocked();
        }
    }

    /// <summary>
    /// Saves an authoritative reminder snapshot from the server while preserving
    /// any local-only reminders still waiting in the offline outbox.
    /// </summary>
    public IReadOnlyList<ReminderResponse> SaveServerReminders(IReadOnlyList<ReminderResponse> serverItems)
    {
        lock (_gate)
        {
            var localOnly = _state.Reminders
                .Where(r => IsLocalId(r.Id) && _state.Outbox.Any(m => m.Kind == MutationKind.Create && m.ReminderId == r.Id))
                .ToList();

            var pendingDeletes = _state.Outbox
                .Where(m => m.Kind == MutationKind.Delete)
                .Select(m => m.ReminderId)
                .ToHashSet(StringComparer.Ordinal);

            var merged = serverItems
                .Where(r => !pendingDeletes.Contains(r.Id))
                .Concat(localOnly)
                .OrderBy(r => r.DueAt)
                .ToList();

            _state.Reminders = merged;
            PersistLocked();
            return merged;
        }
    }

    public void UpsertCachedReminder(ReminderResponse reminder)
    {
        lock (_gate)
        {
            if (UpsertLockedIfChanged(reminder))
            {
                PersistLocked();
            }
        }
    }

    public void UpsertCachedRemindersBatch(IReadOnlyList<ReminderResponse> reminders)
    {
        if (reminders.Count == 0)
        {
            return;
        }

        lock (_gate)
        {
            var changed = false;
            foreach (var reminder in reminders)
            {
                if (UpsertLockedIfChanged(reminder))
                {
                    changed = true;
                }
            }

            if (changed)
            {
                PersistLocked();
            }
        }
    }

    public void RemoveCachedReminder(string reminderId)
    {
        lock (_gate)
        {
            _state.Reminders.RemoveAll(r => string.Equals(r.Id, reminderId, StringComparison.Ordinal));
            PersistLocked();
        }
    }

    public void EnqueueCreate(ReminderResponse optimistic, CreateReminderRequest request)
    {
        lock (_gate)
        {
            UpsertLocked(optimistic);
            _state.Outbox.Add(new PendingReminderMutation
            {
                Kind = MutationKind.Create,
                ReminderId = optimistic.Id,
                Create = request,
            });
            PersistLocked();
        }
    }

    public void EnqueueUpdate(string reminderId, UpdateReminderRequest request, ReminderResponse optimistic)
    {
        lock (_gate)
        {
            UpsertLocked(optimistic);

            if (IsLocalId(reminderId))
            {
                var pendingCreate = _state.Outbox.FirstOrDefault(m =>
                    m.Kind == MutationKind.Create &&
                    string.Equals(m.ReminderId, reminderId, StringComparison.Ordinal));

                if (pendingCreate?.Create is { } existing)
                {
                    pendingCreate.Create = new CreateReminderRequest(
                        Body: request.Body ?? existing.Body,
                        DueAt: request.DueAt ?? existing.DueAt,
                        Timezone: request.Timezone ?? existing.Timezone,
                        Rrule: request.Rrule is null ? existing.Rrule : (request.Rrule.Length == 0 ? null : request.Rrule),
                        RecurrenceUntil: request.Rrule == string.Empty ? null : (request.RecurrenceUntil ?? existing.RecurrenceUntil),
                        DeviceIds: request.ClearDeviceIds == true ? null : (request.DeviceIds ?? existing.DeviceIds));
                    PersistLocked();
                    return;
                }
            }

            _state.Outbox.Add(new PendingReminderMutation
            {
                Kind = MutationKind.Update,
                ReminderId = reminderId,
                Update = request,
            });
            PersistLocked();
        }
    }

    public void EnqueueComplete(string reminderId, bool completed, DateTimeOffset? occurrenceAt, ReminderResponse? optimistic = null)
    {
        lock (_gate)
        {
            if (optimistic is not null)
            {
                UpsertLocked(optimistic);
            }

            if (IsLocalId(reminderId) && occurrenceAt is null)
            {
                var pendingCreate = _state.Outbox.FirstOrDefault(m =>
                    m.Kind == MutationKind.Create &&
                    string.Equals(m.ReminderId, reminderId, StringComparison.Ordinal));

                if (pendingCreate is not null)
                {
                    pendingCreate.AlsoCompleted = completed;
                    PersistLocked();
                    return;
                }
            }

            _state.Outbox.RemoveAll(m =>
                m.Kind == MutationKind.Complete &&
                string.Equals(m.ReminderId, reminderId, StringComparison.Ordinal) &&
                m.OccurrenceAt == occurrenceAt);

            _state.Outbox.Add(new PendingReminderMutation
            {
                Kind = MutationKind.Complete,
                ReminderId = reminderId,
                Completed = completed,
                OccurrenceAt = occurrenceAt,
            });
            PersistLocked();
        }
    }

    public void EnqueueDelete(
        string reminderId,
        ReminderResponse? endedRecurringOptimistic = null,
        bool entireSeries = false)
    {
        lock (_gate)
        {
            if (endedRecurringOptimistic is not null)
            {
                UpsertLocked(endedRecurringOptimistic);
            }
            else
            {
                _state.Reminders.RemoveAll(r => string.Equals(r.Id, reminderId, StringComparison.Ordinal));
            }

            if (IsLocalId(reminderId))
            {
                _state.Outbox.RemoveAll(m => string.Equals(m.ReminderId, reminderId, StringComparison.Ordinal));
                _state.Reminders.RemoveAll(r => string.Equals(r.Id, reminderId, StringComparison.Ordinal));
                _state.Occurrences.RemoveAll(o => string.Equals(o.ReminderId, reminderId, StringComparison.Ordinal));
                PersistLocked();
                return;
            }

            _state.Outbox.RemoveAll(m =>
                string.Equals(m.ReminderId, reminderId, StringComparison.Ordinal) &&
                m.Kind != MutationKind.Create);

            _state.Outbox.Add(new PendingReminderMutation
            {
                Kind = MutationKind.Delete,
                ReminderId = reminderId,
                EntireSeries = entireSeries,
            });
            PersistLocked();
        }
    }

    public void EnqueueUpdateOccurrence(string reminderId, UpdateReminderOccurrenceRequest request)
    {
        lock (_gate)
        {
            _state.Outbox.Add(new PendingReminderMutation
            {
                Kind = MutationKind.UpdateOccurrence,
                ReminderId = reminderId,
                UpdateOccurrence = request,
            });
            PersistLocked();
        }
    }

    public void EnqueueDeleteOccurrence(string reminderId, DateTimeOffset occursAt)
    {
        lock (_gate)
        {
            _state.Outbox.Add(new PendingReminderMutation
            {
                Kind = MutationKind.DeleteOccurrence,
                ReminderId = reminderId,
                OccurrenceAt = occursAt,
            });
            PersistLocked();
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _state = new StoreState();
            lock (_persistGate)
            {
                _pendingSnapshot = null;
                _clearedVersion = ++_pendingVersion;
            }
            try
            {
                if (File.Exists(_filePath))
                {
                    File.Delete(_filePath);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not delete offline reminder cache");
            }
        }
    }

    public async Task FlushPersistenceAsync()
    {
        Task pending;
        lock (_persistGate)
        {
            pending = _activeWriteTask;
        }

        await pending.ConfigureAwait(false);
    }

    /// <summary>
    /// Flushes queued offline reminder mutations in FIFO order. Returns true when
    /// the outbox is completely drained, or false if connectivity dropped mid-flush.
    /// </summary>
    public async Task<bool> FlushAsync(
        PcConnectClient api,
        Action<string, ReminderResponse>? onLocalIdMapped = null,
        CancellationToken ct = default)
    {
        if (!HasPendingMutations)
        {
            return true;
        }

        if (!await _flushLock.WaitAsync(0, ct))
        {
            return false;
        }

        var syncedAny = false;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                PendingReminderMutation? next;
                lock (_gate)
                {
                    next = _state.Outbox.FirstOrDefault();
                }

                if (next is null)
                {
                    break;
                }

                try
                {
                    await ExecuteMutationAsync(api, next, onLocalIdMapped, ct);
                    lock (_gate)
                    {
                        _state.Outbox.Remove(next);
                        PersistLocked();
                    }
                    syncedAny = true;
                }
                catch (Exception ex) when (IsTransientOffline(ex))
                {
                    _logger.LogDebug(ex, "Offline outbox flush paused; server unreachable");
                    return false;
                }
                catch (PcConnectApiException ex) when (
                    ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
                {
                    _logger.LogWarning(ex, "Dropping non-retryable offline mutation {Kind} for {ReminderId}", next.Kind, next.ReminderId);
                    lock (_gate)
                    {
                        _state.Outbox.Remove(next);
                        PersistLocked();
                    }
                    syncedAny = true;
                }
            }

            return true;
        }
        finally
        {
            _flushLock.Release();
            if (syncedAny)
            {
                Flushed?.Invoke();
            }
        }
    }

    public static bool IsTransientOffline(Exception ex) =>
        ex is HttpRequestException or TaskCanceledException or TimeoutException
        || (ex is PcConnectApiException apiEx && (int)apiEx.StatusCode >= 500);

    private async Task ExecuteMutationAsync(
        PcConnectClient api,
        PendingReminderMutation mutation,
        Action<string, ReminderResponse>? onLocalIdMapped,
        CancellationToken ct)
    {
        switch (mutation.Kind)
        {
            case MutationKind.Create when mutation.Create is not null:
            {
                var created = await api.CreateReminderAsync(mutation.Create, ct);
                if (created is null)
                {
                    return;
                }

                if (mutation.AlsoCompleted is { } completed)
                {
                    created = await api.CompleteReminderAsync(created.Id, completed, ct: ct) ?? created;
                }

                var localId = mutation.ReminderId;
                lock (_gate)
                {
                    _state.Reminders.RemoveAll(r => string.Equals(r.Id, localId, StringComparison.Ordinal));
                    UpsertLocked(created);

                    for (var i = 0; i < _state.Occurrences.Count; i++)
                    {
                        if (string.Equals(_state.Occurrences[i].ReminderId, localId, StringComparison.Ordinal))
                        {
                            _state.Occurrences[i] = _state.Occurrences[i] with { ReminderId = created.Id };
                        }
                    }

                    foreach (var remaining in _state.Outbox)
                    {
                        if (!ReferenceEquals(remaining, mutation) &&
                            string.Equals(remaining.ReminderId, localId, StringComparison.Ordinal))
                        {
                            remaining.ReminderId = created.Id;
                        }
                    }
                }

                onLocalIdMapped?.Invoke(localId, created);
                break;
            }

            case MutationKind.Update when mutation.Update is not null:
            {
                var updated = await api.UpdateReminderAsync(mutation.ReminderId, mutation.Update, ct);
                if (updated is not null)
                {
                    lock (_gate)
                    {
                        UpsertLocked(updated);
                    }
                }
                break;
            }

            case MutationKind.Complete:
            {
                var updated = await api.CompleteReminderAsync(
                    mutation.ReminderId,
                    mutation.Completed ?? true,
                    mutation.OccurrenceAt,
                    ct);
                if (updated is not null)
                {
                    lock (_gate)
                    {
                        UpsertLocked(updated);
                    }
                }
                break;
            }

            case MutationKind.Delete:
            {
                await api.DeleteReminderAsync(mutation.ReminderId, mutation.EntireSeries, ct);
                break;
            }

            case MutationKind.UpdateOccurrence when mutation.UpdateOccurrence is not null:
            {
                await api.UpdateReminderOccurrenceAsync(mutation.ReminderId, mutation.UpdateOccurrence, ct);
                break;
            }

            case MutationKind.DeleteOccurrence when mutation.OccurrenceAt is { } occursAt:
            {
                await api.DeleteReminderOccurrenceAsync(mutation.ReminderId, occursAt, ct);
                break;
            }
        }
    }

    private void UpsertLocked(ReminderResponse reminder)
    {
        _state.Reminders.RemoveAll(r => string.Equals(r.Id, reminder.Id, StringComparison.Ordinal));
        _state.Reminders.Add(reminder);
    }

    private bool UpsertLockedIfChanged(ReminderResponse reminder)
    {
        var existingIndex = _state.Reminders.FindIndex(r => string.Equals(r.Id, reminder.Id, StringComparison.Ordinal));
        if (existingIndex >= 0)
        {
            if (ReminderEquals(_state.Reminders[existingIndex], reminder))
            {
                return false;
            }

            _state.Reminders[existingIndex] = reminder;
            return true;
        }

        _state.Reminders.Add(reminder);
        return true;
    }

    private static bool ReminderEquals(ReminderResponse a, ReminderResponse b) =>
        a.Id == b.Id &&
        a.Body == b.Body &&
        a.DueAt == b.DueAt &&
        a.DueLocalTime == b.DueLocalTime &&
        a.Timezone == b.Timezone &&
        a.Rrule == b.Rrule &&
        a.RecurrenceUntil == b.RecurrenceUntil &&
        a.IsCompleted == b.IsCompleted &&
        a.CompletedAt == b.CompletedAt &&
        a.UpdatedAt == b.UpdatedAt &&
        ((a.DeviceIds is null && b.DeviceIds is null) ||
         (a.DeviceIds is not null && b.DeviceIds is not null && a.DeviceIds.SequenceEqual(b.DeviceIds)));

    private void LoadFromDisk()
    {
        try
        {
            if (!File.Exists(_filePath))
            {
                return;
            }

            var encrypted = File.ReadAllBytes(_filePath);
            var jsonBytes = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            var loaded = JsonSerializer.Deserialize<StoreState>(jsonBytes, JsonOptions);
            if (loaded is not null)
            {
                _state = loaded;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read offline reminder cache; starting empty");
            _state = new StoreState();
        }
    }

    private void PersistLocked()
    {
        byte[] jsonBytes;
        try
        {
            jsonBytes = JsonSerializer.SerializeToUtf8Bytes(_state, JsonOptions);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not serialize offline reminder cache");
            return;
        }

        // Keep persistence synchronous in headless unit tests so immediate reloads see writes.
        if (System.Windows.Application.Current is null)
        {
            WriteEncryptedSnapshot(jsonBytes);
            return;
        }

        lock (_persistGate)
        {
            _pendingSnapshot = jsonBytes;
            _pendingVersion++;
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
                byte[]? snapshot;
                long version;
                lock (_persistGate)
                {
                    if (_pendingSnapshot is null || _pendingVersion <= _clearedVersion)
                    {
                        _pendingSnapshot = null;
                        return;
                    }

                    snapshot = _pendingSnapshot;
                    version = _pendingVersion;
                    _pendingSnapshot = null;
                }

                WriteEncryptedSnapshot(snapshot, version);
            }
        }
        finally
        {
            _writerLock.Release();
        }
    }

    private void WriteEncryptedSnapshot(byte[] jsonBytes, long version = long.MaxValue)
    {
        try
        {
            var directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var encrypted = ProtectedData.Protect(jsonBytes, null, DataProtectionScope.CurrentUser);
            lock (_persistGate)
            {
                if (version <= _clearedVersion)
                {
                    return;
                }

                var tempPath = _filePath + ".tmp";
                File.WriteAllBytes(tempPath, encrypted);
                File.Move(tempPath, _filePath, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not persist offline reminder cache");
        }
    }

    public enum MutationKind
    {
        Create,
        Update,
        Complete,
        Delete,
        UpdateOccurrence,
        DeleteOccurrence,
    }

    public sealed class PendingReminderMutation
    {
        public MutationKind Kind { get; set; }
        public string ReminderId { get; set; } = string.Empty;
        public CreateReminderRequest? Create { get; set; }
        public UpdateReminderRequest? Update { get; set; }
        public bool? Completed { get; set; }
        public bool? AlsoCompleted { get; set; }
        public DateTimeOffset? OccurrenceAt { get; set; }
        public UpdateReminderOccurrenceRequest? UpdateOccurrence { get; set; }
        public bool EntireSeries { get; set; }
    }

    private sealed class StoreState
    {
        public List<ReminderResponse> Reminders { get; set; } = [];
        public List<ReminderOccurrenceResponse> Occurrences { get; set; } = [];
        public List<DeviceResponse> Devices { get; set; } = [];
        public ProfileResponse? Profile { get; set; }
        public List<PendingReminderMutation> Outbox { get; set; } = [];
    }
}
