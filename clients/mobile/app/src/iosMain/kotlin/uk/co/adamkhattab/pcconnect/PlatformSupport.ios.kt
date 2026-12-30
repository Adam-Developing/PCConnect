package uk.co.adamkhattab.pcconnect

import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.ExperimentalComposeUiApi
import androidx.compose.ui.backhandler.BackHandler
import io.ktor.client.HttpClient
import io.ktor.client.engine.darwin.Darwin
import io.ktor.client.plugins.websocket.WebSockets
import io.ktor.client.request.get
import io.ktor.client.statement.bodyAsText
import kotlinx.cinterop.ExperimentalForeignApi
import kotlinx.cinterop.addressOf
import kotlinx.cinterop.usePinned
import platform.Foundation.NSDateFormatter
import platform.Foundation.NSLocale
import platform.Foundation.NSLog
import platform.Foundation.NSNotificationCenter
import platform.Foundation.NSRecursiveLock
import platform.Foundation.NSUserDefaults
import platform.Foundation.currentLocale
import platform.Security.SecRandomCopyBytes
import platform.Security.errSecSuccess
import platform.Security.kSecRandomDefault
import platform.UIKit.UIApplicationDidBecomeActiveNotification
import uk.co.adamkhattab.pcconnect.data.KeyValueStorage
import uk.co.adamkhattab.pcconnect.data.LogLevel
import uk.co.adamkhattab.pcconnect.data.ReminderOfflineStore

actual class PlatformLock {
    private val nsLock = NSRecursiveLock()

    actual fun <T> withLock(block: () -> T): T {
        nsLock.lock()
        try {
            return block()
        } finally {
            nsLock.unlock()
        }
    }
}

internal object IosRuntimeConfig {
    var versionName: String = "8.0.0"
    var defaultApiBaseUrl: String = "https://pcconnect.adamdeveloping.co.uk"
    var isDebug: Boolean = false
}

actual object AppBuildInfo {
    actual val versionName: String get() = IosRuntimeConfig.versionName
    actual val defaultApiBaseUrl: String get() = IosRuntimeConfig.defaultApiBaseUrl
    actual val isDebug: Boolean get() = IosRuntimeConfig.isDebug
}

internal actual fun platformLog(level: LogLevel, tag: String, text: String, error: Throwable?) {
    NSLog("%@ %@: %@", level.name.uppercase(), tag, text)
}

@OptIn(ExperimentalForeignApi::class)
internal actual fun secureRandomBytes(size: Int): ByteArray {
    val bytes = ByteArray(size)
    if (size == 0) return bytes
    val status = bytes.usePinned { pinned ->
        SecRandomCopyBytes(kSecRandomDefault, size.toULong(), pinned.addressOf(0))
    }
    if (status != errSecSuccess) {
        return kotlin.random.Random.nextBytes(size)
    }
    return bytes
}

internal actual fun createPlatformHttpClient(): HttpClient =
    HttpClient(Darwin) {
        expectSuccess = false
        install(WebSockets) {
            pingIntervalMillis = 15_000L
        }
        engine {
            configureRequest {
                setTimeoutInterval(20.0)
            }
        }
    }

internal actual fun isPlatformNetworkException(error: Throwable): Boolean {
    val message = error.message.orEmpty()
    val name = error::class.simpleName.orEmpty()
    return name.contains("DarwinHttpRequestException") ||
        name.contains("IOException") ||
        name.contains("Socket") ||
        message.contains("NSURLErrorDomain") ||
        message.contains("offline", ignoreCase = true) ||
        message.contains("connection", ignoreCase = true) ||
        message.contains("timed out", ignoreCase = true)
}

internal actual fun platformDefaultAmPmUppercase(): Boolean = true

@Composable
actual fun rememberIs24HourFormat(): Boolean {
    var is24Hour by remember { mutableStateOf(detectIos24HourFormat()) }

    DisposableEffect(Unit) {
        val observer = NSNotificationCenter.defaultCenter.addObserverForName(
            name = UIApplicationDidBecomeActiveNotification,
            `object` = null,
            queue = null,
        ) { _ ->
            is24Hour = detectIos24HourFormat()
        }
        onDispose {
            NSNotificationCenter.defaultCenter.removeObserver(observer)
        }
    }

    return is24Hour
}

private fun detectIos24HourFormat(): Boolean {
    val template = NSDateFormatter.dateFormatFromTemplate("j", options = 0u, locale = NSLocale.currentLocale)
        ?: return true
    return !template.contains("a")
}

@OptIn(ExperimentalComposeUiApi::class)
@Composable
actual fun PlatformBackHandler(enabled: Boolean, onBack: () -> Unit) {
    BackHandler(enabled = enabled, onBack = onBack)
}

class IosKeyValueStorage(
    private val bridge: IosPlatformBridge,
) : KeyValueStorage {
    private val defaults = NSUserDefaults.standardUserDefaults
    private val prefix = "pcconnect.pref."

    override fun getSecret(key: String): String? = bridge.getSecret(key)

    override fun setSecret(key: String, value: String) = bridge.setSecret(key, value)

    override fun removeSecret(key: String) = bridge.removeSecret(key)

    override fun getString(key: String): String? = defaults.stringForKey(prefix + key)

    override fun setString(key: String, value: String?) {
        if (value == null) {
            defaults.removeObjectForKey(prefix + key)
        } else {
            defaults.setObject(value, forKey = prefix + key)
        }
    }

    override fun getBoolean(key: String, defaultValue: Boolean): Boolean {
        val fullKey = prefix + key
        return if (defaults.objectForKey(fullKey) == null) defaultValue else defaults.boolForKey(fullKey)
    }

    override fun setBoolean(key: String, value: Boolean) {
        defaults.setBool(value, forKey = prefix + key)
    }

    override fun getStringSet(key: String): Set<String> {
        val list = defaults.arrayForKey(prefix + key) ?: return emptySet()
        return list.mapNotNull { it as? String }.toSet()
    }

    override fun setStringSet(key: String, value: Set<String>) {
        defaults.setObject(value.toList(), forKey = prefix + key)
    }

    override fun clearPreservingTheme(themeKey: String) {
        val savedTheme = getString(themeKey)
        bridge.removeSecret(uk.co.adamkhattab.pcconnect.data.TokenStore.KEY_REFRESH)
        bridge.removeSecret(uk.co.adamkhattab.pcconnect.data.TokenStore.KEY_PASSWORD_VERIFIER)

        listOf(
            uk.co.adamkhattab.pcconnect.data.TokenStore.KEY_BASE_URL,
            uk.co.adamkhattab.pcconnect.data.TokenStore.KEY_APP_LOCK,
            uk.co.adamkhattab.pcconnect.data.TokenStore.KEY_BIOMETRIC,
            uk.co.adamkhattab.pcconnect.data.TokenStore.KEY_MOBILE_PROTECTED_COMMANDS,
        ).forEach { key ->
            defaults.removeObjectForKey(prefix + key)
        }

        if (savedTheme != null) {
            setString(themeKey, savedTheme)
        }
    }
}

class IosOfflineStorage(
    private val bridge: IosPlatformBridge,
) : ReminderOfflineStore.Storage {
    override fun read(): String? = bridge.readOfflineCache()
    override fun write(payload: String) = bridge.writeOfflineCache(payload)
    override fun clear() = bridge.clearOfflineCache()
}

/**
 * Checks Apple's iTunes Lookup API for an App Store release. While the iOS app
 * has not yet been published (`resultCount == 0`), reports no update quietly.
 */
class IosStoreUpdateController : StoreUpdateController {
    override val storeName: String = "App Store"
    private val httpClient = createPlatformHttpClient()
    private var lastStoreUrl: String = "https://apps.apple.com"

    override suspend fun checkForUpdate(): StoreUpdateInfo {
        val rawBundleId = platform.Foundation.NSBundle.mainBundle.bundleIdentifier
            ?.trim()
            ?.takeIf { it.isNotEmpty() }
            ?: "com.adamkhattab.pcconnect"
        val bundleId = rawBundleId.removeSuffix(".debug")
        val url = "https://itunes.apple.com/lookup?bundleId=${TimeSupport.encodeUrlQueryComponent(bundleId)}"

        return runCatching {
            val response = httpClient.get(url)
            val body = response.bodyAsText()
            val info = uk.co.adamkhattab.pcconnect.data.PcConnectApi.parseItunesLookupResponse(
                payload = body,
                currentVersion = AppBuildInfo.versionName,
                fallbackStoreUrl = "https://apps.apple.com",
            )
            if (uk.co.adamkhattab.pcconnect.data.PcConnectApi.isSafeHttpsUrl(info.storeUrl)) {
                lastStoreUrl = info.storeUrl
            }
            info
        }.getOrDefault(
            StoreUpdateInfo(
                isUpdateAvailable = false,
                storeName = storeName,
                storeUrl = lastStoreUrl,
            ),
        )
    }

    override fun startUpdate() {
        val target = lastStoreUrl
        if (!uk.co.adamkhattab.pcconnect.data.PcConnectApi.isSafeHttpsUrl(target)) return
        val nsUrl = platform.Foundation.NSURL.URLWithString(target) ?: return
        platform.UIKit.UIApplication.sharedApplication.openURL(nsUrl)
    }

    override fun completeUpdate() {
        startUpdate()
    }
}
