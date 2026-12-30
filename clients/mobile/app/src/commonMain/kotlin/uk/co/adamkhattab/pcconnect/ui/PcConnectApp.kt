package uk.co.adamkhattab.pcconnect.ui

import androidx.compose.animation.AnimatedContent
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.core.FastOutSlowInEasing
import androidx.compose.animation.core.animateDpAsState
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.spring
import androidx.compose.animation.core.tween
import androidx.compose.animation.expandVertically
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.shrinkVertically
import androidx.compose.animation.slideInHorizontally
import androidx.compose.animation.slideOutHorizontally
import androidx.compose.animation.togetherWith
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.asPaddingValues
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.navigationBars
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.safeDrawing
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.windowInsetsPadding
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Snackbar
import androidx.compose.material3.SnackbarDuration
import androidx.compose.material3.SnackbarHost
import androidx.compose.material3.SnackbarHostState
import androidx.compose.material3.SnackbarResult
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.platform.LocalLayoutDirection
import androidx.compose.ui.platform.LocalUriHandler
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import org.jetbrains.compose.resources.DrawableResource
import uk.co.adamkhattab.pcconnect.PlatformBackHandler
import uk.co.adamkhattab.pcconnect.data.CommandTypes
import uk.co.adamkhattab.pcconnect.data.PcConnectApi
import uk.co.adamkhattab.pcconnect.data.Reminder

enum class Tab(val label: String, val icon: DrawableResource) {
    Pcs("PCs", PcIcons.Computer),
    Reminders("Reminders", PcIcons.Notifications),
    Settings("Settings", PcIcons.Settings),
}

private sealed interface AppNavScreen {
    data class TabView(val tab: Tab) : AppNavScreen
    data class DeviceDetail(val deviceId: String) : AppNavScreen
}

private enum class AuthShellGate {
    SignedOut,
    Locked,
    Unlocked,
}

@Composable
fun PcConnectApp(
    viewModel: AppViewModel,
    onShareDownloadLink: () -> Unit,
    onBiometricPrompt: (title: String, subtitle: String, (Boolean) -> Unit) -> Unit,
    biometricAvailable: Boolean,
    onExitApp: () -> Unit = {},
) {
    val state by viewModel.state.collectAsStateWithLifecycle()
    val snackbar = remember { SnackbarHostState() }
    val is24HourFormat = uk.co.adamkhattab.pcconnect.rememberIs24HourFormat()

    // Stored as ordinal Int so iOS SaveableStateRegistry can persist it cleanly.
    var tabOrdinal by rememberSaveable { mutableIntStateOf(Tab.Pcs.ordinal) }
    val tab = Tab.entries.getOrElse(tabOrdinal) { Tab.Pcs }
    var openDeviceId by rememberSaveable { mutableStateOf<String?>(null) }
    var composingFor by remember { mutableStateOf<ReminderTarget?>(null) }

    CompositionLocalProvider(LocalIs24HourFormat provides is24HourFormat) {

    LaunchedEffect(state.messageId, state.message) {
        val msg = state.message ?: return@LaunchedEffect
        val hasUndo = state.canUndo
        val result = snackbar.showSnackbar(
            message = msg,
            actionLabel = if (hasUndo) "Undo" else null,
            withDismissAction = hasUndo,
            duration = if (hasUndo) SnackbarDuration.Long else SnackbarDuration.Short,
        )
        if (result == SnackbarResult.ActionPerformed && hasUndo) {
            viewModel.undoReminderChange()
        } else {
            viewModel.dismissMessage()
        }
    }

    LaunchedEffect(state.isAppLocked) {
        if (state.isAppLocked) {
            composingFor = null
        }
    }

    val shellGate = when {
        !state.isSignedIn -> AuthShellGate.SignedOut
        state.isAppLocked -> AuthShellGate.Locked
        else -> AuthShellGate.Unlocked
    }

    AnimatedContent(
        targetState = shellGate,
        transitionSpec = {
            fadeIn(tween(220, easing = FastOutSlowInEasing)) togetherWith
                fadeOut(tween(180, easing = FastOutSlowInEasing))
        },
        label = "AuthShellTransition",
    ) { gate ->
        when (gate) {
            AuthShellGate.SignedOut -> {
                SignInScreen(
                    state = state,
                    baseUrl = viewModel.baseUrl,
                    onSignIn = viewModel::signIn,
                    onStartUpdate = viewModel::startOrCompleteStoreUpdate,
                    onDismissUpdate = viewModel::dismissUpdateNotice,
                    modifier = Modifier.windowInsetsPadding(WindowInsets.safeDrawing),
                )
            }

            AuthShellGate.Locked -> {
                AppLockScreen(
                    state = state,
                    biometricAvailable = biometricAvailable,
                    onBiometricPrompt = onBiometricPrompt,
                    onUnlockWithBiometric = viewModel::unlockWithBiometric,
                    onUnlockWithPassword = viewModel::unlockWithPassword,
                    onClearError = viewModel::clearAppLockError,
                    onSignOut = viewModel::signOut,
                    onExitApp = onExitApp,
                    modifier = Modifier.windowInsetsPadding(WindowInsets.safeDrawing),
                )
            }

            AuthShellGate.Unlocked -> {
                val openDevice = viewModel.device(openDeviceId)

                PlatformBackHandler(enabled = openDevice != null) { openDeviceId = null }

                BoxWithConstraints(Modifier.fillMaxSize()) {
                    val isLandscape = maxWidth > maxHeight && maxWidth >= 540.dp
                    val isWideScreen = maxWidth >= 600.dp

                    CompositionLocalProvider(
                        LocalIsLandscape provides isLandscape,
                        LocalIsWideScreen provides isWideScreen,
                    ) {
                        Scaffold(
                            containerColor = PcColors.Bg,
                            contentWindowInsets = WindowInsets.safeDrawing,
                            snackbarHost = {
                                SnackbarHost(snackbar) { data ->
                                    Snackbar(
                                        snackbarData = data,
                                        shape = PcShapes.Control,
                                        containerColor = PcColors.SnackbarBg,
                                        contentColor = PcColors.SnackbarInk,
                                        actionColor = PcColors.SnackbarAction,
                                        dismissActionContentColor = PcColors.SnackbarDismiss,
                                    )
                                }
                            },
                            bottomBar = {
                                AnimatedVisibility(
                                    visible = openDevice == null && !isLandscape,
                                    enter = fadeIn(tween(180)) + expandVertically(tween(200)),
                                    exit = fadeOut(tween(140)) + shrinkVertically(tween(180)),
                                ) {
                                    BottomNav(selected = tab, onSelect = { tabOrdinal = it.ordinal })
                                }
                            },
                        ) { padding ->
                            val layoutDir = LocalLayoutDirection.current
                            val navBarBottom = if (isLandscape) 0.dp else WindowInsets.navigationBars.asPaddingValues().calculateBottomPadding()
                            val safePadding = PaddingValues(
                                start = padding.calculateLeftPadding(layoutDir),
                                top = padding.calculateTopPadding(),
                                end = padding.calculateRightPadding(layoutDir),
                                bottom = maxOf(padding.calculateBottomPadding(), navBarBottom),
                            )
                            Row(Modifier.fillMaxSize().padding(safePadding)) {
                                AnimatedVisibility(
                                    visible = openDevice == null && isLandscape,
                                    enter = fadeIn(tween(180)),
                                    exit = fadeOut(tween(140)),
                                ) {
                                    SideNavRail(
                                        selected = tab,
                                        onSelect = { tabOrdinal = it.ordinal },
                                    )
                                }

                                Column(Modifier.weight(1f).fillMaxHeight()) {
                                    AnimatedVisibility(
                                        visible = openDevice == null,
                                        enter = fadeIn(tween(180)) + expandVertically(tween(200)),
                                        exit = fadeOut(tween(140)) + shrinkVertically(tween(180)),
                                    ) {
                                        PcTopBar(
                                            title = when (tab) {
                                                Tab.Pcs -> "My PCs"
                                                Tab.Reminders -> "Reminders"
                                                Tab.Settings -> "Settings"
                                            },
                                            compact = isLandscape,
                                            trailing = {
                                                if (tab != Tab.Settings) {
                                                    ConnectionPill(state.realtimeConnected)
                                                    IconAction(PcIcons.Refresh, "Refresh", viewModel::refresh)
                                                }
                                            },
                                        )
                                    }

                                    AnimatedVisibility(
                                        visible = state.isLoading,
                                        enter = fadeIn(tween(150)) + expandVertically(tween(180)),
                                        exit = fadeOut(tween(150)) + shrinkVertically(tween(180)),
                                    ) {
                                        Box(Modifier.fillMaxWidth().height(2.dp)) {
                                            LinearProgressIndicator(
                                                modifier = Modifier.fillMaxWidth().height(2.dp),
                                                color = PcColors.Primary,
                                                trackColor = Color.Transparent,
                                            )
                                        }
                                    }

                                    AnimatedVisibility(
                                        visible = state.updateNotice != null,
                                        enter = fadeIn(tween(200)) + expandVertically(tween(220)),
                                        exit = fadeOut(tween(160)) + shrinkVertically(tween(180)),
                                    ) {
                                        state.updateNotice?.let { notice ->
                                            Box(Modifier.padding(horizontal = 16.dp, vertical = 6.dp)) {
                                                UpdateNoticeBanner(
                                                    notice = notice,
                                                    isRequired = state.isUpdateRequired,
                                                    isDownloaded = state.isUpdateDownloaded,
                                                    downloadUrl = state.updateDownloadUrl,
                                                    onUpdate = viewModel::startOrCompleteStoreUpdate,
                                                    onDismiss = if (state.isUpdateRequired || state.isUpdateDownloaded) null else viewModel::dismissUpdateNotice,
                                                )
                                            }
                                        }
                                    }

                        val currentNav: AppNavScreen = openDeviceId?.let { AppNavScreen.DeviceDetail(it) }
                            ?: AppNavScreen.TabView(tab)

                        AnimatedContent(
                            targetState = currentNav,
                            transitionSpec = {
                                val initial = initialState
                                val target = targetState
                                when {
                                    target is AppNavScreen.DeviceDetail -> {
                                        (slideInHorizontally(tween(240, easing = FastOutSlowInEasing)) { it } + fadeIn(tween(200))) togetherWith
                                            (slideOutHorizontally(tween(200)) { -it / 4 } + fadeOut(tween(180)))
                                    }
                                    initial is AppNavScreen.DeviceDetail -> {
                                        (slideInHorizontally(tween(220, easing = FastOutSlowInEasing)) { -it / 4 } + fadeIn(tween(180))) togetherWith
                                            (slideOutHorizontally(tween(220)) { it } + fadeOut(tween(180)))
                                    }
                                    initial is AppNavScreen.TabView && target is AppNavScreen.TabView -> {
                                        if (target.tab.ordinal > initial.tab.ordinal) {
                                            (slideInHorizontally(tween(220, easing = FastOutSlowInEasing)) { it / 3 } + fadeIn(tween(200))) togetherWith
                                                (slideOutHorizontally(tween(200)) { -it / 3 } + fadeOut(tween(160)))
                                        } else {
                                            (slideInHorizontally(tween(220, easing = FastOutSlowInEasing)) { -it / 3 } + fadeIn(tween(200))) togetherWith
                                                (slideOutHorizontally(tween(200)) { it / 3 } + fadeOut(tween(160)))
                                        }
                                    }
                                    else -> fadeIn(tween(180)) togetherWith fadeOut(tween(150))
                                }
                            },
                            label = "ScreenNavTransition",
                            modifier = Modifier.weight(1f).fillMaxWidth(),
                        ) { screen ->
                            when (screen) {
                                is AppNavScreen.DeviceDetail -> {
                                    val device = viewModel.device(screen.deviceId)
                                    if (device != null) {
                                        DeviceDetailScreen(
                                            device = device,
                                            state = state,
                                            viewModel = viewModel,
                                            onRefresh = viewModel::refresh,
                                            onBack = { openDeviceId = null },
                                            onCommand = { type -> viewModel.requestCommand(device.id, type) },
                                            onNewReminder = { composingFor = ReminderTarget(device.id) },
                                            onEditReminder = { reminder -> composingFor = ReminderTarget(device.id, reminder) },
                                            onToggleReminder = viewModel::toggleReminder,
                                            onDeleteReminder = viewModel::deleteReminder,
                                            onCancelFutureReminder = viewModel::cancelFutureOccurrences,
                                            onRename = { viewModel.renameDevice(device.id, it) },
                                            onRemove = {
                                                openDeviceId = null
                                                viewModel.revokeDevice(device.id)
                                            },
                                        )
                                    }
                                }

                                is AppNavScreen.TabView -> {
                                    when (screen.tab) {
                                        Tab.Pcs -> DevicesScreen(
                                            state = state,
                                            onRefresh = viewModel::refresh,
                                            onOpenDevice = { openDeviceId = it },
                                            onCommand = viewModel::requestCommand,
                                            onNewReminder = { composingFor = ReminderTarget(it) },
                                            onShareDownloadLink = onShareDownloadLink,
                                        )

                                        Tab.Reminders -> RemindersScreen(
                                            state = state,
                                            viewModel = viewModel,
                                            onRefresh = viewModel::refresh,
                                            onAdd = { composingFor = ReminderTarget(null) },
                                            onEdit = { reminder -> composingFor = ReminderTarget(null, reminder) },
                                            onToggle = viewModel::toggleReminder,
                                            onDelete = viewModel::deleteReminder,
                                            onCancelFuture = viewModel::cancelFutureOccurrences,
                                        )

                                        Tab.Settings -> SettingsScreen(
                                            state = state,
                                            biometricAvailable = biometricAvailable,
                                            onToggleAppLock = viewModel::toggleAppLock,
                                            onToggleBiometric = viewModel::toggleBiometric,
                                            onToggleCommandProtection = viewModel::toggleCommandProtection,
                                            onSelectThemeMode = viewModel::setThemeMode,
                                            onConnectGoogleCalendar = viewModel::connectGoogleCalendar,
                                            onRefreshGoogleCalendar = viewModel::refreshGoogleCalendarStatus,
                                            onSyncGoogleCalendar = viewModel::syncGoogleCalendar,
                                            onToggleGoogleCalendarSync = viewModel::toggleGoogleCalendarSync,
                                            onToggleGoogleCalendarSelection = viewModel::toggleGoogleCalendarSelection,
                                            onDisconnectGoogleCalendar = viewModel::disconnectGoogleCalendar,
                                            baseUrl = viewModel.baseUrl,
                                            onBaseUrl = { viewModel.baseUrl = it },
                                            onCheckForUpdates = viewModel::checkForUpdates,
                                            onStartUpdate = viewModel::startOrCompleteStoreUpdate,
                                            onChangePassword = viewModel::changePassword,
                                            onSignOut = viewModel::signOut,
                                        )
                                    }
                                }
                            }
                        }
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    if (!state.isAppLocked) {
        composingFor?.let { target ->
            val editingReminder = target.reminderToEdit
            ReminderEditorSheet(
                devices = state.devices,
                targetable = state.remindersTargetable,
                initialDeviceId = target.deviceId,
                reminderToEdit = editingReminder,
                onDismiss = { composingFor = null },
                onSave = { id, body, date, times, repeat, deviceIds ->
                    composingFor = null
                    if (id != null) {
                        viewModel.updateReminder(
                            id = id,
                            body = body,
                            date = date,
                            time = times.firstOrNull() ?: AppViewModel.defaultReminderTime(),
                            repeat = repeat,
                            deviceIds = deviceIds,
                        )
                    } else {
                        viewModel.addReminder(body, date, times, repeat, deviceIds)
                    }
                },
                onCancelFuture = if (editingReminder != null &&
                    !editingReminder.rrule.isNullOrBlank() &&
                    !editingReminder.hasHitEndDate()
                ) {
                    {
                        composingFor = null
                        viewModel.cancelFutureOccurrences(editingReminder)
                    }
                } else {
                    null
                },
                onDelete = if (editingReminder != null) {
                    {
                        composingFor = null
                        viewModel.deleteReminder(editingReminder)
                    }
                } else {
                    null
                },
            )
        }
    }

    val isBiometricReady = state.biometricEnabled && biometricAvailable
    var promptedForCommandKey by rememberSaveable { mutableStateOf<String?>(null) }
    var showPasswordDialog by rememberSaveable { mutableStateOf(false) }

    val pending = if (state.isAppLocked) null else state.pendingCommand
    LaunchedEffect(pending) {
        if (pending != null) {
            val key = "${pending.deviceId}:${pending.type}:${pending.requestId}"
            if (isBiometricReady) {
                if (promptedForCommandKey != key) {
                    promptedForCommandKey = key
                    onBiometricPrompt(
                        "Confirm ${CommandTypes.label(pending.type)}",
                        "PCConnect is about to ${CommandTypes.label(pending.type).lowercase()} ${pending.deviceName}",
                    ) { passed ->
                        if (passed) {
                            viewModel.confirmPendingCommandWithBiometric()
                        } else {
                            showPasswordDialog = true
                        }
                    }
                }
            } else {
                showPasswordDialog = true
            }
        } else {
            promptedForCommandKey = null
            showPasswordDialog = false
        }
    }

    if (pending != null && (!isBiometricReady || showPasswordDialog)) {
        ConfirmCommandDialog(
            pending = pending,
            biometricAvailable = isBiometricReady,
            error = state.stepUpError,
            busy = state.isLoading,
            onConfirmWithBiometric = if (isBiometricReady) {
                {
                    onBiometricPrompt(
                        "Confirm ${CommandTypes.label(pending.type)}",
                        "PCConnect is about to ${CommandTypes.label(pending.type).lowercase()} ${pending.deviceName}",
                    ) { passed ->
                        if (passed) {
                            viewModel.confirmPendingCommandWithBiometric()
                        }
                    }
                }
            } else null,
            onConfirmWithPassword = { password ->
                viewModel.confirmPendingCommand(password)
            },
            onDismiss = {
                viewModel.cancelPendingCommand()
                showPasswordDialog = false
                promptedForCommandKey = null
            },
        )
    }
    }
}

private data class ReminderTarget(val deviceId: String?, val reminderToEdit: Reminder? = null)

@Composable
private fun BottomNav(selected: Tab, onSelect: (Tab) -> Unit) {
    Column(
        Modifier
            .fillMaxWidth()
            .background(PcColors.Surface),
    ) {
        Box(Modifier.fillMaxWidth().height(1.dp).background(PcColors.Border))

        BoxWithConstraints(
            Modifier
                .fillMaxWidth()
                .windowInsetsPadding(WindowInsets.navigationBars)
                .height(72.dp)
                .padding(horizontal = 8.dp),
        ) {
            val tabWidth = maxWidth / Tab.entries.size
            val targetOffset = tabWidth * selected.ordinal
            val animatedOffset by animateDpAsState(
                targetValue = targetOffset,
                animationSpec = spring(dampingRatio = 0.8f, stiffness = 450f),
                label = "navIndicatorPill",
            )

            Box(
                Modifier
                    .padding(start = animatedOffset + 8.dp, top = 8.dp)
                    .size(width = tabWidth - 16.dp, height = 56.dp)
                    .clip(RoundedCornerShape(12.dp))
                    .background(PcColors.PrimaryTint),
            )

            Row(Modifier.fillMaxSize()) {
                Tab.entries.forEach { entry ->
                    val active = entry == selected
                    val weight by animateFloatAsState(if (active) 1f else 0f, animationSpec = tween(180), label = "navTint")
                    val iconScale by animateFloatAsState(
                        targetValue = if (active) 1.08f else 1.0f,
                        animationSpec = spring(dampingRatio = 0.55f, stiffness = 500f),
                        label = "navIconScale",
                    )
                    val interaction = remember { MutableInteractionSource() }

                    Column(
                        Modifier
                            .weight(1f)
                            .fillMaxSize()
                            .clickable(interactionSource = interaction, indication = null) { onSelect(entry) },
                        horizontalAlignment = Alignment.CenterHorizontally,
                        verticalArrangement = Arrangement.Center,
                    ) {
                        Box(Modifier.graphicsLayer {
                            scaleX = iconScale
                            scaleY = iconScale
                        }) {
                            PcIcon(
                                entry.icon,
                                entry.label,
                                size = 24.dp,
                                tint = lerpInk(weight),
                            )
                        }
                        Box(Modifier.height(3.dp))
                        Text(
                            entry.label,
                            color = lerpInk(weight),
                            style = PcType.NavLabel.copy(
                                fontWeight = if (active) FontWeight.SemiBold else FontWeight.Medium,
                            ),
                        )
                    }
                }
            }
        }
    }
}

@Composable
private fun SideNavRail(selected: Tab, onSelect: (Tab) -> Unit) {
    Row(
        Modifier
            .fillMaxHeight()
            .width(78.dp)
            .background(PcColors.Surface),
    ) {
        Column(
            Modifier
                .weight(1f)
                .fillMaxHeight()
                .padding(horizontal = 6.dp, vertical = 12.dp),
            verticalArrangement = Arrangement.spacedBy(8.dp, Alignment.CenterVertically),
            horizontalAlignment = Alignment.CenterHorizontally,
        ) {
            Tab.entries.forEach { entry ->
                val active = entry == selected
                val bg = if (active) PcColors.PrimaryTint else Color.Transparent
                val ink = if (active) PcColors.Primary else PcColors.InkSoft

                Column(
                    Modifier
                        .fillMaxWidth()
                        .height(58.dp)
                        .clip(RoundedCornerShape(12.dp))
                        .background(bg)
                        .clickable { onSelect(entry) },
                    horizontalAlignment = Alignment.CenterHorizontally,
                    verticalArrangement = Arrangement.Center,
                ) {
                    PcIcon(entry.icon, entry.label, size = 22.dp, tint = ink)
                    Box(Modifier.height(3.dp))
                    Text(
                        entry.label,
                        color = ink,
                        style = PcType.NavLabel.copy(
                            fontSize = 11.sp,
                            fontWeight = if (active) FontWeight.SemiBold else FontWeight.Medium,
                        ),
                        maxLines = 1,
                    )
                }
            }
        }
        Box(Modifier.fillMaxHeight().width(1.dp).background(PcColors.Border))
    }
}

@Composable
internal fun UpdateNoticeBanner(
    notice: String,
    isRequired: Boolean,
    downloadUrl: String,
    onDismiss: (() -> Unit)?,
    modifier: Modifier = Modifier,
    isDownloaded: Boolean = false,
    onUpdate: (() -> Unit)? = null,
) {
    val uriHandler = LocalUriHandler.current
    val bg = if (isRequired) PcColors.WarnBg else PcColors.PrimaryTint
    val accent = if (isRequired) PcColors.WarnInk else PcColors.Primary
    val textColor = if (isRequired) PcColors.WarnInk else PcColors.Ink

    Column(
        modifier
            .fillMaxWidth()
            .clip(PcShapes.Card)
            .background(bg)
            .padding(horizontal = 14.dp, vertical = 12.dp),
        verticalArrangement = Arrangement.spacedBy(8.dp),
    ) {
        Row(
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(10.dp),
        ) {
            PcIcon(
                if (isRequired) PcIcons.Info else PcIcons.Refresh,
                contentDescription = null,
                size = 18.dp,
                tint = accent,
            )
            Text(
                notice,
                color = textColor,
                style = PcType.BodySmall.copy(fontSize = 13.sp, lineHeight = 18.sp),
                modifier = Modifier.weight(1f),
            )
        }

        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.End,
            verticalAlignment = Alignment.CenterVertically,
        ) {
            if (!isRequired && !isDownloaded && onDismiss != null) {
                TextButton(
                    onClick = onDismiss,
                    contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp),
                ) {
                    Text("Later", color = PcColors.InkSoft, style = PcType.BodySmall)
                }
            }

            if (onUpdate != null || PcConnectApi.isSafeHttpsUrl(downloadUrl)) {
                Box(
                    Modifier
                        .clip(PcShapes.Pill)
                        .background(accent)
                        .clickable {
                            if (onUpdate != null) {
                                onUpdate()
                            } else {
                                runCatching { uriHandler.openUri(downloadUrl) }
                            }
                        }
                        .padding(horizontal = 14.dp, vertical = 6.dp),
                    contentAlignment = Alignment.Center,
                ) {
                    Text(
                        if (isDownloaded) "Install" else "Update",
                        color = Color.White,
                        style = PcType.Label.copy(fontWeight = FontWeight.SemiBold),
                    )
                }
            }
        }
    }
}

@Composable
private fun lerpInk(weight: Float): Color =
    androidx.compose.ui.graphics.lerp(PcColors.InkSoft, PcColors.Primary, weight)
