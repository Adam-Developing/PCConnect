package uk.co.adamkhattab.pcconnect.data

import java.security.MessageDigest
import java.security.SecureRandom
import java.util.Base64
import javax.crypto.SecretKeyFactory
import javax.crypto.spec.PBEKeySpec

/**
 * Derives and checks a salted PBKDF2-HMAC-SHA256 verifier for offline App Lock
 * password fallback. The encoded verifier itself is additionally encrypted at
 * rest under Android Keystore AES-256-GCM inside [TokenStore].
 */
internal object PasswordVerifier {
    private const val ALGORITHM = "PBKDF2WithHmacSHA256"
    private const val ITERATIONS = 120_000
    private const val SALT_BYTES = 16
    private const val KEY_BITS = 256

    private val random = SecureRandom()

    fun create(password: String): String {
        val salt = ByteArray(SALT_BYTES).also(random::nextBytes)
        val derived = derive(password, salt, ITERATIONS, KEY_BITS)
        val encoder = Base64.getEncoder()
        return "$ITERATIONS:${encoder.encodeToString(salt)}:${encoder.encodeToString(derived)}"
    }

    fun verify(password: String, encoded: String): Boolean {
        if (password.isEmpty() || encoded.isBlank()) return false
        val parts = encoded.split(':')
        if (parts.size != 3) return false

        val iterations = parts[0].toIntOrNull()?.takeIf { it in 10_000..1_000_000 } ?: return false
        val decoder = Base64.getDecoder()
        val salt = runCatching { decoder.decode(parts[1]) }.getOrNull()?.takeIf { it.isNotEmpty() } ?: return false
        val expected = runCatching { decoder.decode(parts[2]) }.getOrNull()?.takeIf { it.isNotEmpty() } ?: return false

        val actual = runCatching { derive(password, salt, iterations, expected.size * 8) }.getOrNull() ?: return false
        return MessageDigest.isEqual(actual, expected)
    }

    private fun derive(password: String, salt: ByteArray, iterations: Int, keyBits: Int): ByteArray {
        val chars = password.toCharArray()
        val spec = PBEKeySpec(chars, salt, iterations, keyBits)
        return try {
            SecretKeyFactory.getInstance(ALGORITHM).generateSecret(spec).encoded
        } finally {
            spec.clearPassword()
            chars.fill('\u0000')
        }
    }
}
