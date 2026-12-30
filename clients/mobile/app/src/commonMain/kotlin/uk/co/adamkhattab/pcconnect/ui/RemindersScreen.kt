package uk.co.adamkhattab.pcconnect.ui

import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.animation.AnimatedContent
import androidx.compose.animation.animateContentSize
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.spring
import androidx.compose.animation.core.tween
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.slideInHorizontally
import androidx.compose.animation.slideOutHorizontally
import androidx.compose.animation.togetherWith
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.detectHorizontalDragGestures
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.interaction.collectIsPressedAsState
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.IntrinsicSize
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.ui.window.DialogProperties
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.LazyListScope
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.lazy.grid.GridCells
import androidx.compose.foundation.lazy.grid.LazyVerticalGrid
import androidx.compose.foundation.lazy.grid.items
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.foundation.verticalScroll
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.IconButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.OutlinedTextFieldDefaults
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.pulltorefresh.PullToRefreshBox
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import kotlinx.coroutines.launch
import uk.co.adamkhattab.pcconnect.data.Device
import uk.co.adamkhattab.pcconnect.data.Reminder
import uk.co.adamkhattab.pcconnect.data.ReminderOccurrenceResponse
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.clipToBounds
import androidx.compose.ui.draw.shadow
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.LocalUriHandler
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextDecoration
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import kotlinx.datetime.Clock
import kotlinx.datetime.Instant
import kotlinx.datetime.LocalDate
import kotlinx.datetime.Month
import kotlinx.datetime.TimeZone
import kotlinx.datetime.toLocalDateTime
import org.jetbrains.compose.resources.DrawableResource
import uk.co.adamkhattab.pcconnect.TimeSupport
import uk.co.adamkhattab.pcconnect.YearMonth
import uk.co.adamkhattab.pcconnect.fullDisplayName
import uk.co.adamkhattab.pcconnect.isAfter
import uk.co.adamkhattab.pcconnect.isBefore
import uk.co.adamkhattab.pcconnect.isoNumber
import uk.co.adamkhattab.pcconnect.shortDisplayName

private enum class RemindersViewTab { List, Calendar }

internal fun Reminder.hasHitEndDate(now: Instant = Clock.System.now()): Boolean =
    AppViewModel.parseInstantOrNull(recurrenceUntil)?.isBefore(now) ?: false

internal fun Reminder.isActiveReminder(now: Instant = Clock.System.now()): Boolean =
    if (rrule.isNullOrBlank()) !isCompleted else !hasHitEndDate(now)

internal fun filterRemindersByQuery(
    reminders: List<Reminder>,
    query: String,
    devices: List<Device>,
    is24Hour: Boolean = true,
    zone: TimeZone = TimeZone.currentSystemDefault(),
    now: Instant = Clock.System.now(),
): List<Reminder> {
    val tokens = query.trim().lowercase().split(Regex("\\s+")).filter { it.isNotEmpty() }
    if (tokens.isEmpty()) return reminders

    val deviceNamesById = devices.associate { it.id to it.displayName }

    return reminders.filter { reminder ->
        val isRecurring = !reminder.rrule.isNullOrBlank()
        val isActive = reminder.isActiveReminder(now)
        val isOverdue = !isRecurring && !reminder.isCompleted && (TimeSupport.parseInstantOrNull(reminder.dueAt)?.isBefore(now) ?: false)

        val targetsText = if (reminder.deviceIds.isNullOrEmpty()) {
            "all pcs"
        } else {
            reminder.deviceIds.mapNotNull { deviceNamesById[it] }.joinToString(" ")
        }

        val recurrenceText = listOfNotNull(
            describeRecurrence(reminder.rrule, reminder.dueAt, is24Hour),
            describeRrule(reminder.rrule),
        ).joinToString(" ")

        val statusText = buildString {
            if (!isActive) append("done completed ") else append("active ")
            if (isRecurring) append("recurring ")
            if (isOverdue) append("overdue ")
        }

        val haystack = listOf(
            reminder.body,
            recurrenceText,
            targetsText,
            AppViewModel.formatInstant(reminder.dueAt, is24Hour = is24Hour, zone = zone),
            AppViewModel.formatDay(reminder.dueAt, zone = zone),
            statusText,
            if (reminder.isFromGoogleCalendar) "google calendar" else "",
        ).joinToString(" ").lowercase()

        tokens.all { token -> haystack.contains(token) }
    }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun RemindersScreen(
    state: AppState,
    viewModel: AppViewModel? = null,
    onRefresh: () -> Unit,
    onAdd: () -> Unit,
    onEdit: (Reminder) -> Unit,
    onToggle: (Reminder) -> Unit,
    onDelete: (Reminder) -> Unit,
    onCancelFuture: (Reminder) -> Unit = {},
    modifier: Modifier = Modifier,
) {
    var inspectingId by remember { mutableStateOf<String?>(null) }
    val inspecting = inspectingId?.let { id -> state.reminders.firstOrNull { it.id == id } }
    var viewTab by remember { mutableStateOf(RemindersViewTab.List) }
    var searchQuery by rememberSaveable { mutableStateOf("") }
    val is24Hour = rememberIs24HourFormat()

    val filteredReminders = remember(state.reminders, searchQuery, state.devices, is24Hour) {
        filterRemindersByQuery(
            reminders = state.reminders,
            query = searchQuery,
            devices = state.devices,
            is24Hour = is24Hour,
        )
    }

    PullToRefreshBox(
        isRefreshing = state.isLoading,
        onRefresh = onRefresh,
        modifier = modifier.fillMaxSize(),
    ) {
        if (state.isLoading && state.reminders.isEmpty()) {
            Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) {
                CircularProgressIndicator(color = PcColors.Primary)
            }
        } else {
            Box(Modifier.fillMaxSize()) {
                val isLandscape = LocalIsLandscape.current
                Column(Modifier.fillMaxSize()) {
                    if (isLandscape && state.reminders.isNotEmpty()) {
                        Row(
                            Modifier
                                .fillMaxWidth()
                                .padding(horizontal = 16.dp, vertical = 4.dp),
                            horizontalArrangement = Arrangement.spacedBy(10.dp),
                            verticalAlignment = Alignment.CenterVertically,
                        ) {
                            SegmentedPair(
                                options = listOf("List", "Calendar"),
                                selectedIndex = if (viewTab == RemindersViewTab.List) 0 else 1,
                                onSelect = { viewTab = if (it == 0) RemindersViewTab.List else RemindersViewTab.Calendar },
                                compact = true,
                                modifier = Modifier.width(210.dp),
                            )
                            ReminderSearchBar(
                                query = searchQuery,
                                onQueryChange = { searchQuery = it },
                                onClear = { searchQuery = "" },
                                height = 40.dp,
                                modifier = Modifier.weight(1f),
                            )
                        }
                    } else {
                        // View mode switcher: List vs Calendar
                        Box(Modifier.padding(horizontal = 16.dp, vertical = 6.dp)) {
                            SegmentedPair(
                                options = listOf("List", "Calendar"),
                                selectedIndex = if (viewTab == RemindersViewTab.List) 0 else 1,
                                onSelect = { viewTab = if (it == 0) RemindersViewTab.List else RemindersViewTab.Calendar },
                            )
                        }

                        if (state.reminders.isNotEmpty()) {
                            ReminderSearchBar(
                                query = searchQuery,
                                onQueryChange = { searchQuery = it },
                                onClear = { searchQuery = "" },
                                modifier = Modifier.padding(start = 16.dp, end = 16.dp, bottom = 6.dp),
                            )
                        }
                    }

                    if (state.reminders.isEmpty()) {
                        NothingScheduled(Modifier.fillMaxSize())
                    } else if (viewTab == RemindersViewTab.List) {
                        if (searchQuery.isNotBlank() && filteredReminders.isEmpty()) {
                            Box(
                                Modifier
                                    .fillMaxSize()
                                    .padding(horizontal = 24.dp, vertical = 40.dp),
                                contentAlignment = Alignment.TopCenter,
                            ) {
                                PcCard(Modifier.fillMaxWidth()) {
                                    Column(
                                        Modifier
                                            .fillMaxWidth()
                                            .padding(24.dp),
                                        horizontalAlignment = Alignment.CenterHorizontally,
                                        verticalArrangement = Arrangement.spacedBy(8.dp),
                                    ) {
                                        PcIcon(PcIcons.Search, null, size = 28.dp, tint = PcColors.InkDisabled)
                                        Text(
                                            "No reminders matching \"${searchQuery.trim()}\"",
                                            color = PcColors.InkSoft,
                                            style = PcType.BodySmall,
                                            textAlign = TextAlign.Center,
                                        )
                                        TextButton(onClick = { searchQuery = "" }) {
                                            Text("Clear search", color = PcColors.Primary, style = PcType.BodyStrong)
                                        }
                                    }
                                }
                            }
                        } else {
                            RemindersListView(
                                reminders = filteredReminders,
                                isSearching = searchQuery.isNotBlank(),
                                onToggle = onToggle,
                                onInspect = { inspectingId = it.id },
                                onEdit = onEdit,
                            )
                        }
                    } else {
                        RemindersCalendarView(
                            reminders = filteredReminders,
                            isSearching = searchQuery.isNotBlank(),
                            onToggle = onToggle,
                            onInspect = { inspectingId = it.id },
                            onEdit = onEdit,
                        )
                    }
                }

                // FAB for new reminder
                val fabInteraction = remember { MutableInteractionSource() }
                val fabPressed by fabInteraction.collectIsPressedAsState()
                val fabScale by animateFloatAsState(
                    targetValue = if (fabPressed) 0.94f else 1.0f,
                    animationSpec = spring(dampingRatio = 0.55f, stiffness = 600f),
                    label = "fabScale",
                )

                Box(
                    Modifier
                        .align(Alignment.BottomEnd)
                        .padding(if (isLandscape) 12.dp else 16.dp)
                        .graphicsLayer {
                            scaleX = fabScale
                            scaleY = fabScale
                        }
                        .shadow(10.dp, PcShapes.Tile, ambientColor = PcColors.Primary, spotColor = PcColors.Primary)
                        .size(if (isLandscape) 50.dp else 56.dp)
                        .clip(PcShapes.Tile)
                        .background(PcColors.Primary)
                        .clickable(interactionSource = fabInteraction, indication = null, onClick = onAdd),
                    contentAlignment = Alignment.Center,
                ) {
                    PcIcon(PcIcons.Add, "New reminder", size = if (isLandscape) 24.dp else 26.dp, tint = Color.White)
                }
            }
        }
    }

    inspecting?.let { reminder ->
        ReminderDetailDialog(
            reminder = reminder,
            devices = state.devices,
            remindersTargetable = state.remindersTargetable,
            viewModel = viewModel,
            onDismiss = { inspectingId = null },
            onToggleComplete = if (reminder.rrule.isNullOrBlank()) {
                { onToggle(reminder) }
            } else {
                null
            },
            onEdit = {
                inspectingId = null
                onEdit(reminder)
            },
            onCancelFuture = if (!reminder.rrule.isNullOrBlank() && !reminder.hasHitEndDate()) {
                {
                    inspectingId = null
                    onCancelFuture(reminder)
                }
            } else {
                null
            },
            onDelete = {
                inspectingId = null
                onDelete(reminder)
            },
        )
    }
}

@Composable
private fun ReminderSearchBar(
    query: String,
    onQueryChange: (String) -> Unit,
    onClear: () -> Unit,
    modifier: Modifier = Modifier,
    height: androidx.compose.ui.unit.Dp = 42.dp,
) {
    Row(
        modifier = modifier
            .fillMaxWidth()
            .height(height)
            .clip(PcShapes.Control)
            .background(PcColors.Surface)
            .border(1.dp, PcColors.Border, PcShapes.Control)
            .padding(start = 12.dp, end = 6.dp),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(8.dp),
    ) {
        PcIcon(PcIcons.Search, null, size = 18.dp, tint = PcColors.InkFaint)
        Box(
            modifier = Modifier.weight(1f),
            contentAlignment = Alignment.CenterStart,
        ) {
            if (query.isEmpty()) {
                Text(
                    "Search reminders...",
                    color = PcColors.InkFaint,
                    style = PcType.BodySmall.copy(fontSize = 14.sp),
                )
            }
            BasicTextField(
                value = query,
                onValueChange = onQueryChange,
                singleLine = true,
                textStyle = PcType.BodySmall.copy(color = PcColors.Ink, fontSize = 14.sp),
                cursorBrush = SolidColor(PcColors.Primary),
                modifier = Modifier.fillMaxWidth(),
            )
        }
        if (query.isNotEmpty()) {
            IconButton(
                onClick = onClear,
                modifier = Modifier.size(30.dp),
            ) {
                PcIcon(PcIcons.Close, "Clear search", size = 16.dp, tint = PcColors.InkSoft)
            }
        }
    }
}

private data class ReminderSections(
    val today: List<Reminder>,
    val overdue: List<Reminder>,
    val upcoming: List<Reminder>,
    val recurring: List<Reminder>,
    val done: List<Reminder>,
)

@Composable
private fun RemindersListView(
    reminders: List<Reminder>,
    isSearching: Boolean = false,
    onToggle: (Reminder) -> Unit,
    onInspect: (Reminder) -> Unit,
    onEdit: (Reminder) -> Unit,
) {
    val sections = remember(reminders) {
        val today = mutableListOf<Reminder>()
        val overdue = mutableListOf<Reminder>()
        val upcoming = mutableListOf<Reminder>()
        val recurring = mutableListOf<Reminder>()
        val done = mutableListOf<Reminder>()

        val now = Clock.System.now()
        val zone = TimeZone.currentSystemDefault()
        val todayDate = TimeSupport.today(zone)

        for (r in reminders) {
            if (r.rrule.isNullOrBlank()) {
                if (r.isCompleted) {
                    done.add(r)
                } else {
                    val instant = TimeSupport.parseInstantOrNull(r.dueAt)
                    val date = instant?.toLocalDateTime(zone)?.date
                    when {
                        date == todayDate -> today.add(r)
                        instant != null && instant.isBefore(now) -> overdue.add(r)
                        else -> upcoming.add(r)
                    }
                }
            } else {
                if (r.hasHitEndDate(now)) {
                    done.add(r)
                } else {
                    recurring.add(r)
                }
            }
        }

        done.sortByDescending { it.completedAt ?: it.dueAt }
        ReminderSections(
            today = today,
            overdue = overdue,
            upcoming = upcoming,
            recurring = recurring,
            done = done,
        )
    }

    val todayLabel = remember {
        TimeSupport.today().let {
            "${it.dayOfWeek.shortDisplayName} ${it.dayOfMonth} ${it.month.shortDisplayName}"
        }
    }

    LazyColumn(
        Modifier.fillMaxSize(),
        contentPadding = PaddingValues(start = 16.dp, end = 16.dp, top = 6.dp, bottom = 96.dp),
    ) {
        if (isSearching) {
            item(key = "search:summary", contentType = "summary") {
                Text(
                    if (reminders.size == 1) "1 matching reminder" else "${reminders.size} matching reminders",
                    color = PcColors.InkSoft,
                    style = PcType.Caption.copy(fontSize = 12.5.sp, fontWeight = FontWeight.Medium),
                    modifier = Modifier.padding(start = 4.dp, end = 4.dp, bottom = 14.dp),
                )
            }
        }

        var hasRenderedSection = false

        if (sections.today.isNotEmpty()) {
            reminderGroupItems(
                sectionKey = "today",
                title = "Today",
                trailing = todayLabel,
                reminders = sections.today,
                showDay = false,
                isRecurringGroup = false,
                topSpacing = if (hasRenderedSection) 18.dp else 0.dp,
                onToggle = onToggle,
                onInspect = onInspect,
                onEdit = onEdit,
            )
            hasRenderedSection = true
        }

        if (sections.overdue.isNotEmpty()) {
            reminderGroupItems(
                sectionKey = "overdue",
                title = "Overdue",
                reminders = sections.overdue,
                showDay = true,
                isRecurringGroup = false,
                topSpacing = if (hasRenderedSection) 18.dp else 0.dp,
                onToggle = onToggle,
                onInspect = onInspect,
                onEdit = onEdit,
            )
            hasRenderedSection = true
        }

        if (sections.upcoming.isNotEmpty()) {
            reminderGroupItems(
                sectionKey = "upcoming",
                title = "Upcoming",
                reminders = sections.upcoming,
                showDay = true,
                isRecurringGroup = false,
                topSpacing = if (hasRenderedSection) 18.dp else 0.dp,
                onToggle = onToggle,
                onInspect = onInspect,
                onEdit = onEdit,
            )
            hasRenderedSection = true
        }

        if (sections.recurring.isNotEmpty()) {
            reminderGroupItems(
                sectionKey = "recurring",
                title = "Recurring",
                trailing = "${sections.recurring.size} active",
                reminders = sections.recurring,
                showDay = false,
                isRecurringGroup = true,
                topSpacing = if (hasRenderedSection) 18.dp else 0.dp,
                onToggle = onToggle,
                onInspect = onInspect,
                onEdit = onEdit,
            )
            hasRenderedSection = true
        }

        if (sections.done.isNotEmpty()) {
            reminderGroupItems(
                sectionKey = "done",
                title = "Done",
                reminders = sections.done,
                showDay = true,
                isRecurringGroup = false,
                topSpacing = if (hasRenderedSection) 18.dp else 0.dp,
                onToggle = onToggle,
                onInspect = onInspect,
                onEdit = onEdit,
            )
        }
    }
}

private data class ParsedCalendarReminder(
    val reminder: Reminder,
    val seriesStart: LocalDate,
    val untilDate: LocalDate?,
)

private enum class CalendarViewMode {
    Days,
    Months,
    Years,
}

@Composable
private fun RemindersCalendarView(
    reminders: List<Reminder>,
    isSearching: Boolean = false,
    onToggle: (Reminder) -> Unit,
    onInspect: (Reminder) -> Unit,
    onEdit: (Reminder) -> Unit,
) {
    var viewMonth by remember { mutableStateOf(YearMonth.now()) }
    var selectedDate by remember { mutableStateOf<LocalDate?>(TimeSupport.today()) }
    var viewMode by remember { mutableStateOf(CalendarViewMode.Days) }
    var pickerYear by remember(viewMonth) { mutableIntStateOf(viewMonth.year) }
    var decadeStart by remember(pickerYear) { mutableIntStateOf((pickerYear / 12) * 12) }

    val zone = TimeZone.currentSystemDefault()
    val parsedReminders = remember(reminders, zone) {
        reminders.mapNotNull { r ->
            val seriesStart = TimeSupport.parseInstantOrNull(r.dueAt)
                ?.toLocalDateTime(zone)?.date ?: return@mapNotNull null
            val untilDate = r.recurrenceUntil?.let {
                TimeSupport.parseInstantOrNull(it)?.toLocalDateTime(zone)?.date
            }
            ParsedCalendarReminder(r, seriesStart, untilDate)
        }
    }

    val filteredCalendarReminders = remember(parsedReminders, viewMonth, selectedDate) {
        val filterDate = selectedDate
        if (filterDate != null) {
            parsedReminders.mapNotNull { entry ->
                if (entry.untilDate != null && filterDate > entry.untilDate) return@mapNotNull null
                if (occursOn(entry.reminder.rrule, entry.seriesStart, filterDate)) entry.reminder else null
            }
        } else {
            val daysInMonth = viewMonth.lengthOfMonth()
            parsedReminders.mapNotNull { entry ->
                val matches = (1..daysInMonth).any { day ->
                    val date = viewMonth.atDay(day)
                    if (entry.untilDate != null && date > entry.untilDate) false
                    else occursOn(entry.reminder.rrule, entry.seriesStart, date)
                }
                if (matches) entry.reminder else null
            }
        }
    }

    val density = LocalDensity.current
    val swipeThresholdPx = with(density) { 40.dp.toPx() }
    var totalDragX by remember { mutableFloatStateOf(0f) }

    val calendarSwipeModifier = Modifier.pointerInput(viewMode, viewMonth, pickerYear, decadeStart) {
        detectHorizontalDragGestures(
            onDragStart = {
                totalDragX = 0f
            },
            onHorizontalDrag = { change, dragAmount ->
                change.consume()
                totalDragX += dragAmount
            },
            onDragEnd = {
                if (totalDragX < -swipeThresholdPx) {
                    when (viewMode) {
                        CalendarViewMode.Days -> {
                            viewMonth = viewMonth.plusMonths(1)
                            if (selectedDate?.let { YearMonth.from(it) != viewMonth } == true) {
                                selectedDate = null
                            }
                        }
                        CalendarViewMode.Months -> pickerYear++
                        CalendarViewMode.Years -> decadeStart += 12
                    }
                } else if (totalDragX > swipeThresholdPx) {
                    when (viewMode) {
                        CalendarViewMode.Days -> {
                            viewMonth = viewMonth.minusMonths(1)
                            if (selectedDate?.let { YearMonth.from(it) != viewMonth } == true) {
                                selectedDate = null
                            }
                        }
                        CalendarViewMode.Months -> pickerYear--
                        CalendarViewMode.Years -> decadeStart -= 12
                    }
                }
                totalDragX = 0f
            },
            onDragCancel = {
                totalDragX = 0f
            },
        )
    }

    val isLandscape = LocalIsLandscape.current
    val dayCellHeight = if (isLandscape) 34.dp else 40.dp
    val dayCircleSize = if (isLandscape) 32.dp else 36.dp

    val calendarCard: @Composable () -> Unit = {
        PcCard(Modifier.fillMaxWidth()) {
            Column(Modifier.padding(if (isLandscape) 10.dp else 14.dp)) {
                    // Month navigation header
                    Row(
                        Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.SpaceBetween,
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        Row(
                            modifier = Modifier.weight(1f, fill = false),
                            verticalAlignment = Alignment.CenterVertically,
                        ) {
                            Box(
                                Modifier
                                    .size(36.dp)
                                    .clip(CircleShape)
                                    .clickable {
                                        when (viewMode) {
                                            CalendarViewMode.Days -> {
                                                viewMonth = viewMonth.minusMonths(1)
                                                if (selectedDate?.let { YearMonth.from(it) != viewMonth } == true) {
                                                    selectedDate = null
                                                }
                                            }
                                            CalendarViewMode.Months -> pickerYear--
                                            CalendarViewMode.Years -> decadeStart -= 12
                                        }
                                    },
                                contentAlignment = Alignment.Center,
                            ) {
                                PcIcon(
                                    PcIcons.ChevronRight,
                                    contentDescription = when (viewMode) {
                                        CalendarViewMode.Days -> "Previous month"
                                        CalendarViewMode.Months -> "Previous year"
                                        CalendarViewMode.Years -> "Previous decade"
                                    },
                                    size = 20.dp,
                                    modifier = Modifier.graphicsLayer { rotationZ = 180f },
                                    tint = PcColors.Ink,
                                )
                            }

                            Row(
                                verticalAlignment = Alignment.CenterVertically,
                                modifier = Modifier
                                    .weight(1f, fill = false)
                                    .clip(RoundedCornerShape(8.dp))
                                    .clickable {
                                        when (viewMode) {
                                            CalendarViewMode.Days -> {
                                                pickerYear = viewMonth.year
                                                decadeStart = (pickerYear / 12) * 12
                                                viewMode = CalendarViewMode.Months
                                            }
                                            CalendarViewMode.Months -> {
                                                decadeStart = (pickerYear / 12) * 12
                                                viewMode = CalendarViewMode.Years
                                            }
                                            CalendarViewMode.Years -> {
                                                viewMode = CalendarViewMode.Months
                                            }
                                        }
                                    }
                                    .padding(horizontal = 6.dp, vertical = 4.dp),
                            ) {
                                Text(
                                    text = when (viewMode) {
                                        CalendarViewMode.Days -> "${viewMonth.month.fullDisplayName} ${viewMonth.year}"
                                        CalendarViewMode.Months -> pickerYear.toString()
                                        CalendarViewMode.Years -> "$decadeStart - ${decadeStart + 11}"
                                    },
                                    modifier = Modifier.weight(1f, fill = false),
                                    color = PcColors.Ink,
                                    style = PcType.Heading.copy(fontSize = 17.sp),
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis,
                                )
                                Spacer(Modifier.width(4.dp))
                                PcIcon(
                                    id = if (viewMode == CalendarViewMode.Years) PcIcons.ExpandLess else PcIcons.ExpandMore,
                                    contentDescription = "Switch calendar view",
                                    size = 18.dp,
                                    tint = PcColors.Primary,
                                )
                            }

                            Box(
                                Modifier
                                    .size(36.dp)
                                    .clip(CircleShape)
                                    .clickable {
                                        when (viewMode) {
                                            CalendarViewMode.Days -> {
                                                viewMonth = viewMonth.plusMonths(1)
                                                if (selectedDate?.let { YearMonth.from(it) != viewMonth } == true) {
                                                    selectedDate = null
                                                }
                                            }
                                            CalendarViewMode.Months -> pickerYear++
                                            CalendarViewMode.Years -> decadeStart += 12
                                        }
                                    },
                                contentAlignment = Alignment.Center,
                            ) {
                                PcIcon(
                                    PcIcons.ChevronRight,
                                    contentDescription = when (viewMode) {
                                        CalendarViewMode.Days -> "Next month"
                                        CalendarViewMode.Months -> "Next year"
                                        CalendarViewMode.Years -> "Next decade"
                                    },
                                    size = 20.dp,
                                    tint = PcColors.Ink,
                                )
                            }
                        }

                        TextButton(
                            onClick = {
                                val now = TimeSupport.today()
                                pickerYear = now.year
                                decadeStart = (now.year / 12) * 12
                                viewMonth = YearMonth.now()
                                selectedDate = now
                                viewMode = CalendarViewMode.Days
                            },
                        ) {
                            Text("Today", color = PcColors.Primary, style = PcType.BodyStrong)
                        }
                    }

                    Spacer(Modifier.height(10.dp))

                    Box(
                        modifier = Modifier
                            .fillMaxWidth()
                            .clipToBounds()
                            .then(calendarSwipeModifier),
                    ) {
                        AnimatedContent(
                            targetState = viewMode,
                            transitionSpec = {
                                fadeIn(animationSpec = tween(220)) togetherWith fadeOut(animationSpec = tween(180))
                            },
                            label = "CalendarViewModeTransition",
                        ) { mode ->
                            when (mode) {
                                CalendarViewMode.Days -> {
                                    Column {
                                        // Weekday headers
                                        Row(
                                            Modifier.fillMaxWidth(),
                                            horizontalArrangement = Arrangement.SpaceBetween,
                                        ) {
                                            listOf("M", "T", "W", "T", "F", "S", "S").forEach { initial ->
                                                Box(
                                                    Modifier.weight(1f),
                                                    contentAlignment = Alignment.Center,
                                                ) {
                                                    Text(
                                                        initial,
                                                        color = PcColors.InkFaint,
                                                        style = PcType.Caption.copy(fontWeight = FontWeight.SemiBold),
                                                    )
                                                }
                                            }
                                        }

                                        Spacer(Modifier.height(8.dp))

                                        AnimatedContent(
                                            targetState = viewMonth,
                                            transitionSpec = {
                                                if (targetState.isAfter(initialState)) {
                                                    (slideInHorizontally { width -> width } + fadeIn(animationSpec = tween(220))).togetherWith(
                                                        slideOutHorizontally { width -> -width } + fadeOut(animationSpec = tween(180)),
                                                    )
                                                } else {
                                                    (slideInHorizontally { width -> -width } + fadeIn(animationSpec = tween(220))).togetherWith(
                                                        slideOutHorizontally { width -> width } + fadeOut(animationSpec = tween(180)),
                                                    )
                                                }
                                            },
                                            label = "CalendarDaysTransition",
                                        ) { currentMonth ->
                                            val firstDay = currentMonth.atDay(1)
                                            val daysInMonth = currentMonth.lengthOfMonth()
                                            val startOffset = (firstDay.dayOfWeek.isoNumber + 6) % 7
                                            val totalSlots = ((startOffset + daysInMonth + 6) / 7) * 7
                                            val today = TimeSupport.today()

                                            val eventDaysInMonth = remember(parsedReminders, currentMonth) {
                                                buildSet {
                                                    for (day in 1..daysInMonth) {
                                                        val date = currentMonth.atDay(day)
                                                        val hasAny = parsedReminders.any { entry ->
                                                            if (entry.untilDate != null && date > entry.untilDate) return@any false
                                                            occursOn(entry.reminder.rrule, entry.seriesStart, date)
                                                        }
                                                        if (hasAny) add(day)
                                                    }
                                                }
                                            }

                                            Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                                                for (week in 0 until totalSlots / 7) {
                                                    Row(
                                                        Modifier.fillMaxWidth(),
                                                        horizontalArrangement = Arrangement.SpaceBetween,
                                                    ) {
                                                        for (dayCol in 0..6) {
                                                            val slot = week * 7 + dayCol
                                                            val dayNum = slot - startOffset + 1

                                                            if (dayNum in 1..daysInMonth) {
                                                                val date = currentMonth.atDay(dayNum)
                                                                val isCurrent = date == today
                                                                val isPicked = date == selectedDate
                                                                val hasEvents = dayNum in eventDaysInMonth

                                                                Box(
                                                                    Modifier
                                                                        .weight(1f)
                                                                        .height(dayCellHeight)
                                                                        .clickable {
                                                                            selectedDate = if (selectedDate == date) null else date
                                                                        },
                                                                    contentAlignment = Alignment.Center,
                                                                ) {
                                                                    Box(
                                                                        Modifier
                                                                            .size(dayCircleSize)
                                                                            .clip(CircleShape)
                                                                            .then(
                                                                                when {
                                                                                    isPicked -> Modifier.background(PcColors.Primary)
                                                                                    isCurrent -> Modifier.border(1.5.dp, PcColors.Primary, CircleShape)
                                                                                    else -> Modifier
                                                                                },
                                                                            ),
                                                                        contentAlignment = Alignment.Center,
                                                                    ) {
                                                                        Column(
                                                                            horizontalAlignment = Alignment.CenterHorizontally,
                                                                            verticalArrangement = Arrangement.Center,
                                                                        ) {
                                                                            Text(
                                                                                dayNum.toString(),
                                                                                color = when {
                                                                                    isPicked -> Color.White
                                                                                    isCurrent -> PcColors.Primary
                                                                                    else -> PcColors.Ink
                                                                                },
                                                                                style = PcType.BodySmall.copy(
                                                                                    fontSize = if (isLandscape) 12.5.sp else 13.5.sp,
                                                                                    fontWeight = if (isPicked || isCurrent) FontWeight.SemiBold else FontWeight.Normal,
                                                                                ),
                                                                            )

                                                                            if (hasEvents) {
                                                                                Box(
                                                                                    Modifier
                                                                                        .padding(top = 1.dp)
                                                                                        .size(4.dp)
                                                                                        .clip(CircleShape)
                                                                                        .background(if (isPicked) Color.White else PcColors.Primary),
                                                                                )
                                                                            }
                                                                        }
                                                                    }
                                                                }
                                                            } else {
                                                                Box(Modifier.weight(1f).height(dayCellHeight))
                                                            }
                                                        }
                                                    }
                                                }
                                            }
                                        }
                                    }
                                }

                                CalendarViewMode.Months -> {
                                    AnimatedContent(
                                        targetState = pickerYear,
                                        transitionSpec = {
                                            if (targetState > initialState) {
                                                (slideInHorizontally { width -> width } + fadeIn(animationSpec = tween(220))).togetherWith(
                                                    slideOutHorizontally { width -> -width } + fadeOut(animationSpec = tween(180)),
                                                )
                                            } else {
                                                (slideInHorizontally { width -> -width } + fadeIn(animationSpec = tween(220))).togetherWith(
                                                    slideOutHorizontally { width -> width } + fadeOut(animationSpec = tween(180)),
                                                )
                                            }
                                        },
                                        label = "CalendarMonthsTransition",
                                    ) { yearForMonths ->
                                        CalendarMonthsGrid(
                                            pickerYear = yearForMonths,
                                            selectedMonth = viewMonth,
                                            onMonthSelected = { selectedM ->
                                                viewMonth = YearMonth.of(yearForMonths, selectedM)
                                                if (selectedDate?.let { YearMonth.from(it) != viewMonth } == true) {
                                                    selectedDate = null
                                                }
                                                viewMode = CalendarViewMode.Days
                                            },
                                            onBackToCalendar = {
                                                viewMode = CalendarViewMode.Days
                                            },
                                        )
                                    }
                                }

                                CalendarViewMode.Years -> {
                                    AnimatedContent(
                                        targetState = decadeStart,
                                        transitionSpec = {
                                            if (targetState > initialState) {
                                                (slideInHorizontally { width -> width } + fadeIn(animationSpec = tween(220))).togetherWith(
                                                    slideOutHorizontally { width -> -width } + fadeOut(animationSpec = tween(180)),
                                                )
                                            } else {
                                                (slideInHorizontally { width -> -width } + fadeIn(animationSpec = tween(220))).togetherWith(
                                                    slideOutHorizontally { width -> width } + fadeOut(animationSpec = tween(180)),
                                                )
                                            }
                                        },
                                        label = "CalendarYearsTransition",
                                    ) { currentDecadeStart ->
                                        CalendarYearsGrid(
                                            decadeStart = currentDecadeStart,
                                            selectedYear = pickerYear,
                                            onYearSelected = { chosenYear ->
                                                pickerYear = chosenYear
                                                viewMode = CalendarViewMode.Months
                                            },
                                            onBackToCalendar = {
                                                viewMode = CalendarViewMode.Days
                                            },
                                        )
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }

    val filterDate = selectedDate
    val calTitle = if (filterDate != null) {
        "Reminders on ${AppViewModel.describeDay(filterDate)}"
    } else {
        "All reminders in ${viewMonth.month.fullDisplayName}"
    }

    val listContent: LazyListScope.() -> Unit = {
        if (filteredCalendarReminders.isEmpty()) {
            item(key = "calendar:empty", contentType = "empty") {
                PcCard(Modifier.fillMaxWidth()) {
                    Column(
                        Modifier.padding(24.dp).fillMaxWidth(),
                        horizontalAlignment = Alignment.CenterHorizontally,
                    ) {
                        Text(
                            if (isSearching) "No matching reminders" else "No reminders scheduled",
                            color = PcColors.InkSoft,
                            style = PcType.BodySmall,
                        )
                    }
                }
            }
        } else {
            reminderGroupItems(
                sectionKey = "calendar",
                title = calTitle,
                reminders = filteredCalendarReminders,
                showDay = filterDate == null,
                isRecurringGroup = false,
                topSpacing = 0.dp,
                onToggle = onToggle,
                onInspect = onInspect,
                onEdit = onEdit,
            )
        }
    }

    if (isLandscape) {
        Row(Modifier.fillMaxSize()) {
            Box(
                Modifier
                    .width(318.dp)
                    .fillMaxHeight()
                    .verticalScroll(rememberScrollState())
                    .padding(start = 16.dp, top = 4.dp, bottom = 16.dp),
            ) {
                calendarCard()
            }
            LazyColumn(
                Modifier.weight(1f).fillMaxHeight(),
                contentPadding = PaddingValues(start = 12.dp, end = 16.dp, top = 4.dp, bottom = 84.dp),
                verticalArrangement = Arrangement.spacedBy(12.dp),
                content = listContent,
            )
        }
    } else {
        LazyColumn(
            Modifier.fillMaxSize(),
            contentPadding = PaddingValues(start = 16.dp, end = 16.dp, top = 6.dp, bottom = 96.dp),
            verticalArrangement = Arrangement.spacedBy(16.dp),
        ) {
            item { calendarCard() }
            listContent()
        }
    }
}

@Composable
private fun CalendarMonthsGrid(
    pickerYear: Int,
    selectedMonth: YearMonth,
    onMonthSelected: (Month) -> Unit,
    onBackToCalendar: () -> Unit,
) {
    val now = TimeSupport.today()
    val allMonths = Month.entries

    Column(
        Modifier.fillMaxWidth(),
        verticalArrangement = Arrangement.spacedBy(8.dp),
    ) {
        for (row in 0 until 4) {
            Row(
                Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.spacedBy(8.dp),
            ) {
                for (col in 0 until 3) {
                    val month = allMonths[row * 3 + col]
                    val isPicked = pickerYear == selectedMonth.year && month == selectedMonth.month
                    val isCurrent = pickerYear == now.year && month == now.month

                    Box(
                        Modifier
                            .weight(1f)
                            .height(42.dp)
                            .clip(RoundedCornerShape(8.dp))
                            .then(
                                when {
                                    isPicked -> Modifier.background(PcColors.Primary)
                                    isCurrent -> Modifier
                                        .background(PcColors.PrimaryTint)
                                        .border(1.5.dp, PcColors.Primary, RoundedCornerShape(8.dp))
                                    else -> Modifier
                                        .background(PcColors.Surface)
                                        .border(1.dp, PcColors.Border, RoundedCornerShape(8.dp))
                                },
                            )
                            .clickable { onMonthSelected(month) },
                        contentAlignment = Alignment.Center,
                    ) {
                        Text(
                            month.shortDisplayName,
                            color = when {
                                isPicked -> Color.White
                                isCurrent -> PcColors.Primary
                                else -> PcColors.Ink
                            },
                            style = PcType.BodySmall.copy(
                                fontWeight = if (isPicked || isCurrent) FontWeight.SemiBold else FontWeight.Normal,
                            ),
                        )
                    }
                }
            }
        }

        Spacer(Modifier.height(4.dp))

        Box(
            Modifier.fillMaxWidth(),
            contentAlignment = Alignment.Center,
        ) {
            TextButton(onClick = onBackToCalendar) {
                Text(
                    "Back to calendar",
                    color = PcColors.Primary,
                    style = PcType.Caption.copy(fontWeight = FontWeight.SemiBold),
                )
            }
        }
    }
}

@Composable
private fun CalendarYearsGrid(
    decadeStart: Int,
    selectedYear: Int,
    onYearSelected: (Int) -> Unit,
    onBackToCalendar: () -> Unit,
) {
    val currentYear = TimeSupport.today().year

    Column(
        Modifier.fillMaxWidth(),
        verticalArrangement = Arrangement.spacedBy(8.dp),
    ) {
        for (row in 0 until 4) {
            Row(
                Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.spacedBy(8.dp),
            ) {
                for (col in 0 until 3) {
                    val year = decadeStart + row * 3 + col
                    val isPicked = year == selectedYear
                    val isCurrent = year == currentYear

                    Box(
                        Modifier
                            .weight(1f)
                            .height(42.dp)
                            .clip(RoundedCornerShape(8.dp))
                            .then(
                                when {
                                    isPicked -> Modifier.background(PcColors.Primary)
                                    isCurrent -> Modifier
                                        .background(PcColors.PrimaryTint)
                                        .border(1.5.dp, PcColors.Primary, RoundedCornerShape(8.dp))
                                    else -> Modifier
                                        .background(PcColors.Surface)
                                        .border(1.dp, PcColors.Border, RoundedCornerShape(8.dp))
                                },
                            )
                            .clickable { onYearSelected(year) },
                        contentAlignment = Alignment.Center,
                    ) {
                        Text(
                            year.toString(),
                            color = when {
                                isPicked -> Color.White
                                isCurrent -> PcColors.Primary
                                else -> PcColors.Ink
                            },
                            style = PcType.BodySmall.copy(
                                fontWeight = if (isPicked || isCurrent) FontWeight.SemiBold else FontWeight.Normal,
                            ),
                        )
                    }
                }
            }
        }

        Spacer(Modifier.height(4.dp))

        Box(
            Modifier.fillMaxWidth(),
            contentAlignment = Alignment.Center,
        ) {
            TextButton(onClick = onBackToCalendar) {
                Text(
                    "Back to calendar",
                    color = PcColors.Primary,
                    style = PcType.Caption.copy(fontWeight = FontWeight.SemiBold),
                )
            }
        }
    }
}

private fun LazyListScope.reminderGroupItems(
    sectionKey: String,
    title: String,
    reminders: List<Reminder>,
    showDay: Boolean,
    isRecurringGroup: Boolean = false,
    topSpacing: androidx.compose.ui.unit.Dp = 0.dp,
    onToggle: (Reminder) -> Unit,
    onInspect: (Reminder) -> Unit,
    onEdit: (Reminder) -> Unit,
    trailing: String? = null,
) {
    item(key = "$sectionKey:header", contentType = "groupHeader") {
        Row(
            Modifier
                .fillMaxWidth()
                .padding(start = 2.dp, end = 2.dp, top = topSpacing, bottom = 10.dp),
            horizontalArrangement = Arrangement.SpaceBetween,
            verticalAlignment = Alignment.Bottom,
        ) {
            SectionLabel(title, Modifier.weight(1f).padding(end = 8.dp))
            if (trailing != null) Caption(trailing)
        }
    }

    val lastIndex = reminders.lastIndex
    itemsIndexed(
        items = reminders,
        key = { _, reminder -> "$sectionKey:${reminder.id}" },
        contentType = { _, _ -> "reminderRow" },
    ) { index, reminder ->
        val isFirst = index == 0
        val isLast = index == lastIndex
        val outerTop = if (isFirst) 14.dp else 0.dp
        val outerBottom = if (isLast) 14.dp else 0.dp
        val innerTop = if (isFirst) 13.dp else 0.dp
        val innerBottom = if (isLast) 13.dp else 0.dp
        val outerShape = RoundedCornerShape(
            topStart = outerTop,
            topEnd = outerTop,
            bottomStart = outerBottom,
            bottomEnd = outerBottom,
        )
        val innerShape = RoundedCornerShape(
            topStart = innerTop,
            topEnd = innerTop,
            bottomStart = innerBottom,
            bottomEnd = innerBottom,
        )

        Box(
            Modifier
                .fillMaxWidth()
                .clip(outerShape)
                .background(PcColors.Border)
                .padding(
                    start = 1.dp,
                    end = 1.dp,
                    top = if (isFirst) 1.dp else 0.dp,
                    bottom = if (isLast) 1.dp else 0.dp,
                ),
        ) {
            Column(
                Modifier
                    .fillMaxWidth()
                    .clip(innerShape)
                    .background(PcColors.Surface),
            ) {
                if (index > 0) RowDivider()
                ReminderRow(
                    reminder = reminder,
                    showDay = showDay,
                    isRecurring = isRecurringGroup || !reminder.rrule.isNullOrBlank(),
                    onToggle = { onToggle(reminder) },
                    onClick = { onInspect(reminder) },
                    onEdit = { onEdit(reminder) },
                )
            }
        }
    }
}

@Composable
private fun ReminderRow(
    reminder: Reminder,
    showDay: Boolean,
    isRecurring: Boolean = false,
    onToggle: () -> Unit,
    onClick: () -> Unit,
    onEdit: () -> Unit,
) {
    val done = if (isRecurring) reminder.hasHitEndDate() else reminder.isCompleted
    val is24Hour = rememberIs24HourFormat()

    val offsetMinutes = if (reminder.isFromGoogleCalendar && (reminder.eventOffsetMinutes ?: 0) > 0) {
        reminder.eventOffsetMinutes
    } else {
        null
    }

    val subtitle = remember(reminder.id, reminder.rrule, reminder.dueAt, reminder.completedAt, offsetMinutes, isRecurring, done, is24Hour) {
        val parts = mutableListOf<String>()
        if (offsetMinutes != null) {
            val dueInstant = TimeSupport.parseInstantOrNull(reminder.dueAt)
            if (dueInstant != null) {
                val zone = TimeZone.currentSystemDefault()
                val dueLocal = dueInstant.toLocalDateTime(zone)
                val eventInstant = Instant.fromEpochSeconds(dueInstant.epochSeconds + offsetMinutes * 60L)
                val eventLocal = eventInstant.toLocalDateTime(zone)
                val offsetLabel = formatEventOffsetLabel(offsetMinutes)
                if (isRecurring) {
                    if (eventLocal.date == dueLocal.date) {
                        describeRecurrence(reminder.rrule, eventInstant.toString(), is24Hour)?.let { parts.add("Event: $it") }
                        parts.add("Alert $offsetLabel before")
                    } else {
                        describeRecurrence(reminder.rrule, reminder.dueAt, is24Hour)?.let { parts.add(it) }
                        parts.add("Event ${AppViewModel.formatLocalTime(eventLocal.time, is24Hour)}")
                    }
                } else {
                    val eventTimeStr = AppViewModel.formatLocalTime(eventLocal.time, is24Hour)
                    if (eventLocal.date == dueLocal.date) {
                        parts.add("Event $eventTimeStr")
                    } else {
                        parts.add("Event ${AppViewModel.formatDay(eventInstant.toString(), zone)} $eventTimeStr")
                    }
                }
            } else if (isRecurring) {
                describeRecurrence(reminder.rrule, reminder.dueAt, is24Hour)?.let { parts.add(it) }
            }
        } else if (isRecurring) {
            describeRecurrence(reminder.rrule, reminder.dueAt, is24Hour)?.let { parts.add(it) }
            if (reminder.completedAt != null) {
                parts.add("Last ran: ${AppViewModel.formatInstant(reminder.completedAt, is24Hour)}")
            }
        } else if (done && reminder.completedAt != null) {
            parts.add("Done ${AppViewModel.formatLogTime(reminder.completedAt, is24Hour)}")
        }
        parts.joinToString(" · ")
    }
    val timeText = remember(reminder.dueAt, is24Hour) {
        AppViewModel.formatTime(reminder.dueAt, is24Hour)
    }
    val dayText = remember(reminder.dueAt, showDay, isRecurring) {
        if (showDay && !isRecurring) AppViewModel.formatDay(reminder.dueAt) else null
    }
    val accentColor = remember(reminder.colorHex) {
        parseHexColorOrNull(reminder.colorHex) ?: GoogleCalendarDefaultColor
    }

    Row(
        Modifier
            .fillMaxWidth()
            .height(IntrinsicSize.Min)
            .clickable(onClick = onClick)
            .padding(horizontal = 14.dp, vertical = 12.dp),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(10.dp),
    ) {
        if (reminder.isFromGoogleCalendar) {
            Box(
                Modifier
                    .width(3.5.dp)
                    .fillMaxHeight()
                    .padding(vertical = 2.dp)
                    .clip(RoundedCornerShape(2.dp))
                    .background(if (done) accentColor.copy(alpha = 0.45f) else accentColor),
            )
        }

        if (isRecurring) {
            val ended = reminder.hasHitEndDate()
            Box(
                Modifier
                    .size(24.dp)
                    .clip(CircleShape)
                    .background(if (ended) PcColors.OnlineBg else PcColors.Track)
                    .clickable(onClick = onClick),
                contentAlignment = Alignment.Center,
            ) {
                PcIcon(
                    PcIcons.EventRepeat,
                    if (ended) "Ended recurring reminder" else "Recurring reminder",
                    size = 14.dp,
                    tint = if (ended) PcColors.OnlineInk else PcColors.Primary,
                )
            }
        } else {
            PcCheck(checked = done, round = true, onClick = onToggle)
        }

        Column(Modifier.weight(1f)) {
            Text(
                reminder.body,
                color = if (done) PcColors.InkFaint else PcColors.Ink,
                style = PcType.Body.copy(fontSize = 15.sp, lineHeight = 20.sp),
                textDecoration = if (done) TextDecoration.LineThrough else null,
                maxLines = 3,
                overflow = TextOverflow.Ellipsis,
            )

            if (subtitle.isNotEmpty()) {
                Spacer(Modifier.height(2.dp))
                Caption(subtitle)
            }
        }

        Column(horizontalAlignment = Alignment.End) {
            Row(
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(4.dp),
            ) {
                if (reminder.isFromGoogleCalendar) {
                    PcIcon(
                        PcIcons.GoogleCalendar,
                        "From Google Calendar",
                        size = 13.dp,
                        tint = Color.Unspecified,
                    )
                }
                Text(
                    timeText,
                    color = if (done) PcColors.InkFaint else PcColors.Ink,
                    style = PcType.TimeLabel,
                    maxLines = 1,
                )
            }
            if (dayText != null) Caption(dayText)
        }
    }
}

@Composable
private fun NothingScheduled(modifier: Modifier = Modifier) {
    Column(
        modifier.padding(32.dp),
        horizontalAlignment = Alignment.CenterHorizontally,
        verticalArrangement = Arrangement.Center,
    ) {
        PcIcon(PcIcons.EventAvailable, null, size = 36.dp, tint = PcColors.InkDisabled)
        Spacer(Modifier.height(12.dp))
        Text("No reminders yet", color = PcColors.Ink, style = PcType.BodyStrong)
        Spacer(Modifier.height(6.dp))
        Text(
            "A reminder appears full-screen on the PC you are sitting at, at the time you choose.",
            color = PcColors.InkFaint,
            style = PcType.Caption,
            textAlign = TextAlign.Center,
        )
    }
}

@OptIn(ExperimentalLayoutApi::class)
@Composable
internal fun ReminderDetailDialog(
    reminder: Reminder,
    devices: List<Device> = emptyList(),
    remindersTargetable: Boolean = false,
    viewModel: AppViewModel? = null,
    onDismiss: () -> Unit,
    onToggleComplete: (() -> Unit)? = null,
    onEdit: () -> Unit,
    onCancelFuture: (() -> Unit)? = null,
    onDelete: () -> Unit,
) {
    val is24Hour = rememberIs24HourFormat()
    val uriHandler = LocalUriHandler.current
    val isRecurring = !reminder.rrule.isNullOrBlank()
    val googleAccentColor = remember(reminder.colorHex) {
        parseHexColorOrNull(reminder.colorHex) ?: GoogleCalendarDefaultColor
    }
    val googleUrl = reminder.externalUrl?.takeIf { it.startsWith("https://", ignoreCase = true) }
    val scope = rememberCoroutineScope()

    var occurrences by remember(reminder.id) { mutableStateOf<List<ReminderOccurrenceResponse>>(emptyList()) }
    var oldestFirst by rememberSaveable { mutableStateOf(true) }
    val displayedOccurrences = remember(occurrences, oldestFirst) {
        AppViewModel.sortOccurrences(occurrences, oldestFirst)
    }
    var isLoadingOccurrences by remember(reminder.id) { mutableStateOf(isRecurring) }
    var editingOccurrence by remember(reminder.id) { mutableStateOf<ReminderOccurrenceResponse?>(null) }
    var editText by remember(reminder.id) { mutableStateOf("") }
    var occurrenceUndoMessage by remember(reminder.id) { mutableStateOf<String?>(null) }
    var occurrenceUndoAction by remember(reminder.id) { mutableStateOf<(suspend () -> Unit)?>(null) }

    LaunchedEffect(reminder.id, reminder.rrule, reminder.dueAt) {
        if (isRecurring && viewModel != null) {
            val hadExisting = occurrences.isNotEmpty()
            if (!hadExisting) {
                isLoadingOccurrences = true
            }
            val fetched = viewModel.getOccurrences(reminder)
            val untilLimit = AppViewModel.parseInstantOrNull(reminder.recurrenceUntil)
            val preserved = occurrences.filter { prev ->
                val prevInstant = AppViewModel.parseInstantOrNull(prev.occursAt)
                val withinUntil = untilLimit == null || prevInstant == null || !prevInstant.isAfter(untilLimit)
                withinUntil && fetched.none { AppViewModel.sameOccurrenceInstant(it.occursAt, prev.occursAt) }
            }
            occurrences = AppViewModel.sortOccurrencesOldestToNewest(fetched + preserved)
            isLoadingOccurrences = false
        }
    }

    val statusLabel: String
    val statusTone: Tone
    if (isRecurring) {
        if (reminder.hasHitEndDate()) {
            statusLabel = "Ended"
            statusTone = Tone.Neutral
        } else {
            statusLabel = "Active · Recurring"
            statusTone = Tone.Good
        }
    } else {
        when {
            reminder.isCompleted -> {
                statusLabel = "Completed"
                statusTone = Tone.Good
            }
            AppViewModel.isPast(reminder.dueAt) -> {
                statusLabel = "Overdue"
                statusTone = Tone.Bad
            }
            else -> {
                statusLabel = "Scheduled · One-time"
                statusTone = Tone.Neutral
            }
        }
    }

    val targetSummary = remember(reminder.deviceIds, devices, remindersTargetable) {
        val ids = reminder.deviceIds
        if (ids.isNullOrEmpty()) {
            "All PCs"
        } else {
            val names = ids.mapNotNull { id -> devices.firstOrNull { it.id == id }?.displayName }
            if (names.isNotEmpty()) names.joinToString(", ") else "${ids.size} selected PC(s)"
        }
    }

    AlertDialog(
        onDismissRequest = onDismiss,
        properties = DialogProperties(usePlatformDefaultWidth = false),
        modifier = Modifier.fillMaxWidth(0.92f).widthIn(max = 460.dp),
        containerColor = PcColors.Surface,
        shape = PcShapes.Dialog,
        title = {
            val statusDot = when (statusTone) {
                Tone.Good -> PcColors.OnlineDot
                Tone.Bad -> PcColors.Danger
                Tone.Neutral -> PcColors.InkDisabled
            }
            val statusInk = when (statusTone) {
                Tone.Good -> PcColors.OnlineInk
                Tone.Bad -> PcColors.DangerInk
                Tone.Neutral -> PcColors.InkSoft
            }
            val statusBg = when (statusTone) {
                Tone.Good -> PcColors.OnlineBg
                Tone.Bad -> PcColors.DangerBg
                Tone.Neutral -> PcColors.Track
            }
            Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                Text(reminder.body, color = PcColors.Ink, style = PcType.Heading)
                FlowRow(
                    horizontalArrangement = Arrangement.spacedBy(6.dp),
                    verticalArrangement = Arrangement.spacedBy(6.dp),
                ) {
                    StatusPill(text = statusLabel, ink = statusInk, background = statusBg, dot = statusDot)
                    if (reminder.isFromGoogleCalendar) {
                        Row(
                            modifier = Modifier
                                .height(28.dp)
                                .clip(PcShapes.Pill)
                                .background(PcColors.Track)
                                .padding(horizontal = 9.dp),
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(5.dp),
                        ) {
                            PcIcon(
                                PcIcons.GoogleCalendar,
                                contentDescription = null,
                                size = 14.dp,
                                tint = Color.Unspecified,
                            )
                            Box(
                                Modifier
                                    .size(7.dp)
                                    .clip(CircleShape)
                                    .background(googleAccentColor),
                            )
                            Text(
                                "Google Calendar",
                                color = PcColors.InkSoft,
                                style = PcType.Label,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis,
                            )
                        }
                    }
                }
            }
        },
        text = {
            val showTargets = remindersTargetable || !reminder.deviceIds.isNullOrEmpty() || devices.isNotEmpty()
            val completedMoment = reminder.completedAt?.let {
                AppViewModel.formatOccurrenceMoment(it, is24Hour = is24Hour, compact = true)
            }
            val offsetMinutes = if (reminder.isFromGoogleCalendar && (reminder.eventOffsetMinutes ?: 0) > 0) {
                reminder.eventOffsetMinutes
            } else {
                null
            }
            val dueInstant = TimeSupport.parseInstantOrNull(reminder.dueAt)
            val zone = TimeZone.currentSystemDefault()

            val (scheduleHeadline, scheduleSubline) = if (offsetMinutes != null && dueInstant != null) {
                val dueLocal = dueInstant.toLocalDateTime(zone)
                val eventInstant = Instant.fromEpochSeconds(dueInstant.epochSeconds + offsetMinutes * 60L)
                val eventLocal = eventInstant.toLocalDateTime(zone)
                val offsetLabel = formatEventOffsetLabel(offsetMinutes)
                val alertTime = AppViewModel.formatLocalTime(dueLocal.time, is24Hour)
                if (isRecurring) {
                    if (eventLocal.date == dueLocal.date) {
                        val headline = describeRecurrence(reminder.rrule, eventInstant.toString(), is24Hour) ?: "Recurring"
                        headline to "Alert: $alertTime ($offsetLabel before)"
                    } else {
                        val alertDesc = describeRecurrence(reminder.rrule, reminder.dueAt, is24Hour) ?: "Recurring"
                        "Event at ${AppViewModel.formatLocalTime(eventLocal.time, is24Hour)}" to "Alert: $alertDesc ($offsetLabel before)"
                    }
                } else {
                    val headline = AppViewModel.formatOccurrenceMoment(eventInstant.toString(), is24Hour = is24Hour)
                    val alertMoment = if (dueLocal.date == eventLocal.date) {
                        alertTime
                    } else {
                        AppViewModel.formatOccurrenceMoment(reminder.dueAt, is24Hour = is24Hour, compact = true)
                    }
                    headline to "Alert: $alertMoment ($offsetLabel before)"
                }
            } else if (isRecurring) {
                val headline = describeRecurrence(reminder.rrule, reminder.dueAt, is24Hour) ?: "Recurring"
                headline to "Starts ${AppViewModel.formatOccurrenceMoment(reminder.dueAt, is24Hour = is24Hour, compact = true)}"
            } else {
                AppViewModel.formatOccurrenceMoment(reminder.dueAt, is24Hour = is24Hour) to "One-time reminder"
            }
            val scheduleEndLine = if (isRecurring && reminder.recurrenceUntil != null) {
                "Ends ${AppViewModel.formatOccurrenceMoment(reminder.recurrenceUntil, is24Hour = is24Hour, compact = true)}"
            } else {
                null
            }

            Column(
                modifier = Modifier
                    .fillMaxWidth()
                    .verticalScroll(rememberScrollState()),
                verticalArrangement = Arrangement.spacedBy(8.dp),
            ) {
                // Schedule hero card
                Row(
                    modifier = Modifier
                        .fillMaxWidth()
                        .height(IntrinsicSize.Min)
                        .clip(PcShapes.Control)
                        .background(PcColors.PrimaryTint)
                        .border(1.dp, PcColors.Primary.copy(alpha = 0.16f), PcShapes.Control)
                        .padding(horizontal = 12.dp, vertical = 10.dp),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(12.dp),
                ) {
                    if (reminder.isFromGoogleCalendar) {
                        Box(
                            Modifier
                                .width(4.dp)
                                .fillMaxHeight()
                                .clip(RoundedCornerShape(2.dp))
                                .background(googleAccentColor),
                        )
                    }
                    Box(
                        modifier = Modifier
                            .size(36.dp)
                            .clip(PcShapes.SmallControl)
                            .background(PcColors.Surface)
                            .border(1.dp, PcColors.Primary.copy(alpha = 0.14f), PcShapes.SmallControl),
                        contentAlignment = Alignment.Center,
                    ) {
                        PcIcon(
                            if (isRecurring) PcIcons.EventRepeat else PcIcons.Schedule,
                            null,
                            size = 19.dp,
                            tint = PcColors.Primary,
                        )
                    }

                    Column(
                        modifier = Modifier.weight(1f),
                        verticalArrangement = Arrangement.spacedBy(2.dp),
                    ) {
                        Text(
                            scheduleHeadline,
                            color = PcColors.Ink,
                            style = PcType.BodyStrong.copy(fontSize = 14.5.sp),
                        )
                        Text(
                            scheduleSubline,
                            color = PcColors.InkSoft,
                            style = PcType.Caption.copy(fontSize = 12.sp),
                        )
                        if (scheduleEndLine != null) {
                            Text(
                                scheduleEndLine,
                                color = PcColors.InkSoft,
                                style = PcType.Caption.copy(fontSize = 12.sp),
                            )
                        }
                    }
                }

                if (googleUrl != null) {
                    QuietButton(
                        text = "Open in Google Calendar",
                        onClick = { runCatching { uriHandler.openUri(googleUrl) } },
                        icon = PcIcons.GoogleCalendar,
                        iconTint = Color.Unspecified,
                        height = 42.dp,
                    )
                }

                // Compact visual metadata tiles (Timezone intentionally omitted)
                if (showTargets && completedMoment != null) {
                    Row(
                        modifier = Modifier
                            .fillMaxWidth()
                            .height(IntrinsicSize.Min),
                        horizontalArrangement = Arrangement.spacedBy(8.dp),
                    ) {
                        DetailInfoTile(
                            icon = PcIcons.Devices,
                            iconTint = PcColors.Primary,
                            iconBg = PcColors.PrimaryTint,
                            label = "Shows on",
                            value = targetSummary,
                            modifier = Modifier.weight(1f).fillMaxHeight(),
                        )
                        DetailInfoTile(
                            icon = PcIcons.EventAvailable,
                            iconTint = PcColors.OnlineInk,
                            iconBg = PcColors.OnlineBg,
                            label = if (isRecurring) "Last done" else "Completed",
                            value = completedMoment,
                            modifier = Modifier.weight(1f).fillMaxHeight(),
                        )
                    }
                } else if (showTargets) {
                    DetailInfoBanner(
                        icon = PcIcons.Devices,
                        iconTint = PcColors.Primary,
                        iconBg = PcColors.PrimaryTint,
                        label = "Shows on",
                        value = targetSummary,
                    )
                } else if (completedMoment != null) {
                    DetailInfoBanner(
                        icon = PcIcons.EventAvailable,
                        iconTint = PcColors.OnlineInk,
                        iconBg = PcColors.OnlineBg,
                        label = if (isRecurring) "Last done" else "Completed",
                        value = completedMoment,
                    )
                }

                if (isRecurring) {
                    Spacer(Modifier.height(4.dp))
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.SpaceBetween,
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        Text("OCCURRENCES", color = PcColors.InkSoft, style = PcType.Section)
                        Box(
                            modifier = Modifier
                                .clip(PcShapes.Pill)
                                .background(PcColors.Track)
                                .clickable { oldestFirst = !oldestFirst }
                                .padding(horizontal = 10.dp, vertical = 4.dp),
                        ) {
                            Text(
                                if (oldestFirst) "Oldest → newest" else "Newest → oldest",
                                color = PcColors.Primary,
                                style = PcType.Caption.copy(fontWeight = FontWeight.Medium, fontSize = 12.sp),
                            )
                        }
                    }

                    val undoMsg = occurrenceUndoMessage
                    val undoAct = occurrenceUndoAction
                    if (undoMsg != null && undoAct != null) {
                        Row(
                            modifier = Modifier
                                .fillMaxWidth()
                                .clip(PcShapes.Control)
                                .background(PcColors.OnlineBg)
                                .padding(horizontal = 10.dp, vertical = 4.dp),
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.SpaceBetween,
                        ) {
                            Text(
                                undoMsg,
                                color = PcColors.OnlineInk,
                                style = PcType.Label,
                                modifier = Modifier.weight(1f),
                            )
                            TextButton(
                                onClick = {
                                    occurrenceUndoMessage = null
                                    occurrenceUndoAction = null
                                    scope.launch { undoAct() }
                                },
                            ) {
                                Text("Undo", color = PcColors.OnlineInk, style = PcType.BodyStrong.copy(fontSize = 13.sp))
                            }
                        }
                    }

                    if (isLoadingOccurrences) {
                        Box(
                            Modifier.fillMaxWidth().padding(vertical = 12.dp),
                            contentAlignment = Alignment.Center,
                        ) {
                            CircularProgressIndicator(modifier = Modifier.size(24.dp), color = PcColors.Primary)
                        }
                    } else if (displayedOccurrences.isEmpty()) {
                        Text("No occurrences scheduled", color = PcColors.InkFaint, style = PcType.Caption)
                    } else {
                        Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
                            displayedOccurrences.forEach { occ ->
                                val isCompleted = occ.status == "completed"
                                val isSkipped = occ.status == "skipped"
                                val hasCustom = !occ.customBody.isNullOrBlank()

                                val occDateStr = AppViewModel.formatOccurrenceMoment(occ.occursAt, is24Hour = is24Hour, compact = true)

                                Row(
                                    modifier = Modifier
                                        .fillMaxWidth()
                                        .clip(PcShapes.Control)
                                        .background(PcColors.Track)
                                        .padding(start = 10.dp, end = 6.dp, top = 7.dp, bottom = 7.dp),
                                    verticalAlignment = Alignment.CenterVertically,
                                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                                ) {
                                    // Complete toggle
                                    PcCheck(
                                        checked = isCompleted,
                                        round = true,
                                        onClick = {
                                            if (viewModel != null) {
                                                scope.launch {
                                                    val updated = viewModel.toggleOccurrence(reminder.id, occ.occursAt, occ.status)
                                                    occurrences = AppViewModel.sortOccurrencesOldestToNewest(
                                                        occurrences.map {
                                                            if (AppViewModel.sameOccurrenceInstant(it.occursAt, occ.occursAt)) updated else it
                                                        },
                                                    )
                                                    if (isSkipped) {
                                                        occurrenceUndoMessage = null
                                                        occurrenceUndoAction = null
                                                    }
                                                }
                                            }
                                        },
                                    )

                                    Column(
                                        modifier = Modifier.weight(1f),
                                        verticalArrangement = Arrangement.spacedBy(1.dp),
                                    ) {
                                        Row(
                                            modifier = Modifier.fillMaxWidth(),
                                            verticalAlignment = Alignment.CenterVertically,
                                            horizontalArrangement = Arrangement.spacedBy(6.dp),
                                        ) {
                                            Text(
                                                occDateStr,
                                                color = if (isCompleted || isSkipped) PcColors.InkSoft else PcColors.Ink,
                                                style = PcType.Label.copy(fontSize = 12.sp),
                                                maxLines = 1,
                                                overflow = TextOverflow.Ellipsis,
                                                modifier = Modifier.weight(1f, fill = false),
                                            )
                                            if (isSkipped) {
                                                OccurrenceBadge(
                                                    text = "Stopped",
                                                    ink = PcColors.DangerInk,
                                                    bg = PcColors.DangerBg,
                                                )
                                            } else if (isCompleted) {
                                                OccurrenceBadge(
                                                    text = "Done",
                                                    ink = PcColors.OnlineInk,
                                                    bg = PcColors.OnlineBg,
                                                )
                                            }
                                            if (hasCustom) {
                                                Text(
                                                    "(edited)",
                                                    color = PcColors.InkFaint,
                                                    style = PcType.Caption.copy(fontSize = 10.sp),
                                                    maxLines = 1,
                                                    softWrap = false,
                                                )
                                            }
                                        }

                                        Text(
                                            occ.effectiveBody,
                                            color = if (isCompleted || isSkipped) PcColors.InkFaint else PcColors.Ink,
                                            style = PcType.BodySmall.copy(fontSize = 12.sp),
                                            textDecoration = if (isCompleted || isSkipped) TextDecoration.LineThrough else null,
                                            maxLines = if (hasCustom) 2 else 1,
                                            overflow = TextOverflow.Ellipsis,
                                        )
                                    }

                                    Row(
                                        verticalAlignment = Alignment.CenterVertically,
                                        horizontalArrangement = Arrangement.spacedBy(0.dp),
                                    ) {
                                        // Edit text button
                                        IconButton(
                                            onClick = {
                                                editingOccurrence = occ
                                                editText = occ.effectiveBody
                                            },
                                            modifier = Modifier.size(28.dp),
                                        ) {
                                            PcIcon(PcIcons.Edit, "Edit text", size = 15.dp, tint = PcColors.InkSoft)
                                        }

                                        // Stop / Skip or Restore button
                                        if (!isSkipped) {
                                            IconButton(
                                                onClick = {
                                                    if (viewModel != null) {
                                                        val previousStatus = occ.status
                                                        scope.launch {
                                                            viewModel.stopOccurrence(reminder.id, occ.occursAt)
                                                            occurrences = AppViewModel.sortOccurrencesOldestToNewest(
                                                                occurrences.map {
                                                                    if (AppViewModel.sameOccurrenceInstant(it.occursAt, occ.occursAt)) {
                                                                        it.copy(status = "skipped")
                                                                    } else {
                                                                        it
                                                                    }
                                                                },
                                                            )
                                                            occurrenceUndoMessage = "Occurrence stopped."
                                                            occurrenceUndoAction = {
                                                                val restored = viewModel.revertOccurrence(
                                                                    reminderId = reminder.id,
                                                                    occursAt = occ.occursAt,
                                                                    status = if (previousStatus == "skipped") "pending" else previousStatus,
                                                                )
                                                                occurrences = AppViewModel.sortOccurrencesOldestToNewest(
                                                                    occurrences.map {
                                                                        if (AppViewModel.sameOccurrenceInstant(it.occursAt, occ.occursAt)) restored else it
                                                                    },
                                                                )
                                                            }
                                                        }
                                                    }
                                                },
                                                modifier = Modifier.size(28.dp),
                                            ) {
                                                PcIcon(PcIcons.Close, "Stop occurrence", size = 15.dp, tint = PcColors.DangerInk)
                                            }
                                        } else {
                                            IconButton(
                                                onClick = {
                                                    if (viewModel != null) {
                                                        scope.launch {
                                                            val restored = viewModel.restoreOccurrence(reminder.id, occ.occursAt)
                                                            occurrences = AppViewModel.sortOccurrencesOldestToNewest(
                                                                occurrences.map {
                                                                    if (AppViewModel.sameOccurrenceInstant(it.occursAt, occ.occursAt)) restored else it
                                                                },
                                                            )
                                                            occurrenceUndoMessage = null
                                                            occurrenceUndoAction = null
                                                        }
                                                    }
                                                },
                                                modifier = Modifier.size(28.dp),
                                            ) {
                                                PcIcon(PcIcons.RestartAlt, "Restore occurrence", size = 15.dp, tint = PcColors.OnlineInk)
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }

                    if (!reminder.hasHitEndDate() && onCancelFuture != null) {
                        Spacer(Modifier.height(6.dp))
                        QuietButton(
                            text = "Cancel future occurrences",
                            onClick = onCancelFuture,
                            icon = PcIcons.Close,
                            contentColour = PcColors.WarnInk,
                            iconTint = PcColors.WarnInk,
                            height = 42.dp,
                        )
                    }
                }
            }
        },
        confirmButton = {
            FlowRow(
                horizontalArrangement = Arrangement.spacedBy(2.dp, Alignment.End),
                verticalArrangement = Arrangement.spacedBy(2.dp),
            ) {
                TextButton(
                    onClick = onDismiss,
                    contentPadding = PaddingValues(horizontal = 10.dp, vertical = 6.dp),
                ) {
                    Text("Close", color = PcColors.InkSoft, style = PcType.BodySmall.copy(fontSize = 14.sp))
                }
                if (!isRecurring && onToggleComplete != null) {
                    TextButton(
                        onClick = onToggleComplete,
                        contentPadding = PaddingValues(horizontal = 10.dp, vertical = 6.dp),
                    ) {
                        Text(
                            if (reminder.isCompleted) "Reopen" else "Done",
                            color = PcColors.OnlineInk,
                            style = PcType.BodyStrong,
                        )
                    }
                }
                TextButton(
                    onClick = onEdit,
                    contentPadding = PaddingValues(horizontal = 10.dp, vertical = 6.dp),
                ) {
                    Text("Edit", color = PcColors.Primary, style = PcType.BodyStrong)
                }
                TextButton(
                    onClick = onDelete,
                    contentPadding = PaddingValues(horizontal = 10.dp, vertical = 6.dp),
                ) {
                    Text(
                        if (isRecurring) "Delete series" else "Delete",
                        color = PcColors.DangerInk,
                        style = PcType.BodyStrong,
                    )
                }
            }
        },
        dismissButton = null,
    )

    editingOccurrence?.let { occ ->
        AlertDialog(
            onDismissRequest = { editingOccurrence = null },
            containerColor = PcColors.Surface,
            shape = PcShapes.Dialog,
            title = { Text("Edit Occurrence Text", color = PcColors.Ink, style = PcType.Heading) },
            text = {
                Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    Text("Change reminder text for this single occurrence:", color = PcColors.InkSoft, style = PcType.BodySmall)
                    OutlinedTextField(
                        value = editText,
                        onValueChange = { editText = it },
                        modifier = Modifier.fillMaxWidth(),
                        shape = PcShapes.Control,
                        singleLine = false,
                        maxLines = 3,
                        colors = OutlinedTextFieldDefaults.colors(
                            focusedBorderColor = PcColors.Primary,
                            unfocusedBorderColor = PcColors.Border,
                            focusedTextColor = PcColors.Ink,
                            unfocusedTextColor = PcColors.Ink,
                            cursorColor = PcColors.Primary,
                        ),
                    )
                }
            },
            confirmButton = {
                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    if (!occ.customBody.isNullOrBlank() && viewModel != null) {
                        TextButton(
                            onClick = {
                                val previousCustomBody = occ.customBody
                                scope.launch {
                                    val reset = viewModel.resetOccurrenceText(reminder.id, occ.occursAt)
                                    occurrences = AppViewModel.sortOccurrencesOldestToNewest(
                                        occurrences.map {
                                            if (AppViewModel.sameOccurrenceInstant(it.occursAt, occ.occursAt)) reset else it
                                        },
                                    )
                                    occurrenceUndoMessage = "Occurrence reset."
                                    occurrenceUndoAction = {
                                        val reverted = viewModel.revertOccurrence(
                                            reminderId = reminder.id,
                                            occursAt = occ.occursAt,
                                            customBody = previousCustomBody,
                                        )
                                        occurrences = AppViewModel.sortOccurrencesOldestToNewest(
                                            occurrences.map {
                                                if (AppViewModel.sameOccurrenceInstant(it.occursAt, occ.occursAt)) reverted else it
                                            },
                                        )
                                    }
                                }
                                editingOccurrence = null
                            },
                        ) {
                            Text("Reset", color = PcColors.InkSoft, style = PcType.BodySmall)
                        }
                    }
                    TextButton(
                        onClick = {
                            val target = editingOccurrence ?: return@TextButton
                            val trimmed = editText.trim()
                            if (trimmed.isNotBlank() && trimmed != target.effectiveBody && viewModel != null) {
                                val previousCustomBody = target.customBody
                                scope.launch {
                                    val updated = viewModel.modifyOccurrenceText(reminder.id, target.occursAt, trimmed)
                                    occurrences = AppViewModel.sortOccurrencesOldestToNewest(
                                        occurrences.map {
                                            if (AppViewModel.sameOccurrenceInstant(it.occursAt, target.occursAt)) updated else it
                                        },
                                    )
                                    occurrenceUndoMessage = "Occurrence updated."
                                    occurrenceUndoAction = {
                                        val reverted = viewModel.revertOccurrence(
                                            reminderId = reminder.id,
                                            occursAt = target.occursAt,
                                            customBody = previousCustomBody,
                                            clearCustomBody = previousCustomBody == null,
                                        )
                                        occurrences = AppViewModel.sortOccurrencesOldestToNewest(
                                            occurrences.map {
                                                if (AppViewModel.sameOccurrenceInstant(it.occursAt, target.occursAt)) reverted else it
                                            },
                                        )
                                    }
                                }
                            }
                            editingOccurrence = null
                        },
                    ) {
                        Text("Save", color = PcColors.Primary, style = PcType.BodyStrong)
                    }
                }
            },
            dismissButton = {
                TextButton(onClick = { editingOccurrence = null }) {
                    Text("Cancel", color = PcColors.InkSoft, style = PcType.BodySmall)
                }
            },
        )
    }
}

@Composable
private fun DetailInfoTile(
    icon: DrawableResource,
    iconTint: Color,
    iconBg: Color,
    label: String,
    value: String,
    modifier: Modifier = Modifier,
) {
    Column(
        modifier = modifier
            .clip(PcShapes.Control)
            .background(PcColors.Surface)
            .border(1.dp, PcColors.Border, PcShapes.Control)
            .padding(horizontal = 11.dp, vertical = 9.dp),
        verticalArrangement = Arrangement.spacedBy(5.dp),
    ) {
        Row(
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(6.dp),
        ) {
            Box(
                modifier = Modifier
                    .size(22.dp)
                    .clip(CircleShape)
                    .background(iconBg),
                contentAlignment = Alignment.Center,
            ) {
                PcIcon(icon, null, size = 13.dp, tint = iconTint)
            }
            Text(
                label,
                color = PcColors.InkSoft,
                style = PcType.Caption.copy(fontSize = 11.sp, fontWeight = FontWeight.Medium),
                maxLines = 1,
                overflow = TextOverflow.Ellipsis,
            )
        }
        Text(
            value,
            color = PcColors.Ink,
            style = PcType.Label.copy(fontSize = 12.5.sp, fontWeight = FontWeight.SemiBold),
            maxLines = 2,
            overflow = TextOverflow.Ellipsis,
        )
    }
}

@Composable
private fun DetailInfoBanner(
    icon: DrawableResource,
    iconTint: Color,
    iconBg: Color,
    label: String,
    value: String,
) {
    Row(
        modifier = Modifier
            .fillMaxWidth()
            .clip(PcShapes.Control)
            .background(PcColors.Surface)
            .border(1.dp, PcColors.Border, PcShapes.Control)
            .padding(horizontal = 12.dp, vertical = 9.dp),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(10.dp),
    ) {
        Box(
            modifier = Modifier
                .size(28.dp)
                .clip(CircleShape)
                .background(iconBg),
            contentAlignment = Alignment.Center,
        ) {
            PcIcon(icon, null, size = 15.dp, tint = iconTint)
        }
        Column(modifier = Modifier.weight(1f)) {
            Text(
                label,
                color = PcColors.InkSoft,
                style = PcType.Caption.copy(fontSize = 11.sp, fontWeight = FontWeight.Medium),
            )
            Text(
                value,
                color = PcColors.Ink,
                style = PcType.Label.copy(fontSize = 13.sp, fontWeight = FontWeight.SemiBold),
                maxLines = 2,
                overflow = TextOverflow.Ellipsis,
            )
        }
    }
}

@Composable
private fun OccurrenceBadge(
    text: String,
    ink: Color,
    bg: Color,
) {
    Text(
        text,
        color = ink,
        style = PcType.Caption.copy(fontSize = 10.sp, fontWeight = FontWeight.SemiBold),
        maxLines = 1,
        softWrap = false,
        modifier = Modifier
            .clip(RoundedCornerShape(4.dp))
            .background(bg)
            .padding(horizontal = 5.dp, vertical = 1.dp),
    )
}

private fun formatEventOffsetLabel(minutes: Int): String = when {
    minutes <= 0 -> "0 min"
    minutes % 1440 == 0 -> {
        val days = minutes / 1440
        if (days == 1) "1 day" else "$days days"
    }
    minutes >= 60 -> {
        val hours = minutes / 60
        val rem = minutes % 60
        val hrText = if (hours == 1) "1 hr" else "$hours hrs"
        if (rem == 0) hrText else "$hrText $rem min"
    }
    else -> "$minutes min"
}
