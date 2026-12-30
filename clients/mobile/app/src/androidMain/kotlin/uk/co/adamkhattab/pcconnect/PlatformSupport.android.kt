package uk.co.adamkhattab.pcconnect

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.text.format.DateFormat
import android.util.Base64
import android.util.Log
import androidx.activity.compose.BackHandler
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.platform.LocalContext
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.compose.LocalLifecycleOwner
import io.ktor.client.HttpClient
import io.ktor.client.engine.okhttp.OkHttp
import io.ktor.client.plugins.websocket.WebSockets
import uk.co.adamkhattab.pcconnect.data.KeyValueStorage
import uk.co.adamkhattab.pcconnect.data.LogLevel
import uk.co.adamkhattab.pcconnect.data.ReminderOfflineStore
import java.io.File
import java.io.IOException
import java.security.KeyStore
import java.security.SecureRandom
import java.util.Locale
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

actual class PlatformLock {
    private val monitor = Any()

    actual fun <T> withLock(block: () -> T): T = synchronized(monitor, block)
}

actual object AppBuildInfo {
    actual val versionName: String get() = BuildConfig.VERSION_NAME
    actual val defaultApiBaseUrl: String get() = BuildConfig.DEFAULT_API_BASE_URL
    actual val isDebug: Boolean get() = BuildConfig.DEBUG
}

internal actual fun platformLog(level: LogLevel, tag: String, text: String, error: Throwable?) {
    when (level) {
        LogLevel.Debug -> Log.d(tag, text)
        LogLevel.Info -> Log.i(tag, text)
        LogLevel.Warn -> Log.w(tag, text, error)
        LogLevel.Error -> Log.e(tag, text, error)
    }
}

private val androidSecureRandom = SecureRandom()

internal actual fun secureRandomBytes(size: Int): ByteArray =
    ByteArray(size).also(androidSecureRandom::nextBytes)

internal actual fun createPlatformHttpClient(): HttpClient =
    HttpClient(OkHttp) {
        expectSuccess = false
        install(WebSockets) {
            pingIntervalMillis = 15_000L
        }
        engine {
            config {
                connectTimeout(10, TimeUnit.SECONDS)
                readTimeout(20, TimeUnit.SECONDS)
                retryOnConnectionFailure(true)
            }
        }
    }

internal actual fun isPlatformNetworkException(error: Throwable): Boolean = error is IOException

internal actual fun platformDefaultAmPmUppercase(): Boolean =
    Locale.getDefault().country.equals("US", ignoreCase = true)

@Composable
actual fun rememberIs24HourFormat(): Boolean {
    val context = LocalContext.current
    val lifecycleOwner = LocalLifecycleOwner.current
    var is24Hour by remember(context) { mutableStateOf(DateFormat.is24HourFormat(context)) }

    DisposableEffect(context, lifecycleOwner) {
        is24Hour = DateFormat.is24HourFormat(context)
        val observer = LifecycleEventObserver { _, event ->
            if (event == Lifecycle.Event.ON_RESUME) {
                is24Hour = DateFormat.is24HourFormat(context)
            }
        }
        lifecycleOwner.lifecycle.addObserver(observer)
        onDispose { lifecycleOwner.lifecycle.removeObserver(observer) }
    }

    return is24Hour
}

@Composable
actual fun PlatformBackHandler(enabled: Boolean, onBack: () -> Unit) {
    BackHandler(enabled = enabled, onBack = onBack)
}

/**
 * Android Keystore AES-256-GCM backed `KeyValueStorage` preserving the exact
 * `SharedPreferences("pcconnect.session")` and key alias format from the
 * Android-only build so existing signed-in users stay signed in.
 */
class AndroidKeystoreKeyValueStorage(context: Context) : KeyValueStorage {
    private val preferences = context.getSharedPreferences(PREFERENCES, Context.MODE_PRIVATE)

    override fun getSecret(key: String): String? = decrypt(preferences.getString(key, null))

    override fun setSecret(key: String, value: String) {
        preferences.edit().putString(key, encrypt(value)).apply()
    }

    override fun removeSecret(key: String) {
        preferences.edit().remove(key).apply()
    }

    override fun getString(key: String): String? = preferences.getString(key, null)

    override fun setString(key: String, value: String?) {
        preferences.edit().putString(key, value).apply()
    }

    override fun getBoolean(key: String, defaultValue: Boolean): Boolean =
        preferences.getBoolean(key, defaultValue)

    override fun setBoolean(key: String, value: Boolean) {
        preferences.edit().putBoolean(key, value).apply()
    }

    override fun getStringSet(key: String): Set<String> =
        preferences.getStringSet(key, emptySet()) ?: emptySet()

    override fun setStringSet(key: String, value: Set<String>) {
        preferences.edit().putStringSet(key, HashSet(value)).apply()
    }

    override fun clearPreservingTheme(themeKey: String) {
        val savedTheme = preferences.getString(themeKey, null)
        val editor = preferences.edit().clear()
        if (savedTheme != null) {
            editor.putString(themeKey, savedTheme)
        }
        editor.apply()
    }

    private fun secretKey(): SecretKey = getOrCreateKeystoreKey(KEY_ALIAS)

    private fun encrypt(value: String): String = encryptWithKey(value, secretKey())

    private fun decrypt(stored: String?): String? = decryptWithKey(stored, secretKey())

    private companion object {
        const val PREFERENCES = "pcconnect.session"
        const val KEY_ALIAS = "pcconnect.session.v2"
    }
}

class AndroidKeystoreOfflineStorage(context: Context) : ReminderOfflineStore.Storage {
    private val file = File(context.applicationContext.filesDir, FILE_NAME)
    private val ioLock = Any()
    private var hasCachedValue = false
    private var latestPayload: String? = null
    private var writeGeneration = 0L

    override fun read(): String? {
        synchronized(ioLock) {
            if (hasCachedValue) return latestPayload
        }
        val loaded = if (!file.exists()) {
            null
        } else {
            runCatching {
                decryptWithKey(file.readText(Charsets.UTF_8), getOrCreateKeystoreKey(KEY_ALIAS))
            }.getOrNull()
        }
        synchronized(ioLock) {
            if (!hasCachedValue) {
                hasCachedValue = true
                latestPayload = loaded
            }
            return latestPayload
        }
    }

    override fun write(payload: String) {
        val generation: Long
        synchronized(ioLock) {
            hasCachedValue = true
            latestPayload = payload
            writeGeneration++
            generation = writeGeneration
        }
        offlineWriteExecutor.execute {
            val shouldWrite = synchronized(ioLock) { generation == writeGeneration }
            if (!shouldWrite) return@execute
            runCatching {
                val encrypted = encryptWithKey(payload, getOrCreateKeystoreKey(KEY_ALIAS))
                val stillLatest = synchronized(ioLock) { generation == writeGeneration }
                if (!stillLatest) return@execute
                val tmp = File(file.parentFile, "$FILE_NAME.tmp")
                tmp.writeText(encrypted, Charsets.UTF_8)
                if (!tmp.renameTo(file)) {
                    file.writeText(encrypted, Charsets.UTF_8)
                    tmp.delete()
                }
            }
        }
    }

    override fun clear() {
        synchronized(ioLock) {
            hasCachedValue = true
            latestPayload = null
            writeGeneration++
        }
        offlineWriteExecutor.execute {
            runCatching { if (file.exists()) file.delete() }
        }
    }

    private companion object {
        const val FILE_NAME = "reminders_offline.enc"
        const val KEY_ALIAS = "pcconnect.offline.v2"
        val offlineWriteExecutor = Executors.newSingleThreadExecutor { r ->
            Thread(r, "pcconnect-offline-store").apply { isDaemon = true }
        }
    }
}

private const val ANDROID_KEYSTORE = "AndroidKeyStore"
private const val TRANSFORMATION = "AES/GCM/NoPadding"
private const val TAG_BITS = 128
private val cachedSecretKeys = ConcurrentHashMap<String, SecretKey>()

private fun getOrCreateKeystoreKey(alias: String): SecretKey {
    cachedSecretKeys[alias]?.let { return it }

    val keyStore = KeyStore.getInstance(ANDROID_KEYSTORE).apply { load(null) }
    (keyStore.getEntry(alias, null) as? KeyStore.SecretKeyEntry)?.let {
        cachedSecretKeys[alias] = it.secretKey
        return it.secretKey
    }

    val generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, ANDROID_KEYSTORE)
    generator.init(
        KeyGenParameterSpec.Builder(
            alias,
            KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT,
        )
            .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
            .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
            .setRandomizedEncryptionRequired(true)
            .build(),
    )
    return generator.generateKey().also { cachedSecretKeys[alias] = it }
}

private fun encryptWithKey(value: String, key: SecretKey): String {
    val cipher = Cipher.getInstance(TRANSFORMATION)
    cipher.init(Cipher.ENCRYPT_MODE, key)

    val ciphertext = cipher.doFinal(value.toByteArray(Charsets.UTF_8))
    val iv = cipher.iv

    val payload = ByteArray(1 + iv.size + ciphertext.size)
    payload[0] = iv.size.toByte()
    iv.copyInto(payload, 1)
    ciphertext.copyInto(payload, 1 + iv.size)

    return Base64.encodeToString(payload, Base64.NO_WRAP)
}

private fun decryptWithKey(stored: String?, key: SecretKey): String? {
    if (stored.isNullOrBlank()) return null

    return runCatching {
        val payload = Base64.decode(stored, Base64.NO_WRAP)
        val ivLength = payload[0].toInt()
        val iv = payload.copyOfRange(1, 1 + ivLength)
        val ciphertext = payload.copyOfRange(1 + ivLength, payload.size)

        val cipher = Cipher.getInstance(TRANSFORMATION)
        cipher.init(Cipher.DECRYPT_MODE, key, GCMParameterSpec(TAG_BITS, iv))
        String(cipher.doFinal(ciphertext), Charsets.UTF_8)
    }.getOrNull()
}
