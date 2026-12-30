package uk.co.adamkhattab.pcconnect.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.DatePicker
import androidx.compose.material3.DatePickerDefaults
import androidx.compose.material3.DatePickerDialog
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.SheetValue
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TimePicker
import androidx.compose.material3.TimePickerDefaults
import androidx.compose.material3.rememberDatePickerState
import androidx.compose.material3.rememberModalBottomSheetState
import androidx.compose.material3.rememberTimePickerState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.input.nestedscroll.NestedScrollConnection
import androidx.compose.ui.input.nestedscroll.NestedScrollSource
import androidx.compose.ui.input.nestedscroll.nestedScroll
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Velocity
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import kotlinx.coroutines.launch
import org.jetbrains.compose.resources.DrawableResource
import uk.co.adamkhattab.pcconnect.PlatformBackHandler
import uk.co.adamkhattab.pcconnect.TimeSupport
import uk.co.adamkhattab.pcconnect.data.Device
import uk.co.adamkhattab.pcconnect.data.Reminder
import kotlinx.datetime.LocalDate
import kotlinx.datetime.LocalTime
import kotlinx.datetime.TimeZone
import kotlinx.datetime.toLocalDateTime

private val WeekdayInitials = listOf("M", "T", "W", "T", "F", "S", "S")

internal fun hasUnsavedReminderDraftChanges(
    body: String,
    initialBody: String,
    date: LocalDate,
    initialDate: LocalDate,
    times: List<LocalTime>,
    initialTimes: List<LocalTime>,
    repeat: RepeatSpec,
    initialRepeat: RepeatSpec,
    allPcs: Boolean,
    initialAllPcs: Boolean,
    chosen: Set<String>,
    initialChosen: Set<String>,
): Boolean =
    body != initialBody ||
        date != initialDate ||
        times.sorted() != initialTimes.sorted() ||
        repeat != initialRepeat ||
        allPcs != initialAllPcs ||
        (!allPcs && chosen != initialChosen)

/**
 * The reminder sheet for adding or editing a reminder.
 */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun ReminderEditorSheet(
    devices: List<Device>,
    targetable: Boolean,
    initialDeviceId: String?,
    reminderToEdit: Reminder? = null,
    onDismiss: () -> Unit,
    onSave: (String?, String, LocalDate, List<LocalTime>, RepeatSpec, List<String>?) -> Unit,
    onCancelFuture: (() -> Unit)? = null,
    onDelete: (() -> Unit)? = null,
) {
    val isEditing = reminderToEdit != null
    val is24Hour = rememberIs24HourFormat()
    val scope = rememberCoroutineScope()
    val sheetState = rememberModalBottomSheetState(
        skipPartiallyExpanded = true,
        confirmValueChange = { targetValue -> targetValue != SheetValue.Hidden },
    )

    val initialBody = remember(reminderToEdit) { reminderToEdit?.body.orEmpty() }
    val initialDate = remember(reminderToEdit) {
        reminderToEdit?.let {
            AppViewModel.zoned(it.dueAt)?.date
        } ?: TimeSupport.today()
    }
    val initialTime = remember(reminderToEdit) {
        reminderToEdit?.let {
            AppViewModel.zoned(it.dueAt)?.time ?: AppViewModel.defaultReminderTime()
        } ?: AppViewModel.defaultReminderTime()
    }
    val initialTimes = remember(initialTime) { listOf(initialTime) }
    val initialRepeat = remember(reminderToEdit) {
        reminderToEdit?.let {
            fromRrule(it.rrule, it.recurrenceUntil)
        } ?: RepeatSpec()
    }
    val initialAllPcs = remember(reminderToEdit, initialDeviceId) {
        reminderToEdit?.deviceIds == null && initialDeviceId == null
    }
    val initialChosen = remember(reminderToEdit, initialDeviceId) {
        reminderToEdit?.deviceIds?.toSet() ?: setOfNotNull(initialDeviceId)
    }

    var body by remember(reminderToEdit) { mutableStateOf(initialBody) }
    var date by remember(reminderToEdit) { mutableStateOf(initialDate) }
    var times by remember(reminderToEdit) { mutableStateOf(initialTimes) }
    var repeat by remember(reminderToEdit) { mutableStateOf(initialRepeat) }
    var allPcs by remember(reminderToEdit) { mutableStateOf(initialAllPcs) }
    var chosen by remember(reminderToEdit) { mutableStateOf(initialChosen) }

    var picking by remember { mutableStateOf<Picker?>(null) }
    var showDiscardConfirm by remember { mutableStateOf(false) }

    val hasUnsavedChanges = remember(body, date, times, repeat, allPcs, chosen, reminderToEdit, initialDate, initialTimes, initialRepeat, initialAllPcs, initialChosen) {
        hasUnsavedReminderDraftChanges(
            body = body,
            initialBody = initialBody,
            date = date,
            initialDate = initialDate,
            times = times,
            initialTimes = initialTimes,
            repeat = repeat,
            initialRepeat = initialRepeat,
            allPcs = allPcs,
            initialAllPcs = initialAllPcs,
            chosen = chosen,
            initialChosen = initialChosen,
        )
    }

    val requestClose: () -> Unit = {
        if (hasUnsavedChanges) {
            showDiscardConfirm = true
            scope.launch {
                if (!sheetState.isVisible) {
                    runCatching { sheetState.show() }
                }
            }
        } else {
            onDismiss()
        }
    }

    // Consume leftover downward scroll/fling so scrolling back to the top of
    // the form never accidentally drags the bottom sheet closed.
    val blockDownwardSheetDrag = remember {
        object : NestedScrollConnection {
            override fun onPostScroll(
                consumed: Offset,
                available: Offset,
                source: NestedScrollSource,
            ): Offset = if (available.y > 0f) Offset(0f, available.y) else Offset.Zero

            override suspend fun onPostFling(
                consumed: Velocity,
                available: Velocity,
            ): Velocity = if (available.y > 0f) Velocity(0f, available.y) else Velocity.Zero
        }
    }

    ModalBottomSheet(
        onDismissRequest = requestClose,
        sheetState = sheetState,
        sheetMaxWidth = 560.dp,
        containerColor = PcColors.Surface,
        shape = PcShapes.Sheet,
        dragHandle = null,
    ) {
        PlatformBackHandler(enabled = hasUnsavedChanges && picking == null && !showDiscardConfirm) {
            showDiscardConfirm = true
        }

        Column(
            Modifier
                .fillMaxWidth()
                .nestedScroll(blockDownwardSheetDrag),
        ) {
            Column(Modifier.padding(start = 20.dp, end = 20.dp, top = 16.dp)) {
                Row(
                    Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.SpaceBetween,
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Text(
                        if (isEditing) "Edit reminder" else "New reminder",
                        color = PcColors.Ink,
                        style = PcType.Heading,
                    )
                    IconAction(PcIcons.Close, "Close", requestClose)
                }
            }

            Column(
                Modifier
                    .weight(1f, fill = false)
                    .verticalScroll(rememberScrollState())
                    .padding(horizontal = 20.dp, vertical = 16.dp),
                verticalArrangement = Arrangement.spacedBy(16.dp),
            ) {
                PcTextField(
                    value = body,
                    onValueChange = { body = it },
                    placeholder = "What should it say?",
                    singleLine = false,
                    height = 72.dp,
                    textStyle = PcType.Body.copy(fontSize = 16.sp),
                )

                Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                    PickerField(
                        value = AppViewModel.describeDay(date),
                        icon = PcIcons.CalendarToday,
                        onClick = { picking = Picker.Date },
                        label = if (repeat.kind == RepeatKind.Once) "Date" else "Starts",
                        modifier = Modifier.weight(1f),
                    )
                    PickerField(
                        value = AppViewModel.formatLocalTime(times.minOrNull() ?: LocalTime(9, 0), is24Hour),
                        icon = PcIcons.Schedule,
                        onClick = { picking = Picker.PrimaryTime },
                        label = "Time",
                        mono = true,
                        modifier = Modifier.weight(1f),
                    )
                }

                RepeatEditor(
                    repeat = repeat,
                    times = times,
                    is24Hour = is24Hour,
                    onRepeatChange = { repeat = it },
                    onAddTime = { picking = Picker.ExtraTime },
                    onEditTime = { selected -> picking = Picker.EditChipTime(selected) },
                    onRemoveTime = { removed -> if (times.size > 1) times = times - removed },
                    onPickUntil = { picking = Picker.Until },
                )

                InfoNote(
                    text = scheduleSummary(repeat, date, times.sorted(), is24Hour = is24Hour),
                    icon = PcIcons.EventRepeat,
                    background = PcColors.Track,
                    iconTint = PcColors.InkFaint,
                )

                if (targetable && devices.isNotEmpty()) {
                    ScopePicker(
                        devices = devices,
                        allPcs = allPcs,
                        chosen = chosen,
                        onAllPcs = { allPcs = it },
                        onToggle = { id ->
                            chosen = if (id in chosen) chosen - id else chosen + id
                        },
                    )
                }

                if (isEditing && (onCancelFuture != null || onDelete != null)) {
                    RowDivider()
                    if (onCancelFuture != null) {
                        QuietButton(
                            text = "Cancel future occurrences",
                            onClick = onCancelFuture,
                            icon = PcIcons.Close,
                            contentColour = PcColors.WarnInk,
                            iconTint = PcColors.WarnInk,
                        )
                    }
                    if (onDelete != null) {
                        QuietButton(
                            text = if (!reminderToEdit?.rrule.isNullOrBlank()) {
                                "Delete recurring reminder"
                            } else {
                                "Delete reminder"
                            },
                            onClick = onDelete,
                            icon = PcIcons.Delete,
                            contentColour = PcColors.DangerInk,
                            iconTint = PcColors.DangerInk,
                        )
                    }
                }
            }

            Box(
                Modifier
                    .fillMaxWidth()
                    .background(PcColors.Divider)
                    .height(1.dp),
            )

            Column(Modifier.padding(start = 20.dp, end = 20.dp, top = 12.dp, bottom = 20.dp)) {
                PrimaryButton(
                    text = if (isEditing) "Save changes" else "Save reminder",
                    onClick = {
                        onSave(
                            reminderToEdit?.id,
                            body,
                            date,
                            times.sorted(),
                            repeat,
                            if (targetable && !allPcs) chosen.toList() else null,
                        )
                    },
                    enabled = body.isNotBlank() &&
                        (repeat.kind != RepeatKind.Custom || repeat.selectedDays.isNotEmpty()) &&
                        (!targetable || allPcs || chosen.isNotEmpty()),
                )
            }
        }
    }

    when (val currentPicker = picking) {
        Picker.Date, Picker.Until -> {
            val forUntil = currentPicker == Picker.Until
            DatePickerSheet(
                initial = if (forUntil) repeat.until ?: date else date,
                onDismiss = { picking = null },
                onPick = {
                    if (forUntil) repeat = repeat.copy(until = it) else date = it
                    picking = null
                },
            )
        }

        Picker.PrimaryTime, Picker.ExtraTime, is Picker.EditChipTime -> {
            val initialPickerTime = when (currentPicker) {
                is Picker.EditChipTime -> currentPicker.original
                Picker.ExtraTime -> LocalTime(9, 0)
                else -> times.minOrNull() ?: LocalTime(9, 0)
            }
            TimePickerSheet(
                initial = initialPickerTime,
                is24Hour = is24Hour,
                onDismiss = { picking = null },
                onPick = { picked ->
                    times = when (currentPicker) {
                        is Picker.EditChipTime -> (times - currentPicker.original + picked).distinct().sorted()
                        Picker.ExtraTime -> (times + picked).distinct().sorted()
                        else -> {
                            val currentMin = times.minOrNull() ?: picked
                            (times - currentMin + picked).distinct().sorted()
                        }
                    }
                    picking = null
                },
            )
        }

        null -> Unit
    }

    if (showDiscardConfirm) {
        AlertDialog(
            onDismissRequest = { showDiscardConfirm = false },
            containerColor = PcColors.Surface,
            shape = PcShapes.Dialog,
            title = {
                Text(
                    if (isEditing) "Discard changes?" else "Discard reminder?",
                    color = PcColors.Ink,
                    style = PcType.Heading,
                )
            },
            text = {
                Text(
                    "You have unsaved changes. Closing now will lose what you entered.",
                    color = PcColors.InkSoft,
                    style = PcType.BodySmall,
                )
            },
            confirmButton = {
                TextButton(
                    onClick = {
                        showDiscardConfirm = false
                        onDismiss()
                    },
                ) {
                    Text("Discard", color = PcColors.DangerInk, style = PcType.BodyStrong)
                }
            },
            dismissButton = {
                TextButton(onClick = { showDiscardConfirm = false }) {
                    Text("Keep editing", color = PcColors.Primary, style = PcType.BodyStrong)
                }
            },
        )
    }
}

private sealed interface Picker {
    data object Date : Picker
    data object PrimaryTime : Picker
    data object ExtraTime : Picker
    data class EditChipTime(val original: LocalTime) : Picker
    data object Until : Picker
}

@Composable
private fun RepeatEditor(
    repeat: RepeatSpec,
    times: List<LocalTime>,
    is24Hour: Boolean,
    onRepeatChange: (RepeatSpec) -> Unit,
    onAddTime: () -> Unit,
    onEditTime: (LocalTime) -> Unit,
    onRemoveTime: (LocalTime) -> Unit,
    onPickUntil: () -> Unit,
) {
    Column {
        FieldLabel("Repeat")
        Spacer(Modifier.height(8.dp))

        Row(
            Modifier.horizontalScroll(rememberScrollState()),
            horizontalArrangement = Arrangement.spacedBy(8.dp),
        ) {
            RepeatKind.entries.forEach { kind ->
                PcChip(
                    text = kind.label,
                    style = if (repeat.kind == kind) ChipStyle.Selected else ChipStyle.Outline,
                    onClick = { onRepeatChange(repeat.copy(kind = kind)) },
                )
            }
        }

        if (repeat.kind == RepeatKind.Once) return@Column

        Spacer(Modifier.height(12.dp))

        Column(
            Modifier
                .fillMaxWidth()
                .clip(PcShapes.Control)
                .border(1.dp, PcColors.Border, PcShapes.Control)
                .padding(14.dp),
            verticalArrangement = Arrangement.spacedBy(14.dp),
        ) {
            if (repeat.kind == RepeatKind.Weekly || repeat.kind == RepeatKind.Custom) {
                Column {
                    FieldLabel("On these days")
                    Spacer(Modifier.height(8.dp))

                    Row(
                        Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.SpaceBetween,
                    ) {
                        WeekdayInitials.forEachIndexed { index, initial ->
                            val on = repeat.days.getOrElse(index) { false }

                            Box(
                                Modifier
                                    .size(40.dp)
                                    .clip(CircleShape)
                                    .then(
                                        if (on) {
                                            Modifier.background(PcColors.Primary)
                                        } else {
                                            Modifier.border(1.dp, PcColors.Border, CircleShape)
                                        },
                                    )
                                    .clickable { onRepeatChange(repeat.toggleDay(index)) },
                                contentAlignment = Alignment.Center,
                            ) {
                                Text(
                                    initial,
                                    color = if (on) Color.White else PcColors.InkSoft,
                                    style = PcType.Chip.copy(
                                        fontWeight = if (on) FontWeight.SemiBold else FontWeight.Medium,
                                    ),
                                )
                            }
                        }
                    }
                }
            }

            val unitLabel = when (repeat.kind) {
                RepeatKind.Hourly -> if (repeat.intervalWeeks == 1) "hour" else "hours"
                RepeatKind.Daily -> if (repeat.intervalWeeks == 1) "day" else "days"
                RepeatKind.Monthly -> if (repeat.intervalWeeks == 1) "month" else "months"
                RepeatKind.Yearly -> if (repeat.intervalWeeks == 1) "year" else "years"
                else -> if (repeat.intervalWeeks == 1) "week" else "weeks"
            }

            Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                IntervalField(
                    interval = repeat.intervalWeeks,
                    unit = unitLabel,
                    onChange = { onRepeatChange(repeat.copy(intervalWeeks = it)) },
                    modifier = Modifier.weight(1f),
                )

                Column(Modifier.weight(1f)) {
                    FieldLabel("Ends")
                    Spacer(Modifier.height(6.dp))

                    Row(
                        Modifier
                            .fillMaxWidth()
                            .height(44.dp)
                            .clip(PcShapes.SmallControl)
                            .border(1.dp, PcColors.Border, PcShapes.SmallControl)
                            .clickable {
                                if (repeat.until == null) onPickUntil() else onRepeatChange(repeat.copy(until = null))
                            }
                            .padding(horizontal = 12.dp),
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.SpaceBetween,
                    ) {
                        Text(
                            repeat.until?.let { AppViewModel.describeDay(it) } ?: "Never",
                            modifier = Modifier.weight(1f).padding(end = 6.dp),
                            color = PcColors.Ink,
                            style = PcType.BodySmall.copy(fontSize = 14.5.sp),
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis,
                        )
                        PcIcon(
                            if (repeat.until == null) PcIcons.ExpandMore else PcIcons.Close,
                            null,
                            size = 20.dp,
                            tint = PcColors.InkFaint,
                        )
                    }
                }
            }

            Column {
                FieldLabel("At these times")
                Spacer(Modifier.height(8.dp))

                Row(
                    Modifier.horizontalScroll(rememberScrollState()),
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                ) {
                    times.sorted().forEach { time ->
                        val formattedTime = AppViewModel.formatLocalTime(time, is24Hour)
                        Row(
                            Modifier
                                .height(34.dp)
                                .clip(PcShapes.Pill)
                                .background(PcColors.Track)
                                .clickable { onEditTime(time) }
                                .padding(start = 12.dp, end = if (times.size > 1) 8.dp else 12.dp),
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(6.dp),
                        ) {
                            Text(formattedTime, color = PcColors.Ink, style = PcType.MonoTime)

                            if (times.size > 1) {
                                Box(
                                    Modifier
                                        .size(20.dp)
                                        .clip(CircleShape)
                                        .clickable { onRemoveTime(time) },
                                    contentAlignment = Alignment.Center,
                                ) {
                                    PcIcon(PcIcons.Close, "Remove $formattedTime", size = 16.dp, tint = PcColors.InkFaint)
                                }
                            }
                        }
                    }

                    Row(
                        Modifier
                            .height(34.dp)
                            .clip(PcShapes.Pill)
                            .border(1.dp, PcColors.InkDisabled, PcShapes.Pill)
                            .clickable(onClick = onAddTime)
                            .padding(start = 8.dp, end = 12.dp),
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.spacedBy(4.dp),
                    ) {
                        PcIcon(PcIcons.Add, null, size = 18.dp, tint = PcColors.Primary)
                        Text("Add time", color = PcColors.Primary, style = PcType.Chip)
                    }
                }

                if (times.size > 1) {
                    Spacer(Modifier.height(8.dp))
                    Caption("Each time is saved as its own reminder, so they can be ticked off separately.")
                }
            }
        }
    }
}

@Composable
private fun IntervalField(interval: Int, unit: String, onChange: (Int) -> Unit, modifier: Modifier = Modifier) {
    var open by remember { mutableStateOf(false) }

    Column(modifier) {
        FieldLabel("Repeat every")
        Spacer(Modifier.height(6.dp))

        Box {
            Row(
                Modifier
                    .fillMaxWidth()
                    .height(44.dp)
                    .clip(PcShapes.SmallControl)
                    .border(1.dp, PcColors.Border, PcShapes.SmallControl)
                    .clickable { open = true }
                    .padding(horizontal = 12.dp),
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.SpaceBetween,
            ) {
                Text(
                    "$interval $unit",
                    modifier = Modifier.weight(1f).padding(end = 6.dp),
                    color = PcColors.Ink,
                    style = PcType.BodySmall.copy(fontSize = 14.5.sp),
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                )
                PcIcon(PcIcons.ExpandMore, null, size = 20.dp, tint = PcColors.InkFaint)
            }

            DropdownMenu(
                expanded = open,
                onDismissRequest = { open = false },
                containerColor = PcColors.Surface,
            ) {
                listOf(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 12, 14, 21, 30).forEach { n ->
                    DropdownMenuItem(
                        text = {
                            Text(
                                "$n $unit",
                                color = PcColors.Ink,
                                style = PcType.BodySmall,
                            )
                        },
                        onClick = {
                            onChange(n)
                            open = false
                        },
                    )
                }
            }
        }
    }
}

@Composable
private fun ScopePicker(
    devices: List<Device>,
    allPcs: Boolean,
    chosen: Set<String>,
    onAllPcs: (Boolean) -> Unit,
    onToggle: (String) -> Unit,
) {
    Column {
        FieldLabel("Show on")
        Spacer(Modifier.height(8.dp))

        SegmentedPair(
            options = listOf("All PCs", "Choose PCs"),
            selectedIndex = if (allPcs) 0 else 1,
            onSelect = { onAllPcs(it == 0) },
        )

        Spacer(Modifier.height(10.dp))

        if (allPcs) {
            Caption(
                "Appears on every PC signed in to this account — including ones you add later.",
                Modifier.padding(horizontal = 2.dp),
            )
        } else {
            Column(
                Modifier
                    .fillMaxWidth()
                    .clip(PcShapes.Control)
                    .border(1.dp, PcColors.Border, PcShapes.Control),
            ) {
                devices.forEachIndexed { index, device ->
                    if (index > 0) RowDivider()

                    Row(
                        Modifier
                            .fillMaxWidth()
                            .clickable { onToggle(device.id) }
                            .padding(horizontal = 14.dp, vertical = 11.dp),
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.spacedBy(12.dp),
                    ) {
                        PcCheck(checked = device.id in chosen)
                        Text(device.displayName, Modifier.weight(1f), color = PcColors.Ink, style = PcType.Body)
                        Caption(if (device.isOnline) "online" else "offline")
                    }
                }
            }
        }
    }
}

@Composable
private fun PickerField(
    value: String,
    icon: DrawableResource,
    onClick: () -> Unit,
    label: String,
    modifier: Modifier = Modifier,
    mono: Boolean = false,
) {
    Column(modifier) {
        FieldLabel(label)
        Spacer(Modifier.height(6.dp))

        Row(
            Modifier
                .fillMaxWidth()
                .height(44.dp)
                .clip(PcShapes.SmallControl)
                .border(1.dp, PcColors.Border, PcShapes.SmallControl)
                .clickable(onClick = onClick)
                .padding(horizontal = 12.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(8.dp),
        ) {
            PcIcon(icon, null, size = 18.dp, tint = PcColors.InkFaint)
            Text(
                value,
                modifier = Modifier.weight(1f),
                color = PcColors.Ink,
                style = if (mono) PcType.MonoTime else PcType.BodySmall.copy(fontSize = 14.5.sp),
                maxLines = 1,
                overflow = TextOverflow.Ellipsis,
            )
        }
    }
}

// ── the platform pickers ─────────────────────────────────────────────────────

@OptIn(ExperimentalMaterial3Api::class)
@Composable
private fun DatePickerSheet(initial: LocalDate, onDismiss: () -> Unit, onPick: (LocalDate) -> Unit) {
    val state = rememberDatePickerState(
        initialSelectedDateMillis = TimeSupport.epochMillisStartOfDayUtc(initial),
    )

    DatePickerDialog(
        onDismissRequest = onDismiss,
        colors = DatePickerDefaults.colors(containerColor = PcColors.Surface),
        confirmButton = {
            TextButton(
                onClick = {
                    state.selectedDateMillis?.let {
                        onPick(TimeSupport.localDateFromEpochMillisUtc(it))
                    }
                },
            ) {
                Text("Done", color = PcColors.Primary, style = PcType.BodyStrong)
            }
        },
        dismissButton = {
            TextButton(onClick = onDismiss) {
                Text("Cancel", color = PcColors.InkSoft, style = PcType.BodySmall)
            }
        },
    ) {
        DatePicker(state = state, colors = DatePickerDefaults.colors(containerColor = PcColors.Surface))
    }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
private fun TimePickerSheet(initial: LocalTime, is24Hour: Boolean, onDismiss: () -> Unit, onPick: (LocalTime) -> Unit) {
    val state = rememberTimePickerState(initial.hour, initial.minute, is24Hour = is24Hour)

    DatePickerDialog(
        onDismissRequest = onDismiss,
        colors = DatePickerDefaults.colors(containerColor = PcColors.Surface),
        confirmButton = {
            TextButton(onClick = { onPick(LocalTime(state.hour, state.minute)) }) {
                Text("Done", color = PcColors.Primary, style = PcType.BodyStrong)
            }
        },
        dismissButton = {
            TextButton(onClick = onDismiss) {
                Text("Cancel", color = PcColors.InkSoft, style = PcType.BodySmall)
            }
        },
    ) {
        Box(
            Modifier
                .fillMaxWidth()
                .heightIn(min = 240.dp)
                .padding(horizontal = 24.dp, vertical = 12.dp),
            contentAlignment = Alignment.Center,
        ) {
            TimePicker(
                state = state,
                colors = TimePickerDefaults.colors(
                    clockDialColor = PcColors.Track,
                    clockDialSelectedContentColor = Color.White,
                    clockDialUnselectedContentColor = PcColors.Ink,
                    selectorColor = PcColors.Primary,
                    containerColor = PcColors.Surface,
                    periodSelectorBorderColor = PcColors.Border,
                    periodSelectorSelectedContainerColor = PcColors.PrimaryTint,
                    periodSelectorUnselectedContainerColor = Color.Transparent,
                    periodSelectorSelectedContentColor = PcColors.Primary,
                    periodSelectorUnselectedContentColor = PcColors.InkSoft,
                    timeSelectorSelectedContainerColor = PcColors.PrimaryTint,
                    timeSelectorUnselectedContainerColor = PcColors.Track,
                    timeSelectorSelectedContentColor = PcColors.Primary,
                    timeSelectorUnselectedContentColor = PcColors.Ink,
                ),
            )
        }
    }
}
