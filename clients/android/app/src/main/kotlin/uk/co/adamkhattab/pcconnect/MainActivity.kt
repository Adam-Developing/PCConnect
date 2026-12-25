package uk.co.adamkhattab.pcconnect

import android.content.Intent
import android.os.Bundle
import android.view.WindowManager
import androidx.activity.SystemBarStyle
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.biometric.BiometricManager
import androidx.biometric.BiometricPrompt
import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.core.content.ContextCompat
import androidx.fragment.app.FragmentActivity
import androidx.lifecycle.ViewModelProvider
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewmodel.initializer
import androidx.lifecycle.viewmodel.viewModelFactory
import uk.co.adamkhattab.pcconnect.ui.AppViewModel
import uk.co.adamkhattab.pcconnect.ui.PcConnectApp
import uk.co.adamkhattab.pcconnect.ui.PcConnectTheme
import uk.co.adamkhattab.pcconnect.ui.resolveIsDarkTheme

// FragmentActivity rather than ComponentActivity: BiometricPrompt needs a
// fragment host to show its system dialog.
class MainActivity : FragmentActivity() {

    private var isBiometricPromptActive = false

    private val viewModel: AppViewModel by lazy {
        val application = application as PcConnectApplication

        ViewModelProvider(
            this,
            viewModelFactory {
                initializer {
                    AppViewModel(application.api, application.tokenStore, application.offlineStore)
                }
            },
        )[AppViewModel::class.java]
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()

        setContent {
            val state by viewModel.state.collectAsStateWithLifecycle()
            val isDark = resolveIsDarkTheme(state.themeMode, isSystemInDarkTheme())

            DisposableEffect(isDark) {
                enableEdgeToEdge(
                    statusBarStyle = if (isDark) {
                        SystemBarStyle.dark(android.graphics.Color.TRANSPARENT)
                    } else {
                        SystemBarStyle.light(android.graphics.Color.TRANSPARENT, android.graphics.Color.TRANSPARENT)
                    },
                    navigationBarStyle = if (isDark) {
                        SystemBarStyle.dark(android.graphics.Color.TRANSPARENT)
                    } else {
                        SystemBarStyle.light(android.graphics.Color.TRANSPARENT, android.graphics.Color.TRANSPARENT)
                    },
                )
                window.decorView.setBackgroundColor(if (isDark) 0xFF0B1120.toInt() else 0xFFF8FAFC.toInt())
                onDispose {}
            }

            LaunchedEffect(state.isAppLocked) {
                if (state.isAppLocked) {
                    window.addFlags(WindowManager.LayoutParams.FLAG_SECURE)
                } else {
                    window.clearFlags(WindowManager.LayoutParams.FLAG_SECURE)
                }
            }

            PcConnectTheme(themeMode = state.themeMode, darkTheme = isDark) {
                PcConnectApp(
                    viewModel = viewModel,
                    onShareDownloadLink = ::shareDownloadLink,
                    onBiometricPrompt = ::promptBiometric,
                    biometricAvailable = canAuthenticate(),
                    onExitApp = { moveTaskToBack(true) },
                )
            }
        }
    }

    override fun onResume() {
        super.onResume()
        if (!isBiometricPromptActive) {
            viewModel.refreshDevicesQuietly()
        }
    }

    override fun onStop() {
        super.onStop()
        if (!isChangingConfigurations && !isBiometricPromptActive) {
            viewModel.lockIfEnabled()
        }
    }

    /**
     * The design's "Send myself the download link".
     *
     * A share sheet rather than a mail the server sends: the phone already
     * knows every way this person messages themselves, and it needs no new
     * endpoint and no address stored anywhere.
     */
    private fun shareDownloadLink() {
        val downloadUrl = "${(application as PcConnectApplication).api.baseUrl.trimEnd('/')}/v2/site/download"
        val share = Intent(Intent.ACTION_SEND).apply {
            type = "text/plain"
            putExtra(Intent.EXTRA_SUBJECT, "PCConnect for Windows")
            putExtra(Intent.EXTRA_TEXT, downloadUrl)
        }

        startActivity(Intent.createChooser(share, "Send the download link"))
    }

    private fun canAuthenticate(): Boolean =
        BiometricManager.from(this).canAuthenticate(
            BiometricManager.Authenticators.BIOMETRIC_STRONG or BiometricManager.Authenticators.BIOMETRIC_WEAK,
        ) == BiometricManager.BIOMETRIC_SUCCESS

    /**
     * Standard Android fingerprint / biometric prompt.
     */
    private fun promptBiometric(title: String, subtitle: String, onResult: (Boolean) -> Unit) {
        val prompt = BiometricPrompt(
            this,
            ContextCompat.getMainExecutor(this),
            object : BiometricPrompt.AuthenticationCallback() {
                override fun onAuthenticationSucceeded(result: BiometricPrompt.AuthenticationResult) {
                    isBiometricPromptActive = false
                    onResult(true)
                }

                override fun onAuthenticationError(errorCode: Int, errString: CharSequence) {
                    isBiometricPromptActive = false
                    onResult(false)
                }
            },
        )

        isBiometricPromptActive = true
        runCatching {
            prompt.authenticate(
                BiometricPrompt.PromptInfo.Builder()
                    .setTitle(title)
                    .setSubtitle(subtitle)
                    .setNegativeButtonText("Use password")
                    .setAllowedAuthenticators(
                        BiometricManager.Authenticators.BIOMETRIC_STRONG or BiometricManager.Authenticators.BIOMETRIC_WEAK,
                    )
                    .build(),
            )
        }.onFailure {
            isBiometricPromptActive = false
            onResult(false)
        }
    }
}
