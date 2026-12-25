package uk.co.adamkhattab.pcconnect.data

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import java.io.File
import java.io.IOException
import java.security.KeyStore
import java.time.Instant
import java.time.OffsetDateTime
import java.util.UUID
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

@Serializable
data class PendingReminderMutation(
    val operationId: String = UUID.randomUUID().toString(),
    val kind: String,
    val reminderId: String,
    val create: CreateReminderRequest? = null,
    val update: UpdateReminderRequest? = null,
    val completed: Boolean? = null,
    val occurrenceAt: String? = null,
    val updateOccurrence: UpdateReminderOccurrenceRequest? = null,
    val entireSeries: Boolean = false,
)

/**
 * Encrypted offline cache and FIFO mutation outbox for reminders, paired PCs,
 * and profile metadata on Android.
 *
 * Uses Android Keystore AES-256-GCM in production so reminder bodies never sit
 * in cleartext on disk, while accepting an injectable [Storage] for fast JVM
 * unit tests.
 */
class ReminderOfflineStore(
    private val storage: Storage,
) {
    constructor(context: Context) : this(AndroidKeystoreFileStorage(context.applicationContext))

    interface Storage {
        fun read(): String?
        fun write(payload: String)
        fun clear()
    }

    class InMemoryStorage : Storage {
        @Volatile
        private var raw: String? = null

        override fun read(): String? = raw
        override fun write(payload: String) {
            raw = payload
        }
        override fun clear() {
            raw = null
        }
    }

    interface MutationExecutor {
        suspend fun createReminder(request: CreateReminderRequest): Reminder
        suspend fun updateReminder(reminderId: String, request: UpdateReminderRequest): Reminder
        suspend fun completeReminder(reminderId: String, completed: Boolean, occurrenceAt: String?): Reminder
        suspend fun deleteReminder(reminderId: String, entireSeries: Boolean = false)
        suspend fun updateReminderOccurrence(
            reminderId: String,
            request: UpdateReminderOccurrenceRequest,
        ): ReminderOccurrenceResponse
        suspend fun deleteReminderOccurrence(reminderId: String, occursAt: String)
    }

    private class ApiMutationExecutor(private val api: PcConnectApi) : MutationExecutor {
        override suspend fun createReminder(request: CreateReminderRequest): Reminder =
            api.createReminder(request)

        override suspend fun updateReminder(reminderId: String, request: UpdateReminderRequest): Reminder =
            api.updateReminder(reminderId, request)

        override suspend fun completeReminder(
            reminderId: String,
            completed: Boolean,
            occurrenceAt: String?,
        ): Reminder =
            if (occurrenceAt != null) {
                api.completeOccurrence(reminderId, occurrenceAt, completed)
            } else {
                api.completeReminder(reminderId, completed)
            }

        override suspend fun deleteReminder(reminderId: String, entireSeries: Boolean) =
            api.deleteReminder(reminderId, entireSeries = entireSeries)

        override suspend fun updateReminderOccurrence(
            reminderId: String,
            request: UpdateReminderOccurrenceRequest,
        ): ReminderOccurrenceResponse =
            api.updateReminderOccurrence(reminderId, request)

        override suspend fun deleteReminderOccurrence(reminderId: String, occursAt: String) =
            api.deleteReminderOccurrence(reminderId, occursAt)
    }

    @Serializable
    private data class OfflineState(
        val reminders: List<Reminder> = emptyList(),
        val devices: List<Device> = emptyList(),
        val profile: Profile? = null,
        val remindersTargetable: Boolean = false,
        val outbox: List<PendingReminderMutation> = emptyList(),
    )

    private val lock = Any()
    private val json = Json {
        ignoreUnknownKeys = true
        encodeDefaults = true
        explicitNulls = false
    }

    private var state: OfflineState = loadLocked()

    val hasPendingMutations: Boolean
        get() = synchronized(lock) { state.outbox.isNotEmpty() }

    val pendingCount: Int
        get() = synchronized(lock) { state.outbox.size }

    fun getReminders(): List<Reminder> = synchronized(lock) { state.reminders }

    fun getDevices(): List<Device> = synchronized(lock) { state.devices }

    fun getProfile(): Profile? = synchronized(lock) { state.profile }

    fun getRemindersTargetable(): Boolean = synchronized(lock) { state.remindersTargetable }

    fun getOutbox(): List<PendingReminderMutation> = synchronized(lock) { state.outbox }

    fun saveRemindersTargetable(targetable: Boolean) = synchronized(lock) {
        if (state.remindersTargetable != targetable) {
            state = state.copy(remindersTargetable = targetable)
            persistLocked()
        }
    }

    fun saveDevices(devices: List<Device>) = synchronized(lock) {
        state = state.copy(devices = devices)
        persistLocked()
    }

    fun saveProfile(profile: Profile) = synchronized(lock) {
        state = state.copy(profile = profile)
        persistLocked()
    }

    /**
     * Merges a fresh server reminder list with any un-flushed offline changes
     * so background refreshes never clobber queued local edits or deletions.
     */
    fun saveServerReminders(serverItems: List<Reminder>): List<Reminder> = synchronized(lock) {
        val pendingDeletes = state.outbox
            .filter { it.kind == KIND_DELETE }
            .mapTo(HashSet()) { it.reminderId }
        val pendingModifiedIds = state.outbox
            .filter { it.kind == KIND_UPDATE || (it.kind == KIND_COMPLETE && it.occurrenceAt == null) }
            .mapTo(HashSet()) { it.reminderId }
        val cachedById = state.reminders.associateBy { it.id }

        val merged = mutableListOf<Reminder>()
        for (item in serverItems) {
            if (item.id in pendingDeletes) {
                // Recurring series with past occurrences stay in cache in their optimistic ended state
                cachedById[item.id]?.let { merged.add(it) }
                continue
            }
            if (item.id in pendingModifiedIds) {
                merged.add(cachedById[item.id] ?: item)
            } else {
                merged.add(item)
            }
        }

        // Keep local reminders not yet flushed to the server
        for (cached in state.reminders) {
            if (isLocalId(cached.id) && cached.id !in pendingDeletes && merged.none { it.id == cached.id }) {
                merged.add(cached)
            }
        }

        val sorted = merged.sortedBy { it.dueAt }
        state = state.copy(reminders = sorted)
        persistLocked()
        sorted
    }

    fun upsertCachedReminder(reminder: Reminder) = synchronized(lock) {
        state = state.copy(reminders = state.reminders.upsert(reminder))
        persistLocked()
    }

    fun removeCachedReminder(reminderId: String) = synchronized(lock) {
        state = state.copy(reminders = state.reminders.filterNot { it.id == reminderId })
        persistLocked()
    }

    fun enqueueCreate(optimistic: Reminder, request: CreateReminderRequest) = synchronized(lock) {
        val nextOutbox = state.outbox + PendingReminderMutation(
            kind = KIND_CREATE,
            reminderId = optimistic.id,
            create = request,
        )
        state = state.copy(
            reminders = state.reminders.upsert(optimistic),
            outbox = nextOutbox,
        )
        persistLocked()
    }

    fun enqueueUpdate(
        reminderId: String,
        request: UpdateReminderRequest,
        optimistic: Reminder,
    ) = synchronized(lock) {
        val outbox = state.outbox.toMutableList()
        if (isLocalId(reminderId)) {
            val createIndex = outbox.indexOfFirst { it.kind == KIND_CREATE && it.reminderId == reminderId }
            if (createIndex >= 0) {
                val existing = outbox[createIndex].create
                if (existing != null) {
                    val mergedCreate = CreateReminderRequest(
                        body = request.body ?: existing.body,
                        dueAt = request.dueAt ?: existing.dueAt,
                        timezone = request.timezone ?: existing.timezone,
                        rrule = if (request.rrule != null) request.rrule.ifEmpty { null } else existing.rrule,
                        recurrenceUntil = request.recurrenceUntil ?: existing.recurrenceUntil,
                        deviceIds = if (request.clearDeviceIds == true) null else (request.deviceIds ?: existing.deviceIds),
                    )
                    outbox[createIndex] = outbox[createIndex].copy(create = mergedCreate)
                    state = state.copy(
                        reminders = state.reminders.upsert(optimistic),
                        outbox = outbox,
                    )
                    persistLocked()
                    return
                }
            }
        }

        outbox.removeAll { it.kind == KIND_UPDATE && it.reminderId == reminderId }
        outbox.add(
            PendingReminderMutation(
                kind = KIND_UPDATE,
                reminderId = reminderId,
                update = request,
            ),
        )
        state = state.copy(
            reminders = state.reminders.upsert(optimistic),
            outbox = outbox,
        )
        persistLocked()
    }

    fun enqueueComplete(
        reminderId: String,
        completed: Boolean,
        occurrenceAt: String? = null,
        optimistic: Reminder? = null,
    ) = synchronized(lock) {
        val outbox = state.outbox.toMutableList()
        outbox.removeAll {
            it.kind == KIND_COMPLETE &&
                it.reminderId == reminderId &&
                it.occurrenceAt == occurrenceAt
        }
        outbox.add(
            PendingReminderMutation(
                kind = KIND_COMPLETE,
                reminderId = reminderId,
                completed = completed,
                occurrenceAt = occurrenceAt,
            ),
        )
        val nextReminders = if (optimistic != null) {
            state.reminders.upsert(optimistic)
        } else {
            state.reminders
        }
        state = state.copy(reminders = nextReminders, outbox = outbox)
        persistLocked()
    }

    fun enqueueDelete(
        reminderId: String,
        optimisticEnded: Reminder? = null,
        entireSeries: Boolean = false,
    ) = synchronized(lock) {
        val outbox = state.outbox.toMutableList()
        if (isLocalId(reminderId)) {
            outbox.removeAll { it.reminderId == reminderId }
            state = state.copy(
                reminders = state.reminders.filterNot { it.id == reminderId },
                outbox = outbox,
            )
            persistLocked()
            return
        }

        outbox.removeAll {
            it.reminderId == reminderId &&
                (it.kind == KIND_UPDATE || it.kind == KIND_COMPLETE || it.kind == KIND_DELETE)
        }
        outbox.add(
            PendingReminderMutation(
                kind = KIND_DELETE,
                reminderId = reminderId,
                entireSeries = entireSeries,
            ),
        )
        val nextReminders = if (optimisticEnded != null) {
            state.reminders.upsert(optimisticEnded)
        } else {
            state.reminders.filterNot { it.id == reminderId }
        }
        state = state.copy(reminders = nextReminders, outbox = outbox)
        persistLocked()
    }

    fun enqueueUpdateOccurrence(
        reminderId: String,
        request: UpdateReminderOccurrenceRequest,
    ) = synchronized(lock) {
        val targetKey = normalizeInstantKey(request.occursAt)
        val outbox = state.outbox.toMutableList()
        outbox.removeAll {
            it.reminderId == reminderId &&
                (
                    (it.kind == KIND_UPDATE_OCCURRENCE && it.updateOccurrence?.let { u -> normalizeInstantKey(u.occursAt) == targetKey } == true) ||
                        (it.kind == KIND_DELETE_OCCURRENCE && it.occurrenceAt?.let { o -> normalizeInstantKey(o) == targetKey } == true)
                    )
        }
        outbox.add(
            PendingReminderMutation(
                kind = KIND_UPDATE_OCCURRENCE,
                reminderId = reminderId,
                updateOccurrence = request,
            ),
        )
        state = state.copy(outbox = outbox)
        persistLocked()
    }

    fun enqueueDeleteOccurrence(reminderId: String, occursAt: String) = synchronized(lock) {
        val targetKey = normalizeInstantKey(occursAt)
        val outbox = state.outbox.toMutableList()
        outbox.removeAll {
            it.reminderId == reminderId &&
                (
                    (it.kind == KIND_DELETE_OCCURRENCE && it.occurrenceAt?.let { o -> normalizeInstantKey(o) == targetKey } == true) ||
                        (it.kind == KIND_UPDATE_OCCURRENCE && it.updateOccurrence?.let { u -> normalizeInstantKey(u.occursAt) == targetKey } == true)
                    )
        }
        outbox.add(
            PendingReminderMutation(
                kind = KIND_DELETE_OCCURRENCE,
                reminderId = reminderId,
                occurrenceAt = occursAt,
            ),
        )
        state = state.copy(outbox = outbox)
        persistLocked()
    }

    fun applyPendingOccurrenceOverrides(
        reminder: Reminder,
        occurrences: List<ReminderOccurrenceResponse>,
    ): List<ReminderOccurrenceResponse> = synchronized(lock) {
        val relevant = state.outbox.filter {
            it.reminderId == reminder.id &&
                (
                    it.kind == KIND_UPDATE_OCCURRENCE ||
                        it.kind == KIND_DELETE_OCCURRENCE ||
                        (it.kind == KIND_COMPLETE && it.occurrenceAt != null)
                    )
        }
        if (relevant.isEmpty()) return occurrences

        val byInstant = occurrences.associateBy { normalizeInstantKey(it.occursAt) }.toMutableMap()
        for (mutation in relevant) {
            when (mutation.kind) {
                KIND_DELETE_OCCURRENCE -> {
                    val occursAt = mutation.occurrenceAt ?: continue
                    val key = normalizeInstantKey(occursAt)
                    val current = byInstant[key] ?: ReminderOccurrenceResponse(
                        reminderId = reminder.id,
                        occursAt = occursAt,
                        effectiveBody = reminder.body,
                    )
                    byInstant[key] = current.copy(status = "skipped")
                }

                KIND_COMPLETE -> {
                    val occursAt = mutation.occurrenceAt ?: continue
                    val key = normalizeInstantKey(occursAt)
                    val done = mutation.completed ?: true
                    val current = byInstant[key] ?: ReminderOccurrenceResponse(
                        reminderId = reminder.id,
                        occursAt = occursAt,
                        effectiveBody = reminder.body,
                    )
                    byInstant[key] = current.copy(
                        status = if (done) "completed" else "pending",
                        completedAt = if (done) (current.completedAt ?: Instant.now().toString()) else null,
                    )
                }

                KIND_UPDATE_OCCURRENCE -> {
                    val req = mutation.updateOccurrence ?: continue
                    val key = normalizeInstantKey(req.occursAt)
                    val current = byInstant[key] ?: ReminderOccurrenceResponse(
                        reminderId = reminder.id,
                        occursAt = req.occursAt,
                        effectiveBody = reminder.body,
                    )
                    val nextCustom = when {
                        req.clearCustomBody == true -> null
                        req.customBody != null -> req.customBody
                        else -> current.customBody
                    }
                    val nextStatus = req.status ?: current.status
                    byInstant[key] = current.copy(
                        status = nextStatus,
                        completedAt = if (nextStatus == "completed") {
                            current.completedAt ?: Instant.now().toString()
                        } else if (req.status != null) {
                            null
                        } else {
                            current.completedAt
                        },
                        customBody = nextCustom,
                        effectiveBody = nextCustom ?: reminder.body,
                    )
                }
            }
        }
        byInstant.values.toList()
    }

    suspend fun flush(
        api: PcConnectApi,
        onLocalIdMapped: ((String, Reminder) -> Unit)? = null,
    ): Boolean = flush(ApiMutationExecutor(api), onLocalIdMapped)

    suspend fun flush(
        executor: MutationExecutor,
        onLocalIdMapped: ((String, Reminder) -> Unit)? = null,
    ): Boolean {
        var appliedAny = false

        while (true) {
            val next = synchronized(lock) { state.outbox.firstOrNull() } ?: break

            try {
                when (next.kind) {
                    KIND_CREATE -> {
                        val createReq = next.create
                        if (createReq == null) {
                            dropMutation(next.operationId)
                            continue
                        }
                        val created = executor.createReminder(createReq)
                        remapLocalReminder(next.operationId, next.reminderId, created)
                        onLocalIdMapped?.invoke(next.reminderId, created)
                        appliedAny = true
                    }

                    KIND_UPDATE -> {
                        val updateReq = next.update
                        if (updateReq == null || isLocalId(next.reminderId)) {
                            dropMutation(next.operationId)
                            continue
                        }
                        val updated = executor.updateReminder(next.reminderId, updateReq)
                        completeMutationWithReminder(next.operationId, updated)
                        appliedAny = true
                    }

                    KIND_COMPLETE -> {
                        if (isLocalId(next.reminderId)) {
                            dropMutation(next.operationId)
                            continue
                        }
                        val updated = executor.completeReminder(
                            next.reminderId,
                            next.completed ?: true,
                            next.occurrenceAt,
                        )
                        completeMutationWithReminder(next.operationId, updated)
                        appliedAny = true
                    }

                    KIND_DELETE -> {
                        if (isLocalId(next.reminderId)) {
                            dropMutation(next.operationId)
                            continue
                        }
                        executor.deleteReminder(next.reminderId, entireSeries = next.entireSeries)
                        dropMutation(next.operationId)
                        appliedAny = true
                    }

                    KIND_UPDATE_OCCURRENCE -> {
                        val req = next.updateOccurrence
                        if (req == null || isLocalId(next.reminderId)) {
                            dropMutation(next.operationId)
                            continue
                        }
                        executor.updateReminderOccurrence(next.reminderId, req)
                        dropMutation(next.operationId)
                        appliedAny = true
                    }

                    KIND_DELETE_OCCURRENCE -> {
                        val occursAt = next.occurrenceAt
                        if (occursAt == null || isLocalId(next.reminderId)) {
                            dropMutation(next.operationId)
                            continue
                        }
                        executor.deleteReminderOccurrence(next.reminderId, occursAt)
                        dropMutation(next.operationId)
                        appliedAny = true
                    }

                    else -> dropMutation(next.operationId)
                }
            } catch (error: Throwable) {
                if (isTransientOffline(error)) {
                    return appliedAny
                }
                if (error is ApiException && error.statusCode in PERMANENT_DROP_STATUSES) {
                    AppLog.w(TAG, "Dropping permanently rejected offline mutation ${next.kind} (${error.statusCode})")
                    dropMutation(next.operationId)
                    continue
                }
                AppLog.w(TAG, "Offline outbox paused on ${next.kind}: ${error.message}")
                return appliedAny
            }
        }

        return appliedAny
    }

    fun clear() = synchronized(lock) {
        state = OfflineState()
        storage.clear()
    }

    private fun dropMutation(operationId: String) = synchronized(lock) {
        state = state.copy(outbox = state.outbox.filterNot { it.operationId == operationId })
        persistLocked()
    }

    private fun completeMutationWithReminder(operationId: String, serverReminder: Reminder) = synchronized(lock) {
        state = state.copy(
            reminders = state.reminders.upsert(serverReminder),
            outbox = state.outbox.filterNot { it.operationId == operationId },
        )
        persistLocked()
    }

    private fun remapLocalReminder(operationId: String, localId: String, created: Reminder) = synchronized(lock) {
        val nextReminders = state.reminders
            .filterNot { it.id == localId || it.id == created.id }
            .plus(created)
            .sortedBy { it.dueAt }
        val nextOutbox = state.outbox
            .filterNot { it.operationId == operationId }
            .map { item ->
                if (item.reminderId == localId) item.copy(reminderId = created.id) else item
            }
        state = state.copy(reminders = nextReminders, outbox = nextOutbox)
        persistLocked()
    }

    private fun loadLocked(): OfflineState {
        val raw = runCatching { storage.read() }.getOrNull() ?: return OfflineState()
        return runCatching { json.decodeFromString<OfflineState>(raw) }.getOrDefault(OfflineState())
    }

    private fun persistLocked() {
        runCatching {
            storage.write(json.encodeToString(state))
        }.onFailure {
            AppLog.w(TAG, "Could not persist encrypted offline state: ${it.message}")
        }
    }

    private fun List<Reminder>.upsert(incoming: Reminder): List<Reminder> =
        (filterNot { it.id == incoming.id } + incoming).sortedBy { it.dueAt }

    private fun normalizeInstantKey(value: String): String =
        (
            runCatching { Instant.parse(value) }.getOrNull()
                ?: runCatching { OffsetDateTime.parse(value).toInstant() }.getOrNull()
            )?.epochSecond?.toString()
            ?: value

    private class AndroidKeystoreFileStorage(context: Context) : Storage {
        private val file = File(context.filesDir, FILE_NAME)

        override fun read(): String? {
            if (!file.exists()) return null
            return runCatching {
                val encoded = file.readText(Charsets.UTF_8)
                decrypt(encoded)
            }.getOrNull()
        }

        override fun write(payload: String) {
            val encrypted = encrypt(payload)
            val tmp = File(file.parentFile, "$FILE_NAME.tmp")
            tmp.writeText(encrypted, Charsets.UTF_8)
            if (!tmp.renameTo(file)) {
                file.writeText(encrypted, Charsets.UTF_8)
                tmp.delete()
            }
        }

        override fun clear() {
            runCatching { if (file.exists()) file.delete() }
        }

        private fun secretKey(): SecretKey {
            val keyStore = KeyStore.getInstance(ANDROID_KEYSTORE).apply { load(null) }
            (keyStore.getEntry(KEY_ALIAS, null) as? KeyStore.SecretKeyEntry)?.let { return it.secretKey }

            val generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, ANDROID_KEYSTORE)
            generator.init(
                KeyGenParameterSpec.Builder(
                    KEY_ALIAS,
                    KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT,
                )
                    .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                    .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                    .setRandomizedEncryptionRequired(true)
                    .build(),
            )
            return generator.generateKey()
        }

        private fun encrypt(value: String): String {
            val cipher = Cipher.getInstance(TRANSFORMATION)
            cipher.init(Cipher.ENCRYPT_MODE, secretKey())

            val ciphertext = cipher.doFinal(value.toByteArray(Charsets.UTF_8))
            val iv = cipher.iv

            val payload = ByteArray(1 + iv.size + ciphertext.size)
            payload[0] = iv.size.toByte()
            iv.copyInto(payload, 1)
            ciphertext.copyInto(payload, 1 + iv.size)

            return Base64.encodeToString(payload, Base64.NO_WRAP)
        }

        private fun decrypt(stored: String): String? {
            if (stored.isBlank()) return null
            return runCatching {
                val payload = Base64.decode(stored, Base64.NO_WRAP)
                val ivLength = payload[0].toInt()
                val iv = payload.copyOfRange(1, 1 + ivLength)
                val ciphertext = payload.copyOfRange(1 + ivLength, payload.size)

                val cipher = Cipher.getInstance(TRANSFORMATION)
                cipher.init(Cipher.DECRYPT_MODE, secretKey(), GCMParameterSpec(TAG_BITS, iv))
                String(cipher.doFinal(ciphertext), Charsets.UTF_8)
            }.getOrNull()
        }
    }

    companion object {
        private const val TAG = "PCConnect.Offline"
        private const val FILE_NAME = "reminders_offline.enc"
        private const val ANDROID_KEYSTORE = "AndroidKeyStore"
        private const val KEY_ALIAS = "pcconnect.offline.v2"
        private const val TRANSFORMATION = "AES/GCM/NoPadding"
        private const val TAG_BITS = 128

        const val LOCAL_ID_PREFIX = "local-"
        const val KIND_CREATE = "create"
        const val KIND_UPDATE = "update"
        const val KIND_COMPLETE = "complete"
        const val KIND_DELETE = "delete"
        const val KIND_UPDATE_OCCURRENCE = "update_occurrence"
        const val KIND_DELETE_OCCURRENCE = "delete_occurrence"

        private val PERMANENT_DROP_STATUSES = setOf(400, 404, 405, 409, 422)

        fun createLocalId(): String = "$LOCAL_ID_PREFIX${UUID.randomUUID().toString().replace("-", "")}"

        fun isLocalId(id: String?): Boolean =
            !id.isNullOrEmpty() && id.startsWith(LOCAL_ID_PREFIX, ignoreCase = true)

        fun isTransientOffline(error: Throwable): Boolean = when (error) {
            is IOException -> true
            is ApiException ->
                error.statusCode == 0 ||
                    error.code == "network.unavailable" ||
                    error.statusCode == 408 ||
                    error.statusCode >= 500
            else -> false
        }
    }
}
