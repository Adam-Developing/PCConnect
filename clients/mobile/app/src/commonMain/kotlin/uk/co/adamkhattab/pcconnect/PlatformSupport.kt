package uk.co.adamkhattab.pcconnect

import androidx.compose.runtime.Composable
import androidx.compose.runtime.Immutable
import io.ktor.client.HttpClient
import kotlinx.datetime.Clock
import kotlinx.datetime.DateTimeUnit
import kotlinx.datetime.DayOfWeek
import kotlinx.datetime.Instant
import kotlinx.datetime.LocalDate
import kotlinx.datetime.LocalDateTime
import kotlinx.datetime.LocalTime
import kotlinx.datetime.Month
import kotlinx.datetime.TimeZone
import kotlinx.datetime.atStartOfDayIn
import kotlinx.datetime.atTime
import kotlinx.datetime.minus
import kotlinx.datetime.plus
import kotlinx.datetime.toInstant
import kotlinx.datetime.toLocalDateTime
import uk.co.adamkhattab.pcconnect.data.LogLevel
import kotlin.uuid.ExperimentalUuidApi
import kotlin.uuid.Uuid

expect class PlatformLock() {
    fun <T> withLock(block: () -> T): T
}

expect object AppBuildInfo {
    val versionName: String
    val defaultApiBaseUrl: String
    val isDebug: Boolean
}

data class StoreUpdateInfo(
    val isUpdateAvailable: Boolean,
    val availableVersion: String? = null,
    val isDownloadedReadyToInstall: Boolean = false,
    val storeName: String,
    val storeUrl: String,
)

interface StoreUpdateController {
    val storeName: String
    suspend fun checkForUpdate(): StoreUpdateInfo
    fun startUpdate()
    fun completeUpdate()
}

internal expect fun platformLog(level: LogLevel, tag: String, text: String, error: Throwable?)

internal expect fun secureRandomBytes(size: Int): ByteArray

internal expect fun createPlatformHttpClient(): HttpClient

internal expect fun isPlatformNetworkException(error: Throwable): Boolean

internal expect fun platformDefaultAmPmUppercase(): Boolean

@Composable
expect fun rememberIs24HourFormat(): Boolean

@Composable
expect fun PlatformBackHandler(enabled: Boolean = true, onBack: () -> Unit)

/** Locale hint controlling AM/PM casing without depending on `java.util.Locale`. */
enum class DisplayLocale {
    Default,
    UK,
    US;

    val amPmUppercase: Boolean
        get() = when (this) {
            US -> true
            UK -> false
            Default -> platformDefaultAmPmUppercase()
        }
}

/** Multiplatform replacement for `java.time.YearMonth`. */
@Immutable
data class YearMonth(val year: Int, val month: Month) : Comparable<YearMonth> {
    val monthValue: Int get() = month.ordinal + 1

    fun lengthOfMonth(): Int = when (month) {
        Month.JANUARY, Month.MARCH, Month.MAY, Month.JULY, Month.AUGUST, Month.OCTOBER, Month.DECEMBER -> 31
        Month.APRIL, Month.JUNE, Month.SEPTEMBER, Month.NOVEMBER -> 30
        Month.FEBRUARY -> if (isLeapYear(year)) 29 else 28
        else -> 30
    }

    fun atDay(dayOfMonth: Int): LocalDate = LocalDate(year, month, dayOfMonth)

    fun plusMonths(months: Long): YearMonth {
        if (months == 0L) return this
        val total = year.toLong() * 12L + (month.ordinal.toLong()) + months
        val newYear = total.floorDiv(12L).toInt()
        val newMonthIndex = total.mod(12L).toInt()
        return YearMonth(newYear, Month.entries[newMonthIndex])
    }

    fun minusMonths(months: Long): YearMonth = plusMonths(-months)

    fun isAfter(other: YearMonth): Boolean = this > other

    override fun compareTo(other: YearMonth): Int {
        val yc = year.compareTo(other.year)
        return if (yc != 0) yc else month.ordinal.compareTo(other.month.ordinal)
    }

    companion object {
        fun now(zone: TimeZone = TimeZone.currentSystemDefault()): YearMonth =
            from(Clock.System.now().toLocalDateTime(zone).date)

        fun of(year: Int, month: Month): YearMonth = YearMonth(year, month)

        fun from(date: LocalDate): YearMonth = YearMonth(date.year, date.month)

        private fun isLeapYear(year: Int): Boolean =
            (year % 4 == 0 && year % 100 != 0) || (year % 400 == 0)
    }
}

object TimeSupport {
    fun currentTimeMillis(): Long = Clock.System.now().toEpochMilliseconds()

    fun nowInstant(): Instant = Clock.System.now()

    fun today(zone: TimeZone = TimeZone.currentSystemDefault()): LocalDate =
        Clock.System.now().toLocalDateTime(zone).date

    fun nowLocalDateTime(zone: TimeZone = TimeZone.currentSystemDefault()): LocalDateTime =
        Clock.System.now().toLocalDateTime(zone)

    @OptIn(ExperimentalUuidApi::class)
    fun randomUuidString(): String = Uuid.random().toString()

    /** RFC 3986 percent-encoding for URL query parameter values (UTF-8). */
    fun encodeUrlQueryComponent(value: String): String {
        val bytes = value.encodeToByteArray()
        val out = StringBuilder(bytes.size)
        for (raw in bytes) {
            val b = raw.toInt() and 0xFF
            val ch = b.toChar()
            if ((ch in 'a'..'z') || (ch in 'A'..'Z') || (ch in '0'..'9') || ch == '-' || ch == '_' || ch == '.' || ch == '~') {
                out.append(ch)
            } else {
                out.append('%')
                out.append(HEX_DIGITS[b ushr 4])
                out.append(HEX_DIGITS[b and 0x0F])
            }
        }
        return out.toString()
    }

    fun parseInstantOrNull(value: String?): Instant? {
        if (value.isNullOrBlank()) return null
        return runCatching { Instant.parse(value.trim()) }.getOrNull()
    }

    fun localDateFromEpochMillisUtc(millis: Long): LocalDate =
        Instant.fromEpochMilliseconds(millis).toLocalDateTime(TimeZone.UTC).date

    fun epochMillisStartOfDayUtc(date: LocalDate): Long =
        date.atStartOfDayIn(TimeZone.UTC).toEpochMilliseconds()

    private const val HEX_DIGITS = "0123456789ABCDEF"
}

// ── kotlinx.datetime convenience extensions matching java.time readability ──

fun LocalDate.plusDays(days: Long): LocalDate = plus(days.toInt(), DateTimeUnit.DAY)

fun LocalDate.minusDays(days: Long): LocalDate = minus(days.toInt(), DateTimeUnit.DAY)

fun LocalDate.isBefore(other: LocalDate): Boolean = this < other

fun LocalDate.isAfter(other: LocalDate): Boolean = this > other

fun LocalDate.daysUntilDate(other: LocalDate): Long = (other.toEpochDays() - this.toEpochDays()).toLong()

fun Instant.isBefore(other: Instant): Boolean = this < other

fun Instant.isAfter(other: Instant): Boolean = this > other

fun Instant.minusSeconds(seconds: Long): Instant = Instant.fromEpochSeconds(epochSeconds - seconds, nanosecondsOfSecond)

fun Instant.plusSeconds(seconds: Long): Instant = Instant.fromEpochSeconds(epochSeconds + seconds, nanosecondsOfSecond)

fun LocalDateTime.toInstantSafe(zone: TimeZone): Instant = toInstant(zone)

fun LocalDate.atEndOfDayInstant(zone: TimeZone): Instant =
    atTime(LocalTime(23, 59, 59, 999_000_000)).toInstant(zone)

/** ISO weekday value: Monday = 1 .. Sunday = 7. */
val DayOfWeek.isoNumber: Int get() = ordinal + 1

val DayOfWeek.fullDisplayName: String
    get() = when (this) {
        DayOfWeek.MONDAY -> "Monday"
        DayOfWeek.TUESDAY -> "Tuesday"
        DayOfWeek.WEDNESDAY -> "Wednesday"
        DayOfWeek.THURSDAY -> "Thursday"
        DayOfWeek.FRIDAY -> "Friday"
        DayOfWeek.SATURDAY -> "Saturday"
        DayOfWeek.SUNDAY -> "Sunday"
        else -> name
    }

val DayOfWeek.shortDisplayName: String
    get() = when (this) {
        DayOfWeek.MONDAY -> "Mon"
        DayOfWeek.TUESDAY -> "Tue"
        DayOfWeek.WEDNESDAY -> "Wed"
        DayOfWeek.THURSDAY -> "Thu"
        DayOfWeek.FRIDAY -> "Fri"
        DayOfWeek.SATURDAY -> "Sat"
        DayOfWeek.SUNDAY -> "Sun"
        else -> name.take(3)
    }

val Month.fullDisplayName: String
    get() = when (this) {
        Month.JANUARY -> "January"
        Month.FEBRUARY -> "February"
        Month.MARCH -> "March"
        Month.APRIL -> "April"
        Month.MAY -> "May"
        Month.JUNE -> "June"
        Month.JULY -> "July"
        Month.AUGUST -> "August"
        Month.SEPTEMBER -> "September"
        Month.OCTOBER -> "October"
        Month.NOVEMBER -> "November"
        Month.DECEMBER -> "December"
        else -> name
    }

val Month.shortDisplayName: String
    get() = when (this) {
        Month.JANUARY -> "Jan"
        Month.FEBRUARY -> "Feb"
        Month.MARCH -> "Mar"
        Month.APRIL -> "Apr"
        Month.MAY -> "May"
        Month.JUNE -> "Jun"
        Month.JULY -> "Jul"
        Month.AUGUST -> "Aug"
        Month.SEPTEMBER -> "Sep"
        Month.OCTOBER -> "Oct"
        Month.NOVEMBER -> "Nov"
        Month.DECEMBER -> "Dec"
        else -> name.take(3)
    }

val Month.monthValue: Int get() = ordinal + 1

fun formatTwoDigits(value: Int): String = value.toString().padStart(2, '0')

fun formatThreeDigits(value: Int): String = value.toString().padStart(3, '0')
