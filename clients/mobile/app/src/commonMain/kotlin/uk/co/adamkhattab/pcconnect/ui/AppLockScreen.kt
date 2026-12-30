package uk.co.adamkhattab.pcconnect.ui

import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableLongStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.text.input.VisualTransformation
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.compose.LocalLifecycleOwner
import org.jetbrains.compose.resources.painterResource
import uk.co.adamkhattab.pcconnect.PlatformBackHandler

@Composable
fun AppLockScreen(
    state: AppState,
    biometricAvailable: Boolean,
    onBiometricPrompt: (title: String, subtitle: String, (Boolean) -> Unit) -> Unit,
    onUnlockWithBiometric: () -> Unit,
    onUnlockWithPassword: (String) -> Unit,
    onClearError: () -> Unit,
    onSignOut: () -> Unit,
    onExitApp: () -> Unit,
    modifier: Modifier = Modifier,
) {
    PlatformBackHandler(onBack = onExitApp)

    var password by remember(state.lockSessionId) { mutableStateOf("") }
    var reveal by remember(state.lockSessionId) { mutableStateOf(false) }
    var promptedSessionId by rememberSaveable { mutableLongStateOf(0L) }

    val lifecycleOwner = LocalLifecycleOwner.current
    var isResumed by remember(lifecycleOwner) {
        mutableStateOf(lifecycleOwner.lifecycle.currentState.isAtLeast(Lifecycle.State.RESUMED))
    }

    DisposableEffect(lifecycleOwner) {
        val observer = LifecycleEventObserver { _, _ ->
            isResumed = lifecycleOwner.lifecycle.currentState.isAtLeast(Lifecycle.State.RESUMED)
        }
        lifecycleOwner.lifecycle.addObserver(observer)
        onDispose { lifecycleOwner.lifecycle.removeObserver(observer) }
    }

    fun triggerBiometric() {
        onClearError()
        onBiometricPrompt(
            "Unlock PCConnect",
            "Confirm with your fingerprint or use your password",
        ) { passed ->
            if (passed) {
                password = ""
                onUnlockWithBiometric()
            }
        }
    }

    LaunchedEffect(biometricAvailable, isResumed, state.lockSessionId) {
        if (biometricAvailable && isResumed && state.lockSessionId > 0L && promptedSessionId != state.lockSessionId) {
            promptedSessionId = state.lockSessionId
            triggerBiometric()
        }
    }

    val canSubmit = password.isNotBlank() && !state.isLoading
    val accountHint = state.profile?.email?.takeIf { it.isNotBlank() }

    BoxWithConstraints(
        modifier = modifier
            .fillMaxSize()
            .background(PcColors.Bg)
            .verticalScroll(rememberScrollState())
            .imePadding()
            .padding(horizontal = 24.dp, vertical = 18.dp),
        contentAlignment = Alignment.Center,
    ) {
        val compact = maxWidth > maxHeight && maxHeight < 520.dp
        Column(
            Modifier.widthIn(max = 440.dp).fillMaxWidth(),
            verticalArrangement = Arrangement.Center,
        ) {
        Row(
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Image(
                painter = painterResource(PcIcons.Logo),
                contentDescription = null,
                modifier = Modifier.size(if (compact) 46.dp else 56.dp).clip(PcShapes.Tile),
                contentScale = ContentScale.Crop,
            )
            Spacer(Modifier.width(14.dp))
            Box(
                Modifier
                    .size(40.dp)
                    .clip(CircleShape)
                    .background(PcColors.PrimaryTint),
                contentAlignment = Alignment.Center,
            ) {
                PcIcon(
                    PcIcons.Lock,
                    contentDescription = null,
                    size = 20.dp,
                    tint = PcColors.Primary,
                )
            }
        }

        Spacer(Modifier.height(20.dp))

        Text(
            "PCConnect is locked",
            color = PcColors.Ink,
            style = PcType.Display,
        )

        Spacer(Modifier.height(8.dp))

        Text(
            text = if (biometricAvailable) {
                "Unlock with your fingerprint or enter your PCConnect password" +
                    (if (accountHint != null) " for $accountHint." else ".")
            } else {
                "Enter your PCConnect password" +
                    (if (accountHint != null) " for $accountHint" else "") +
                    " to continue."
            },
            color = PcColors.InkSoft,
            style = PcType.BodySmall.copy(fontSize = 14.5.sp, lineHeight = 21.sp),
        )

        Spacer(Modifier.height(26.dp))

        PcTextField(
            value = password,
            onValueChange = {
                password = it
                if (state.appLockError != null) onClearError()
            },
            label = "PCConnect password",
            placeholder = "Enter your password",
            isError = state.appLockError != null,
            enabled = !state.isLoading,
            keyboardOptions = KeyboardOptions(
                keyboardType = KeyboardType.Password,
                imeAction = ImeAction.Done,
            ),
            keyboardActions = KeyboardActions(
                onDone = { if (canSubmit) onUnlockWithPassword(password) },
            ),
            visualTransformation = if (reveal) VisualTransformation.None else PasswordVisualTransformation(),
            trailing = {
                IconAction(
                    icon = if (reveal) PcIcons.VisibilityOff else PcIcons.Visibility,
                    contentDescription = if (reveal) "Hide password" else "Show password",
                    onClick = { reveal = !reveal },
                    tint = PcColors.InkFaint,
                )
            },
        )

        state.appLockError?.let { err ->
            Spacer(Modifier.height(10.dp))
            Text(err, color = PcColors.DangerInk, style = PcType.Caption)
        }

        Spacer(Modifier.height(18.dp))

        PrimaryButton(
            text = "Unlock",
            onClick = { onUnlockWithPassword(password) },
            enabled = canSubmit,
            loading = state.isLoading,
        )

        if (biometricAvailable) {
            Spacer(Modifier.height(10.dp))

            QuietButton(
                text = "Unlock with fingerprint",
                icon = PcIcons.Fingerprint,
                iconTint = PcColors.Primary,
                contentColour = PcColors.Primary,
                enabled = !state.isLoading,
                onClick = ::triggerBiometric,
            )
        }

        Spacer(Modifier.height(22.dp))

        Box(Modifier.fillMaxWidth(), contentAlignment = Alignment.Center) {
            TextLink(
                text = "Sign out",
                onClick = onSignOut,
                colour = PcColors.DangerInk,
            )
        }
        }
    }
}
