package uk.co.adamkhattab.pcconnect.data

/**
 * Theme preference persisted on the device independently of the server contract.
 */
enum class ThemeMode(val storageKey: String, val label: String) {
    System("system", "System"),
    Light("light", "Light"),
    Dark("dark", "Dark");

    companion object {
        fun fromStorageKey(value: String?): ThemeMode =
            entries.firstOrNull { it.storageKey.equals(value?.trim(), ignoreCase = true) } ?: System
    }
}

/**
 * Platform-backed storage for session secrets and device-local preferences.
 *
 * On Android, secrets are encrypted under Android Keystore AES-256-GCM inside
 * `SharedPreferences("pcconnect.session")`. On iOS, secrets are stored in the
 * iOS Keychain (`AfterFirstUnlockThisDeviceOnly`) and non-secret preferences in
 * `NSUserDefaults`.
 */
interface KeyValueStorage {
    fun getSecret(key: String): String?
    fun setSecret(key: String, value: String)
    fun removeSecret(key: String)

    fun getString(key: String): String?
    fun setString(key: String, value: String?)

    fun getBoolean(key: String, defaultValue: Boolean): Boolean
    fun setBoolean(key: String, value: Boolean)

    fun getStringSet(key: String): Set<String>
    fun setStringSet(key: String, value: Set<String>)

    fun clearPreservingTheme(themeKey: String)
}

class InMemoryKeyValueStorage : KeyValueStorage {
    private val secrets = mutableMapOf<String, String>()
    private val strings = mutableMapOf<String, String>()
    private val booleans = mutableMapOf<String, Boolean>()
    private val sets = mutableMapOf<String, Set<String>>()

    override fun getSecret(key: String): String? = secrets[key]
    override fun setSecret(key: String, value: String) {
        secrets[key] = value
    }
    override fun removeSecret(key: String) {
        secrets.remove(key)
    }

    override fun getString(key: String): String? = strings[key]
    override fun setString(key: String, value: String?) {
        if (value == null) strings.remove(key) else strings[key] = value
    }

    override fun getBoolean(key: String, defaultValue: Boolean): Boolean = booleans[key] ?: defaultValue
    override fun setBoolean(key: String, value: Boolean) {
        booleans[key] = value
    }

    override fun getStringSet(key: String): Set<String> = sets[key]?.toSet() ?: emptySet()
    override fun setStringSet(key: String, value: Set<String>) {
        sets[key] = value.toSet()
    }

    override fun clearPreservingTheme(themeKey: String) {
        val savedTheme = strings[themeKey]
        secrets.clear()
        strings.clear()
        booleans.clear()
        sets.clear()
        if (savedTheme != null) {
            strings[themeKey] = savedTheme
        }
    }
}

/**
 * Rotating refresh token, offline password verifier, and local device
 * preferences. The short-lived access token is never persisted at all.
 */
class TokenStore(private val storage: KeyValueStorage) {

    private val lock = uk.co.adamkhattab.pcconnect.PlatformLock()
    private var refreshLoaded = false
    private var cachedRefreshToken: String? = null
    private var cachedThemeMode: ThemeMode? = null
    private var baseUrlLoaded = false
    private var cachedBaseUrl: String? = null
    private var cachedAppLockEnabled: Boolean? = null
    private var cachedRequireBiometric: Boolean? = null
    private var cachedMobileProtected: Set<String>? = null
    private var dismissedUpdateLoaded = false
    private var cachedDismissedUpdateVersion: String? = null

    fun readRefreshToken(): String? = lock.withLock {
        if (!refreshLoaded) {
            cachedRefreshToken = storage.getSecret(KEY_REFRESH)
            refreshLoaded = true
        }
        cachedRefreshToken
    }

    fun writeRefreshToken(token: String) = lock.withLock {
        cachedRefreshToken = token
        refreshLoaded = true
        storage.setSecret(KEY_REFRESH, token)
    }

    fun clear() = lock.withLock {
        val currentTheme = cachedThemeMode
        val currentDismissedUpdate = readDismissedUpdateVersionUnlocked()
        cachedRefreshToken = null
        refreshLoaded = true
        cachedBaseUrl = null
        baseUrlLoaded = true
        cachedAppLockEnabled = false
        cachedRequireBiometric = true
        cachedMobileProtected = emptySet()
        cachedThemeMode = currentTheme
        storage.clearPreservingTheme(KEY_THEME_MODE)
        cachedDismissedUpdateVersion = currentDismissedUpdate
        dismissedUpdateLoaded = true
        if (currentDismissedUpdate != null) {
            storage.setString(KEY_DISMISSED_UPDATE_VERSION, currentDismissedUpdate)
        }
    }

    private fun readDismissedUpdateVersionUnlocked(): String? {
        if (!dismissedUpdateLoaded) {
            cachedDismissedUpdateVersion = storage.getString(KEY_DISMISSED_UPDATE_VERSION)
                ?.trim()
                ?.takeIf { it.isNotEmpty() }
            dismissedUpdateLoaded = true
        }
        return cachedDismissedUpdateVersion
    }

    var dismissedUpdateVersion: String?
        get() = lock.withLock { readDismissedUpdateVersionUnlocked() }
        set(value) = lock.withLock {
            val normalized = value?.trim()?.takeIf { it.isNotEmpty() }
            cachedDismissedUpdateVersion = normalized
            dismissedUpdateLoaded = true
            storage.setString(KEY_DISMISSED_UPDATE_VERSION, normalized)
        }

    var themeMode: ThemeMode
        get() = lock.withLock {
            cachedThemeMode ?: ThemeMode.fromStorageKey(storage.getString(KEY_THEME_MODE)).also {
                cachedThemeMode = it
            }
        }
        set(value) = lock.withLock {
            cachedThemeMode = value
            storage.setString(KEY_THEME_MODE, value.storageKey)
        }

    var baseUrl: String?
        get() = lock.withLock {
            if (!baseUrlLoaded) {
                cachedBaseUrl = storage.getString(KEY_BASE_URL)
                baseUrlLoaded = true
            }
            cachedBaseUrl
        }
        set(value) = lock.withLock {
            cachedBaseUrl = value
            baseUrlLoaded = true
            storage.setString(KEY_BASE_URL, value)
        }

    var appLockEnabled: Boolean
        get() = lock.withLock {
            cachedAppLockEnabled ?: storage.getBoolean(KEY_APP_LOCK, false).also {
                cachedAppLockEnabled = it
            }
        }
        set(value) = lock.withLock {
            cachedAppLockEnabled = value
            storage.setBoolean(KEY_APP_LOCK, value)
        }

    var requireBiometricForDestructive: Boolean
        get() = lock.withLock {
            cachedRequireBiometric ?: storage.getBoolean(KEY_BIOMETRIC, true).also {
                cachedRequireBiometric = it
            }
        }
        set(value) = lock.withLock {
            cachedRequireBiometric = value
            storage.setBoolean(KEY_BIOMETRIC, value)
        }

    fun saveOfflinePasswordVerifier(password: String) {
        if (password.isEmpty()) return
        val verifier = PasswordVerifier.create(password)
        storage.setSecret(KEY_PASSWORD_VERIFIER, verifier)
    }

    fun hasOfflinePasswordVerifier(): Boolean =
        storage.getSecret(KEY_PASSWORD_VERIFIER) != null

    fun verifyOfflinePassword(password: String): Boolean {
        val stored = storage.getSecret(KEY_PASSWORD_VERIFIER) ?: return false
        return PasswordVerifier.verify(password, stored)
    }

    var mobileProtectedCommands: Set<String>
        get() = lock.withLock {
            cachedMobileProtected ?: storage.getStringSet(KEY_MOBILE_PROTECTED_COMMANDS)
                .intersect(CommandTypes.ALL.toSet())
                .also { cachedMobileProtected = it }
        }
        set(value) = lock.withLock {
            val filtered = value.intersect(CommandTypes.ALL.toSet())
            cachedMobileProtected = filtered
            storage.setStringSet(KEY_MOBILE_PROTECTED_COMMANDS, filtered)
        }

    companion object {
        const val KEY_REFRESH = "refreshToken"
        const val KEY_BASE_URL = "baseUrl"
        const val KEY_THEME_MODE = "themeMode"
        const val KEY_APP_LOCK = "appLockEnabled"
        const val KEY_BIOMETRIC = "requireBiometric"
        const val KEY_PASSWORD_VERIFIER = "passwordVerifier"
        const val KEY_MOBILE_PROTECTED_COMMANDS = "mobileProtectedCommands"
        const val KEY_DISMISSED_UPDATE_VERSION = "dismissedUpdateVersion"
    }
}
