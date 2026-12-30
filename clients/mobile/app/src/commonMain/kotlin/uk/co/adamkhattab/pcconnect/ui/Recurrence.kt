package uk.co.adamkhattab.pcconnect.ui

import kotlinx.datetime.DayOfWeek
import kotlinx.datetime.Instant
import kotlinx.datetime.LocalDate
import kotlinx.datetime.LocalTime
import kotlinx.datetime.TimeZone
import kotlinx.datetime.toLocalDateTime
import uk.co.adamkhattab.pcconnect.DisplayLocale
import uk.co.adamkhattab.pcconnect.PlatformLock
import uk.co.adamkhattab.pcconnect.TimeSupport
import uk.co.adamkhattab.pcconnect.daysUntilDate
import uk.co.adamkhattab.pcconnect.formatTwoDigits
import uk.co.adamkhattab.pcconnect.fullDisplayName
import uk.co.adamkhattab.pcconnect.isBefore
import uk.co.adamkhattab.pcconnect.isoNumber
import uk.co.adamkhattab.pcconnect.minusDays
import uk.co.adamkhattab.pcconnect.monthValue
import uk.co.adamkhattab.pcconnect.plusDays
import uk.co.adamkhattab.pcconnect.shortDisplayName

private data class ParsedRrule(
    val freq: String?,
    val interval: Int,
    val byDay: List<String>,
    val byMonthDay: List<Int>,
)

private val parsedRruleCacheLock = PlatformLock()
private val parsedRruleCache = LinkedHashMap<String, ParsedRrule>()

private fun parseRruleCached(rrule: String): ParsedRrule {
    parsedRruleCacheLock.withLock {
        parsedRruleCache[rrule]
    }?.let { return it }
    val parts = rrule.removePrefix("RRULE:").split(';')
    var freq: String? = null
    var interval = 1
    var byDay: List<String> = emptyList()
    var byMonthDay: List<Int> = emptyList()

    for (segment in parts) {
        val eq = segment.indexOf('=')
        if (eq <= 0) continue
        val key = segment.substring(0, eq).trim().uppercase()
        val value = segment.substring(eq + 1).trim()
        when (key) {
            "FREQ" -> freq = value.uppercase()
            "INTERVAL" -> interval = value.toIntOrNull()?.coerceAtLeast(1) ?: 1
            "BYDAY" -> byDay = value.split(',').mapNotNull { it.trim().uppercase().takeIf(String::isNotEmpty) }
            "BYMONTHDAY" -> byMonthDay = value.split(',').mapNotNull { it.trim().toIntOrNull() }
        }
    }

    val parsed = ParsedRrule(freq, interval, byDay, byMonthDay)
    parsedRruleCacheLock.withLock {
        if (parsedRruleCache.size >= 128) {
            val firstKey = parsedRruleCache.keys.firstOrNull()
            if (firstKey != null) parsedRruleCache.remove(firstKey)
        }
        parsedRruleCache[rrule] = parsed
    }
    return parsed
}

private fun parseOrdinalByDay(token: String): Pair<Int, DayOfWeek>? {
    if (token.length < 3) return null
    val code = token.takeLast(2)
    val dow = DayCodes.entries.firstOrNull { it.value == code }?.key ?: return null
    val ord = token.dropLast(2).toIntOrNull() ?: return null
    if (ord == 0 || ord < -5 || ord > 5) return null
    return ord to dow
}

private fun daysInMonthOf(year: Int, monthNumber: Int): Int = when (monthNumber) {
    1, 3, 5, 7, 8, 10, 12 -> 31
    4, 6, 9, 11 -> 30
    2 -> if ((year % 4 == 0 && year % 100 != 0) || year % 400 == 0) 29 else 28
    else -> 30
}

private fun matchesOrdinalWeekdayInMonth(day: LocalDate, ordinal: Int, targetDow: DayOfWeek): Boolean {
    if (day.dayOfWeek != targetDow) return false
    return if (ordinal > 0) {
        ((day.dayOfMonth - 1) / 7) + 1 == ordinal
    } else {
        val daysInMonth = daysInMonthOf(day.year, day.monthNumber)
        ((daysInMonth - day.dayOfMonth) / 7) + 1 == -ordinal
    }
}

/** Repeat options matching desktop companion. */
enum class RepeatKind(val label: String) {
    Once("Once"),
    Daily("Daily"),
    Weekly("Weekly"),
    Monthly("Monthly"),
    Yearly("Yearly"),
    Hourly("Hourly"),
    Custom("Custom"),
}

data class RepeatSpec(
    val kind: RepeatKind = RepeatKind.Once,
    val days: List<Boolean> = List(7) { false },
    val intervalWeeks: Int = 1,
    val until: LocalDate? = null,
) {
    val selectedDays: List<DayOfWeek>
        get() = DayOfWeek.entries.filterIndexed { index, _ -> days.getOrElse(index) { false } }

    fun toggleDay(index: Int): RepeatSpec =
        copy(days = days.mapIndexed { i, on -> if (i == index) !on else on })
}

val DayCodes = mapOf(
    DayOfWeek.MONDAY to "MO",
    DayOfWeek.TUESDAY to "TU",
    DayOfWeek.WEDNESDAY to "WE",
    DayOfWeek.THURSDAY to "TH",
    DayOfWeek.FRIDAY to "FR",
    DayOfWeek.SATURDAY to "SA",
    DayOfWeek.SUNDAY to "SU",
)

fun rruleFor(spec: RepeatSpec, startDate: LocalDate): String? {
    val intervalStr = if (spec.intervalWeeks > 1) ";INTERVAL=${spec.intervalWeeks}" else ""
    return when (spec.kind) {
        RepeatKind.Once -> null
        RepeatKind.Hourly -> "FREQ=HOURLY$intervalStr"
        RepeatKind.Daily -> "FREQ=DAILY$intervalStr"
        RepeatKind.Monthly -> "FREQ=MONTHLY$intervalStr"
        RepeatKind.Yearly -> "FREQ=YEARLY$intervalStr"
        RepeatKind.Weekly -> if (spec.intervalWeeks > 1) "FREQ=WEEKLY$intervalStr" else "FREQ=WEEKLY"
        RepeatKind.Custom -> buildString {
            append("FREQ=WEEKLY")
            append(intervalStr)
            val days = spec.selectedDays.ifEmpty { listOf(startDate.dayOfWeek) }
            append(";BYDAY=").append(days.joinToString(",") { DayCodes.getValue(it) })
        }
    }
}

fun fromRrule(rrule: String?, recurrenceUntil: String? = null): RepeatSpec {
    if (rrule.isNullOrBlank()) return RepeatSpec(kind = RepeatKind.Once)

    val parts = rrule.removePrefix("RRULE:")
        .split(';')
        .mapNotNull {
            val p = it.split('=', limit = 2)
            if (p.size == 2) p[0].uppercase() to p[1] else null
        }.toMap()

    val freq = parts["FREQ"]?.uppercase()
    val byDay = parts["BYDAY"]?.split(',')?.filter { it.isNotBlank() } ?: emptyList()
    val interval = parts["INTERVAL"]?.toIntOrNull()?.coerceAtLeast(1) ?: 1
    val untilDate = recurrenceUntil?.let {
        TimeSupport.parseInstantOrNull(it)?.toLocalDateTime(TimeZone.currentSystemDefault())?.date
    }

    val daysList = DayOfWeek.entries.map { day ->
        val code = DayCodes[day]
        byDay.contains(code)
    }

    return when (freq) {
        "HOURLY" -> RepeatSpec(kind = RepeatKind.Hourly, intervalWeeks = interval, until = untilDate)
        "DAILY" -> RepeatSpec(kind = RepeatKind.Daily, intervalWeeks = interval, until = untilDate)
        "MONTHLY" -> RepeatSpec(kind = RepeatKind.Monthly, intervalWeeks = interval, until = untilDate)
        "YEARLY" -> RepeatSpec(kind = RepeatKind.Yearly, intervalWeeks = interval, until = untilDate)
        "WEEKLY" -> RepeatSpec(
            kind = RepeatKind.Weekly,
            days = daysList,
            intervalWeeks = interval,
            until = untilDate,
        )
        else -> RepeatSpec(kind = RepeatKind.Once, until = untilDate)
    }
}

fun occursOn(rrule: String?, seriesStart: LocalDate, day: LocalDate): Boolean {
    if (day.isBefore(seriesStart)) return false
    if (rrule.isNullOrBlank()) return day == seriesStart

    val parsed = parseRruleCached(rrule)
    val interval = parsed.interval

    return when (parsed.freq) {
        "HOURLY" -> true
        "DAILY" -> {
            val daysBetween = seriesStart.daysUntilDate(day)
            daysBetween % interval == 0L
        }
        "MONTHLY" -> {
            val monthsBetween = (day.year - seriesStart.year) * 12 + (day.monthNumber - seriesStart.monthNumber)
            if (monthsBetween < 0 || monthsBetween % interval != 0) return false
            if (parsed.byDay.isNotEmpty()) {
                parsed.byDay.any { token ->
                    val ord = parseOrdinalByDay(token)
                    if (ord != null) {
                        matchesOrdinalWeekdayInMonth(day, ord.first, ord.second)
                    } else {
                        DayCodes[day.dayOfWeek] == token
                    }
                }
            } else if (parsed.byMonthDay.isNotEmpty()) {
                val daysInMonth = daysInMonthOf(day.year, day.monthNumber)
                parsed.byMonthDay.any { md ->
                    val target = if (md > 0) md else daysInMonth + 1 + md
                    day.dayOfMonth == target
                }
            } else {
                day.dayOfMonth == seriesStart.dayOfMonth
            }
        }
        "YEARLY" -> {
            val yearsBetween = day.year - seriesStart.year
            yearsBetween >= 0 && yearsBetween % interval == 0 &&
                day.monthNumber == seriesStart.monthNumber &&
                day.dayOfMonth == seriesStart.dayOfMonth
        }
        "WEEKLY" -> {
            val startMonday = seriesStart.minusDays(((seriesStart.dayOfWeek.isoNumber + 6) % 7).toLong())
            val dayMonday = day.minusDays(((day.dayOfWeek.isoNumber + 6) % 7).toLong())
            val weeksBetween = startMonday.daysUntilDate(dayMonday) / 7L
            if (weeksBetween % interval != 0L) return false

            if (parsed.byDay.isEmpty()) {
                day.dayOfWeek == seriesStart.dayOfWeek
            } else {
                parsed.byDay.any { DayCodes[day.dayOfWeek] == it }
            }
        }
        else -> day == seriesStart
    }
}

fun describeRrule(rrule: String?): String? {
    if (rrule.isNullOrBlank()) return null

    val parsed = parseRruleCached(rrule)
    val byDay = parsed.byDay
    val interval = parsed.interval

    return when (parsed.freq) {
        "HOURLY" -> if (interval == 1) "Every hour" else "Every $interval hours"
        "DAILY" -> if (interval == 1) "Every day" else "Every $interval days"
        "MONTHLY" -> describeMonthlyRule(byDay, parsed.byMonthDay, interval, null, null)
        "YEARLY" -> if (interval == 1) "Every year" else "Every $interval years"
        "WEEKLY" -> when {
            byDay.toSet() == setOf("MO", "TU", "WE", "TH", "FR") -> "Every weekday"
            byDay.isEmpty() && interval == 1 -> "Every week"
            interval > 1 && byDay.isEmpty() -> "Every $interval weeks"
            else -> {
                val names = byDay.mapNotNull { code -> DayCodes.entries.firstOrNull { it.value == code }?.key }
                    .map { it.shortDisplayName }
                val every = if (interval > 1) "Every $interval weeks on " else "Every "
                every + joinNaturally(names)
            }
        }
        else -> rrule
    }
}

private fun describeMonthlyRule(
    byDay: List<String>,
    byMonthDay: List<Int>,
    interval: Int,
    defaultDay: Int?,
    timeStr: String?,
): String {
    val prefix = if (interval == 1) "Every month" else "Every $interval months"
    val suffix = if (timeStr != null) " at $timeStr" else ""

    if (byDay.size == 1) {
        val ordPair = parseOrdinalByDay(byDay[0])
        if (ordPair != null) {
            val ordLabel = when (val ord = ordPair.first) {
                -1 -> "last"
                1 -> "1st"
                2 -> "2nd"
                3 -> "3rd"
                in 4..5 -> "${ord}th"
                else -> "${-ord}th-to-last"
            }
            return "$prefix on the $ordLabel ${ordPair.second.fullDisplayName}$suffix"
        }
    }

    val md = byMonthDay.firstOrNull()
    if (md != null) {
        if (md == -1) return "$prefix on the last day$suffix"
        if (md in 1..31) return "$prefix on the ${ordinal(md)}$suffix"
    }

    return if (defaultDay != null) {
        "$prefix on the ${ordinal(defaultDay)}$suffix"
    } else {
        prefix + suffix
    }
}

fun formatNaturalTime(time: LocalTime, is24Hour: Boolean = false): String {
    if (is24Hour) {
        return "${formatTwoDigits(time.hour)}:${formatTwoDigits(time.minute)}"
    }
    val hour12 = if (time.hour % 12 == 0) 12 else time.hour % 12
    val amPm = if (time.hour < 12) "am" else "pm"
    return if (time.minute == 0) {
        "$hour12 $amPm"
    } else {
        "$hour12:${formatTwoDigits(time.minute)} $amPm"
    }
}

fun describeRecurrence(
    rrule: String?,
    date: LocalDate,
    time: LocalTime,
    is24Hour: Boolean = false,
): String? {
    if (rrule.isNullOrBlank()) return null

    val parsed = parseRruleCached(rrule)
    val byDay = parsed.byDay
    val interval = parsed.interval
    val timeStr = formatNaturalTime(time, is24Hour)

    return when (parsed.freq) {
        "HOURLY" -> if (interval == 1) "Every hour" else "Every $interval hours"
        "DAILY" -> if (interval == 1) "Every day at $timeStr" else "Every $interval days at $timeStr"
        "MONTHLY" -> describeMonthlyRule(byDay, parsed.byMonthDay, interval, date.dayOfMonth, timeStr)
        "YEARLY" -> {
            val monthName = date.month.fullDisplayName
            if (interval == 1) "Every ${date.dayOfMonth} $monthName at $timeStr" else "Every $interval years on ${date.dayOfMonth} $monthName at $timeStr"
        }
        "WEEKLY" -> {
            val days = if (byDay.isEmpty()) {
                listOf(date.dayOfWeek)
            } else {
                byDay.mapNotNull { code -> DayCodes.entries.firstOrNull { it.value == code }?.key }
            }

            if (days.toSet() == setOf(DayOfWeek.MONDAY, DayOfWeek.TUESDAY, DayOfWeek.WEDNESDAY, DayOfWeek.THURSDAY, DayOfWeek.FRIDAY)) {
                if (interval == 1) "Every weekday at $timeStr" else "Every $interval weeks on weekdays at $timeStr"
            } else {
                val names = days.map { it.fullDisplayName }
                val dayDesc = joinNaturally(names)
                if (interval == 1) "Every $dayDesc at $timeStr" else "Every $interval weeks on $dayDesc at $timeStr"
            }
        }
        else -> describeRrule(rrule)
    }
}

fun describeRecurrence(
    rrule: String?,
    dueAt: String,
    is24Hour: Boolean = false,
    zone: TimeZone = TimeZone.currentSystemDefault(),
): String? {
    if (rrule.isNullOrBlank()) return null
    val moment = AppViewModel.zoned(dueAt, zone) ?: return describeRrule(rrule)
    return describeRecurrence(rrule, moment.date, moment.time, is24Hour)
}

fun scheduleSummary(
    spec: RepeatSpec,
    date: LocalDate,
    times: List<LocalTime>,
    today: LocalDate = TimeSupport.today(),
    is24Hour: Boolean = true,
    locale: DisplayLocale = DisplayLocale.Default,
): String {
    val timeList = joinNaturally(times.map { AppViewModel.formatLocalTime(it, is24Hour, locale) })
    val longDate = "${date.dayOfWeek.fullDisplayName} ${date.dayOfMonth} ${date.month.fullDisplayName}"

    val start = when (date) {
        today -> "today"
        today.plusDays(1) -> "tomorrow"
        else -> "on $longDate"
    }

    val ends = spec.until?.let {
        " Ends on ${it.dayOfMonth} ${it.month.fullDisplayName}."
    } ?: if (spec.kind == RepeatKind.Once) "" else " Doesn't end."

    val weekday = date.dayOfWeek.fullDisplayName
    val n = spec.intervalWeeks

    return when (spec.kind) {
        RepeatKind.Once ->
            "Once — ${if (start == "on $longDate") longDate else "$start, $longDate"}, at $timeList."

        RepeatKind.Hourly ->
            (if (n == 1) "Every hour" else "Every $n hours") + " at $timeList, starting $start.$ends"

        RepeatKind.Daily ->
            (if (n == 1) "Every day" else "Every $n days") + " at $timeList, starting $start.$ends"

        RepeatKind.Weekly -> {
            val picked = spec.selectedDays.map { it.fullDisplayName }
            val dayDesc = if (picked.isEmpty()) weekday else joinNaturally(picked)
            val every = if (n > 1) "Every $n weeks on $dayDesc" else "Every $dayDesc"
            "$every at $timeList, starting $start.$ends"
        }

        RepeatKind.Monthly -> {
            val every = if (n > 1) "Every $n months on the ${ordinal(date.dayOfMonth)}" else "On the ${ordinal(date.dayOfMonth)} of every month"
            "$every at $timeList, starting $start.$ends"
        }

        RepeatKind.Yearly -> {
            val every = if (n > 1) "Every $n years" else "Every year"
            "$every on ${date.dayOfMonth} ${date.month.fullDisplayName} at $timeList, starting $start.$ends"
        }

        RepeatKind.Custom -> {
            val picked = spec.selectedDays.map { it.fullDisplayName }
            if (picked.isEmpty()) {
                "Pick at least one day."
            } else {
                val every = if (spec.intervalWeeks > 1) {
                    "Every ${spec.intervalWeeks} weeks on ${joinNaturally(picked)}"
                } else {
                    "Every ${joinNaturally(picked)}"
                }
                "$every at $timeList, starting $start.$ends"
            }
        }
    }
}

internal fun joinNaturally(values: List<String>): String = when (values.size) {
    0 -> ""
    1 -> values.first()
    else -> values.dropLast(1).joinToString(", ") + " and " + values.last()
}

internal fun ordinal(day: Int): String {
    val suffix = when {
        day % 100 in 11..13 -> "th"
        day % 10 == 1 -> "st"
        day % 10 == 2 -> "nd"
        day % 10 == 3 -> "rd"
        else -> "th"
    }
    return "$day$suffix"
}
