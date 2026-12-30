package uk.co.adamkhattab.pcconnect

import android.content.Intent
import android.net.Uri
import android.os.Bundle
import android.view.WindowManager
import androidx.activity.SystemBarStyle
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.IntentSenderRequest
import androidx.activity.result.contract.ActivityResultContracts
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
import com.google.android.play.core.appupdate.AppUpdateManager
import com.google.android.play.core.appupdate.AppUpdateManagerFactory
import com.google.android.play.core.appupdate.AppUpdateOptions
import com.google.android.play.core.install.InstallStateUpdatedListener
import com.google.android.play.core.install.model.AppUpdateType
import com.google.android.play.core.install.model.InstallStatus
import com.google.android.play.core.install.model.UpdateAvailability
import kotlinx.coroutines.suspendCancellableCoroutine
import uk.co.adamkhattab.pcconnect.ui.AppViewModel
import uk.co.adamkhattab.pcconnect.ui.PcConnectApp
import uk.co.adamkhattab.pcconnect.ui.PcConnectTheme
import uk.co.adamkhattab.pcconnect.ui.resolveIsDarkTheme
import kotlin.coroutines.resume

// FragmentActivity rather than ComponentActivity: BiometricPrompt needs a
// fragment host to show its system dialog.
class MainActivity : FragmentActivity() {

    private var isBiometricPromptActive = false
    private var isPlayUpdatePromptActive = false

    private val appUpdateManager: AppUpdateManager by lazy {
        AppUpdateManagerFactory.create(applicationContext)
    }

    private val playUpdateLauncher = registerForActivityResult(
        ActivityResultContracts.StartIntentSenderForResult(),
    ) {
        isPlayUpdatePromptActive = false
    }

    private val installStateListener = InstallStateUpdatedListener { state ->
        if (state.installStatus() == InstallStatus.DOWNLOADED) {
            viewModel.onStoreUpdateDownloaded()
        }
    }

    private val storeUpdateController: StoreUpdateController by lazy {
        object : StoreUpdateController {
            override val storeName: String = "Google Play"

            override suspend fun checkForUpdate(): StoreUpdateInfo =
                suspendCancellableCoroutine { cont ->
                    runCatching {
                        appUpdateManager.appUpdateInfo
                            .addOnSuccessListener { info ->
                                if (!cont.isActive) return@addOnSuccessListener
                                val ready = info.installStatus() == InstallStatus.DOWNLOADED
                                val available = info.updateAvailability() == UpdateAvailability.UPDATE_AVAILABLE &&
                                    info.isUpdateTypeAllowed(AppUpdateType.FLEXIBLE)
                                val version = info.availableVersionCode().takeIf { it > 0 }?.toString()
                                cont.resume(
                                    StoreUpdateInfo(
                                        isUpdateAvailable = available || ready,
                                        availableVersion = version,
                                        isDownloadedReadyToInstall = ready,
                                        storeName = storeName,
                                        storeUrl = PLAY_STORE_URL,
                                    ),
                                )
                            }
                            .addOnFailureListener {
                                if (!cont.isActive) return@addOnFailureListener
                                cont.resume(
                                    StoreUpdateInfo(
                                        isUpdateAvailable = false,
                                        storeName = storeName,
                                        storeUrl = PLAY_STORE_URL,
                                    ),
                                )
                            }
                    }.onFailure {
                        if (cont.isActive) {
                            cont.resume(
                                StoreUpdateInfo(
                                    isUpdateAvailable = false,
                                    storeName = storeName,
                                    storeUrl = PLAY_STORE_URL,
                                ),
                            )
                        }
                    }
                }

            override fun startUpdate() {
                runCatching {
                    appUpdateManager.appUpdateInfo
                        .addOnSuccessListener { info ->
                            if (info.installStatus() == InstallStatus.DOWNLOADED) {
                                appUpdateManager.completeUpdate()
                            } else if (info.updateAvailability() == UpdateAvailability.UPDATE_AVAILABLE &&
                                info.isUpdateTypeAllowed(AppUpdateType.FLEXIBLE)
                            ) {
                                isPlayUpdatePromptActive = true
                                val started = runCatching {
                                    appUpdateManager.startUpdateFlowForResult(
                                        info,
                                        playUpdateLauncher,
                                        AppUpdateOptions.newBuilder(AppUpdateType.FLEXIBLE).build(),
                                    )
                                }.getOrDefault(false)
                                if (!started) {
                                    isPlayUpdatePromptActive = false
                                    openPlayStoreListing()
                                }
                            } else {
                                openPlayStoreListing()
                            }
                        }
                        .addOnFailureListener { openPlayStoreListing() }
                }.onFailure { openPlayStoreListing() }
            }

            override fun completeUpdate() {
                runCatching { appUpdateManager.completeUpdate() }
            }
        }
    }

    private fun openPlayStoreListing() {
        val marketIntent = Intent(Intent.ACTION_VIEW, Uri.parse("market://details?id=$PLAY_PACKAGE_ID")).apply {
            setPackage("com.android.vending")
        }
        val openedMarket = runCatching {
            startActivity(marketIntent)
            true
        }.getOrDefault(false)
        if (!openedMarket) {
            runCatching {
                startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(PLAY_STORE_URL)))
            }
        }
    }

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
        viewModel.attachStoreUpdater(storeUpdateController)
        runCatching { appUpdateManager.registerListener(installStateListener) }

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
        if (!isBiometricPromptActive && !isPlayUpdatePromptActive) {
            viewModel.refreshDevicesQuietly()
        }
        runCatching {
            appUpdateManager.appUpdateInfo.addOnSuccessListener { info ->
                if (info.installStatus() == InstallStatus.DOWNLOADED) {
                    viewModel.onStoreUpdateDownloaded()
                }
            }
        }
    }

    override fun onStop() {
        super.onStop()
        if (!isChangingConfigurations && !isBiometricPromptActive && !isPlayUpdatePromptActive) {
            viewModel.lockIfEnabled()
        }
    }

    override fun onDestroy() {
        runCatching { appUpdateManager.unregisterListener(installStateListener) }
        super.onDestroy()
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

    companion object {
        private const val PLAY_PACKAGE_ID = "com.adamkhattab.pcconnect"
        private const val PLAY_STORE_URL = "https://play.google.com/store/apps/details?id=$PLAY_PACKAGE_ID"
    }
}
