package uk.co.adamkhattab.pcconnect

/**
 * Primitive-only Kotlin-to-Swift bridge implemented by `IosPlatformBridgeImpl.swift`
 * in `iosApp/` using Apple's Keychain, CryptoKit AES-256-GCM, LocalAuthentication,
 * UIActivityViewController, and UIWindowScene APIs.
 */
interface BiometricResultCallback {
    fun onResult(passed: Boolean)
}

interface IosPlatformBridge {
    fun getSecret(key: String): String?
    fun setSecret(key: String, value: String)
    fun removeSecret(key: String)

    fun readOfflineCache(): String?
    fun writeOfflineCache(payload: String)
    fun clearOfflineCache()

    fun isBiometricAvailable(): Boolean
    fun promptBiometric(title: String, subtitle: String, callback: BiometricResultCallback)

    fun shareText(title: String, text: String)
    fun applyInterfaceStyle(themeKey: String)

    fun appVersionName(): String
    fun defaultApiBaseUrl(): String
    fun isDebugBuild(): Boolean
}
