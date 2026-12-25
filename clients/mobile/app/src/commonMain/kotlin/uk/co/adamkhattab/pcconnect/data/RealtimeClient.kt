package uk.co.adamkhattab.pcconnect.data

import io.ktor.client.plugins.websocket.DefaultClientWebSocketSession
import io.ktor.client.plugins.websocket.webSocketSession
import io.ktor.client.request.header
import io.ktor.client.request.post
import io.ktor.client.statement.bodyAsText
import io.ktor.websocket.Frame
import io.ktor.websocket.close
import io.ktor.websocket.readText
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asSharedFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.intOrNull
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import uk.co.adamkhattab.pcconnect.TimeSupport
import kotlin.math.min
import kotlin.random.Random

/**
 * When to poll and how long to wait, while the realtime connection is unhealthy.
 */
class FallbackPollingPolicy(
    private val base: Long = 5_000,
    private val max: Long = 30_000,
) {
    var current: Long = base
        private set

    fun nextInterval(): Long {
        current = min(current * 2, max)
        return jitter(current)
    }

    fun reset(): Long {
        current = base
        return jitter(base)
    }

    companion object {
        fun shouldPoll(socketHealthy: Boolean): Boolean = !socketHealthy

        fun jitter(interval: Long, fraction: Double = Random.nextDouble(-1.0, 1.0)): Long =
            maxOf(1L, (interval * (1 + (0.2 * fraction.coerceIn(-1.0, 1.0)))).toLong())
    }
}

sealed interface SignalRFrame {
    data object HandshakeAck : SignalRFrame
    data class Invocation(val target: String, val arguments: List<JsonElement>) : SignalRFrame
    data object Ping : SignalRFrame
    data class Close(val error: String? = null) : SignalRFrame
    data class Other(val type: Int) : SignalRFrame
}

/**
 * Lightweight ASP.NET Core SignalR JSON Hub Protocol codec running purely in
 * Kotlin Multiplatform (`commonMain`).
 */
object SignalRJsonProtocol {
    const val RECORD_SEPARATOR: Char = '\u001e'
    const val HANDSHAKE_PAYLOAD: String = """{"protocol":"json","version":1}""" + "\u001e"
    const val PING_PAYLOAD: String = """{"type":6}""" + "\u001e"

    private val parserJson = Json { ignoreUnknownKeys = true }

    fun parseFrames(rawText: String): List<SignalRFrame> {
        if (rawText.isEmpty()) return emptyList()
        val frames = mutableListOf<SignalRFrame>()

        for (chunk in rawText.split(RECORD_SEPARATOR)) {
            val trimmed = chunk.trim()
            if (trimmed.isEmpty()) continue

            val obj = runCatching { parserJson.parseToJsonElement(trimmed).jsonObject }.getOrNull() ?: continue
            val type = obj["type"]?.jsonPrimitive?.intOrNull

            if (type == null) {
                val err = obj["error"]?.jsonPrimitive?.content?.takeIf { it.isNotBlank() }
                if (err != null) {
                    frames.add(SignalRFrame.Close(err))
                } else {
                    frames.add(SignalRFrame.HandshakeAck)
                }
                continue
            }

            when (type) {
                1 -> {
                    val target = obj["target"]?.jsonPrimitive?.content ?: continue
                    val args = obj["arguments"]?.jsonArray?.toList() ?: emptyList()
                    frames.add(SignalRFrame.Invocation(target, args))
                }
                6 -> frames.add(SignalRFrame.Ping)
                7 -> frames.add(SignalRFrame.Close(obj["error"]?.jsonPrimitive?.content))
                else -> frames.add(SignalRFrame.Other(type))
            }
        }

        return frames
    }
}

@Serializable
private data class NegotiateResponse(
    val connectionToken: String? = null,
    val connectionId: String? = null,
    val url: String? = null,
    val accessToken: String? = null,
)

/**
 * Multiplatform SignalR realtime client over Ktor WebSockets.
 */
class RealtimeClient(
    private val api: PcConnectApi,
    private val scope: CoroutineScope,
) {
    private val json = Json { ignoreUnknownKeys = true }
    private val policy = FallbackPollingPolicy()

    private var socketSession: DefaultClientWebSocketSession? = null
    private var receiveJob: Job? = null
    private var pingJob: Job? = null
    private var fallbackJob: Job? = null
    private var candidateUrls: List<String> = emptyList()

    private val _connected = MutableStateFlow(false)
    val connected: StateFlow<Boolean> = _connected.asStateFlow()

    private val _commandStatus = MutableSharedFlow<CommandStatusEvent>(extraBufferCapacity = 32)
    val commandStatus: SharedFlow<CommandStatusEvent> = _commandStatus.asSharedFlow()

    private val _presence = MutableSharedFlow<DevicePresenceEvent>(extraBufferCapacity = 32)
    val presence: SharedFlow<DevicePresenceEvent> = _presence.asSharedFlow()

    private val _reminderDue = MutableSharedFlow<ReminderDueEvent>(extraBufferCapacity = 16)
    val reminderDue: SharedFlow<ReminderDueEvent> = _reminderDue.asSharedFlow()

    private val _reminderChanged = MutableSharedFlow<ReminderChangedEvent>(extraBufferCapacity = 16)
    val reminderChanged: SharedFlow<ReminderChangedEvent> = _reminderChanged.asSharedFlow()

    var serverClockOffsetMillis: Long = 0
        private set

    suspend fun start() {
        val discovery = runCatching { api.discovery() }.getOrNull()

        val candidates = listOfNotNull(
            discovery?.realtimeUrl,
            toWebSocketBaseUrl(api.baseUrl) + "/rt",
        ).distinct()
        candidateUrls = candidates

        discovery?.let {
            serverClockOffsetMillis = TimeSupport.parseInstantOrNull(it.serverTime)
                ?.let { server -> server.toEpochMilliseconds() - TimeSupport.currentTimeMillis() }
                ?: 0L
        }

        for (url in candidates) {
            if (tryConnect(url)) return
        }

        AppLog.w(TAG, "Could not connect to any realtime URL; falling back to polling")
    }

    private suspend fun tryConnect(rawUrl: String): Boolean {
        tearDownSocket()

        val accessToken = api.accessToken()
        if (accessToken.isNullOrEmpty()) return false

        val wsUrl = negotiateWebSocketUrl(rawUrl, accessToken)

        return try {
            val session = api.http.webSocketSession(wsUrl)
            session.send(Frame.Text(SignalRJsonProtocol.HANDSHAKE_PAYLOAD))

            val firstFrame = session.incoming.receive()
            val handshakeText = (firstFrame as? Frame.Text)?.readText().orEmpty()
            val frames = SignalRJsonProtocol.parseFrames(handshakeText)

            if (frames.any { it is SignalRFrame.Close } || frames.none { it is SignalRFrame.HandshakeAck }) {
                AppLog.w(TAG, "Realtime handshake rejected for $rawUrl")
                runCatching { session.close() }
                return false
            }

            socketSession = session
            _connected.value = true
            policy.reset()
            AppLog.i(TAG, "Realtime connected to $rawUrl")

            frames.forEach { frame ->
                if (frame !is SignalRFrame.HandshakeAck) handleFrame(frame)
            }

            receiveJob = scope.launch {
                try {
                    for (incoming in session.incoming) {
                        if (incoming is Frame.Text) {
                            SignalRJsonProtocol.parseFrames(incoming.readText()).forEach(::handleFrame)
                        }
                    }
                } catch (cancel: CancellationException) {
                    throw cancel
                } catch (error: Throwable) {
                    AppLog.w(TAG, "Realtime connection closed", error)
                } finally {
                    if (socketSession === session) {
                        _connected.value = false
                        socketSession = null
                        pingJob?.cancel()
                        pingJob = null
                    }
                }
            }

            pingJob = scope.launch {
                while (isActive) {
                    delay(15_000L)
                    runCatching { session.send(Frame.Text(SignalRJsonProtocol.PING_PAYLOAD)) }
                        .onFailure {
                            if (socketSession === session) {
                                _connected.value = false
                                socketSession = null
                            }
                            return@launch
                        }
                }
            }

            true
        } catch (cancel: CancellationException) {
            throw cancel
        } catch (error: Throwable) {
            AppLog.w(TAG, "Realtime connect to $rawUrl failed", error)
            tearDownSocket()
            false
        }
    }

    private suspend fun negotiateWebSocketUrl(rawUrl: String, accessToken: String): String {
        val httpBase = toHttpBaseUrl(rawUrl).trimEnd('/')
        val negotiateUrl = "$httpBase/negotiate?negotiateVersion=1"

        val negotiated = runCatching {
            val response = api.http.post(negotiateUrl) {
                header("Authorization", "Bearer $accessToken")
            }
            if (response.status.value in 200..299) {
                json.decodeFromString<NegotiateResponse>(response.bodyAsText())
            } else {
                null
            }
        }.getOrNull()

        val effectiveBase = toWebSocketBaseUrl(negotiated?.url ?: rawUrl)
        val effectiveToken = negotiated?.accessToken ?: accessToken
        val connId = negotiated?.connectionToken ?: negotiated?.connectionId

        val separator = if ('?' in effectiveBase) '&' else '?'
        val query = buildList {
            if (!connId.isNullOrBlank()) {
                add("id=${TimeSupport.encodeUrlQueryComponent(connId)}")
            }
            add("access_token=${TimeSupport.encodeUrlQueryComponent(effectiveToken)}")
        }.joinToString("&")
        return "$effectiveBase$separator$query"
    }

    private fun handleFrame(frame: SignalRFrame) {
        when (frame) {
            is SignalRFrame.Invocation -> {
                if (frame.target == "auth.expired") {
                    AppLog.w(TAG, "Realtime auth expired")
                    scope.launch { tearDownSocket() }
                    return
                }
                val payload = frame.arguments.firstOrNull() ?: return
                val raw = payload.toString()
                when (frame.target) {
                    "command.status" -> runCatching {
                        json.decodeFromString<RealtimeEnvelope<CommandStatusEvent>>(raw).data
                    }.onSuccess { _commandStatus.tryEmit(it) }
                        .onFailure { AppLog.w(TAG, "Could not decode command.status payload", it) }

                    "device.presence" -> runCatching {
                        json.decodeFromString<RealtimeEnvelope<DevicePresenceEvent>>(raw).data
                    }.onSuccess { _presence.tryEmit(it) }
                        .onFailure { AppLog.w(TAG, "Could not decode device.presence payload", it) }

                    "reminder.due" -> runCatching {
                        json.decodeFromString<RealtimeEnvelope<ReminderDueEvent>>(raw).data
                    }.onSuccess { _reminderDue.tryEmit(it) }
                        .onFailure { AppLog.w(TAG, "Could not decode reminder.due payload", it) }

                    "reminder.changed" -> runCatching {
                        json.decodeFromString<RealtimeEnvelope<ReminderChangedEvent>>(raw).data
                    }.onSuccess { _reminderChanged.tryEmit(it) }
                        .onFailure { AppLog.w(TAG, "Could not decode reminder.changed payload", it) }
                }
            }

            is SignalRFrame.Close -> {
                if (!frame.error.isNullOrBlank()) {
                    AppLog.w(TAG, "Realtime closed by server: ${frame.error}")
                }
                scope.launch { tearDownSocket() }
            }

            SignalRFrame.Ping, SignalRFrame.HandshakeAck, is SignalRFrame.Other -> Unit
        }
    }

    fun startFallbackLoop(onPoll: suspend () -> Unit) {
        fallbackJob?.cancel()
        fallbackJob = scope.launch {
            while (isActive) {
                val wait = if (FallbackPollingPolicy.shouldPoll(_connected.value)) {
                    runCatching { onPoll() }

                    if (!_connected.value) {
                        val urls = candidateUrls.ifEmpty { listOf(toWebSocketBaseUrl(api.baseUrl) + "/rt") }
                        for (url in urls) {
                            if (tryConnect(url)) break
                        }
                        if (_connected.value) {
                            AppLog.i(TAG, "Realtime reconnected")
                            runCatching { onPoll() }
                        }
                    }

                    if (_connected.value) policy.reset() else policy.nextInterval()
                } else {
                    policy.reset()
                }

                delay(wait)
            }
        }
    }

    suspend fun stop() {
        fallbackJob?.cancel()
        fallbackJob = null
        tearDownSocket()
    }

    private suspend fun tearDownSocket() {
        receiveJob?.cancel()
        receiveJob = null
        pingJob?.cancel()
        pingJob = null
        val old = socketSession
        socketSession = null
        _connected.value = false
        if (old != null) {
            runCatching { old.close() }
        }
    }

    private fun toWebSocketBaseUrl(raw: String): String {
        val trimmed = raw.trimEnd('/')
        return when {
            trimmed.startsWith("https://", ignoreCase = true) -> "wss://" + trimmed.substring(8)
            trimmed.startsWith("http://", ignoreCase = true) -> "ws://" + trimmed.substring(7)
            else -> trimmed
        }
    }

    private fun toHttpBaseUrl(raw: String): String {
        val trimmed = raw.trimEnd('/')
        return when {
            trimmed.startsWith("wss://", ignoreCase = true) -> "https://" + trimmed.substring(6)
            trimmed.startsWith("ws://", ignoreCase = true) -> "http://" + trimmed.substring(5)
            else -> trimmed
        }
    }

    private companion object {
        const val TAG = "PCConnect.Realtime"
    }
}
