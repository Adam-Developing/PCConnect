package uk.co.adamkhattab.pcconnect

import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.ui.window.ComposeUIViewController
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import platform.Foundation.NSNotificationCenter
import platform.UIKit.UIApplicationDidBecomeActiveNotification
import platform.UIKit.UIApplicationDidEnterBackgroundNotification
import platform.UIKit.UIViewController
import uk.co.adamkhattab.pcconnect.data.PcConnectApi
import uk.co.adamkhattab.pcconnect.data.ReminderOfflineStore
import uk.co.adamkhattab.pcconnect.data.TokenStore
import uk.co.adamkhattab.pcconnect.ui.AppViewModel
import uk.co.adamkhattab.pcconnect.ui.PcConnectApp
import uk.co.adamkhattab.pcconnect.ui.PcConnectTheme
import uk.co.adamkhattab.pcconnect.ui.resolveIsDarkTheme

private object IosAppContainer {
    private var initialized = false
    lateinit var bridge: IosPlatformBridge
    lateinit var viewModel: AppViewModel
    var isBiometricPromptActive: Boolean = false

    fun isPrivacyShieldRequired(): Boolean {
        if (!initialized) return false
        val state = viewModel.state.value
        return state.isSignedIn && state.appLockEnabled
    }

    fun ensureInitialized(platformBridge: IosPlatformBridge) {
        if (initialized) {
            bridge = platformBridge
            return
        }
        bridge = platformBridge
        IosRuntimeConfig.versionName = platformBridge.appVersionName()
        IosRuntimeConfig.defaultApiBaseUrl = platformBridge.defaultApiBaseUrl()
        IosRuntimeConfig.isDebug = platformBridge.isDebugBuild()

        val tokenStore = TokenStore(IosKeyValueStorage(platformBridge))
        val offlineStore = ReminderOfflineStore(IosOfflineStorage(platformBridge))
        val api = PcConnectApi(
            tokens = tokenStore,
            defaultBaseUrl = IosRuntimeConfig.defaultApiBaseUrl,
            clientVersion = IosRuntimeConfig.versionName,
        )
        viewModel = AppViewModel(api, tokenStore, offlineStore)
        viewModel.attachStoreUpdater(IosStoreUpdateController())
        initialized = true
    }
}

fun isIosPrivacyShieldRequired(): Boolean = IosAppContainer.isPrivacyShieldRequired()

fun MainViewController(platformBridge: IosPlatformBridge): UIViewController {
    IosAppContainer.ensureInitialized(platformBridge)
    val viewModel = IosAppContainer.viewModel

    return ComposeUIViewController {
        val state by viewModel.state.collectAsStateWithLifecycle()
        val isDark = resolveIsDarkTheme(state.themeMode, isSystemInDarkTheme())

        LaunchedEffect(state.themeMode) {
            IosAppContainer.bridge.applyInterfaceStyle(state.themeMode.storageKey)
        }

        DisposableEffect(Unit) {
            val nc = NSNotificationCenter.defaultCenter
            val bgObserver = nc.addObserverForName(
                name = UIApplicationDidEnterBackgroundNotification,
                `object` = null,
                queue = null,
            ) { _ ->
                if (!IosAppContainer.isBiometricPromptActive) {
                    viewModel.lockIfEnabled()
                }
            }
            val activeObserver = nc.addObserverForName(
                name = UIApplicationDidBecomeActiveNotification,
                `object` = null,
                queue = null,
            ) { _ ->
                if (!IosAppContainer.isBiometricPromptActive) {
                    viewModel.refreshDevicesQuietly()
                }
            }
            onDispose {
                nc.removeObserver(bgObserver)
                nc.removeObserver(activeObserver)
            }
        }

        PcConnectTheme(themeMode = state.themeMode, darkTheme = isDark) {
            PcConnectApp(
                viewModel = viewModel,
                onShareDownloadLink = {
                    val downloadUrl = "${viewModel.baseUrl.trimEnd('/')}/v2/site/download"
                    IosAppContainer.bridge.shareText("PCConnect for Windows", downloadUrl)
                },
                onBiometricPrompt = { title, subtitle, onResult ->
                    IosAppContainer.isBiometricPromptActive = true
                    IosAppContainer.bridge.promptBiometric(
                        title = title,
                        subtitle = subtitle,
                        callback = object : BiometricResultCallback {
                            override fun onResult(passed: Boolean) {
                                IosAppContainer.isBiometricPromptActive = false
                                onResult(passed)
                            }
                        },
                    )
                },
                biometricAvailable = IosAppContainer.bridge.isBiometricAvailable(),
                onExitApp = { /* iOS does not programmatically exit apps */ },
            )
        }
    }
}
