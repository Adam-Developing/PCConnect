package uk.co.adamkhattab.pcconnect.ui

import androidx.compose.animation.AnimatedContent
import androidx.compose.animation.core.tween
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.togetherWith
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import uk.co.adamkhattab.pcconnect.data.CommandPolicy
import uk.co.adamkhattab.pcconnect.data.CommandTypes
import uk.co.adamkhattab.pcconnect.data.Device

/**
 * "My PCs".
 *
 * The safe commands are one tap from the list. Anything that ends a session or
 * a power state lives one level down, on the PC's own screen, behind a
 * confirmation — so "shut down" is never adjacent to "lock".
 */
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.pulltorefresh.PullToRefreshBox

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun DevicesScreen(
    state: AppState,
    onRefresh: () -> Unit,
    onOpenDevice: (String) -> Unit,
    onCommand: (String, String) -> Unit,
    onNewReminder: (String?) -> Unit,
    onShareDownloadLink: () -> Unit,
    modifier: Modifier = Modifier,
) {
    PullToRefreshBox(
        isRefreshing = state.isLoading,
        onRefresh = onRefresh,
        modifier = modifier.fillMaxSize(),
    ) {
        if (state.isLoading && state.devices.isEmpty()) {
            Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) {
                CircularProgressIndicator(color = PcColors.Primary)
            }
        } else {
            AnimatedContent(
                targetState = state.devices.isEmpty(),
                transitionSpec = { fadeIn(tween(200)) togetherWith fadeOut(tween(180)) },
                label = "DevicesEmptyState",
                modifier = Modifier.fillMaxSize(),
            ) { isEmpty ->
        if (isEmpty) {
            NoDevicesYet(
                accountEmail = state.profile?.email ?: state.profile?.fullName?.ifBlank { null } ?: "your account",
                onShareDownloadLink = onShareDownloadLink,
                modifier = Modifier.fillMaxSize(),
            )
        } else {
            val isWide = LocalIsWideScreen.current
            LazyColumn(
                Modifier.fillMaxSize(),
                contentPadding = androidx.compose.foundation.layout.PaddingValues(
                    start = 16.dp,
                    end = 16.dp,
                    top = 6.dp,
                    bottom = 32.dp,
                ),
                verticalArrangement = Arrangement.spacedBy(10.dp),
            ) {
                if (isWide) {
                    items(state.devices.chunked(2), key = { pair -> pair.joinToString("-") { it.id } }) { pair ->
                        Row(
                            Modifier.fillMaxWidth().animateItem(),
                            horizontalArrangement = Arrangement.spacedBy(10.dp),
                        ) {
                            pair.forEach { device ->
                                DeviceCard(
                                    device = device,
                                    showReminderCount = state.remindersTargetable,
                                    onOpen = { onOpenDevice(device.id) },
                                    onCommand = { type -> onCommand(device.id, type) },
                                    onNewReminder = { onNewReminder(device.id) },
                                    modifier = Modifier.weight(1f),
                                )
                            }
                            if (pair.size == 1) Spacer(Modifier.weight(1f))
                        }
                    }
                } else {
                    items(state.devices, key = { it.id }) { device ->
                        DeviceCard(
                            device = device,
                            showReminderCount = state.remindersTargetable,
                            onOpen = { onOpenDevice(device.id) },
                            onCommand = { type -> onCommand(device.id, type) },
                            onNewReminder = { onNewReminder(device.id) },
                            modifier = Modifier.animateItem(),
                        )
                    }
                }

                item {
                    Spacer(Modifier.height(2.dp))
                    AddAPcCard()
                }
            }
        }
    }
    }
    }
}

@OptIn(ExperimentalLayoutApi::class)
@Composable
private fun DeviceCard(
    device: Device,
    showReminderCount: Boolean,
    onOpen: () -> Unit,
    onCommand: (String) -> Unit,
    onNewReminder: () -> Unit,
    modifier: Modifier = Modifier,
) {
    val is24Hour = rememberIs24HourFormat()

    PcCard(modifier.fillMaxWidth(), onClick = onOpen) {
        Column(Modifier.padding(16.dp)) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                Column(Modifier.weight(1f)) {
                    Text(device.displayName, color = PcColors.Ink, style = PcType.CardTitle)

                    Spacer(Modifier.height(3.dp))

                    Row(
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.spacedBy(6.dp),
                    ) {
                        Dot(if (device.isOnline) PcColors.OnlineDot else PcColors.OfflineDot, 8.dp)
                        Text(
                            describeDevice(device, showReminderCount, is24Hour),
                            color = PcColors.InkSoft,
                            style = PcType.Caption.copy(fontSize = 13.sp),
                        )
                    }
                }

                PcIcon(PcIcons.ChevronRight, null, size = 22.dp, tint = PcColors.InkFaint)
            }

            Spacer(Modifier.height(14.dp))

            FlowRow(
                horizontalArrangement = Arrangement.spacedBy(8.dp),
                verticalArrangement = Arrangement.spacedBy(8.dp),
            ) {
                listOf(CommandTypes.LOCK, CommandTypes.SLEEP).forEach { type ->
                    if (CommandPolicy.isCommandAllowed(device, type)) {
                        val enabled = device.isOnline
                        PcChip(
                            text = CommandTypes.label(type),
                            icon = PcIcons.forCommand(type),
                            style = if (enabled) ChipStyle.Outline else ChipStyle.Disabled,
                            onClick = { onCommand(type) },
                        )
                    }
                }

                PcChip(
                    text = "Reminder",
                    icon = PcIcons.Add,
                    style = ChipStyle.Tinted,
                    onClick = onNewReminder,
                )
            }
        }
    }
}

private fun describeDevice(device: Device, showReminderCount: Boolean, is24Hour: Boolean): String = buildList {
    add(
        if (device.isOnline) {
            "Online"
        } else {
            device.lastSeenAt?.let { "Last seen ${AppViewModel.formatLogTime(it, is24Hour)}" } ?: "Never seen"
        },
    )
    if (device.osVersion.isNotBlank()) add(device.osVersion)
}.joinToString(" · ")

/** Where a PC gets added, in the design's numbered-steps card. */
@Composable
private fun NoDevicesYet(
    accountEmail: String,
    onShareDownloadLink: () -> Unit,
    modifier: Modifier = Modifier,
) {
    Column(
        modifier
            .fillMaxSize()
            .padding(16.dp),
        verticalArrangement = Arrangement.Center,
    ) {
        PcCard(Modifier.fillMaxWidth(), shape = PcShapes.Tile) {
            Column(
                Modifier.padding(horizontal = 24.dp, vertical = 28.dp),
                horizontalAlignment = Alignment.CenterHorizontally,
            ) {
                Box(
                    Modifier
                        .size(64.dp)
                        .clip(androidx.compose.foundation.shape.RoundedCornerShape(20.dp))
                        .background(PcColors.PrimaryTint),
                    contentAlignment = Alignment.Center,
                ) {
                    PcIcon(PcIcons.Computer, null, size = 32.dp, tint = PcColors.Primary)
                }

                Spacer(Modifier.height(18.dp))
                Text("No PCs yet", color = PcColors.Ink, style = PcType.Heading.copy(fontSize = 19.sp))
                Spacer(Modifier.height(8.dp))
                Text(
                    "Install PCConnect on a Windows PC and sign in there as $accountEmail. " +
                        "The PC will appear here automatically.",
                    color = PcColors.InkSoft,
                    style = PcType.BodySmall,
                    textAlign = TextAlign.Center,
                )

                Spacer(Modifier.height(22.dp))

                Column(Modifier.fillMaxWidth(), verticalArrangement = Arrangement.spacedBy(10.dp)) {
                    listOf(
                        "Download PCConnect for Windows",
                        "Sign in with this account on the PC",
                    ).forEachIndexed { index, step ->
                        Row(
                            horizontalArrangement = Arrangement.spacedBy(12.dp),
                            verticalAlignment = Alignment.CenterVertically,
                        ) {
                            Box(
                                Modifier.size(24.dp).clip(CircleShape).background(PcColors.Ink),
                                contentAlignment = Alignment.Center,
                            ) {
                                Text(
                                    "${index + 1}",
                                    color = PcColors.OnInk,
                                    style = PcType.MonoSmall.copy(fontWeight = FontWeight.SemiBold),
                                )
                            }
                            Text(step, color = PcColors.Ink, style = PcType.BodySmall)
                        }
                    }
                }

                Spacer(Modifier.height(12.dp))

                QuietButton(
                    text = "Send myself the download link",
                    onClick = onShareDownloadLink,
                    icon = PcIcons.IosShare,
                )
            }
        }
    }
}

/** Explains the only supported way to add another PC. */
@Composable
private fun AddAPcCard() {
    PcCard(Modifier.fillMaxWidth()) {
        Column(Modifier.padding(16.dp)) {
            Text("Add another PC", color = PcColors.Ink, style = PcType.BodyStrong)
            Spacer(Modifier.height(4.dp))
            Caption("Install PCConnect there and sign in with this account. It will appear in this list automatically.")
        }
    }
}
