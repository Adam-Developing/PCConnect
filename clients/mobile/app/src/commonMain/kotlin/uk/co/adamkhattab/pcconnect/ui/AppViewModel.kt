package uk.co.adamkhattab.pcconnect.ui

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import uk.co.adamkhattab.pcconnect.data.ApiException
import uk.co.adamkhattab.pcconnect.data.AppLog
import uk.co.adamkhattab.pcconnect.data.Capabilities
import uk.co.adamkhattab.pcconnect.data.Command
import uk.co.adamkhattab.pcconnect.data.CommandPolicy
import uk.co.adamkhattab.pcconnect.data.CommandTypes
import uk.co.adamkhattab.pcconnect.data.CreateReminderRequest
import uk.co.adamkhattab.pcconnect.data.Device
import uk.co.adamkhattab.pcconnect.data.ErrorCodes
import uk.co.adamkhattab.pcconnect.data.GoogleCalendarStatus
import uk.co.adamkhattab.pcconnect.data.PcConnectApi
import uk.co.adamkhattab.pcconnect.data.Profile
import uk.co.adamkhattab.pcconnect.data.RealtimeClient
import uk.co.adamkhattab.pcconnect.data.RegisterRequest
import uk.co.adamkhattab.pcconnect.data.Reminder
import uk.co.adamkhattab.pcconnect.data.ReminderOccurrenceResponse
import uk.co.adamkhattab.pcconnect.data.ReminderOfflineStore
import uk.co.adamkhattab.pcconnect.data.StepUpMethods
import uk.co.adamkhattab.pcconnect.data.ThemeMode
import uk.co.adamkhattab.pcconnect.data.TokenStore
import uk.co.adamkhattab.pcconnect.data.UpdateDeviceRequest
import uk.co.adamkhattab.pcconnect.data.UpdateGoogleCalendarRequest
import uk.co.adamkhattab.pcconnect.data.UpdateReminderOccurrenceRequest
import uk.co.adamkhattab.pcconnect.data.UpdateReminderRequest
import kotlinx.datetime.Clock
import kotlinx.datetime.Instant
import kotlinx.datetime.LocalDate
import kotlinx.datetime.LocalDateTime
import kotlinx.datetime.LocalTime
import kotlinx.datetime.TimeZone
import kotlinx.datetime.atTime
import kotlinx.datetime.toInstant
import kotlinx.datetime.toLocalDateTime
import uk.co.adamkhattab.pcconnect.AppBuildInfo
import uk.co.adamkhattab.pcconnect.DisplayLocale
import uk.co.adamkhattab.pcconnect.PlatformLock
import uk.co.adamkhattab.pcconnect.StoreUpdateController
import uk.co.adamkhattab.pcconnect.StoreUpdateInfo
import uk.co.adamkhattab.pcconnect.TimeSupport
import uk.co.adamkhattab.pcconnect.atEndOfDayInstant
import uk.co.adamkhattab.pcconnect.formatTwoDigits
import uk.co.adamkhattab.pcconnect.isAfter
import uk.co.adamkhattab.pcconnect.isBefore
import uk.co.adamkhattab.pcconnect.minusDays
import uk.co.adamkhattab.pcconnect.minusSeconds
import uk.co.adamkhattab.pcconnect.plusDays
import uk.co.adamkhattab.pcconnect.plusSeconds
import uk.co.adamkhattab.pcconnect.shortDisplayName

/** A command whose target PC requires the person to confirm it. */
data class PendingCommand(
    val deviceId: String,
    val deviceName: String,
    val type: String,
    val requestId: Long = 0L,
)

data class AppState(
    val isSignedIn: Boolean = false,
    val isLoading: Boolean = false,
    val message: String? = null,
    val messageId: Long = 0L,
    val canUndo: Boolean = false,
    val updateNotice: String? = null,
    val isUpdateRequired: Boolean = false,
    val isUpdateAvailable: Boolean = false,
    val isUpdateDownloaded: Boolean = false,
    val availableUpdateVersion: String? = null,
    val updateStoreName: String = "Google Play",
    val updateDownloadUrl: String = PcConnectApi.DEFAULT_MOBILE_DOWNLOAD_URL,
    val isUpdateBannerDismissed: Boolean = false,
    val isCheckingForUpdates: Boolean = false,
    val realtimeConnected: Boolean = false,
    val profile: Profile? = null,
    val devices: List<Device> = emptyList(),
    val commands: List<Command> = emptyList(),
    val reminders: List<Reminder> = emptyList(),
    val pendingCommand: PendingCommand? = null,
    /** Set when a step-up was refused, so the dialog can stay open and say why. */
    val stepUpError: String? = null,
    val appLockEnabled: Boolean = false,
    val isAppLocked: Boolean = false,
    val lockSessionId: Long = 0L,
    val appLockError: String? = null,
    val biometricEnabled: Boolean = false,
    val themeMode: ThemeMode = ThemeMode.System,
    /**
     * Local phone-level protected commands. Target desktop preferences always
     * take priority over these settings when showing or sending commands.
     */
    val mobileProtectedCommands: Set<String> = emptySet(),
    /**
     * Whether the server understands a reminder that names its PCs. The picker
     * only appears when it does; otherwise every reminder shows everywhere,
     * which is what the server actually does.
     */
    val remindersTargetable: Boolean = false,
    val googleCalendar: GoogleCalendarStatus? = null,
    val isGoogleCalendarBusy: Boolean = false,
)

internal data class ResolvedMobileUpdate(
    val updateNotice: String?,
    val isUpdateRequired: Boolean,
    val isUpdateAvailable: Boolean,
    val isUpdateDownloaded: Boolean,
    val availableUpdateVersion: String?,
    val updateStoreName: String,
    val updateDownloadUrl: String,
    val isUpdateBannerDismissed: Boolean,
)

internal fun resolveMobileUpdateState(
    currentVersion: String,
    discovery: uk.co.adamkhattab.pcconnect.data.Discovery?,
    storeInfo: StoreUpdateInfo?,
    fallbackStoreName: String,
    dismissedVersion: String?,
): ResolvedMobileUpdate {
    val belowMin = discovery != null && PcConnectApi.isBelowMinimum(discovery, currentVersion)
    val downloaded = storeInfo?.isDownloadedReadyToInstall == true
    val storeAvailable = !belowMin && (storeInfo?.isUpdateAvailable == true || downloaded)
    val storeName = storeInfo?.storeName ?: fallbackStoreName
    val availableVersion = if (belowMin) {
        discovery?.let { PcConnectApi.recommendedVersion(it) }
    } else {
        storeInfo?.availableVersion
    }
    val downloadUrl = if (belowMin) {
        PcConnectApi.resolveDownloadUrl(discovery)
    } else {
        storeInfo?.storeUrl?.takeIf { PcConnectApi.isSafeHttpsUrl(it) }
            ?: PcConnectApi.resolveDownloadUrl(discovery)
    }

    val dismissKey = availableVersion?.takeIf { it.isNotBlank() } ?: "store-update"
    val dismissed = !belowMin &&
        !downloaded &&
        storeAvailable &&
        dismissedVersion.equals(dismissKey, ignoreCase = true)

    val displayVersion = availableVersion?.takeIf { it.contains('.') }?.let { " (v$it)" }.orEmpty()
    val notice = when {
        belowMin -> "This version of PCConnect ($currentVersion) is no longer supported. " +
            "Please update from $storeName to keep using it."
        downloaded -> "Update downloaded from $storeName. Tap Install to restart."
        storeAvailable && !dismissed -> "An update$displayVersion is available on $storeName. Please update."
        else -> null
    }

    return ResolvedMobileUpdate(
        updateNotice = notice,
        isUpdateRequired = belowMin,
        isUpdateAvailable = storeAvailable,
        isUpdateDownloaded = downloaded,
        availableUpdateVersion = availableVersion,
        updateStoreName = storeName,
        updateDownloadUrl = downloadUrl,
        isUpdateBannerDismissed = dismissed,
    )
}

class AppViewModel(
    private val api: PcConnectApi,
    private val tokens: TokenStore,
    private val offlineStore: ReminderOfflineStore? = null,
) : ViewModel() {

    private sealed interface PendingReminderUndo {
        data class Deleted(val snapshot: Reminder, val entireSeries: Boolean = false) : PendingReminderUndo
        data class FutureCancelled(val snapshot: Reminder, val hadPastOccurrences: Boolean) : PendingReminderUndo
        data class Edited(val previous: Reminder, val updated: Reminder) : PendingReminderUndo
    }

    private val _state = MutableStateFlow(AppState())
    val state: StateFlow<AppState> = _state.asStateFlow()

    private val flushMutex = Mutex()
    private val inFlightDeletesLock = PlatformLock()
    private val inFlightFullDeletes: MutableSet<String> = HashSet()
    private var pendingUndo: PendingReminderUndo? = null
    private var googleCalendarKnownDisconnected = false
    private var nextMessageId: Long = 1L
    private var nextPendingCommandId: Long = 1L
    private var nextLockSessionId: Long = 1L
    private var lastVersionCheckMs: Long = 0L
    private var storeUpdater: StoreUpdateController? = null

    fun attachStoreUpdater(controller: StoreUpdateController) {
        storeUpdater = controller
        _state.update { it.copy(updateStoreName = controller.storeName) }
    }

    val realtime = RealtimeClient(api, viewModelScope)

    fun device(deviceId: String?): Device? = _state.value.devices.firstOrNull { it.id == deviceId }

    init {
        val initiallySignedIn = api.isSignedIn
        val appLockOn = tokens.appLockEnabled
        val initiallyLocked = initiallySignedIn && appLockOn
        val initialLockSession = if (initiallyLocked) nextLockSessionId++ else 0L
        _state.update {
            it.copy(
                isSignedIn = initiallySignedIn,
                appLockEnabled = appLockOn,
                isAppLocked = initiallyLocked,
                lockSessionId = initialLockSession,
                biometricEnabled = tokens.requireBiometricForDestructive,
                themeMode = tokens.themeMode,
                mobileProtectedCommands = tokens.mobileProtectedCommands,
                remindersTargetable = offlineStore?.getRemindersTargetable() ?: false,
                profile = if (initiallySignedIn) offlineStore?.getProfile() else null,
                devices = if (initiallySignedIn) offlineStore?.getDevices().orEmpty() else emptyList(),
                reminders = if (initiallySignedIn) offlineStore?.getReminders().orEmpty() else emptyList(),
            )
        }

        viewModelScope.launch {
            checkVersion()
            if (api.isSignedIn) onSignedIn()
        }

        viewModelScope.launch {
            var wasConnected = false
            realtime.connected.collect { connected ->
                _state.update { it.copy(realtimeConnected = connected) }
                if (connected && !wasConnected && _state.value.isSignedIn) {
                    runCatching { syncOfflineAndRefresh() }
                }
                wasConnected = connected
            }
        }

        viewModelScope.launch {
            realtime.presence.collect { event ->
                if (_state.value.devices.none { it.id == event.deviceId }) {
                    // A PC signed in while this phone was already open. Presence
                    // is the first event the new agent emits, so reload the account
                    // list instead of silently discarding an unknown device id.
                    runCatching { refreshAll() }
                } else {
                    _state.update { state ->
                        state.copy(
                            devices = state.devices.map {
                                if (it.id == event.deviceId) it.copy(isOnline = event.isOnline) else it
                            },
                        )
                    }
                }
            }
        }

        viewModelScope.launch {
            realtime.commandStatus.collect { event ->
                AppLog.i(
                    TAG,
                    "command ${event.id.take(8)} -> ${event.status}" + (event.resultCode?.let { " ($it)" } ?: ""),
                )

                val outcomeMessage = when (event.status) {
                    "succeeded" -> "Done."
                    "expired" -> "Not delivered — that PC was offline."
                    "failed" -> event.resultMessage ?: "That PC could not do it."
                    else -> null
                }

                _state.update { state ->
                    val updatedCommands = state.commands.map {
                        if (it.id == event.id) {
                            it.copy(status = event.status, resultMessage = event.resultMessage)
                        } else {
                            it
                        }
                    }
                    // The phone reports the real outcome. v1 said
                    // {"message":"Success"} for "a row was written" (05 §6).
                    if (outcomeMessage != null) {
                        pendingUndo = null
                        state.copy(
                            commands = updatedCommands,
                            message = outcomeMessage,
                            messageId = nextMessageId++,
                            canUndo = false,
                        )
                    } else {
                        state.copy(commands = updatedCommands)
                    }
                }

                runCatching { syncAfterAction() }
            }
        }

        viewModelScope.launch {
            realtime.reminderChanged.collect { event ->
                AppLog.i(TAG, "reminder ${event.reminderId.take(8)} ${event.type} elsewhere")
                when {
                    event.type.equals("deleted", ignoreCase = true) -> {
                        offlineStore?.removeCachedReminder(event.reminderId)
                        _state.update { state ->
                            if (state.reminders.none { it.id == event.reminderId }) state
                            else state.copy(reminders = state.reminders.removeById(event.reminderId))
                        }
                    }
                    event.reminder != null -> {
                        if (inFlightDeletesLock.withLock { event.reminderId in inFlightFullDeletes }) {
                            // Suppress intermediate "updated" event emitted by the 2-step
                            // full delete fallback against an older live server.
                            return@collect
                        }
                        val incoming = event.reminder
                        offlineStore?.upsertCachedReminder(incoming)
                        _state.update { state ->
                            if (state.reminders.firstOrNull { it.id == incoming.id } == incoming) state
                            else state.copy(reminders = state.reminders.upsert(incoming))
                        }
                    }
                    else -> refreshReminders()
                }
            }
        }

        viewModelScope.launch {
            realtime.reminderDue.collect { event ->
                _state.update { it.copy(message = "Reminder: ${event.body}") }
                refreshReminders()
            }
        }
    }

    fun onStoreUpdateDownloaded() {
        _state.update {
            it.copy(
                isUpdateAvailable = true,
                isUpdateDownloaded = true,
                isUpdateBannerDismissed = false,
                updateNotice = "Update downloaded from ${it.updateStoreName}. Tap Install to restart.",
            )
        }
    }

    fun startOrCompleteStoreUpdate() {
        val updater = storeUpdater ?: return
        if (_state.value.isUpdateDownloaded) {
            updater.completeUpdate()
        } else {
            updater.startUpdate()
        }
    }

    private suspend fun checkVersion(manual: Boolean = false) {
        if (manual) {
            _state.update { it.copy(isCheckingForUpdates = true) }
        }

        try {
            val discovery = runCatching { api.discovery() }.getOrNull()
            val storeInfo = storeUpdater?.let { updater ->
                runCatching { updater.checkForUpdate() }.getOrNull()
            }

            if (discovery == null && storeInfo == null) {
                if (manual) {
                    emitMessage("Could not check for updates right now.")
                }
                return
            }

            lastVersionCheckMs = TimeSupport.currentTimeMillis()
            val currentVersion = AppBuildInfo.versionName

            val targetable = discovery?.let { Capabilities.REMINDER_TARGETS in it.capabilities }
                ?: _state.value.remindersTargetable
            if (discovery != null) {
                offlineStore?.saveRemindersTargetable(targetable)
            }

            // Server discovery is used ONLY for the unsupported-API minimum gate on mobile;
            // non-forceful mobile update prompts come from the native store (Google Play / App Store).
            if (manual && !storeInfo?.availableVersion.isNullOrBlank() && storeInfo?.isUpdateAvailable == true) {
                tokens.dismissedUpdateVersion = null
            } else if (manual && storeInfo?.isUpdateAvailable == true) {
                tokens.dismissedUpdateVersion = null
            }

            val resolved = resolveMobileUpdateState(
                currentVersion = currentVersion,
                discovery = discovery,
                storeInfo = storeInfo,
                fallbackStoreName = storeUpdater?.storeName ?: _state.value.updateStoreName,
                dismissedVersion = tokens.dismissedUpdateVersion,
            )

            _state.update {
                it.copy(
                    remindersTargetable = targetable,
                    updateNotice = resolved.updateNotice,
                    isUpdateRequired = resolved.isUpdateRequired,
                    isUpdateAvailable = resolved.isUpdateAvailable,
                    isUpdateDownloaded = resolved.isUpdateDownloaded,
                    availableUpdateVersion = resolved.availableUpdateVersion,
                    updateStoreName = resolved.updateStoreName,
                    updateDownloadUrl = resolved.updateDownloadUrl,
                    isUpdateBannerDismissed = resolved.isUpdateBannerDismissed,
                )
            }

            if (manual) {
                val displayVersion = resolved.availableUpdateVersion?.takeIf { it.contains('.') }?.let { " (v$it)" }.orEmpty()
                when {
                    resolved.isUpdateDownloaded ->
                        emitMessage("Update downloaded from ${resolved.updateStoreName}. Tap Install to restart.")
                    resolved.isUpdateRequired || resolved.isUpdateAvailable ->
                        emitMessage("An update$displayVersion is available on ${resolved.updateStoreName}. Please update.")
                    else ->
                        emitMessage("No updates found on ${resolved.updateStoreName} ($currentVersion).")
                }
            }
        } finally {
            if (manual) {
                _state.update { it.copy(isCheckingForUpdates = false) }
            }
        }
    }

    fun checkForUpdates() {
        if (_state.value.isCheckingForUpdates) return
        viewModelScope.launch { checkVersion(manual = true) }
    }

    fun dismissUpdateNotice() {
        val current = _state.value
        if (current.isUpdateRequired || current.isUpdateDownloaded) return
        val dismissKey = current.availableUpdateVersion?.takeIf { it.isNotBlank() } ?: "store-update"
        tokens.dismissedUpdateVersion = dismissKey
        _state.update { it.copy(isUpdateBannerDismissed = true, updateNotice = null) }
    }

    // ── session ──────────────────────────────────────────────────────────────

    fun signIn(email: String, password: String) = launchWithMessage {
        AppLog.i(TAG, "Signing in")
        api.login(email, password)
        googleCalendarKnownDisconnected = false
        runCatching { tokens.saveOfflinePasswordVerifier(password) }
        _state.update { it.copy(isAppLocked = false, appLockError = null) }
        onSignedIn()
    }

    fun register(firstName: String, lastName: String, email: String, password: String) = launchWithMessage {
        api.register(
            RegisterRequest(
                firstName = firstName,
                lastName = lastName,
                email = email,
                password = password,
                timezone = TimeZone.currentSystemDefault().id,
                clientKind = "mobile",
                clientVersion = AppBuildInfo.versionName,
            ),
        )
        onSignedIn()
    }

    fun signOut() = launchWithMessage {
        AppLog.i(TAG, "Signing out")

        // The log names devices and reminders' timings. It belongs to the
        // session that produced it, not to whoever signs in next on a shared
        // phone.
        AppLog.clear()
        realtime.stop()
        api.signOut()
        offlineStore?.clear()
        val previous = _state.value
        _state.value = AppState(
            message = "Signed out.",
            remindersTargetable = previous.remindersTargetable,
            updateNotice = previous.updateNotice,
            isUpdateRequired = previous.isUpdateRequired,
            isUpdateAvailable = previous.isUpdateAvailable,
            isUpdateDownloaded = previous.isUpdateDownloaded,
            availableUpdateVersion = previous.availableUpdateVersion,
            updateStoreName = previous.updateStoreName,
            updateDownloadUrl = previous.updateDownloadUrl,
            isUpdateBannerDismissed = previous.isUpdateBannerDismissed,
            appLockEnabled = tokens.appLockEnabled,
            isAppLocked = false,
            biometricEnabled = tokens.requireBiometricForDestructive,
            themeMode = tokens.themeMode,
            mobileProtectedCommands = tokens.mobileProtectedCommands,
        )
    }

    fun changePassword(current: String, replacement: String) = launchWithMessage {
        api.changePassword(current, replacement)
        runCatching { tokens.saveOfflinePasswordVerifier(replacement) }
        _state.update { it.copy(message = "Password changed.") }
    }

    /** Always reports the same thing, because the endpoint always answers the same thing. */
    fun forgotPassword(email: String) = launchWithMessage {
        api.forgotPassword(email)
        _state.update { it.copy(message = "If that address has an account, a reset link is on its way.") }
    }

    private suspend fun onSignedIn() {
        _state.update {
            it.copy(
                isSignedIn = true,
                profile = it.profile ?: offlineStore?.getProfile(),
                devices = it.devices.ifEmpty { offlineStore?.getDevices().orEmpty() },
                reminders = it.reminders.ifEmpty { offlineStore?.getReminders().orEmpty() },
            )
        }

        val token = runCatching { api.accessToken() }.getOrNull()
        if (!api.isSignedIn) {
            // The server explicitly rejected the refresh token with 401.
            offlineStore?.clear()
            _state.value = AppState(
                remindersTargetable = _state.value.remindersTargetable,
                appLockEnabled = tokens.appLockEnabled,
                isAppLocked = false,
                biometricEnabled = tokens.requireBiometricForDestructive,
                themeMode = tokens.themeMode,
                mobileProtectedCommands = tokens.mobileProtectedCommands,
            )
            return
        }

        if (token != null) {
            runCatching { syncOfflineAndRefresh() }
        }

        realtime.start()

        // Push is the mechanism; this is the safety net for a phone that has
        // just come off a captive portal, airplane mode, or out of a tunnel (05 §5).
        realtime.startFallbackLoop { syncOfflineAndRefresh() }
    }

    // ── data ─────────────────────────────────────────────────────────────────

    fun refresh() = launchWithMessage {
        try {
            flushOfflineOutbox()
            syncGoogleCalendarOnManualRefresh()
            refreshAll()
            if (TimeSupport.currentTimeMillis() - lastVersionCheckMs >= 15L * 60L * 1000L) {
                checkVersion(manual = false)
            }
        } catch (error: Throwable) {
            if (offlineStore != null && ReminderOfflineStore.isTransientOffline(error)) {
                emitMessage("Offline — showing saved reminders. Changes will sync when connected.")
            } else {
                throw error
            }
        }
    }

    private suspend fun syncGoogleCalendarOnManualRefresh() {
        val currentStatus = _state.value.googleCalendar
        if (googleCalendarKnownDisconnected && currentStatus?.isConnected != true) return
        if (currentStatus != null && !currentStatus.isConnected) return

        try {
            val sync = api.syncGoogleCalendar()
            googleCalendarKnownDisconnected = !sync.status.isConnected
            _state.update { it.copy(googleCalendar = sync.status) }
        } catch (failure: ApiException) {
            if (failure.code == ErrorCodes.GOOGLE_CALENDAR_NOT_CONNECTED ||
                failure.code == ErrorCodes.GOOGLE_CALENDAR_NOT_CONFIGURED ||
                failure.statusCode == 404 ||
                failure.statusCode == 503
            ) {
                googleCalendarKnownDisconnected = true
            } else {
                AppLog.d(TAG, "Google Calendar sync on refresh failed: ${failure.code}")
            }
        } catch (ignored: Throwable) {
            AppLog.d(TAG, "Google Calendar sync on refresh skipped: ${ignored.message}")
        }
    }

    private suspend fun flushOfflineOutbox(): Boolean {
        val store = offlineStore ?: return false
        if (!store.hasPendingMutations) return false

        return flushMutex.withLock {
            if (!store.hasPendingMutations) return@withLock false
            store.flush(api) { localId, created ->
                _state.update { current ->
                    current.copy(
                        reminders = current.reminders
                            .filterNot { it.id == localId || it.id == created.id }
                            .plus(created)
                            .sortedBy { it.dueAt },
                    )
                }
                when (val undo = pendingUndo) {
                    is PendingReminderUndo.Edited -> {
                        if (undo.previous.id == localId || undo.updated.id == localId) {
                            pendingUndo = PendingReminderUndo.Edited(
                                previous = if (undo.previous.id == localId) undo.previous.copy(id = created.id) else undo.previous,
                                updated = if (undo.updated.id == localId) created else undo.updated,
                            )
                        }
                    }
                    is PendingReminderUndo.Deleted -> {
                        if (undo.snapshot.id == localId) {
                            pendingUndo = PendingReminderUndo.Deleted(
                                snapshot = undo.snapshot.copy(id = created.id),
                                entireSeries = undo.entireSeries,
                            )
                        }
                    }
                    is PendingReminderUndo.FutureCancelled -> {
                        if (undo.snapshot.id == localId) {
                            pendingUndo = PendingReminderUndo.FutureCancelled(
                                snapshot = undo.snapshot.copy(id = created.id),
                                hadPastOccurrences = undo.hadPastOccurrences,
                            )
                        }
                    }
                    null -> {}
                }
            }
        }
    }

    private suspend fun syncOfflineAndRefresh() {
        flushOfflineOutbox()
        refreshAll()
    }

    private suspend fun refreshAll() {
        // Warm the access token once so the parallel calls below do not race a refresh.
        api.accessToken()

        val (devices, profile, serverReminders, commands, googleCalendarStatus) = coroutineScope {
            val devicesDeferred = async { api.devices() }
            val profileDeferred = async { runCatching { api.profile() }.getOrNull() }
            val remindersDeferred = async { runCatching { api.reminders() }.getOrNull() }
            val commandsDeferred = async { runCatching { api.commands() }.getOrNull() }
            val gcalDeferred = async { runCatching { api.googleCalendarStatus() }.getOrNull() }
            RefreshSnapshot(
                devices = devicesDeferred.await(),
                profile = profileDeferred.await(),
                reminders = remindersDeferred.await(),
                commands = commandsDeferred.await(),
                googleCalendar = gcalDeferred.await(),
            )
        }

        offlineStore?.saveDevices(devices)
        if (profile != null) {
            offlineStore?.saveProfile(profile)
        }
        val mergedReminders = if (serverReminders != null) {
            offlineStore?.saveServerReminders(serverReminders) ?: serverReminders.sortedBy { it.dueAt }
        } else {
            null
        }
        if (googleCalendarStatus != null) {
            googleCalendarKnownDisconnected = !googleCalendarStatus.isConnected
        }

        _state.update {
            it.copy(
                profile = profile ?: it.profile,
                devices = devices,
                commands = commands ?: it.commands,
                reminders = mergedReminders ?: it.reminders,
                googleCalendar = googleCalendarStatus ?: it.googleCalendar,
            )
        }
    }

    private data class RefreshSnapshot(
        val devices: List<Device>,
        val profile: Profile?,
        val reminders: List<Reminder>?,
        val commands: List<Command>?,
        val googleCalendar: GoogleCalendarStatus?,
    )

    private suspend fun refreshReminders() {
        flushOfflineOutbox()
        runCatching { api.reminders() }.onSuccess { serverReminders ->
            val merged = offlineStore?.saveServerReminders(serverReminders) ?: serverReminders.sortedBy { r -> r.dueAt }
            _state.update { it.copy(reminders = merged) }
        }
    }

    /**
     * Silently refreshes devices, commands, and reminders after an action without
     * clobbering any active snackbar message or pending undo state.
     */
    private suspend fun syncAfterAction() {
        runCatching { flushOfflineOutbox() }
        coroutineScope {
            val devicesDeferred = async { runCatching { api.devices() }.getOrNull() }
            val commandsDeferred = async { runCatching { api.commands() }.getOrNull() }
            val remindersDeferred = async { runCatching { api.reminders() }.getOrNull() }
            val devices = devicesDeferred.await()
            val commands = commandsDeferred.await()
            val reminders = remindersDeferred.await()
            if (devices != null) offlineStore?.saveDevices(devices)
            val mergedReminders = if (reminders != null) {
                offlineStore?.saveServerReminders(reminders) ?: reminders.sortedBy { r -> r.dueAt }
            } else {
                null
            }
            _state.update { current ->
                current.copy(
                    devices = devices ?: current.devices,
                    commands = commands ?: current.commands,
                    reminders = mergedReminders ?: current.reminders,
                )
            }
        }
    }

    fun refreshDevicesQuietly() {
        if (!_state.value.isSignedIn || _state.value.isAppLocked) return
        viewModelScope.launch {
            val fresh = runCatching { api.devices() }.getOrNull() ?: return@launch
            offlineStore?.saveDevices(fresh)
            _state.update { current ->
                if (current.devices == fresh) current else current.copy(devices = fresh)
            }
        }
    }

    fun renameDevice(deviceId: String, displayName: String) = launchWithMessage {
        val trimmed = displayName.trim()
        if (trimmed.isEmpty()) return@launchWithMessage

        api.renameDevice(deviceId, trimmed)
        refreshAll()
        _state.update { it.copy(message = "Renamed to $trimmed.") }
    }

    fun revokeDevice(deviceId: String) = launchWithMessage {
        api.revokeDevice(deviceId)
        refreshAll()
        AppLog.i(TAG, "Removed device $deviceId")
        _state.update { it.copy(message = "That PC has been removed.") }
    }

    // ── commands ─────────────────────────────────────────────────────────────

    /**
     * Enforces target desktop preferences first (available commands + desktop-required
     * confirmation), falling back to mobile-protected command settings only for
     * commands allowed and left unprotected by that desktop.
     */
    fun requestCommand(deviceId: String, type: String) {
        val device = device(deviceId) ?: return

        if (!CommandPolicy.isCommandAllowed(device, type)) {
            emitMessage("${CommandTypes.label(type)} is disabled in ${device.displayName}'s desktop preferences.")
            return
        }

        if (CommandPolicy.isCommandProtected(device, type, _state.value.mobileProtectedCommands)) {
            _state.update {
                it.copy(
                    pendingCommand = PendingCommand(
                        deviceId = deviceId,
                        deviceName = device.displayName,
                        type = type,
                        requestId = nextPendingCommandId++,
                    ),
                    stepUpError = null,
                )
            }
        } else {
            launchWithMessage { sendCommandNow(deviceId, type, stepUpToken = null) }
        }
    }

    fun cancelPendingCommand() = _state.update { it.copy(pendingCommand = null, stepUpError = null) }

    /**
     * Confirms the pending command directly using the biometric step-up token
     * after standard Android fingerprint verification.
     */
    fun confirmPendingCommandWithBiometric() {
        val pending = _state.value.pendingCommand ?: return

        viewModelScope.launch {
            _state.update { it.copy(isLoading = true, stepUpError = null, message = null) }

            try {
                val challenge = api.beginStepUp()
                val token = api.verifyStepUpWithBiometric(challenge.challengeId)

                sendCommandNow(pending.deviceId, pending.type, token.stepUpToken)
            } catch (failure: ApiException) {
                AppLog.w(TAG, "${failure.code} (${failure.statusCode}): ${failure.message}")
                if (failure.code == ErrorCodes.STEP_UP_INVALID || failure.isStepUpRequired) {
                    _state.update {
                        it.copy(
                            pendingCommand = pending,
                            stepUpError = if (failure.isStepUpRequired) {
                                "Please confirm to continue."
                            } else {
                                failure.message
                            },
                        )
                    }
                } else {
                    _state.update {
                        it.copy(
                            pendingCommand = null,
                            stepUpError = null,
                            message = failure.message,
                            messageId = nextMessageId++,
                        )
                    }
                }
            } finally {
                _state.update { it.copy(isLoading = false) }
            }
        }
    }

    fun setStepUpError(error: String?) {
        _state.update { it.copy(stepUpError = error) }
    }

    /**
     * Confirms a destructive or protected command with the password.
     *
     * The dialog stays open until the password is accepted.
     */
    fun confirmPendingCommand(password: String) {
        val pending = _state.value.pendingCommand ?: return

        viewModelScope.launch {
            _state.update { it.copy(isLoading = true, stepUpError = null, message = null) }

            try {
                val challenge = api.beginStepUp()
                val token = api.verifyStepUp(challenge.challengeId, password)
                runCatching { tokens.saveOfflinePasswordVerifier(password) }

                sendCommandNow(pending.deviceId, pending.type, token.stepUpToken)
            } catch (failure: ApiException) {
                AppLog.w(TAG, "${failure.code} (${failure.statusCode}): ${failure.message}")

                if (failure.code == ErrorCodes.STEP_UP_INVALID || failure.isStepUpRequired) {
                    // Still pending: the person can correct the typo in place.
                    _state.update {
                        it.copy(
                            pendingCommand = pending,
                            stepUpError = if (failure.isStepUpRequired) {
                                "Please confirm to continue."
                            } else {
                                failure.message
                            },
                        )
                    }
                } else {
                    _state.update {
                        it.copy(
                            pendingCommand = null,
                            stepUpError = null,
                            message = failure.message,
                            messageId = nextMessageId++,
                        )
                    }
                }
            } finally {
                _state.update { it.copy(isLoading = false) }
            }
        }
    }

    private suspend fun sendCommandNow(deviceId: String, type: String, stepUpToken: String?) {
        val targetName = device(deviceId)?.displayName ?: "that PC"
        val command = try {
            api.issueCommand(deviceId, type, stepUpToken)
        } catch (failure: ApiException) {
            if (shouldEscalateCommandToStepUp(failure, stepUpToken)) {
                AppLog.i(TAG, "Server requires step-up for $type on $targetName; opening challenge")
                _state.update {
                    it.copy(
                        pendingCommand = PendingCommand(
                            deviceId = deviceId,
                            deviceName = targetName,
                            type = type,
                            requestId = nextPendingCommandId++,
                        ),
                        stepUpError = null,
                        message = null,
                        canUndo = false,
                    )
                }
                refreshDevicesQuietly()
                return
            }
            if (failure.code == ErrorCodes.COMMAND_TYPE_NOT_ALLOWED) {
                refreshDevicesQuietly()
            }
            throw failure
        }

        emitMessage(
            text = "${CommandTypes.label(type)} sent to $targetName.",
        ) { state ->
            state.copy(
                pendingCommand = null,
                stepUpError = null,
                commands = listOf(command) + state.commands,
            )
        }
        syncAfterAction()
    }

    // ── reminders ────────────────────────────────────────────────────────────

    /**
     * Saves a reminder.
     *
     * One series per time: `BYHOUR`/`BYMINUTE` multiply out, so "10:30 and
     * 15:45" in a single rule would fire four times a day rather than twice.
     * See [rruleFor].
     */
    fun addReminder(
        body: String,
        date: LocalDate,
        times: List<LocalTime>,
        repeat: RepeatSpec,
        deviceIds: List<String>?,
    ) = launchWithMessage {
        val schedule = buildSchedule(date, repeat, deviceIds)
        val trimmedBody = body.trim()
        val sortedTimes = times.sorted()

        // The local time the person typed becomes a UTC instant, with their
        // IANA zone travelling alongside it. v1 stored a naive wall clock
        // and fired it at UK time for everybody (S2-07).
        fun requestFor(time: LocalTime) = CreateReminderRequest(
            body = trimmedBody,
            dueAt = schedule.dueAtIso(date, time),
            timezone = schedule.zone.id,
            rrule = schedule.rrule,
            recurrenceUntil = schedule.until,
            deviceIds = schedule.targetDeviceIds,
        )

        try {
            val created = if (sortedTimes.size <= 1) {
                sortedTimes.map { time -> api.createReminder(requestFor(time)) }
            } else {
                api.accessToken()
                coroutineScope {
                    sortedTimes.map { time -> async { api.createReminder(requestFor(time)) } }.awaitAll()
                }
            }

            created.forEach { offlineStore?.upsertCachedReminder(it) }
            emitMessage(
                text = if (created.size == 1) "Reminder added." else "${created.size} reminders added.",
            ) { state ->
                state.copy(reminders = state.reminders.upsertAll(created))
            }
        } catch (error: Throwable) {
            if (offlineStore == null || !ReminderOfflineStore.isTransientOffline(error)) throw error

            val nowIso = Clock.System.now().toString()
            val localCreated = sortedTimes.map { time ->
                val req = requestFor(time)
                val optimistic = Reminder(
                    id = ReminderOfflineStore.createLocalId(),
                    body = req.body,
                    dueAt = req.dueAt,
                    dueLocalTime = formatTime24(time),
                    timezone = req.timezone ?: schedule.zone.id,
                    rrule = req.rrule,
                    recurrenceUntil = req.recurrenceUntil,
                    isCompleted = false,
                    completedAt = null,
                    createdAt = nowIso,
                    updatedAt = nowIso,
                    deviceIds = req.deviceIds,
                )
                offlineStore.enqueueCreate(optimistic, req)
                optimistic
            }

            emitMessage(
                text = if (localCreated.size == 1) {
                    "Reminder saved offline — will sync when connected."
                } else {
                    "${localCreated.size} reminders saved offline — will sync when connected."
                },
            ) { state ->
                state.copy(reminders = state.reminders.upsertAll(localCreated))
            }
        }
    }

    fun updateReminder(
        id: String,
        body: String,
        date: LocalDate,
        time: LocalTime,
        repeat: RepeatSpec,
        deviceIds: List<String>?,
    ) = launchWithMessage {
        val previous = _state.value.reminders.firstOrNull { it.id == id }
        val schedule = buildSchedule(date, repeat, deviceIds)
        val trimmedBody = body.trim()
        val dueIso = schedule.dueAtIso(date, time)
        val updateReq = UpdateReminderRequest(
            body = trimmedBody,
            dueAt = dueIso,
            timezone = schedule.zone.id,
            rrule = schedule.rrule ?: "",
            recurrenceUntil = schedule.until,
            deviceIds = schedule.targetDeviceIds,
            clearDeviceIds = if (schedule.targetDeviceIds == null && !previous?.deviceIds.isNullOrEmpty()) true else null,
        )

        fun buildOptimistic(): Reminder {
            val nowIso = Clock.System.now().toString()
            return Reminder(
                id = id,
                body = trimmedBody,
                dueAt = dueIso,
                dueLocalTime = formatTime24(time),
                timezone = schedule.zone.id,
                rrule = schedule.rrule,
                recurrenceUntil = schedule.until,
                isCompleted = previous?.isCompleted ?: false,
                completedAt = previous?.completedAt,
                createdAt = previous?.createdAt ?: nowIso,
                updatedAt = nowIso,
                deviceIds = schedule.targetDeviceIds,
                source = previous?.source,
                externalUrl = previous?.externalUrl,
                colorHex = previous?.colorHex,
                eventOffsetMinutes = previous?.eventOffsetMinutes,
            )
        }

        if (offlineStore != null && ReminderOfflineStore.isLocalId(id)) {
            val optimistic = buildOptimistic()
            offlineStore.enqueueUpdate(id, updateReq, optimistic)
            emitMessage(
                text = "Reminder updated offline — will sync when connected.",
                undo = previous?.let { PendingReminderUndo.Edited(it, optimistic) },
            ) { state ->
                state.copy(reminders = state.reminders.upsert(optimistic))
            }
            return@launchWithMessage
        }

        try {
            val updated = api.updateReminder(id, updateReq)
            offlineStore?.upsertCachedReminder(updated)
            emitMessage(
                text = "Reminder updated.",
                undo = previous?.let { PendingReminderUndo.Edited(it, updated) },
            ) { state ->
                state.copy(reminders = state.reminders.upsert(updated))
            }
        } catch (error: Throwable) {
            if (offlineStore == null || !ReminderOfflineStore.isTransientOffline(error)) throw error

            val optimistic = buildOptimistic()
            offlineStore.enqueueUpdate(id, updateReq, optimistic)
            emitMessage(
                text = "Reminder updated offline — will sync when connected.",
                undo = previous?.let { PendingReminderUndo.Edited(it, optimistic) },
            ) { state ->
                state.copy(reminders = state.reminders.upsert(optimistic))
            }
        }
    }

    fun toggleReminder(reminder: Reminder) {
        val nextCompleted = !reminder.isCompleted
        val nowIso = Clock.System.now().toString()
        val optimistic = reminder.copy(
            isCompleted = nextCompleted,
            completedAt = if (nextCompleted) nowIso else null,
            updatedAt = nowIso,
        )

        // Apply immediately so tapping the checkbox feels instantaneous.
        _state.update { state -> state.copy(reminders = state.reminders.upsert(optimistic)) }

        if (offlineStore != null && ReminderOfflineStore.isLocalId(reminder.id)) {
            offlineStore.enqueueComplete(reminder.id, nextCompleted, null, optimistic)
            return
        }

        viewModelScope.launch {
            try {
                val updated = api.completeReminder(reminder.id, nextCompleted)
                offlineStore?.upsertCachedReminder(updated)
                _state.update { state -> state.copy(reminders = state.reminders.upsert(updated)) }
            } catch (error: Throwable) {
                if (offlineStore != null && ReminderOfflineStore.isTransientOffline(error)) {
                    offlineStore.enqueueComplete(reminder.id, nextCompleted, null, optimistic)
                    emitMessage(
                        text = if (nextCompleted) {
                            "Completed offline — will sync when connected."
                        } else {
                            "Reopened offline — will sync when connected."
                        },
                    )
                } else {
                    // Revert optimistic change on real server rejection.
                    _state.update { state -> state.copy(reminders = state.reminders.upsert(reminder)) }
                    emitMessage((error as? ApiException)?.message ?: "Could not update reminder.")
                }
            }
        }
    }

    fun deleteReminder(reminder: Reminder) = launchWithMessage {
        val isRecurring = !reminder.rrule.isNullOrBlank()

        if (offlineStore != null && ReminderOfflineStore.isLocalId(reminder.id)) {
            offlineStore.enqueueDelete(reminder.id, entireSeries = isRecurring)
            emitMessage(
                text = if (isRecurring) "Recurring reminder deleted." else "Reminder deleted.",
            ) { state ->
                state.copy(reminders = state.reminders.removeById(reminder.id))
            }
            return@launchWithMessage
        }

        inFlightDeletesLock.withLock { inFlightFullDeletes.add(reminder.id) }
        try {
            api.deleteReminder(reminder.id, entireSeries = isRecurring)
            offlineStore?.removeCachedReminder(reminder.id)
            val msg = if (isRecurring) "Recurring reminder deleted." else "Reminder deleted."
            emitMessage(
                text = msg,
                undo = PendingReminderUndo.Deleted(reminder, entireSeries = isRecurring),
            ) { state ->
                state.copy(reminders = state.reminders.removeById(reminder.id))
            }
        } catch (error: Throwable) {
            if (offlineStore == null || !ReminderOfflineStore.isTransientOffline(error)) throw error

            offlineStore.enqueueDelete(reminder.id, optimisticEnded = null, entireSeries = isRecurring)
            val msg = if (isRecurring) {
                "Recurring reminder deleted offline — will sync when connected."
            } else {
                "Reminder deleted offline — will sync when connected."
            }
            emitMessage(text = msg) { state ->
                state.copy(reminders = state.reminders.removeById(reminder.id))
            }
        } finally {
            inFlightDeletesLock.withLock { inFlightFullDeletes.remove(reminder.id) }
        }
    }

    fun cancelFutureOccurrences(reminder: Reminder) = launchWithMessage {
        if (reminder.rrule.isNullOrBlank()) return@launchWithMessage

        val hasPastOccurrences = parseInstantOrNull(reminder.dueAt)?.isBefore(Clock.System.now()) == true
        val isRecurringActiveWithPast = hasPastOccurrences && !reminder.hasHitEndDate()
        val nowIso = Clock.System.now().toString()
        val ended = if (isRecurringActiveWithPast) {
            reminder.copy(
                recurrenceUntil = nowIso,
                isCompleted = true,
                completedAt = reminder.completedAt ?: nowIso,
                updatedAt = nowIso,
            )
        } else {
            null
        }

        if (offlineStore != null && ReminderOfflineStore.isLocalId(reminder.id)) {
            if (ended != null) {
                val updateReq = UpdateReminderRequest(
                    rrule = ended.rrule,
                    recurrenceUntil = ended.recurrenceUntil,
                )
                offlineStore.enqueueUpdate(reminder.id, updateReq, ended)
                offlineStore.enqueueComplete(reminder.id, completed = true, occurrenceAt = null, optimistic = ended)
                emitMessage(text = "Future occurrences cancelled.") { state ->
                    state.copy(reminders = state.reminders.upsert(ended))
                }
            } else {
                offlineStore.enqueueDelete(reminder.id)
                emitMessage(text = "Future occurrences cancelled.") { state ->
                    state.copy(reminders = state.reminders.removeById(reminder.id))
                }
            }
            return@launchWithMessage
        }

        try {
            api.deleteReminder(reminder.id, entireSeries = false)
            if (ended != null) {
                offlineStore?.upsertCachedReminder(ended)
            } else {
                offlineStore?.removeCachedReminder(reminder.id)
            }
            emitMessage(
                text = "Future occurrences cancelled.",
                undo = PendingReminderUndo.FutureCancelled(reminder, hadPastOccurrences = isRecurringActiveWithPast),
            ) { state ->
                if (ended != null) {
                    state.copy(reminders = state.reminders.upsert(ended))
                } else {
                    state.copy(reminders = state.reminders.removeById(reminder.id))
                }
            }
        } catch (error: Throwable) {
            if (offlineStore == null || !ReminderOfflineStore.isTransientOffline(error)) throw error

            offlineStore.enqueueDelete(reminder.id, optimisticEnded = ended, entireSeries = false)
            emitMessage(text = "Future occurrences cancelled offline — will sync when connected.") { state ->
                if (ended != null) {
                    state.copy(reminders = state.reminders.upsert(ended))
                } else {
                    state.copy(reminders = state.reminders.removeById(reminder.id))
                }
            }
        }
    }

    fun undoReminderChange() {
        val undo = pendingUndo ?: return
        pendingUndo = null
        launchWithMessage {
            when (undo) {
                is PendingReminderUndo.FutureCancelled -> {
                    val restored = if (undo.hadPastOccurrences) {
                        try {
                            val patched = api.updateReminder(
                                undo.snapshot.id,
                                UpdateReminderRequest(
                                    rrule = undo.snapshot.rrule,
                                    recurrenceUntil = undo.snapshot.recurrenceUntil,
                                ),
                            )
                            if (!undo.snapshot.isCompleted) {
                                api.completeReminder(patched.id, false)
                            } else {
                                patched
                            }
                        } catch (e: ApiException) {
                            if (e.statusCode == 404 || e.statusCode == 405) {
                                api.restoreReminder(undo.snapshot.id)
                            } else {
                                throw e
                            }
                        }
                    } else {
                        restoreOrRecreateReminder(undo.snapshot)
                    }
                    offlineStore?.upsertCachedReminder(restored)
                    emitMessage("Future occurrences restored.") { state ->
                        state.copy(reminders = state.reminders.upsert(restored))
                    }
                    syncAfterAction()
                }

                is PendingReminderUndo.Deleted -> {
                    var restored = restoreOrRecreateReminder(undo.snapshot)
                    if (!undo.snapshot.rrule.isNullOrBlank() &&
                        (restored.recurrenceUntil != undo.snapshot.recurrenceUntil ||
                            restored.isCompleted != undo.snapshot.isCompleted)
                    ) {
                        // Reverse the intermediate end-series state if a 2-step delete
                        // fallback occurred on an older live server.
                        restored = runCatching {
                            val patched = api.updateReminder(
                                restored.id,
                                UpdateReminderRequest(
                                    rrule = undo.snapshot.rrule,
                                    recurrenceUntil = undo.snapshot.recurrenceUntil,
                                ),
                            )
                            if (!undo.snapshot.isCompleted) {
                                api.completeReminder(patched.id, false)
                            } else {
                                patched
                            }
                        }.getOrDefault(restored)
                    }
                    offlineStore?.upsertCachedReminder(restored)
                    emitMessage("Reminder restored.") { state ->
                        state.copy(reminders = state.reminders.upsert(restored))
                    }
                    syncAfterAction()
                }

                is PendingReminderUndo.Edited -> {
                    val prev = undo.previous
                    val revertReq = UpdateReminderRequest(
                        body = prev.body,
                        dueAt = prev.dueAt,
                        timezone = prev.timezone,
                        rrule = prev.rrule ?: "",
                        recurrenceUntil = prev.recurrenceUntil,
                        deviceIds = prev.deviceIds,
                        clearDeviceIds = if (prev.deviceIds == null && !undo.updated.deviceIds.isNullOrEmpty()) true else null,
                    )
                    if (offlineStore != null && ReminderOfflineStore.isLocalId(prev.id)) {
                        offlineStore.enqueueUpdate(prev.id, revertReq, prev)
                        emitMessage("Changes undone.") { state ->
                            state.copy(reminders = state.reminders.upsert(prev))
                        }
                        return@launchWithMessage
                    }
                    try {
                        val reverted = api.updateReminder(prev.id, revertReq)
                        offlineStore?.upsertCachedReminder(reverted)
                        emitMessage("Changes undone.") { state ->
                            state.copy(reminders = state.reminders.upsert(reverted))
                        }
                        syncAfterAction()
                    } catch (error: Throwable) {
                        if (offlineStore == null || !ReminderOfflineStore.isTransientOffline(error)) throw error
                        offlineStore.enqueueUpdate(prev.id, revertReq, prev)
                        emitMessage("Changes undone offline — will sync when connected.") { state ->
                            state.copy(reminders = state.reminders.upsert(prev))
                        }
                    }
                }
            }
        }
    }

    private suspend fun restoreOrRecreateReminder(snapshot: Reminder): Reminder =
        try {
            api.restoreReminder(snapshot.id)
        } catch (e: ApiException) {
            if (e.statusCode == 404 || e.statusCode == 405) {
                val recreated = api.createReminder(
                    CreateReminderRequest(
                        body = snapshot.body,
                        dueAt = snapshot.dueAt,
                        timezone = snapshot.timezone,
                        rrule = snapshot.rrule,
                        recurrenceUntil = snapshot.recurrenceUntil,
                        deviceIds = snapshot.deviceIds,
                    ),
                )
                if (snapshot.isCompleted) {
                    api.completeReminder(recreated.id, true)
                } else {
                    recreated
                }
            } else {
                throw e
            }
        }

    private data class ReminderSchedule(
        val zone: TimeZone,
        val rrule: String?,
        val until: String?,
        val targetDeviceIds: List<String>?,
    ) {
        fun dueAtIso(date: LocalDate, time: LocalTime): String =
            date.atTime(time).toInstant(zone).toString()
    }

    private fun buildSchedule(date: LocalDate, repeat: RepeatSpec, deviceIds: List<String>?): ReminderSchedule {
        val zone = TimeZone.currentSystemDefault()
        val rrule = rruleFor(repeat, date)
        val until = repeat.until
            ?.let { it.atEndOfDayInstant(zone).toString() }
            ?.takeIf { rrule != null }
        val targets = deviceIds?.takeIf { _state.value.remindersTargetable }
        return ReminderSchedule(zone, rrule, until, targets)
    }

    private fun List<Reminder>.upsert(incoming: Reminder): List<Reminder> =
        (filterNot { it.id == incoming.id } + incoming).sortedBy { it.dueAt }

    private fun List<Reminder>.upsertAll(incoming: Collection<Reminder>): List<Reminder> {
        if (incoming.isEmpty()) return this
        val ids = incoming.mapTo(HashSet(incoming.size)) { it.id }
        return (filterNot { it.id in ids } + incoming).sortedBy { it.dueAt }
    }

    private fun List<Reminder>.removeById(id: String): List<Reminder> =
        filterNot { it.id == id }

    suspend fun getOccurrences(reminder: Reminder): List<ReminderOccurrenceResponse> {
        val now = Clock.System.now()
        val (defaultServerList, pastRangeServerList) = if (ReminderOfflineStore.isLocalId(reminder.id)) {
            null to null
        } else {
            val dueInstant = parseInstantOrNull(reminder.dueAt)
            val untilInstant = parseInstantOrNull(reminder.recurrenceUntil)

            coroutineScope {
                if (untilInstant != null && untilInstant.isBefore(now)) {
                    val lookback = occurrenceLookbackSeconds(reminder.rrule, isEnded = true)
                    val candidateFrom = untilInstant.minusSeconds(lookback)
                    val fromBound = if (dueInstant != null && dueInstant.isAfter(candidateFrom) && !dueInstant.isAfter(untilInstant)) {
                        dueInstant
                    } else {
                        candidateFrom
                    }
                    val endedRangeDeferred = async {
                        runCatching {
                            api.getReminderOccurrences(
                                reminderId = reminder.id,
                                from = fromBound.toString(),
                                to = untilInstant.toString(),
                                limit = 200,
                            )
                        }.getOrNull()
                    }
                    val defaultDeferred = async {
                        runCatching { api.getReminderOccurrences(reminder.id) }.getOrNull()
                    }
                    defaultDeferred.await() to endedRangeDeferred.await()
                } else if (dueInstant != null && dueInstant.isBefore(now)) {
                    val lookback = occurrenceLookbackSeconds(reminder.rrule, isEnded = false)
                    val candidateFrom = now.minusSeconds(lookback)
                    val fromBound = if (dueInstant.isAfter(candidateFrom)) dueInstant else candidateFrom
                    val defaultDeferred = async {
                        runCatching { api.getReminderOccurrences(reminder.id) }.getOrNull()
                    }
                    val pastDeferred = async {
                        runCatching {
                            api.getReminderOccurrences(
                                reminderId = reminder.id,
                                from = fromBound.toString(),
                                to = now.toString(),
                                limit = 200,
                            )
                        }.getOrNull()
                    }
                    defaultDeferred.await() to pastDeferred.await()
                } else {
                    runCatching { api.getReminderOccurrences(reminder.id) }.getOrNull() to null
                }
            }
        }

        val baseList = mergeOccurrencesForDetail(
            reminder = reminder,
            defaultServerList = defaultServerList,
            pastRangeServerList = pastRangeServerList,
            now = now,
        )
        val merged = offlineStore?.applyPendingOccurrenceOverrides(reminder, baseList) ?: baseList
        return sortOccurrencesOldestToNewest(merged)
    }

    private fun seriesBodyFor(reminderId: String): String =
        _state.value.reminders.firstOrNull { it.id == reminderId }?.body.orEmpty()

    suspend fun toggleOccurrence(reminderId: String, occursAt: String, currentStatus: String): ReminderOccurrenceResponse {
        val willComplete = currentStatus != "completed"
        val nextStatus = if (willComplete) "completed" else "pending"
        val req = UpdateReminderOccurrenceRequest(
            occursAt = occursAt,
            status = nextStatus,
        )
        val optimistic = ReminderOccurrenceResponse(
            reminderId = reminderId,
            occursAt = occursAt,
            status = nextStatus,
            completedAt = if (willComplete) Clock.System.now().toString() else null,
            effectiveBody = seriesBodyFor(reminderId),
        )

        if (offlineStore != null && ReminderOfflineStore.isLocalId(reminderId)) {
            offlineStore.enqueueUpdateOccurrence(reminderId, req)
            return optimistic
        }

        return try {
            val updated = api.updateReminderOccurrence(reminderId, req)
            syncAfterAction()
            updated
        } catch (error: Throwable) {
            if (offlineStore != null && ReminderOfflineStore.isTransientOffline(error)) {
                offlineStore.enqueueUpdateOccurrence(reminderId, req)
                optimistic
            } else {
                throw error
            }
        }
    }

    suspend fun modifyOccurrenceText(reminderId: String, occursAt: String, newText: String): ReminderOccurrenceResponse {
        val req = UpdateReminderOccurrenceRequest(
            occursAt = occursAt,
            customBody = newText,
        )
        val optimistic = ReminderOccurrenceResponse(
            reminderId = reminderId,
            occursAt = occursAt,
            customBody = newText,
            effectiveBody = newText,
        )

        if (offlineStore != null && ReminderOfflineStore.isLocalId(reminderId)) {
            offlineStore.enqueueUpdateOccurrence(reminderId, req)
            return optimistic
        }

        return try {
            val updated = api.updateReminderOccurrence(reminderId, req)
            syncAfterAction()
            updated
        } catch (error: Throwable) {
            if (offlineStore != null && ReminderOfflineStore.isTransientOffline(error)) {
                offlineStore.enqueueUpdateOccurrence(reminderId, req)
                optimistic
            } else {
                throw error
            }
        }
    }

    suspend fun resetOccurrenceText(reminderId: String, occursAt: String): ReminderOccurrenceResponse {
        val req = UpdateReminderOccurrenceRequest(
            occursAt = occursAt,
            clearCustomBody = true,
        )
        val optimistic = ReminderOccurrenceResponse(
            reminderId = reminderId,
            occursAt = occursAt,
            customBody = null,
            effectiveBody = seriesBodyFor(reminderId),
        )

        if (offlineStore != null && ReminderOfflineStore.isLocalId(reminderId)) {
            offlineStore.enqueueUpdateOccurrence(reminderId, req)
            return optimistic
        }

        return try {
            val updated = api.updateReminderOccurrence(reminderId, req)
            syncAfterAction()
            updated
        } catch (error: Throwable) {
            if (offlineStore != null && ReminderOfflineStore.isTransientOffline(error)) {
                offlineStore.enqueueUpdateOccurrence(reminderId, req)
                optimistic
            } else {
                throw error
            }
        }
    }

    suspend fun revertOccurrence(
        reminderId: String,
        occursAt: String,
        status: String? = null,
        customBody: String? = null,
        clearCustomBody: Boolean = false,
    ): ReminderOccurrenceResponse {
        val req = UpdateReminderOccurrenceRequest(
            occursAt = occursAt,
            status = status,
            customBody = customBody,
            clearCustomBody = clearCustomBody,
        )
        val effectiveCustom = if (clearCustomBody) null else customBody
        val optimistic = ReminderOccurrenceResponse(
            reminderId = reminderId,
            occursAt = occursAt,
            status = status ?: "pending",
            customBody = effectiveCustom,
            effectiveBody = effectiveCustom ?: seriesBodyFor(reminderId),
        )

        if (offlineStore != null && ReminderOfflineStore.isLocalId(reminderId)) {
            offlineStore.enqueueUpdateOccurrence(reminderId, req)
            return optimistic
        }

        return try {
            val updated = api.updateReminderOccurrence(reminderId, req)
            syncAfterAction()
            updated
        } catch (error: Throwable) {
            if (offlineStore != null && ReminderOfflineStore.isTransientOffline(error)) {
                offlineStore.enqueueUpdateOccurrence(reminderId, req)
                optimistic
            } else {
                throw error
            }
        }
    }

    suspend fun stopOccurrence(reminderId: String, occursAt: String) {
        if (offlineStore != null && ReminderOfflineStore.isLocalId(reminderId)) {
            offlineStore.enqueueDeleteOccurrence(reminderId, occursAt)
            return
        }

        try {
            api.deleteReminderOccurrence(reminderId, occursAt)
            syncAfterAction()
        } catch (error: Throwable) {
            if (offlineStore != null && ReminderOfflineStore.isTransientOffline(error)) {
                offlineStore.enqueueDeleteOccurrence(reminderId, occursAt)
            } else {
                throw error
            }
        }
    }

    suspend fun restoreOccurrence(reminderId: String, occursAt: String): ReminderOccurrenceResponse {
        val req = UpdateReminderOccurrenceRequest(
            occursAt = occursAt,
            status = "pending",
        )
        val optimistic = ReminderOccurrenceResponse(
            reminderId = reminderId,
            occursAt = occursAt,
            status = "pending",
            effectiveBody = seriesBodyFor(reminderId),
        )

        if (offlineStore != null && ReminderOfflineStore.isLocalId(reminderId)) {
            offlineStore.enqueueUpdateOccurrence(reminderId, req)
            return optimistic
        }

        return try {
            val updated = api.updateReminderOccurrence(reminderId, req)
            syncAfterAction()
            updated
        } catch (error: Throwable) {
            if (offlineStore != null && ReminderOfflineStore.isTransientOffline(error)) {
                offlineStore.enqueueUpdateOccurrence(reminderId, req)
                optimistic
            } else {
                throw error
            }
        }
    }

    // ── Google Calendar integration ──────────────────────────────────────────

    fun refreshGoogleCalendarStatus() {
        viewModelScope.launch {
            val status = runCatching { api.googleCalendarStatus() }.getOrNull() ?: return@launch
            val wasConnected = _state.value.googleCalendar?.isConnected == true
            googleCalendarKnownDisconnected = !status.isConnected
            _state.update { it.copy(googleCalendar = status) }
            if (!wasConnected && status.isConnected) {
                emitMessage("Google Calendar connected.")
                runCatching { refreshReminders() }
            }
        }
    }

    fun connectGoogleCalendar(onOpenUrl: (String) -> Unit) {
        if (_state.value.isGoogleCalendarBusy) return
        viewModelScope.launch {
            _state.update { it.copy(isGoogleCalendarBusy = true) }
            try {
                val res = api.connectGoogleCalendar(clientKind = "mobile")
                onOpenUrl(res.authorizationUrl)
            } catch (failure: ApiException) {
                emitMessage(failure.message)
            } finally {
                _state.update { it.copy(isGoogleCalendarBusy = false) }
            }
        }
    }

    fun syncGoogleCalendar() {
        if (_state.value.isGoogleCalendarBusy) return
        viewModelScope.launch {
            _state.update { it.copy(isGoogleCalendarBusy = true) }
            try {
                val res = api.syncGoogleCalendar()
                _state.update { it.copy(googleCalendar = res.status) }
                runCatching { refreshReminders() }
                emitMessage("Synced Google Calendar (${res.created} added, ${res.updated} updated).")
            } catch (failure: ApiException) {
                emitMessage(failure.message)
            } finally {
                _state.update { it.copy(isGoogleCalendarBusy = false) }
            }
        }
    }

    fun toggleGoogleCalendarSync(enabled: Boolean) {
        if (_state.value.isGoogleCalendarBusy) return
        viewModelScope.launch {
            _state.update { it.copy(isGoogleCalendarBusy = true) }
            try {
                val updated = api.updateGoogleCalendar(UpdateGoogleCalendarRequest(syncEnabled = enabled))
                _state.update { it.copy(googleCalendar = updated) }
                if (enabled) runCatching { refreshReminders() }
            } catch (failure: ApiException) {
                emitMessage(failure.message)
            } finally {
                _state.update { it.copy(isGoogleCalendarBusy = false) }
            }
        }
    }

    fun toggleGoogleCalendarSelection(calendarId: String) {
        val status = _state.value.googleCalendar ?: return
        if (_state.value.isGoogleCalendarBusy) return

        val nextIds = status.calendars.mapNotNull { cal ->
            val selected = if (cal.id == calendarId) !cal.isSelected else cal.isSelected
            if (selected) cal.id else null
        }

        if (nextIds.isEmpty() && status.syncEnabled) {
            emitMessage("Select at least one calendar to sync, or turn automatic sync off.")
            return
        }

        viewModelScope.launch {
            _state.update { it.copy(isGoogleCalendarBusy = true) }
            try {
                val updated = api.updateGoogleCalendar(UpdateGoogleCalendarRequest(selectedCalendarIds = nextIds))
                _state.update { it.copy(googleCalendar = updated) }
                runCatching { refreshReminders() }
            } catch (failure: ApiException) {
                emitMessage(failure.message)
            } finally {
                _state.update { it.copy(isGoogleCalendarBusy = false) }
            }
        }
    }

    fun disconnectGoogleCalendar() {
        if (_state.value.isGoogleCalendarBusy) return
        viewModelScope.launch {
            _state.update { it.copy(isGoogleCalendarBusy = true) }
            try {
                api.disconnectGoogleCalendar(keepImportedReminders = false)
                val updated = runCatching { api.googleCalendarStatus() }.getOrNull()
                    ?: _state.value.googleCalendar?.copy(
                        isConnected = false,
                        googleEmail = null,
                        syncEnabled = false,
                        connectedAt = null,
                        lastSyncedAt = null,
                        lastSyncError = null,
                        importedReminderCount = 0,
                        calendars = emptyList(),
                    )
                _state.update { it.copy(googleCalendar = updated) }
                runCatching { refreshReminders() }
                emitMessage("Google Calendar disconnected.")
            } catch (failure: ApiException) {
                emitMessage(failure.message)
            } finally {
                _state.update { it.copy(isGoogleCalendarBusy = false) }
            }
        }
    }

    // ── settings ─────────────────────────────────────────────────────────────

    fun toggleAppLock(enable: Boolean) {
        tokens.appLockEnabled = enable
        val id = nextMessageId++
        _state.update {
            it.copy(
                appLockEnabled = enable,
                isAppLocked = if (!enable) false else it.isAppLocked,
                appLockError = null,
                message = if (enable) "App lock enabled." else "App lock disabled.",
                messageId = id,
                canUndo = false,
            )
        }
    }

    fun lockIfEnabled() {
        val current = _state.value
        if (!current.isSignedIn || !current.appLockEnabled) return

        val sessionId = if (current.isAppLocked && current.lockSessionId > 0L) {
            current.lockSessionId
        } else {
            nextLockSessionId++
        }
        _state.update {
            it.copy(
                isAppLocked = true,
                lockSessionId = sessionId,
                appLockError = null,
                pendingCommand = null,
                stepUpError = null,
            )
        }
    }

    fun unlockWithBiometric() {
        _state.update { it.copy(isAppLocked = false, appLockError = null) }
    }

    fun clearAppLockError() {
        _state.update { it.copy(appLockError = null) }
    }

    fun unlockWithPassword(password: String) {
        if (password.isBlank() || _state.value.isLoading) return

        viewModelScope.launch {
            _state.update { it.copy(isLoading = true, appLockError = null) }
            try {
                val challenge = api.beginStepUp()
                api.verifyStepUp(challenge.challengeId, password)
                runCatching { tokens.saveOfflinePasswordVerifier(password) }
                _state.update { it.copy(isAppLocked = false, appLockError = null) }
            } catch (failure: ApiException) {
                if (!api.isSignedIn) {
                    offlineStore?.clear()
                    _state.value = AppState(
                        message = "Your session has expired. Sign in again.",
                        messageId = nextMessageId++,
                        remindersTargetable = _state.value.remindersTargetable,
                        appLockEnabled = tokens.appLockEnabled,
                        isAppLocked = false,
                        biometricEnabled = tokens.requireBiometricForDestructive,
                        themeMode = tokens.themeMode,
                        mobileProtectedCommands = tokens.mobileProtectedCommands,
                    )
                } else if (ReminderOfflineStore.isTransientOffline(failure)) {
                    if (tokens.hasOfflinePasswordVerifier()) {
                        if (tokens.verifyOfflinePassword(password)) {
                            _state.update { it.copy(isAppLocked = false, appLockError = null) }
                        } else {
                            _state.update { it.copy(appLockError = "Incorrect password.") }
                        }
                    } else {
                        _state.update {
                            it.copy(appLockError = "Connect to the internet or use fingerprint to unlock.")
                        }
                    }
                } else {
                    _state.update { it.copy(appLockError = failure.message) }
                }
            } finally {
                _state.update { it.copy(isLoading = false) }
            }
        }
    }

    fun setThemeMode(mode: ThemeMode) {
        if (_state.value.themeMode == mode) return
        tokens.themeMode = mode
        _state.update { it.copy(themeMode = mode) }
    }

    fun toggleBiometric(enable: Boolean) {
        tokens.requireBiometricForDestructive = enable
        _state.update {
            it.copy(
                biometricEnabled = enable,
                message = if (enable) "Fingerprint confirmation enabled." else "Fingerprint confirmation disabled.",
            )
        }
    }

    fun toggleCommandProtection(commandType: String) {
        if (commandType !in CommandTypes.ALL) return

        val current = _state.value.mobileProtectedCommands
        val next = if (commandType in current) current - commandType else current + commandType
        tokens.mobileProtectedCommands = next
        _state.update { it.copy(mobileProtectedCommands = next) }
    }

    var requireBiometric: Boolean
        get() = tokens.requireBiometricForDestructive
        set(value) {
            tokens.requireBiometricForDestructive = value
            _state.update { it.copy(biometricEnabled = value) }
        }

    var baseUrl: String
        get() = api.baseUrl
        set(value) {
            api.baseUrl = value.trim().trimEnd('/')
        }

    fun dismissMessage() {
        pendingUndo = null
        _state.update { it.copy(message = null, canUndo = false) }
    }

    private fun emitMessage(
        text: String,
        undo: PendingReminderUndo? = null,
        transform: (AppState) -> AppState = { it },
    ) {
        pendingUndo = undo
        val id = nextMessageId++
        _state.update { current ->
            transform(current).copy(
                message = text,
                messageId = id,
                canUndo = undo != null,
            )
        }
    }

    private fun launchWithMessage(block: suspend () -> Unit) {
        viewModelScope.launch {
            pendingUndo = null
            _state.update { it.copy(isLoading = true, message = null, canUndo = false) }

            try {
                block()
            } catch (failure: ApiException) {
                // The message is for a person; the code is what the app reacts
                // to (04 §3.1). Neither is a stack trace, which is what the Java
                // app printed (S2-13). Both go to the in-app log, so a failure
                // that produced only a snackbar can still be read afterwards.
                AppLog.w(TAG, "${failure.code} (${failure.statusCode}): ${failure.message}")

                val id = nextMessageId++
                _state.update {
                    it.copy(
                        message = failure.message,
                        messageId = id,
                        canUndo = false,
                        isSignedIn = if (failure.isUnauthorised && failure.code == ErrorCodes.TOKEN_INVALID) {
                            false
                        } else {
                            it.isSignedIn
                        },
                        isAppLocked = if (failure.isUnauthorised && failure.code == ErrorCodes.TOKEN_INVALID) {
                            false
                        } else {
                            it.isAppLocked
                        },
                    )
                }
            } finally {
                _state.update { it.copy(isLoading = false) }
            }
        }
    }

    companion object {
        private const val TAG = "PCConnect.App"

        private fun formatTime24(time: LocalTime): String =
            "${formatTwoDigits(time.hour)}:${formatTwoDigits(time.minute)}"

        fun parseInstantOrNull(value: String?): Instant? = TimeSupport.parseInstantOrNull(value)

        fun sameOccurrenceInstant(a: String, b: String): Boolean {
            if (a == b) return true
            val ia = parseInstantOrNull(a)
            val ib = parseInstantOrNull(b)
            return ia != null && ib != null && ia.epochSeconds == ib.epochSeconds
        }

        fun zoned(value: String, zone: TimeZone = TimeZone.currentSystemDefault()): LocalDateTime? =
            parseInstantOrNull(value)?.toLocalDateTime(zone)

        fun formatLocalTime(
            time: LocalTime,
            is24Hour: Boolean = true,
            locale: DisplayLocale = DisplayLocale.Default,
        ): String =
            if (is24Hour) {
                formatTime24(time)
            } else {
                val h12 = if (time.hour % 12 == 0) 12 else time.hour % 12
                val amPm = if (time.hour < 12) {
                    if (locale.amPmUppercase) "AM" else "am"
                } else {
                    if (locale.amPmUppercase) "PM" else "pm"
                }
                "$h12:${formatTwoDigits(time.minute)} $amPm"
            }

        fun formatInstant(
            value: String,
            is24Hour: Boolean = true,
            zone: TimeZone = TimeZone.currentSystemDefault(),
            locale: DisplayLocale = DisplayLocale.Default,
        ): String {
            val moment = zoned(value, zone) ?: return value
            val dayPart = "${moment.dayOfWeek.shortDisplayName} ${moment.dayOfMonth} ${moment.month.shortDisplayName}"
            return "$dayPart ${formatLocalTime(moment.time, is24Hour, locale)}"
        }

        fun formatTime(
            value: String,
            is24Hour: Boolean = true,
            zone: TimeZone = TimeZone.currentSystemDefault(),
            locale: DisplayLocale = DisplayLocale.Default,
        ): String =
            zoned(value, zone)?.let { formatLocalTime(it.time, is24Hour, locale) } ?: value

        fun formatDay(value: String, zone: TimeZone = TimeZone.currentSystemDefault()): String {
            val moment = zoned(value, zone) ?: return value
            return describeDay(moment.date)
        }

        fun describeDay(date: LocalDate, today: LocalDate = TimeSupport.today()): String = when (date) {
            today -> "Today"
            today.plusDays(1) -> "Tomorrow"
            today.minusDays(1) -> "Yesterday"
            else -> formatCalendarDay(date, today)
        }

        fun formatCalendarDay(date: LocalDate, today: LocalDate = TimeSupport.today()): String {
            val base = "${date.dayOfWeek.shortDisplayName} ${date.dayOfMonth} ${date.month.shortDisplayName}"
            return if (date.year != today.year) "$base ${date.year}" else base
        }

        fun formatOccurrenceMoment(
            value: String,
            is24Hour: Boolean = true,
            zone: TimeZone = TimeZone.currentSystemDefault(),
            today: LocalDate = TimeSupport.today(zone),
            compact: Boolean = false,
            locale: DisplayLocale = DisplayLocale.Default,
        ): String {
            val moment = zoned(value, zone) ?: return value
            val date = moment.date
            val cal = formatCalendarDay(date, today)
            val time = formatLocalTime(moment.time, is24Hour, locale)
            if (compact) {
                return "$cal · $time"
            }
            val relative = when (date) {
                today -> " (Today)"
                today.plusDays(1) -> " (Tomorrow)"
                today.minusDays(1) -> " (Yesterday)"
                else -> ""
            }
            return "$cal$relative at $time"
        }

        fun sortOccurrencesOldestToNewest(items: List<ReminderOccurrenceResponse>): List<ReminderOccurrenceResponse> =
            items.sortedWith(
                compareBy<ReminderOccurrenceResponse> {
                    parseInstantOrNull(it.occursAt) ?: Instant.DISTANT_FUTURE
                }.thenBy { it.occursAt },
            )

        fun sortOccurrences(
            items: List<ReminderOccurrenceResponse>,
            oldestFirst: Boolean = true,
        ): List<ReminderOccurrenceResponse> {
            val ascending = sortOccurrencesOldestToNewest(items)
            return if (oldestFirst) ascending else ascending.asReversed()
        }

        internal fun targetOccurrenceCount(rrule: String?): Int {
            val rule = rrule.orEmpty()
            return when {
                rule.contains("FREQ=HOURLY", ignoreCase = true) -> 10
                rule.contains("FREQ=DAILY", ignoreCase = true) -> 7
                else -> 3
            }
        }

        internal fun occurrenceLookbackSeconds(rrule: String?, isEnded: Boolean): Long {
            val rule = rrule.orEmpty()
            val interval = parseHourlyInterval(rrule)
            return when {
                rule.contains("FREQ=HOURLY", ignoreCase = true) -> {
                    val hours = if (isEnded) 168L else 120L
                    minOf(interval * hours * 3600L, maxOf(hours * 3600L, interval * 24L * 3600L))
                }
                rule.contains("FREQ=DAILY", ignoreCase = true) -> {
                    val days = if (isEnded) 60L else 30L
                    minOf(180L * interval * 86_400L, maxOf(days * 86_400L, interval * 14L * 86_400L))
                }
                rule.contains("FREQ=WEEKLY", ignoreCase = true) -> maxOf(120L * 86_400L, interval * 70L * 86_400L)
                rule.contains("FREQ=MONTHLY", ignoreCase = true) -> 730L * 86_400L
                rule.contains("FREQ=YEARLY", ignoreCase = true) -> 3650L * 86_400L
                else -> 30L * 86_400L
            }
        }

        internal fun mergeOccurrencesForDetail(
            reminder: Reminder,
            defaultServerList: List<ReminderOccurrenceResponse>?,
            pastRangeServerList: List<ReminderOccurrenceResponse>?,
            now: Instant = Clock.System.now(),
            zone: TimeZone = TimeZone.currentSystemDefault(),
        ): List<ReminderOccurrenceResponse> {
            val targetCount = targetOccurrenceCount(reminder.rrule)
            val untilInstant = parseInstantOrNull(reminder.recurrenceUntil)
            val isEnded = untilInstant != null && untilInstant.isBefore(now)

            fun instantKey(occ: ReminderOccurrenceResponse): String =
                parseInstantOrNull(occ.occursAt)?.epochSeconds?.toString() ?: occ.occursAt

            fun preferOccurrence(
                existing: ReminderOccurrenceResponse?,
                candidate: ReminderOccurrenceResponse,
            ): ReminderOccurrenceResponse {
                if (existing == null) return candidate
                if (candidate.id > 0 && existing.id == 0L) return candidate
                if (existing.id > 0 && candidate.id == 0L) return existing
                if (candidate.status != "pending" && existing.status == "pending") return candidate
                return candidate
            }

            if (isEnded) {
                val combined = LinkedHashMap<String, ReminderOccurrenceResponse>()
                defaultServerList.orEmpty().forEach { occ ->
                    val key = instantKey(occ)
                    combined[key] = preferOccurrence(combined[key], occ)
                }
                pastRangeServerList.orEmpty().forEach { occ ->
                    val key = instantKey(occ)
                    combined[key] = preferOccurrence(combined[key], occ)
                }
                if (combined.isNotEmpty()) {
                    val sorted = sortOccurrencesOldestToNewest(combined.values.toList())
                    val maxKeep = maxOf(targetCount, 10)
                    return if (sorted.size <= maxKeep) sorted else sorted.takeLast(maxKeep)
                }
                return generateLocalOccurrencesFor(reminder, now, zone)
            }

            if (defaultServerList.isNullOrEmpty() && pastRangeServerList.isNullOrEmpty()) {
                return generateLocalOccurrencesFor(reminder, now, zone)
            }

            val pastInteracted = sortOccurrencesOldestToNewest(
                pastRangeServerList.orEmpty().filter { occ ->
                    occ.id > 0L || !occ.status.equals("pending", ignoreCase = true) || !occ.customBody.isNullOrBlank()
                },
            ).takeLast(maxOf(5, targetCount))

            val merged = LinkedHashMap<String, ReminderOccurrenceResponse>()
            defaultServerList.orEmpty().forEach { occ ->
                val key = instantKey(occ)
                merged[key] = preferOccurrence(merged[key], occ)
            }
            pastInteracted.forEach { occ ->
                val key = instantKey(occ)
                merged[key] = preferOccurrence(merged[key], occ)
            }

            return if (merged.isNotEmpty()) {
                sortOccurrencesOldestToNewest(merged.values.toList())
            } else {
                generateLocalOccurrencesFor(reminder, now, zone)
            }
        }

        fun parseHourlyInterval(rrule: String?): Long {
            if (rrule.isNullOrBlank()) return 1L
            return rrule.split(';')
                .firstOrNull { it.trim().startsWith("INTERVAL=", ignoreCase = true) }
                ?.substringAfter('=')
                ?.trim()
                ?.toLongOrNull()
                ?.coerceAtLeast(1L)
                ?: 1L
        }

        internal fun generateLocalOccurrencesFor(
            reminder: Reminder,
            now: Instant = Clock.System.now(),
            zone: TimeZone = TimeZone.currentSystemDefault(),
        ): List<ReminderOccurrenceResponse> {
            val dueInstant = parseInstantOrNull(reminder.dueAt) ?: return emptyList()
            val dueLocal = dueInstant.toLocalDateTime(zone)
            val seriesStart = dueLocal.date
            val seriesTime = dueLocal.time
            val today = now.toLocalDateTime(zone).date
            val rrule = reminder.rrule.orEmpty()
            val targetCount = targetOccurrenceCount(reminder.rrule)

            val untilInstant = parseInstantOrNull(reminder.recurrenceUntil)
            val isEnded = untilInstant != null && untilInstant.isBefore(now)
            val list = mutableListOf<ReminderOccurrenceResponse>()

            if (rrule.contains("FREQ=HOURLY", ignoreCase = true)) {
                val intervalHours = parseHourlyInterval(rrule)
                var curInstant = dueInstant
                val cutoff = now.minusSeconds(300)
                val stepSeconds = intervalHours * 3600L
                if (untilInstant != null && untilInstant.isBefore(now)) {
                    val totalSpan = untilInstant.epochSeconds - curInstant.epochSeconds
                    if (totalSpan >= 0L) {
                        val totalSteps = totalSpan / stepSeconds
                        val skipSteps = (totalSteps - (targetCount - 1)).coerceAtLeast(0L)
                        if (skipSteps > 0L) {
                            curInstant = curInstant.plusSeconds(skipSteps * stepSeconds)
                        }
                    }
                } else if (curInstant.isBefore(cutoff)) {
                    val elapsedSeconds = cutoff.epochSeconds - curInstant.epochSeconds
                    val steps = (elapsedSeconds + stepSeconds - 1L) / stepSeconds
                    if (steps > 0L) {
                        curInstant = curInstant.plusSeconds(steps * stepSeconds)
                    }
                }
                while (list.size < targetCount && list.size < 50) {
                    if (untilInstant != null && curInstant.isAfter(untilInstant)) break
                    list.add(
                        ReminderOccurrenceResponse(
                            id = 0,
                            reminderId = reminder.id,
                            occursAt = curInstant.toString(),
                            status = "pending",
                            completedAt = null,
                            customBody = null,
                            effectiveBody = reminder.body,
                        ),
                    )
                    curInstant = curInstant.plusSeconds(stepSeconds)
                }
            } else {
                val maxDays = if (rrule.contains("FREQ=YEARLY", ignoreCase = true)) 365L * 6 else 365L * 2
                val untilDate = untilInstant?.toLocalDateTime(zone)?.date
                if (isEnded && untilDate != null) {
                    val lookbackDays = occurrenceLookbackSeconds(rrule, isEnded = true) / 86_400L
                    val candidateStart = untilDate.minusDays(lookbackDays)
                    var cur = if (seriesStart.isAfter(candidateStart)) seriesStart else candidateStart
                    val candidates = mutableListOf<ReminderOccurrenceResponse>()
                    while (!cur.isAfter(untilDate)) {
                        if (occursOn(reminder.rrule, seriesStart, cur)) {
                            val curInstant = cur.atTime(seriesTime).toInstant(zone)
                            if (!curInstant.isAfter(untilInstant!!)) {
                                candidates.add(
                                    ReminderOccurrenceResponse(
                                        id = 0,
                                        reminderId = reminder.id,
                                        occursAt = curInstant.toString(),
                                        status = "pending",
                                        completedAt = null,
                                        customBody = null,
                                        effectiveBody = reminder.body,
                                    ),
                                )
                            }
                        }
                        cur = cur.plusDays(1)
                    }
                    list.addAll(candidates.takeLast(targetCount))
                } else {
                    val fromDate = if (seriesStart.isAfter(today)) seriesStart else today
                    val toDate = listOfNotNull(today.plusDays(maxDays), untilDate).minOrNull() ?: today.plusDays(maxDays)

                    var cur = fromDate
                    while (!cur.isAfter(toDate) && list.size < targetCount) {
                        if (occursOn(reminder.rrule, seriesStart, cur)) {
                            val curInstant = cur.atTime(seriesTime).toInstant(zone)
                            if (untilInstant == null || !curInstant.isAfter(untilInstant)) {
                                list.add(
                                    ReminderOccurrenceResponse(
                                        id = 0,
                                        reminderId = reminder.id,
                                        occursAt = curInstant.toString(),
                                        status = "pending",
                                        completedAt = null,
                                        customBody = null,
                                        effectiveBody = reminder.body,
                                    ),
                                )
                            }
                        }
                        cur = cur.plusDays(1)
                    }
                }
            }
            return sortOccurrencesOldestToNewest(list)
        }

        fun formatLogTime(
            value: String,
            is24Hour: Boolean = true,
            zone: TimeZone = TimeZone.currentSystemDefault(),
            locale: DisplayLocale = DisplayLocale.Default,
            today: LocalDate = TimeSupport.today(zone),
        ): String {
            val moment = zoned(value, zone) ?: return value
            val day = describeDay(moment.date, today)
            val time = formatLocalTime(moment.time, is24Hour, locale)
            return "$day $time"
        }

        fun isToday(value: String, zone: TimeZone = TimeZone.currentSystemDefault()): Boolean =
            zoned(value, zone)?.date == TimeSupport.today(zone)

        fun isPast(value: String): Boolean =
            parseInstantOrNull(value)?.isBefore(Clock.System.now()) ?: false

        internal fun shouldEscalateCommandToStepUp(failure: ApiException, attemptedToken: String?): Boolean =
            attemptedToken == null && failure.isStepUpRequired

        fun defaultReminderTime(now: LocalDateTime = TimeSupport.nowLocalDateTime()): LocalTime {
            val nextHour = (now.hour + 1) % 24
            return LocalTime(nextHour, 0)
        }
    }
}
