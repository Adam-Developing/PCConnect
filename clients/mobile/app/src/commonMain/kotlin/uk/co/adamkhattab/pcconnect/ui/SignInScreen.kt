package uk.co.adamkhattab.pcconnect.ui

import androidx.compose.foundation.Image
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.LocalUriHandler
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.text.input.VisualTransformation
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import org.jetbrains.compose.resources.painterResource

@Composable
fun SignInScreen(
    state: AppState,
    baseUrl: String,
    onSignIn: (String, String) -> Unit,
    onStartUpdate: (() -> Unit)? = null,
    onDismissUpdate: () -> Unit = {},
    modifier: Modifier = Modifier,
) {
    var email by rememberSaveable { mutableStateOf("") }
    var password by rememberSaveable { mutableStateOf("") }
    var reveal by remember { mutableStateOf(false) }
    val uriHandler = LocalUriHandler.current

    val canSubmit = email.isNotBlank() && password.isNotBlank() && !state.isLoading

    BoxWithConstraints(
        modifier = modifier
            .fillMaxSize()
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
        state.updateNotice?.let { notice ->
            UpdateNoticeBanner(
                notice = notice,
                isRequired = state.isUpdateRequired,
                isDownloaded = state.isUpdateDownloaded,
                downloadUrl = state.updateDownloadUrl,
                onUpdate = onStartUpdate,
                onDismiss = if (state.isUpdateRequired || state.isUpdateDownloaded) null else onDismissUpdate,
            )
            Box(Modifier.height(if (compact) 12.dp else 18.dp))
        }

        Image(
            painter = painterResource(PcIcons.Logo),
            contentDescription = null,
            modifier = Modifier.size(if (compact) 48.dp else 60.dp).clip(PcShapes.Tile),
            contentScale = ContentScale.Crop,
        )

        Box(Modifier.height(if (compact) 12.dp else 20.dp))

        Text(
            "Sign in",
            color = PcColors.Ink,
            style = PcType.Display,
        )

        Box(Modifier.height(8.dp))

        Text(
            "Change your PC's state from your phone, and set reminders that " +
                "appear on the screen you're sitting at.",
            color = PcColors.InkSoft,
            style = PcType.BodySmall.copy(fontSize = 14.5.sp, lineHeight = 21.sp),
        )

        Box(Modifier.height(28.dp))

        PcTextField(
            value = email,
            onValueChange = { email = it },
            label = "Email address",
            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Email),
        )

        Box(Modifier.height(14.dp))

        PcTextField(
            value = password,
            onValueChange = { password = it },
            label = "Password",
            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Password),
            visualTransformation = if (reveal) VisualTransformation.None else PasswordVisualTransformation(),
            labelTrailing = {
                TextLink(
                    "Forgot it?",
                    onClick = {
                        val resetUrl = "${baseUrl.trim().trimEnd('/')}/v2/site/password-reset"
                        runCatching { uriHandler.openUri(resetUrl) }
                    },
                )
            },
            trailing = {
                IconAction(
                    icon = if (reveal) PcIcons.VisibilityOff else PcIcons.Visibility,
                    contentDescription = if (reveal) "Hide password" else "Show password",
                    onClick = { reveal = !reveal },
                    tint = PcColors.InkFaint,
                )
            },
        )

        Box(Modifier.height(20.dp))

        PrimaryButton(
            text = "Sign in",
            onClick = { onSignIn(email.trim(), password) },
            enabled = canSubmit,
            loading = state.isLoading,
        )

        Box(Modifier.height(10.dp))

        QuietButton(
            text = "Sign up",
            onClick = {
                val signUpUrl = "${baseUrl.trim().trimEnd('/')}/v2/site/sign-up"
                runCatching { uriHandler.openUri(signUpUrl) }
            },
        )

        Box(Modifier.height(20.dp))

        InfoNote(
            text = "Install PCConnect on a Windows PC and sign in there with this " +
                "account. Your PC appears automatically under My PCs.",
            icon = PcIcons.Devices,
        )

        state.message?.let {
            Box(Modifier.height(16.dp))
            Text(it, color = PcColors.DangerInk, style = PcType.Caption)
        }
        }
    }
}
