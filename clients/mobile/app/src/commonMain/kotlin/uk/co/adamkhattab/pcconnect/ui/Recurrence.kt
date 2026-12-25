package uk.co.adamkhattab.pcconnect.ui

import kotlinx.datetime.DayOfWeek
import kotlinx.datetime.Instant
import kotlinx.datetime.LocalDate
import kotlinx.datetime.LocalTime
import kotlinx.datetime.TimeZone
import kotlinx.datetime.toLocalDateTime
import uk.co.adamkhattab.pcconnect.DisplayLocale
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

    val parts = rrule.removePrefix("RRULE:")
        .split(';')
        .mapNotNull {
            val p = it.split('=', limit = 2)
            if (p.size == 2) p[0].uppercase() to p[1] else null
        }.toMap()

    val interval = parts["INTERVAL"]?.toIntOrNull()?.coerceAtLeast(1) ?: 1
    val freq = parts["FREQ"]?.uppercase()

    return when (freq) {
        "HOURLY" -> true
        "DAILY" -> {
            val daysBetween = seriesStart.daysUntilDate(day)
            daysBetween % interval == 0L
        }
        "MONTHLY" -> {
            val monthsBetween = (day.year - seriesStart.year) * 12 + (day.monthNumber - seriesStart.monthNumber)
            monthsBetween >= 0 && monthsBetween % interval == 0 && day.dayOfMonth == seriesStart.dayOfMonth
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

            val byDay = parts["BYDAY"]?.split(',')?.filter { it.isNotBlank() } ?: emptyList()
            if (byDay.isEmpty()) {
                day.dayOfWeek == seriesStart.dayOfWeek
            } else {
                byDay.any { DayCodes[day.dayOfWeek] == it }
            }
        }
        else -> day == seriesStart
    }
}

fun describeRrule(rrule: String?): String? {
    if (rrule.isNullOrBlank()) return null

    val parts = rrule.removePrefix("RRULE:").split(';').mapNotNull {
        val (key, value) = it.split('=', limit = 2).let { p -> p.first() to p.getOrNull(1).orEmpty() }
        if (value.isBlank()) null else key.uppercase() to value
    }.toMap()

    val byDay = parts["BYDAY"]?.split(',')?.filter { it.isNotBlank() }.orEmpty()
    val interval = parts["INTERVAL"]?.toIntOrNull()?.coerceAtLeast(1) ?: 1

    return when (parts["FREQ"]?.uppercase()) {
        "HOURLY" -> if (interval == 1) "Every hour" else "Every $interval hours"
        "DAILY" -> if (interval == 1) "Every day" else "Every $interval days"
        "MONTHLY" -> if (interval == 1) "Every month" else "Every $interval months"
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

    val parts = rrule.removePrefix("RRULE:").split(';').mapNotNull {
        val (key, value) = it.split('=', limit = 2).let { p -> p.first() to p.getOrNull(1).orEmpty() }
        if (value.isBlank()) null else key.uppercase() to value
    }.toMap()

    val byDay = parts["BYDAY"]?.split(',')?.filter { it.isNotBlank() }.orEmpty()
    val interval = parts["INTERVAL"]?.toIntOrNull()?.coerceAtLeast(1) ?: 1
    val timeStr = formatNaturalTime(time, is24Hour)

    return when (parts["FREQ"]?.uppercase()) {
        "HOURLY" -> if (interval == 1) "Every hour" else "Every $interval hours"
        "DAILY" -> if (interval == 1) "Every day at $timeStr" else "Every $interval days at $timeStr"
        "MONTHLY" -> {
            val ord = ordinal(date.dayOfMonth)
            if (interval == 1) "Every month on the $ord at $timeStr" else "Every $interval months on the $ord at $timeStr"
        }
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
