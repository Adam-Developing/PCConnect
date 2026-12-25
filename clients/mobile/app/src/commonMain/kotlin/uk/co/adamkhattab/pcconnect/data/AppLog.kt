package uk.co.adamkhattab.pcconnect.data

import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.datetime.Instant
import kotlinx.datetime.TimeZone
import kotlinx.datetime.toLocalDateTime
import uk.co.adamkhattab.pcconnect.DisplayLocale
import uk.co.adamkhattab.pcconnect.TimeSupport
import uk.co.adamkhattab.pcconnect.formatThreeDigits
import uk.co.adamkhattab.pcconnect.formatTwoDigits
import uk.co.adamkhattab.pcconnect.platformLog

enum class LogLevel { Debug, Info, Warn, Error }

data class LogEntry(
    val at: Long,
    val level: LogLevel,
    val tag: String,
    val message: String,
) {
    fun timestamp(is24Hour: Boolean = true, locale: DisplayLocale = DisplayLocale.Default): String {
        val local = Instant.fromEpochMilliseconds(at).toLocalDateTime(TimeZone.currentSystemDefault())
        val millis = formatThreeDigits((at % 1000L).toInt().let { if (it < 0) it + 1000 else it })
        return if (is24Hour) {
            "${formatTwoDigits(local.hour)}:${formatTwoDigits(local.minute)}:${formatTwoDigits(local.second)}.$millis"
        } else {
            val h12 = if (local.hour % 12 == 0) 12 else local.hour % 12
            val amPm = if (local.hour < 12) {
                if (locale.amPmUppercase) "AM" else "am"
            } else {
                if (locale.amPmUppercase) "PM" else "pm"
            }
            "$h12:${formatTwoDigits(local.minute)}:${formatTwoDigits(local.second)}.$millis $amPm"
        }
    }

    override fun toString(): String =
        "${timestamp(is24Hour = true, locale = DisplayLocale.UK)} ${level.name.uppercase()} $tag: $message"
}

/**
 * What the app did, kept where the person using it can see it.
 *
 * **Nothing secret is ever written here.** No access or refresh token, no device
 * secret, no password, no reminder text, and no request or response body.
 */
object AppLog {
    private const val CAPACITY = 400

    private val _entries = MutableStateFlow<List<LogEntry>>(emptyList())

    /** Oldest first, so the UI can decide which end to show. */
    val entries: StateFlow<List<LogEntry>> = _entries.asStateFlow()

    fun d(tag: String, message: String) = record(LogLevel.Debug, tag, message, null)

    fun i(tag: String, message: String) = record(LogLevel.Info, tag, message, null)

    fun w(tag: String, message: String, error: Throwable? = null) = record(LogLevel.Warn, tag, message, error)

    fun e(tag: String, message: String, error: Throwable? = null) = record(LogLevel.Error, tag, message, error)

    fun clear() {
        _entries.value = emptyList()
    }

    /** The whole buffer as text, for the clipboard. */
    fun dump(): String = _entries.value.joinToString("\n") { it.toString() }

    private fun record(level: LogLevel, tag: String, message: String, error: Throwable?) {
        val text = if (error == null) message else "$message — ${error::class.simpleName ?: "Error"}: ${error.message}"
        platformLog(level, tag, text, error)

        val entry = LogEntry(TimeSupport.currentTimeMillis(), level, tag, text)

        _entries.update { existing ->
            if (existing.size < CAPACITY) existing + entry else existing.drop(existing.size - CAPACITY + 1) + entry
        }
    }

    private inline fun MutableStateFlow<List<LogEntry>>.update(transform: (List<LogEntry>) -> List<LogEntry>) {
        while (true) {
            val current = value
            if (compareAndSet(current, transform(current))) return
        }
    }
}
