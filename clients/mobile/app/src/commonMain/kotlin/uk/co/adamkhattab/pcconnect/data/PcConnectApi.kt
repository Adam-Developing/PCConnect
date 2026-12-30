package uk.co.adamkhattab.pcconnect.data

import io.ktor.client.HttpClient
import io.ktor.client.request.header
import io.ktor.client.request.request
import io.ktor.client.request.setBody
import io.ktor.client.statement.bodyAsText
import io.ktor.http.ContentType
import io.ktor.http.HttpMethod
import io.ktor.http.contentType
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.serialization.encodeToString
import kotlinx.serialization.json.Json
import uk.co.adamkhattab.pcconnect.TimeSupport
import uk.co.adamkhattab.pcconnect.createPlatformHttpClient
import kotlin.concurrent.Volatile

/** A failed call, carrying the stable error code the UI switches on (04 §3.1). */
class ApiException(
    val statusCode: Int,
    val code: String,
    override val message: String,
    val retryAfterSeconds: Int? = null,
) : Exception(message) {
    val isStepUpRequired: Boolean get() = code == ErrorCodes.STEP_UP_REQUIRED
    val isUnauthorised: Boolean get() = statusCode == 401
}

/**
 * The shared v2 API client backed by Ktor (`OkHttp` on Android, `Darwin` on iOS).
 */
class PcConnectApi(
    private val tokens: TokenStore,
    defaultBaseUrl: String,
    private val clientVersion: String,
    internal val http: HttpClient = createPlatformHttpClient(),
) {
    @PublishedApi
    internal val jsonFormat: Json = Json {
        ignoreUnknownKeys = true
        encodeDefaults = false
        explicitNulls = false
    }

    private val refreshLock = Mutex()

    @Volatile
    private var accessToken: String? = null

    @Volatile
    private var accessTokenExpiresAt: Long = 0

    var baseUrl: String = run {
        val stored = tokens.baseUrl
        if (stored == "http://127.0.0.1:5080" && defaultBaseUrl != "http://127.0.0.1:5080") {
            tokens.baseUrl = null
            defaultBaseUrl
        } else {
            stored ?: defaultBaseUrl
        }
    }
        set(value) {
            field = value.trimEnd('/')
            tokens.baseUrl = field
        }

    val isSignedIn: Boolean get() = tokens.readRefreshToken() != null

    // ── auth ─────────────────────────────────────────────────────────────────

    suspend fun discovery(): Discovery = get("/v2/meta/discovery", authenticated = false)

    suspend fun register(request: RegisterRequest): TokenPair =
        post<RegisterRequest, TokenPair>("/v2/auth/register", request, authenticated = false).also(::adopt)

    suspend fun login(email: String, password: String): TokenPair =
        post<LoginRequest, TokenPair>(
            "/v2/auth/login",
            LoginRequest(email = email, password = password, clientKind = "mobile", clientVersion = clientVersion),
            authenticated = false,
        ).also(::adopt)

    suspend fun signOut() {
        tokens.readRefreshToken()?.let { refresh ->
            runCatching { post<LogoutRequest, Unit>("/v2/auth/logout", LogoutRequest(refresh), authenticated = false) }
        }

        accessToken = null
        accessTokenExpiresAt = 0
        tokens.clear()
    }

    private fun adopt(pair: TokenPair) {
        accessToken = pair.accessToken
        accessTokenExpiresAt = TimeSupport.currentTimeMillis() + (pair.expiresInSeconds * 1000L)
        tokens.writeRefreshToken(pair.refreshToken)
    }

    suspend fun accessToken(): String? {
        accessToken?.let { if (accessTokenExpiresAt > TimeSupport.currentTimeMillis() + 30_000) return it }

        return refreshLock.withLock {
            accessToken?.let { if (accessTokenExpiresAt > TimeSupport.currentTimeMillis() + 30_000) return it }

            val refresh = tokens.readRefreshToken() ?: return null

            try {
                post<RefreshRequest, TokenPair>("/v2/auth/refresh", RefreshRequest(refresh), authenticated = false)
                    .also(::adopt)
                    .accessToken
            } catch (expired: ApiException) {
                if (expired.isUnauthorised) {
                    tokens.clear()
                    accessToken = null
                }
                null
            }
        }
    }

    // ── step-up (ADR-0011) ───────────────────────────────────────────────────

    suspend fun beginStepUp(): StepUpChallenge = post("/v2/auth/step-up/start", Unit)

    suspend fun verifyStepUp(challengeId: String, password: String): StepUpToken =
        post(
            "/v2/auth/step-up/verify",
            StepUpVerifyRequest(challengeId, StepUpMethods.PASSWORD_METHOD, password = password),
        )

    suspend fun verifyStepUpWithBiometric(challengeId: String): StepUpToken =
        post(
            "/v2/auth/step-up/verify",
            StepUpVerifyRequest(challengeId, StepUpMethods.BIOMETRIC_METHOD),
        )

    // ── devices, commands, reminders ─────────────────────────────────────────

    suspend fun devices(): List<Device> = get<Page<Device>>("/v2/devices").items

    suspend fun renameDevice(deviceId: String, displayName: String): Device =
        patch("/v2/devices/$deviceId", UpdateDeviceRequest(displayName = displayName))

    suspend fun updateDevice(deviceId: String, request: UpdateDeviceRequest): Device =
        patch("/v2/devices/$deviceId", request)

    suspend fun revokeDevice(deviceId: String) = delete("/v2/devices/$deviceId")

    suspend fun issueCommand(deviceId: String, type: String, stepUpToken: String? = null): Command =
        post(
            "/v2/commands",
            IssueCommandRequest(
                id = TimeSupport.randomUuidString(),
                deviceId = deviceId,
                type = type,
                stepUpToken = stepUpToken,
            ),
        )

    suspend fun commands(limit: Int = 25): List<Command> =
        get<Page<Command>>("/v2/commands?limit=$limit").items

    suspend fun command(commandId: String): Command = get("/v2/commands/$commandId")

    suspend fun reminders(limit: Int = 200): List<Reminder> {
        val pageSize = limit.coerceIn(1, 200)
        val maxPages = 10
        val results = mutableListOf<Reminder>()
        val seenIds = HashSet<String>()
        var cursor: String? = null

        for (pageIndex in 0 until maxPages) {
            val path = if (cursor.isNullOrBlank()) {
                "/v2/reminders?limit=$pageSize"
            } else {
                "/v2/reminders?limit=$pageSize&cursor=${TimeSupport.encodeUrlQueryComponent(cursor)}"
            }

            val page = get<Page<Reminder>>(path)
            if (page.items.isEmpty()) break

            for (item in page.items) {
                if (seenIds.add(item.id)) {
                    results.add(item)
                }
            }

            val next = page.nextCursor
            if (next.isNullOrBlank()) break
            cursor = next
        }

        return results
    }

    suspend fun reminder(reminderId: String): Reminder = get("/v2/reminders/$reminderId")

    suspend fun createReminder(request: CreateReminderRequest): Reminder = post("/v2/reminders", request)

    suspend fun updateReminder(reminderId: String, request: UpdateReminderRequest): Reminder =
        patch("/v2/reminders/$reminderId", request)

    suspend fun completeReminder(reminderId: String, completed: Boolean = true): Reminder =
        post("/v2/reminders/$reminderId/complete", CompleteReminderRequest(completed))

    suspend fun completeOccurrence(reminderId: String, occurrenceAt: String, completed: Boolean = true): Reminder =
        post(
            "/v2/reminders/$reminderId/complete",
            CompleteReminderRequest(completed = completed, occurrenceAt = occurrenceAt),
        )

    suspend fun getReminderOccurrences(
        reminderId: String,
        from: String? = null,
        to: String? = null,
        limit: Int = 50,
    ): List<ReminderOccurrenceResponse> {
        val query = mutableListOf("limit=$limit")
        if (from != null) query.add("from=${TimeSupport.encodeUrlQueryComponent(from)}")
        if (to != null) query.add("to=${TimeSupport.encodeUrlQueryComponent(to)}")
        val qs = query.joinToString("&")
        return get("/v2/reminders/$reminderId/occurrences?$qs")
    }

    suspend fun updateReminderOccurrence(
        reminderId: String,
        request: UpdateReminderOccurrenceRequest,
    ): ReminderOccurrenceResponse = post("/v2/reminders/$reminderId/occurrences", request)

    suspend fun deleteReminderOccurrence(
        reminderId: String,
        occursAt: String,
    ) {
        val encoded = TimeSupport.encodeUrlQueryComponent(occursAt)
        delete("/v2/reminders/$reminderId/occurrences?occursAt=$encoded")
    }

    // ── integrations (Google Calendar) ───────────────────────────────────────

    suspend fun googleCalendarStatus(): GoogleCalendarStatus =
        get("/v2/integrations/google-calendar")

    suspend fun connectGoogleCalendar(clientKind: String = "mobile"): GoogleCalendarConnectResponse =
        post("/v2/integrations/google-calendar/connect", GoogleCalendarConnectRequest(clientKind))

    suspend fun updateGoogleCalendar(request: UpdateGoogleCalendarRequest): GoogleCalendarStatus =
        patch("/v2/integrations/google-calendar", request)

    suspend fun syncGoogleCalendar(): GoogleCalendarSyncResponse =
        post("/v2/integrations/google-calendar/sync", Unit)

    suspend fun disconnectGoogleCalendar(keepImportedReminders: Boolean = false) {
        val path = if (keepImportedReminders) {
            "/v2/integrations/google-calendar?keepImportedReminders=true"
        } else {
            "/v2/integrations/google-calendar"
        }
        delete(path)
    }

    suspend fun deleteReminder(reminderId: String, entireSeries: Boolean = false) {
        val path = if (entireSeries) {
            "/v2/reminders/$reminderId?entireSeries=true"
        } else {
            "/v2/reminders/$reminderId"
        }
        delete(path)

        if (entireSeries) {
            val stillExists = runCatching { reminder(reminderId) }.getOrNull()
            if (stillExists != null && stillExists.id == reminderId) {
                delete(path)
            }
        }
    }

    suspend fun restoreReminder(reminderId: String): Reminder = post("/v2/reminders/$reminderId/restore", Unit)

    suspend fun profile(): Profile = get("/v2/account/profile")

    suspend fun changePassword(currentPassword: String, newPassword: String) {
        post<ChangePasswordRequest, Unit>(
            "/v2/auth/password/change",
            ChangePasswordRequest(currentPassword, newPassword),
        )
    }

    suspend fun forgotPassword(email: String) {
        post<ForgotPasswordRequest, Unit>(
            "/v2/auth/password/forgot",
            ForgotPasswordRequest(email),
            authenticated = false,
        )
    }

    // ── transport ────────────────────────────────────────────────────────────

    private suspend inline fun <reified T> get(path: String, authenticated: Boolean = true): T =
        send(path, "GET", null, authenticated)

    private suspend inline fun <reified TRequest, reified TResponse> post(
        path: String,
        body: TRequest,
        authenticated: Boolean = true,
    ): TResponse = send(path, "POST", encode(body), authenticated)

    private suspend inline fun <reified TRequest, reified TResponse> patch(
        path: String,
        body: TRequest,
    ): TResponse = send(path, "PATCH", encode(body), true)

    private suspend fun delete(path: String) {
        send<Unit>(path, "DELETE", null, true)
    }

    @PublishedApi
    internal inline fun <reified T> encode(value: T): String =
        if (value is Unit) "{}" else jsonFormat.encodeToString(value)

    @PublishedApi
    internal suspend inline fun <reified T> send(
        path: String,
        method: String,
        body: String?,
        authenticated: Boolean,
    ): T {
        var response = execute(path, method, body, authenticated)

        if (response.first == 401 && authenticated && isTokenProblem(response.second)) {
            invalidateAccessToken()
            if (accessToken() != null) {
                response = execute(path, method, body, authenticated)
            }
        }

        val (status, payload) = response

        if (status !in 200..299) {
            val envelope = runCatching { jsonFormat.decodeFromString<ErrorEnvelope>(payload) }.getOrNull()
            throw ApiException(
                status,
                envelope?.error?.code ?: "http.$status",
                envelope?.error?.message ?: "The request failed.",
            )
        }

        return if (T::class == Unit::class) {
            @Suppress("UNCHECKED_CAST")
            Unit as T
        } else {
            jsonFormat.decodeFromString(payload)
        }
    }

    @PublishedApi
    internal fun isTokenProblem(payload: String): Boolean {
        val code = runCatching { jsonFormat.decodeFromString<ErrorEnvelope>(payload).error.code }.getOrNull()
            ?: return true

        return code == ErrorCodes.TOKEN_INVALID || code == ErrorCodes.TOKEN_EXPIRED
    }

    @PublishedApi
    internal fun invalidateAccessToken() {
        accessTokenExpiresAt = 0
    }

    @PublishedApi
    internal suspend fun execute(
        path: String,
        method: String,
        body: String?,
        authenticated: Boolean,
    ): Pair<Int, String> {
        val token = if (authenticated) accessToken() else null
        val startedAt = TimeSupport.currentTimeMillis()
        val httpMethod = HttpMethod.parse(method)

        return try {
            val response = http.request(baseUrl + path) {
                this.method = httpMethod
                header("X-Request-Id", TimeSupport.randomUuidString().replace("-", ""))
                if (token != null) {
                    header("Authorization", "Bearer $token")
                }
                if (method != "GET" && method != "DELETE") {
                    contentType(ContentType.Application.Json)
                    setBody(body ?: "{}")
                }
            }
            val status = response.status.value
            val payload = response.bodyAsText()
            val elapsed = TimeSupport.currentTimeMillis() - startedAt
            val line = "$method $path -> $status in ${elapsed}ms"
            if (status in 200..299) AppLog.d(TAG, line) else AppLog.w(TAG, line)
            status to payload
        } catch (cancel: CancellationException) {
            throw cancel
        } catch (offline: Throwable) {
            AppLog.e(TAG, "$method $path failed after ${TimeSupport.currentTimeMillis() - startedAt}ms", offline)
            throw ApiException(0, "network.unavailable", "Could not reach PCConnect: ${offline.message}")
        }
    }

    companion object {
        @PublishedApi
        internal const val TAG = "PCConnect.Api"

        const val DEFAULT_MOBILE_DOWNLOAD_URL =
            "https://play.google.com/store/apps/details?id=com.adamkhattab.pcconnect"

        fun isBelowMinimum(discovery: Discovery, current: String): Boolean {
            val minimum = lookupCaseInsensitive(discovery.minimumSupportedClient, "mobile") ?: return false
            val comparison = compareVersionsOrNull(current, minimum) ?: return false
            return comparison < 0
        }

        fun isUpdateAvailable(discovery: Discovery, current: String): Boolean {
            val recommended = lookupCaseInsensitive(discovery.recommendedClient, "mobile") ?: return false
            val comparison = compareVersionsOrNull(current, recommended) ?: return false
            return comparison < 0
        }

        fun recommendedVersion(discovery: Discovery): String? =
            lookupCaseInsensitive(discovery.recommendedClient, "mobile")
                ?.trim()
                ?.takeIf { it.isNotEmpty() }

        fun resolveDownloadUrl(
            discovery: Discovery?,
            fallbackUrl: String = DEFAULT_MOBILE_DOWNLOAD_URL,
        ): String {
            val candidate = discovery?.clientDownloadUrls
                ?.let { lookupCaseInsensitive(it, "mobile") }
                ?.trim()
            if (isSafeHttpsUrl(candidate)) return candidate!!
            return if (isSafeHttpsUrl(fallbackUrl)) fallbackUrl.trim() else DEFAULT_MOBILE_DOWNLOAD_URL
        }

        fun isSafeHttpsUrl(url: String?): Boolean {
            val value = url?.trim().orEmpty()
            return value.startsWith("https://", ignoreCase = true) && value.length > "https://".length
        }

        fun compareVersions(left: String, right: String): Int =
            compareVersionsOrNull(left, right) ?: 0

        private fun compareVersionsOrNull(left: String, right: String): Int? {
            val a = normalizeVersion(left) ?: return null
            val b = normalizeVersion(right) ?: return null

            for (index in 0 until maxOf(a.size, b.size)) {
                val comparison = (a.getOrElse(index) { 0 }).compareTo(b.getOrElse(index) { 0 })
                if (comparison != 0) return comparison
            }

            return 0
        }

        private fun normalizeVersion(raw: String): List<Int>? {
            val trimmed = raw.trim().removePrefix("v").removePrefix("V")
            val core = trimmed.substringBefore('-').substringBefore('+').trim()
            if (core.isEmpty()) return null
            val segments = core.split('.')
            val parsed = ArrayList<Int>(segments.size)
            for (segment in segments) {
                val value = segment.toIntOrNull() ?: return null
                if (value < 0) return null
                parsed.add(value)
            }
            return parsed
        }

        fun lookupCaseInsensitive(map: Map<String, String>, key: String): String? =
            map[key] ?: map.entries.firstOrNull { it.key.equals(key, ignoreCase = true) }?.value

        /**
         * Parses Apple's iTunes Lookup JSON (`https://itunes.apple.com/lookup?bundleId=...`).
         * Returns `isUpdateAvailable = false` while the app is not yet released on the App Store
         * (`resultCount == 0`).
         */
        fun parseItunesLookupResponse(
            payload: String,
            currentVersion: String,
            fallbackStoreUrl: String = "https://apps.apple.com",
        ): uk.co.adamkhattab.pcconnect.StoreUpdateInfo {
            val notAvailable = uk.co.adamkhattab.pcconnect.StoreUpdateInfo(
                isUpdateAvailable = false,
                storeName = "App Store",
                storeUrl = fallbackStoreUrl,
            )

            return runCatching {
                val root = kotlinx.serialization.json.Json.parseToJsonElement(payload) as? kotlinx.serialization.json.JsonObject
                    ?: return@runCatching notAvailable
                val count = (root["resultCount"] as? kotlinx.serialization.json.JsonPrimitive)?.content?.toIntOrNull() ?: 0
                if (count <= 0) return@runCatching notAvailable
                val results = root["results"] as? kotlinx.serialization.json.JsonArray ?: return@runCatching notAvailable
                val first = results.firstOrNull() as? kotlinx.serialization.json.JsonObject ?: return@runCatching notAvailable
                val storeVersion = (first["version"] as? kotlinx.serialization.json.JsonPrimitive)
                    ?.content?.trim()?.takeIf { it.isNotEmpty() } ?: return@runCatching notAvailable
                val trackViewUrl = (first["trackViewUrl"] as? kotlinx.serialization.json.JsonPrimitive)
                    ?.content?.trim()?.takeIf { isSafeHttpsUrl(it) } ?: fallbackStoreUrl

                val cmp = compareVersionsOrNull(currentVersion, storeVersion) ?: 0
                uk.co.adamkhattab.pcconnect.StoreUpdateInfo(
                    isUpdateAvailable = cmp < 0,
                    availableVersion = storeVersion,
                    storeName = "App Store",
                    storeUrl = trackViewUrl,
                )
            }.getOrDefault(notAvailable)
        }
    }
}
