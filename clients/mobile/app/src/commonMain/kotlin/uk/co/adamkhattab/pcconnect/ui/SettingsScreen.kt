package uk.co.adamkhattab.pcconnect.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalUriHandler
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.compose.LocalLifecycleOwner
import uk.co.adamkhattab.pcconnect.AppBuildInfo
import uk.co.adamkhattab.pcconnect.data.CommandTypes
import uk.co.adamkhattab.pcconnect.data.GoogleCalendarStatus
import uk.co.adamkhattab.pcconnect.data.PcConnectApi
import uk.co.adamkhattab.pcconnect.data.ThemeMode

@Composable
fun SettingsScreen(
    state: AppState,
    biometricAvailable: Boolean,
    onToggleAppLock: (Boolean) -> Unit,
    onToggleBiometric: (Boolean) -> Unit,
    onToggleCommandProtection: (String) -> Unit,
    onSelectThemeMode: (ThemeMode) -> Unit = {},
    onConnectGoogleCalendar: ((String) -> Unit) -> Unit = {},
    onRefreshGoogleCalendar: () -> Unit = {},
    onSyncGoogleCalendar: () -> Unit = {},
    onToggleGoogleCalendarSync: (Boolean) -> Unit = {},
    onToggleGoogleCalendarSelection: (String) -> Unit = {},
    onDisconnectGoogleCalendar: () -> Unit = {},
    baseUrl: String,
    onBaseUrl: (String) -> Unit,
    onCheckForUpdates: () -> Unit = {},
    onStartUpdate: (() -> Unit)? = null,
    onChangePassword: (String, String) -> Unit,
    onSignOut: () -> Unit,
    modifier: Modifier = Modifier,
) {
    var changingPassword by remember { mutableStateOf(false) }
    val isWide = LocalIsWideScreen.current

    LazyColumn(
        modifier.fillMaxSize(),
        contentPadding = PaddingValues(start = 16.dp, end = 16.dp, top = 6.dp, bottom = 32.dp),
        verticalArrangement = Arrangement.spacedBy(14.dp),
    ) {
        if (isWide) {
            item {
                Row(
                    Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.spacedBy(14.dp),
                    verticalAlignment = Alignment.Top,
                ) {
                    Column(
                        Modifier.weight(1f),
                        verticalArrangement = Arrangement.spacedBy(14.dp),
                    ) {
                        ProfileCard(state)
                        AppearanceCard(
                            themeMode = state.themeMode,
                            onSelectThemeMode = onSelectThemeMode,
                        )
                        AppUpdatesCard(
                            state = state,
                            onCheckForUpdates = onCheckForUpdates,
                            onStartUpdate = onStartUpdate,
                        )
                        AdvancedCard(baseUrl = baseUrl, onBaseUrl = onBaseUrl)
                    }
                    Column(
                        Modifier.weight(1f),
                        verticalArrangement = Arrangement.spacedBy(14.dp),
                    ) {
                        GoogleCalendarCard(
                            status = state.googleCalendar,
                            busy = state.isGoogleCalendarBusy,
                            onConnect = onConnectGoogleCalendar,
                            onRefreshStatus = onRefreshGoogleCalendar,
                            onSyncNow = onSyncGoogleCalendar,
                            onToggleSync = onToggleGoogleCalendarSync,
                            onToggleCalendar = onToggleGoogleCalendarSelection,
                            onDisconnect = onDisconnectGoogleCalendar,
                        )
                        SecurityCard(
                            state = state,
                            biometricAvailable = biometricAvailable,
                            onToggleAppLock = onToggleAppLock,
                            onToggleBiometric = onToggleBiometric,
                            onToggleCommandProtection = onToggleCommandProtection,
                            onChangePassword = { changingPassword = true },
                        )
                        ActivityCard(state)
                        QuietButton(
                            text = "Sign out",
                            onClick = onSignOut,
                            contentColour = PcColors.DangerInk,
                        )
                    }
                }
            }
        } else {
            item { ProfileCard(state) }
            item {
                AppearanceCard(
                    themeMode = state.themeMode,
                    onSelectThemeMode = onSelectThemeMode,
                )
            }
            item {
                GoogleCalendarCard(
                    status = state.googleCalendar,
                    busy = state.isGoogleCalendarBusy,
                    onConnect = onConnectGoogleCalendar,
                    onRefreshStatus = onRefreshGoogleCalendar,
                    onSyncNow = onSyncGoogleCalendar,
                    onToggleSync = onToggleGoogleCalendarSync,
                    onToggleCalendar = onToggleGoogleCalendarSelection,
                    onDisconnect = onDisconnectGoogleCalendar,
                )
            }
            item {
                SecurityCard(
                    state = state,
                    biometricAvailable = biometricAvailable,
                    onToggleAppLock = onToggleAppLock,
                    onToggleBiometric = onToggleBiometric,
                    onToggleCommandProtection = onToggleCommandProtection,
                    onChangePassword = { changingPassword = true },
                )
            }
            item { ActivityCard(state) }
            item {
                AppUpdatesCard(
                    state = state,
                    onCheckForUpdates = onCheckForUpdates,
                    onStartUpdate = onStartUpdate,
                )
            }
            item { AdvancedCard(baseUrl = baseUrl, onBaseUrl = onBaseUrl) }

            item {
                QuietButton(
                    text = "Sign out",
                    onClick = onSignOut,
                    contentColour = PcColors.DangerInk,
                )
            }
        }

        item {
            Text(
                "PCConnect ${AppBuildInfo.versionName}",
                Modifier.fillMaxWidth(),
                color = PcColors.InkFaint,
                style = PcType.Caption.copy(fontSize = 12.sp),
                textAlign = TextAlign.Center,
            )
        }
    }

    if (changingPassword) {
        ChangePasswordDialog(
            onDismiss = { changingPassword = false },
            onConfirm = { current, replacement ->
                onChangePassword(current, replacement)
                changingPassword = false
            },
        )
    }
}

@Composable
private fun ProfileCard(state: AppState) {
    val profile = state.profile

    PcCard(Modifier.fillMaxWidth()) {
        Row(
            Modifier.padding(horizontal = 16.dp, vertical = 14.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(14.dp),
        ) {
            Box(
                Modifier.size(44.dp).clip(CircleShape).background(PcColors.PrimaryTint),
                contentAlignment = Alignment.Center,
            ) {
                Text(
                    initialsOf(profile?.fullName?.ifBlank { null } ?: profile?.email ?: "?"),
                    color = PcColors.Primary,
                    style = PcType.BodyStrong.copy(fontSize = 16.sp),
                )
            }

            Column(Modifier.weight(1f)) {
                Text(
                    profile?.fullName?.ifBlank { null } ?: profile?.email ?: "Signed in",
                    color = PcColors.Ink,
                    style = PcType.BodyStrong.copy(fontSize = 16.sp),
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                )
                Text(
                    profile?.email ?: "",
                    color = PcColors.InkSoft,
                    style = PcType.Caption.copy(fontSize = 13.sp),
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                )
            }
        }
    }
}

internal fun initialsOf(name: String): String =
    name.split(' ', '.', '_', '-')
        .filter { it.isNotBlank() }
        .take(2)
        .map { it.first().uppercaseChar() }
        .joinToString("")
        .ifEmpty { "?" }

@Composable
private fun AppearanceCard(
    themeMode: ThemeMode,
    onSelectThemeMode: (ThemeMode) -> Unit,
) {
    PcCard(Modifier.fillMaxWidth()) {
        Column(Modifier.padding(horizontal = 16.dp, vertical = 14.dp)) {
            Row(
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(14.dp),
            ) {
                Box(
                    Modifier
                        .size(40.dp)
                        .clip(CircleShape)
                        .background(PcColors.PrimaryTint),
                    contentAlignment = Alignment.Center,
                ) {
                    PcIcon(
                        PcIcons.Contrast,
                        contentDescription = null,
                        size = 22.dp,
                        tint = PcColors.Primary,
                    )
                }

                Column(Modifier.weight(1f)) {
                    Text("Appearance", color = PcColors.Ink, style = PcType.BodyStrong)
                    Caption(
                        when (themeMode) {
                            ThemeMode.System -> "Follows your phone's system theme"
                            ThemeMode.Light -> "Always uses the light theme"
                            ThemeMode.Dark -> "Always uses the dark theme"
                        },
                    )
                }
            }

            Spacer(Modifier.height(14.dp))

            val modes = ThemeMode.entries
            SegmentedPair(
                options = modes.map { it.label },
                selectedIndex = modes.indexOf(themeMode).coerceAtLeast(0),
                onSelect = { index -> modes.getOrNull(index)?.let(onSelectThemeMode) },
            )
        }
    }
}

@Composable
private fun GoogleCalendarCard(
    status: GoogleCalendarStatus?,
    busy: Boolean,
    onConnect: ((String) -> Unit) -> Unit,
    onRefreshStatus: () -> Unit,
    onSyncNow: () -> Unit,
    onToggleSync: (Boolean) -> Unit,
    onToggleCalendar: (String) -> Unit,
    onDisconnect: () -> Unit,
) {
    val uriHandler = LocalUriHandler.current
    val lifecycleOwner = LocalLifecycleOwner.current
    val is24Hour = rememberIs24HourFormat()
    var awaitingAuth by rememberSaveable { mutableStateOf(false) }

    DisposableEffect(lifecycleOwner, awaitingAuth) {
        val observer = LifecycleEventObserver { _, event ->
            if (event == Lifecycle.Event.ON_RESUME && awaitingAuth) {
                awaitingAuth = false
                onRefreshStatus()
            }
        }
        lifecycleOwner.lifecycle.addObserver(observer)
        onDispose { lifecycleOwner.lifecycle.removeObserver(observer) }
    }

    val isConnected = status?.isConnected == true
    val isConfigured = status?.isConfigured == true

    PcCard(Modifier.fillMaxWidth()) {
        Column(Modifier.padding(horizontal = 16.dp, vertical = 14.dp)) {
            Row(
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(12.dp),
            ) {
                Box(
                    Modifier
                        .size(40.dp)
                        .clip(CircleShape)
                        .background(PcColors.Track),
                    contentAlignment = Alignment.Center,
                ) {
                    PcIcon(
                        PcIcons.GoogleCalendar,
                        contentDescription = null,
                        size = 22.dp,
                        tint = Color.Unspecified,
                    )
                }

                Column(Modifier.weight(1f)) {
                    Text("Google Calendar", color = PcColors.Ink, style = PcType.BodyStrong)
                    Caption(
                        when {
                            status == null -> "Checking connection status..."
                            isConnected -> status.googleEmail ?: "Connected"
                            !isConfigured -> "Not configured on this server"
                            else -> "Import events using their reminder lead time"
                        },
                    )
                }

                if (status != null) {
                    StatusPill(
                        text = if (isConnected) "Connected" else "Not linked",
                        ink = if (isConnected) PcColors.OnlineInk else PcColors.InkSoft,
                        background = if (isConnected) PcColors.OnlineBg else PcColors.Track,
                        dot = if (isConnected) PcColors.OnlineDot else null,
                    )
                }
            }

            Spacer(Modifier.height(10.dp))
            Caption(
                "Events trigger reminders using Google Calendar's 'Remind me X before' setting, or at start time if none is set.",
            )

            status?.lastSyncError?.takeIf { it.isNotBlank() }?.let { err ->
                Spacer(Modifier.height(10.dp))
                InfoNote(
                    text = err,
                    icon = PcIcons.Info,
                    background = PcColors.DangerBg,
                    iconTint = PcColors.DangerInk,
                )
            }

            if (status != null && isConfigured && !isConnected) {
                Spacer(Modifier.height(12.dp))
                PrimaryButton(
                    text = "Connect Google Calendar",
                    enabled = !busy,
                    loading = busy,
                    height = 44.dp,
                    onClick = {
                        onConnect { url ->
                            awaitingAuth = true
                            runCatching { uriHandler.openUri(url) }
                        }
                    },
                )
            }

            if (isConnected && status != null) {
                Spacer(Modifier.height(10.dp))
                Caption(
                    buildString {
                        status.lastSyncedAt?.let {
                            append("Last synced ${AppViewModel.formatLogTime(it, is24Hour)}")
                        } ?: append("Initial sync pending")
                        append(" · ")
                        append(
                            if (status.importedReminderCount == 1) {
                                "1 imported reminder"
                            } else {
                                "${status.importedReminderCount} imported reminders"
                            },
                        )
                    },
                    color = PcColors.InkSoft,
                )

                Spacer(Modifier.height(10.dp))
                RowDivider()

                Row(
                    Modifier
                        .fillMaxWidth()
                        .clickable(enabled = !busy) { onToggleSync(!status.syncEnabled) }
                        .padding(vertical = 12.dp),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(12.dp),
                ) {
                    Column(Modifier.weight(1f)) {
                        Text("Automatic sync", color = PcColors.Ink, style = PcType.Body)
                        Caption("Keep upcoming events imported in the background")
                    }
                    PcSwitch(
                        checked = status.syncEnabled,
                        onCheckedChange = onToggleSync,
                        enabled = !busy,
                    )
                }

                if (status.calendars.isNotEmpty()) {
                    Column(
                        Modifier
                            .fillMaxWidth()
                            .clip(PcShapes.Control)
                            .border(1.dp, PcColors.Border, PcShapes.Control),
                    ) {
                        status.calendars.forEachIndexed { index, cal ->
                            if (index > 0) RowDivider()
                            Row(
                                Modifier
                                    .fillMaxWidth()
                                    .clickable(enabled = !busy) { onToggleCalendar(cal.id) }
                                    .padding(horizontal = 12.dp, vertical = 10.dp),
                                verticalAlignment = Alignment.CenterVertically,
                                horizontalArrangement = Arrangement.spacedBy(12.dp),
                            ) {
                                PcCheck(checked = cal.isSelected)
                                Box(
                                    Modifier
                                        .size(9.dp)
                                        .clip(CircleShape)
                                        .background(parseHexColorOrNull(cal.colorHex) ?: GoogleCalendarDefaultColor),
                                )
                                Text(
                                    if (cal.isPrimary) "${cal.summary} (Primary)" else cal.summary,
                                    color = PcColors.Ink,
                                    style = PcType.BodySmall,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis,
                                    modifier = Modifier.weight(1f),
                                )
                            }
                        }
                    }
                }

                Spacer(Modifier.height(12.dp))
                Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                    QuietButton(
                        text = "Sync now",
                        icon = PcIcons.Sync,
                        enabled = !busy,
                        height = 42.dp,
                        onClick = onSyncNow,
                        modifier = Modifier.weight(1f),
                    )
                    QuietButton(
                        text = "Disconnect",
                        enabled = !busy,
                        height = 42.dp,
                        contentColour = PcColors.DangerInk,
                        onClick = onDisconnect,
                        modifier = Modifier.weight(1f),
                    )
                }
            }
        }
    }
}

@Composable
private fun SecurityCard(
    state: AppState,
    biometricAvailable: Boolean,
    onToggleAppLock: (Boolean) -> Unit,
    onToggleBiometric: (Boolean) -> Unit,
    onToggleCommandProtection: (String) -> Unit,
    onChangePassword: () -> Unit,
) {
    PcCard(Modifier.fillMaxWidth()) {
        // Whole-app lock with fingerprint or password
        Row(
            Modifier
                .fillMaxWidth()
                .clickable { onToggleAppLock(!state.appLockEnabled) }
                .padding(horizontal = 16.dp, vertical = 14.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(14.dp),
        ) {
            Box(
                Modifier
                    .size(40.dp)
                    .clip(CircleShape)
                    .background(if (state.appLockEnabled) PcColors.PrimaryTint else PcColors.Track),
                contentAlignment = Alignment.Center,
            ) {
                PcIcon(
                    PcIcons.Lock,
                    null,
                    size = 22.dp,
                    tint = if (state.appLockEnabled) PcColors.Primary else PcColors.InkFaint,
                )
            }

            Column(Modifier.weight(1f)) {
                Text("App lock", color = PcColors.Ink, style = PcType.BodyStrong)
                Caption(
                    if (state.appLockEnabled) {
                        if (biometricAvailable) {
                            "Require fingerprint or password to open PCConnect"
                        } else {
                            "Require your PCConnect password to open the app"
                        }
                    } else {
                        "Lock PCConnect with fingerprint or password when closed"
                    },
                )
            }

            PcSwitch(
                checked = state.appLockEnabled,
                onCheckedChange = onToggleAppLock,
            )
        }

        RowDivider(startIndent = 16.dp)

        // Single option for fingerprint confirmation
        Row(
            Modifier
                .fillMaxWidth()
                .clickable(enabled = biometricAvailable) { onToggleBiometric(!state.biometricEnabled) }
                .padding(horizontal = 16.dp, vertical = 14.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(14.dp),
        ) {
            Box(
                Modifier
                    .size(40.dp)
                    .clip(CircleShape)
                    .background(if (state.biometricEnabled) PcColors.PrimaryTint else PcColors.Track),
                contentAlignment = Alignment.Center,
            ) {
                PcIcon(
                    PcIcons.Fingerprint,
                    null,
                    size = 24.dp,
                    tint = if (state.biometricEnabled) PcColors.Primary else PcColors.InkFaint,
                )
            }

            Column(Modifier.weight(1f)) {
                Text("Fingerprint confirmation", color = PcColors.Ink, style = PcType.BodyStrong)
                Caption(
                    if (!biometricAvailable) {
                        "Fingerprint sensor unavailable on this device"
                    } else if (state.biometricEnabled) {
                        "Confirm protected commands using your fingerprint"
                    } else {
                        "Disabled (password required for protected commands)"
                    },
                )
            }

            PcSwitch(
                checked = state.biometricEnabled,
                onCheckedChange = onToggleBiometric,
                enabled = biometricAvailable,
            )
        }

        RowDivider(startIndent = 16.dp)

        // Mobile-owned command protection preferences (freely editable across multiple PCs)
        Column(Modifier.padding(horizontal = 16.dp, vertical = 14.dp)) {
            Text("Protected commands", color = PcColors.Ink, style = PcType.BodyStrong)
            Spacer(Modifier.height(2.dp))
            Caption("Choose your mobile preferences for commands sent from this phone:")

            Spacer(Modifier.height(10.dp))

            InfoNote(
                text = "You can edit your mobile preferences freely for all your PCs. When controlling a specific PC, that desktop's own preferences take priority.",
                icon = PcIcons.Info,
                background = PcColors.PrimaryTint,
                iconTint = PcColors.Primary,
                modifier = Modifier.fillMaxWidth(),
            )

            Spacer(Modifier.height(12.dp))

            val allCommands = listOf(
                CommandTypes.SHUTDOWN,
                CommandTypes.RESTART,
                CommandTypes.SIGN_OUT,
                CommandTypes.HIBERNATE,
                CommandTypes.SLEEP,
                CommandTypes.LOCK,
            )

            val confirmLabel = if (state.biometricEnabled) "fingerprint confirmation" else "password confirmation"

            Column(
                Modifier
                    .fillMaxWidth()
                    .clip(PcShapes.Control)
                    .border(1.dp, PcColors.Border, PcShapes.Control),
            ) {
                allCommands.forEachIndexed { index, cmdType ->
                    if (index > 0) RowDivider()

                    val isProtected = cmdType in state.mobileProtectedCommands

                    val iconTint = when (cmdType) {
                        CommandTypes.SHUTDOWN, CommandTypes.RESTART -> PcColors.Danger
                        CommandTypes.HIBERNATE, CommandTypes.SLEEP, CommandTypes.SIGN_OUT -> PcColors.WarnInk
                        else -> PcColors.Primary
                    }

                    Row(
                        Modifier
                            .fillMaxWidth()
                            .clickable { onToggleCommandProtection(cmdType) }
                            .padding(horizontal = 14.dp, vertical = 12.dp),
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.spacedBy(12.dp),
                    ) {
                        Box(
                            Modifier
                                .size(36.dp)
                                .clip(PcShapes.SmallControl)
                                .background(if (isProtected) iconTint.copy(alpha = 0.12f) else PcColors.Track),
                            contentAlignment = Alignment.Center,
                        ) {
                            PcIcon(
                                PcIcons.forCommand(cmdType),
                                null,
                                size = 20.dp,
                                tint = if (isProtected) iconTint else PcColors.InkSoft,
                            )
                        }

                        Column(Modifier.weight(1f)) {
                            Text(
                                CommandTypes.label(cmdType),
                                color = PcColors.Ink,
                                style = PcType.BodyStrong,
                            )
                            Caption(
                                if (isProtected) {
                                    "Requires $confirmLabel"
                                } else {
                                    "No mobile confirmation"
                                },
                            )
                        }

                        PcSwitch(
                            checked = isProtected,
                            onCheckedChange = { onToggleCommandProtection(cmdType) },
                        )
                    }
                }
            }
        }

        RowDivider(startIndent = 16.dp)

        SettingRow(
            icon = PcIcons.Key,
            title = "Change password",
            onClick = onChangePassword,
        )
    }
}

@Composable
private fun SettingRow(
    icon: org.jetbrains.compose.resources.DrawableResource,
    title: String,
    onClick: () -> Unit,
    subtitle: String? = null,
) {
    Row(
        Modifier
            .fillMaxWidth()
            .clickable(onClick = onClick)
            .padding(horizontal = 16.dp, vertical = 14.dp),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(14.dp),
    ) {
        PcIcon(icon, null, size = 22.dp)

        Column(Modifier.weight(1f)) {
            Text(title, color = PcColors.Ink, style = PcType.Body)
            if (subtitle != null) Caption(subtitle)
        }

        PcIcon(PcIcons.ChevronRight, null, size = 22.dp, tint = PcColors.InkFaint)
    }
}

/**
 * What has been sent from this phone and what came back.
 *
 * The app this replaces failed silently: a command that did not work left no
 * trace at all. This is the first thing to ask someone for when they say it
 * isn't working.
 */
@Composable
private fun ActivityCard(state: AppState) {
    var open by rememberSaveable { mutableStateOf(false) }

    PcCard(Modifier.fillMaxWidth()) {
        Row(
            Modifier
                .fillMaxWidth()
                .clickable { open = !open }
                .padding(horizontal = 16.dp, vertical = 14.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(14.dp),
        ) {
            PcIcon(PcIcons.History, null, size = 22.dp)

            Column(Modifier.weight(1f)) {
                Row(
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                ) {
                    Text("Activity", color = PcColors.Ink, style = PcType.Body)
                    Text(
                        "${state.commands.size}",
                        Modifier
                            .clip(PcShapes.Pill)
                            .background(PcColors.Track)
                            .padding(horizontal = 7.dp, vertical = 2.dp),
                        color = PcColors.InkFaint,
                        style = PcType.Label.copy(fontSize = 12.sp),
                    )
                }
                Caption("Commands sent from this phone and what happened.")
            }

            PcIcon(
                if (open) PcIcons.ExpandLess else PcIcons.ExpandMore,
                null,
                size = 22.dp,
                tint = PcColors.InkFaint,
            )
        }

        if (open) {
            val is24Hour = rememberIs24HourFormat()
            if (state.commands.isEmpty()) {
                Column(Modifier.padding(horizontal = 16.dp, vertical = 14.dp)) {
                    Caption("Nothing sent from this phone yet.")
                }
            } else {
                state.commands.take(20).forEach { command ->
                    RowDivider()

                    Row(
                        Modifier.fillMaxWidth().padding(horizontal = 14.dp, vertical = 11.dp),
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.spacedBy(12.dp),
                    ) {
                        Text(
                            AppViewModel.formatLogTime(command.issuedAt, is24Hour),
                            Modifier.widthIn(min = 52.dp),
                            color = PcColors.InkSoft,
                            style = PcType.MonoSmall,
                        )

                        Column(Modifier.weight(1f)) {
                            Text(
                                CommandTypes.label(command.type),
                                color = PcColors.Ink,
                                style = PcType.BodySmall.copy(fontSize = 14.5.sp),
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis,
                            )
                            val devName = state.devices.firstOrNull { it.id == command.deviceId }?.displayName
                                ?: "That PC"
                            val failureMessage = command.resultMessage?.takeIf { it.isNotBlank() && command.status == "failed" }

                            if (failureMessage != null) {
                                Text(
                                    "$devName · $failureMessage",
                                    color = PcColors.DangerInk,
                                    style = PcType.Caption.copy(fontSize = 12.sp),
                                    maxLines = 2,
                                    overflow = TextOverflow.Ellipsis,
                                )
                            } else {
                                Caption(devName)
                            }
                        }

                        OutcomeBadge(
                            text = outcomeLabel(command),
                            tone = outcomeTone(command),
                        )
                    }
                }
            }
        }
    }
}

/**
 * The backend address.
 *
 * The address is here because a build-time default must stay overridable at
 * runtime (06 §1) — the app this replaces compiled a developer's LAN address
 * into a release build.
 */
@Composable
private fun AppUpdatesCard(
    state: AppState,
    onCheckForUpdates: () -> Unit,
    onStartUpdate: (() -> Unit)? = null,
) {
    val uriHandler = LocalUriHandler.current
    val storeName = state.updateStoreName
    val versionSuffix = state.availableUpdateVersion?.takeIf { it.contains('.') }?.let { " (v$it)" }.orEmpty()
    val statusText = when {
        state.isCheckingForUpdates -> "Installed ${AppBuildInfo.versionName} · Checking $storeName..."
        state.isUpdateRequired -> "Installed ${AppBuildInfo.versionName} · Update required on $storeName"
        state.isUpdateDownloaded -> "Update downloaded from $storeName · Ready to install"
        state.isUpdateAvailable -> "Installed ${AppBuildInfo.versionName} · Update$versionSuffix available on $storeName"
        else -> "Installed ${AppBuildInfo.versionName} · Checked via $storeName"
    }

    PcCard(Modifier.fillMaxWidth()) {
        Column(Modifier.padding(horizontal = 16.dp, vertical = 14.dp)) {
            Row(
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(14.dp),
            ) {
                Box(
                    Modifier
                        .size(40.dp)
                        .clip(CircleShape)
                        .background(if (state.isUpdateRequired) PcColors.WarnBg else PcColors.PrimaryTint),
                    contentAlignment = Alignment.Center,
                ) {
                    PcIcon(
                        PcIcons.Refresh,
                        contentDescription = null,
                        size = 22.dp,
                        tint = if (state.isUpdateRequired) PcColors.WarnInk else PcColors.Primary,
                    )
                }

                Column(Modifier.weight(1f)) {
                    Text("App updates", color = PcColors.Ink, style = PcType.BodyStrong)
                    Caption(statusText)
                }
            }

            Spacer(Modifier.height(12.dp))

            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                QuietButton(
                    text = if (state.isCheckingForUpdates) "Checking..." else "Check for updates",
                    onClick = onCheckForUpdates,
                    enabled = !state.isCheckingForUpdates,
                    height = 42.dp,
                    modifier = Modifier.weight(1f),
                )

                if (state.isUpdateAvailable || state.isUpdateRequired || state.isUpdateDownloaded) {
                    PrimaryButton(
                        text = if (state.isUpdateDownloaded) "Install update" else "Update",
                        onClick = {
                            if (onStartUpdate != null) {
                                onStartUpdate()
                            } else {
                                val url = state.updateDownloadUrl
                                if (PcConnectApi.isSafeHttpsUrl(url)) {
                                    runCatching { uriHandler.openUri(url) }
                                }
                            }
                        },
                        height = 42.dp,
                        modifier = Modifier.weight(1f),
                    )
                }
            }
        }
    }
}

@Composable
private fun AdvancedCard(baseUrl: String, onBaseUrl: (String) -> Unit) {
    var draft by rememberSaveable(baseUrl) { mutableStateOf(baseUrl) }

    PcCard(Modifier.fillMaxWidth()) {
        Column(Modifier.padding(16.dp)) {
            Text("PCConnect server", color = PcColors.Ink, style = PcType.Body)
            Spacer(Modifier.height(8.dp))

            PcTextField(
                value = draft,
                onValueChange = { draft = it },
                height = 46.dp,
                textStyle = PcType.MonoTime.copy(fontSize = 13.sp),
                keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Uri),
            )

            if (draft.trim().trimEnd('/') != baseUrl) {
                Spacer(Modifier.height(8.dp))
                QuietButton("Save server address", onClick = { onBaseUrl(draft) }, height = 42.dp)
            }
        }
    }
}

@Composable
private fun ChangePasswordDialog(onDismiss: () -> Unit, onConfirm: (String, String) -> Unit) {
    var current by remember { mutableStateOf("") }
    var replacement by remember { mutableStateOf("") }

    val ready = current.isNotEmpty() && replacement.length >= 12

    AlertDialog(
        onDismissRequest = onDismiss,
        containerColor = PcColors.Surface,
        shape = PcShapes.Dialog,
        title = { Text("Change password", color = PcColors.Ink, style = PcType.Heading) },
        text = {
            Column {
                PcTextField(
                    value = current,
                    onValueChange = { current = it },
                    label = "Current password",
                    height = 48.dp,
                    keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Password),
                    visualTransformation = PasswordVisualTransformation(),
                )
                Spacer(Modifier.height(12.dp))
                PcTextField(
                    value = replacement,
                    onValueChange = { replacement = it },
                    label = "New password",
                    height = 48.dp,
                    keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Password),
                    visualTransformation = PasswordVisualTransformation(),
                )
                Spacer(Modifier.height(10.dp))
                Caption("At least 12 characters. Every other signed-in session stays signed in.")
            }
        },
        confirmButton = {
            TextButton(onClick = { onConfirm(current, replacement) }, enabled = ready) {
                Text(
                    "Change it",
                    color = if (ready) PcColors.Primary else PcColors.InkDisabled,
                    style = PcType.BodyStrong,
                )
            }
        },
        dismissButton = {
            TextButton(onClick = onDismiss) {
                Text("Cancel", color = PcColors.InkSoft, style = PcType.BodySmall)
            }
        },
    )
}
