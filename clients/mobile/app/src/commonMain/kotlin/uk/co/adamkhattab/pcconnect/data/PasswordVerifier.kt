package uk.co.adamkhattab.pcconnect.data

import uk.co.adamkhattab.pcconnect.secureRandomBytes
import kotlin.io.encoding.Base64
import kotlin.io.encoding.ExperimentalEncodingApi

/**
 * Pure-Kotlin RFC 8018 PBKDF2-HMAC-SHA256 verifier for offline App Lock
 * password fallback. Produces and verifies the exact same wire format as
 * `javax.crypto.SecretKeyFactory("PBKDF2WithHmacSHA256")`:
 * `<iterations>:<base64Salt>:<base64Derived>`.
 */
internal object PasswordVerifier {
    private const val ITERATIONS = 120_000
    private const val SALT_BYTES = 16
    private const val KEY_BYTES = 32

    @OptIn(ExperimentalEncodingApi::class)
    fun create(password: String): String {
        val salt = secureRandomBytes(SALT_BYTES)
        val derived = pbkdf2HmacSha256(password.encodeToByteArray(), salt, ITERATIONS, KEY_BYTES)
        return "$ITERATIONS:${Base64.encode(salt)}:${Base64.encode(derived)}"
    }

    @OptIn(ExperimentalEncodingApi::class)
    fun verify(password: String, encoded: String): Boolean {
        if (password.isEmpty() || encoded.isBlank()) return false
        val parts = encoded.split(':')
        if (parts.size != 3) return false

        val iterations = parts[0].toIntOrNull()?.takeIf { it in 10_000..1_000_000 } ?: return false
        val salt = runCatching { Base64.decode(parts[1]) }.getOrNull()?.takeIf { it.isNotEmpty() } ?: return false
        val expected = runCatching { Base64.decode(parts[2]) }.getOrNull()?.takeIf { it.isNotEmpty() } ?: return false

        val passwordBytes = password.encodeToByteArray()
        val actual = try {
            pbkdf2HmacSha256(passwordBytes, salt, iterations, expected.size)
        } finally {
            passwordBytes.fill(0)
        }
        return constantTimeEquals(actual, expected)
    }

    internal fun pbkdf2HmacSha256(
        password: ByteArray,
        salt: ByteArray,
        iterations: Int,
        dkLen: Int,
    ): ByteArray {
        val hLen = 32
        val blocks = (dkLen + hLen - 1) / hLen
        val output = ByteArray(blocks * hLen)
        val keyPad = hmacKeyPad(password)

        val saltWithIndex = ByteArray(salt.size + 4)
        salt.copyInto(saltWithIndex, 0)

        for (block in 1..blocks) {
            saltWithIndex[salt.size] = ((block ushr 24) and 0xFF).toByte()
            saltWithIndex[salt.size + 1] = ((block ushr 16) and 0xFF).toByte()
            saltWithIndex[salt.size + 2] = ((block ushr 8) and 0xFF).toByte()
            saltWithIndex[salt.size + 3] = (block and 0xFF).toByte()

            var u = hmacSha256WithKeyPad(keyPad, saltWithIndex)
            val t = u.copyOf()
            for (i in 2..iterations) {
                u = hmacSha256WithKeyPad(keyPad, u)
                for (j in 0 until hLen) {
                    t[j] = (t[j].toInt() xor u[j].toInt()).toByte()
                }
            }
            t.copyInto(output, (block - 1) * hLen)
        }

        keyPad.fill(0)
        return if (output.size == dkLen) output else output.copyOf(dkLen)
    }

    private fun constantTimeEquals(a: ByteArray, b: ByteArray): Boolean {
        if (a.size != b.size) return false
        var diff = 0
        for (i in a.indices) {
            diff = diff or (a[i].toInt() xor b[i].toInt())
        }
        return diff == 0
    }

    // ── HMAC-SHA256 ──────────────────────────────────────────────────────────

    private const val BLOCK_SIZE = 64

    private fun hmacKeyPad(key: ByteArray): ByteArray {
        val normalized = if (key.size > BLOCK_SIZE) sha256(key) else key
        val out = ByteArray(BLOCK_SIZE)
        normalized.copyInto(out, 0)
        return out
    }

    private fun hmacSha256WithKeyPad(keyPad: ByteArray, message: ByteArray): ByteArray {
        val inner = ByteArray(BLOCK_SIZE + message.size)
        val outer = ByteArray(BLOCK_SIZE + 32)
        for (i in 0 until BLOCK_SIZE) {
            val k = keyPad[i].toInt()
            inner[i] = (k xor 0x36).toByte()
            outer[i] = (k xor 0x5C).toByte()
        }
        message.copyInto(inner, BLOCK_SIZE)
        val innerHash = sha256(inner)
        innerHash.copyInto(outer, BLOCK_SIZE)
        return sha256(outer)
    }

    // ── FIPS 180-4 SHA-256 ───────────────────────────────────────────────────

    private val K = intArrayOf(
        0x428a2f98, 0x71374491, 0xb5c0fbcf.toInt(), 0xe9b5dba5.toInt(),
        0x3956c25b, 0x59f111f1, 0x923f82a4.toInt(), 0xab1c5ed5.toInt(),
        0xd807aa98.toInt(), 0x12835b01, 0x243185be, 0x550c7dc3,
        0x72be5d74, 0x80deb1fe.toInt(), 0x9bdc06a7.toInt(), 0xc19bf174.toInt(),
        0xe49b69c1.toInt(), 0xefbe4786.toInt(), 0x0fc19dc6, 0x240ca1cc,
        0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
        0x983e5152.toInt(), 0xa831c66d.toInt(), 0xb00327c8.toInt(), 0xbf597fc7.toInt(),
        0xc6e00bf3.toInt(), 0xd5a79147.toInt(), 0x06ca6351, 0x14292967,
        0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13,
        0x650a7354, 0x766a0abb, 0x81c2c92e.toInt(), 0x92722c85.toInt(),
        0xa2bfe8a1.toInt(), 0xa81a664b.toInt(), 0xc24b8b70.toInt(), 0xc76c51a3.toInt(),
        0xd192e819.toInt(), 0xd6990624.toInt(), 0xf40e3585.toInt(), 0x106aa070,
        0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5,
        0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
        0x748f82ee, 0x78a5636f, 0x84c87814.toInt(), 0x8cc70208.toInt(),
        0x90befffa.toInt(), 0xa4506ceb.toInt(), 0xbef9a3f7.toInt(), 0xc67178f2.toInt(),
    )

    internal fun sha256(data: ByteArray): ByteArray {
        var h0 = 0x6a09e667
        var h1 = 0xbb67ae85.toInt()
        var h2 = 0x3c6ef372
        var h3 = 0xa54ff53a.toInt()
        var h4 = 0x510e527f
        var h5 = 0x9b05688c.toInt()
        var h6 = 0x1f83d9ab
        var h7 = 0x5be0cd19

        val bitLength = data.size.toLong() * 8L
        val paddedLength = ((data.size + 9 + 63) / 64) * 64
        val padded = ByteArray(paddedLength)
        data.copyInto(padded, 0)
        padded[data.size] = 0x80.toByte()
        for (i in 0..7) {
            padded[paddedLength - 1 - i] = ((bitLength ushr (i * 8)) and 0xFFL).toByte()
        }

        val w = IntArray(64)
        var offset = 0
        while (offset < paddedLength) {
            for (i in 0..15) {
                val idx = offset + i * 4
                w[i] = ((padded[idx].toInt() and 0xFF) shl 24) or
                    ((padded[idx + 1].toInt() and 0xFF) shl 16) or
                    ((padded[idx + 2].toInt() and 0xFF) shl 8) or
                    (padded[idx + 3].toInt() and 0xFF)
            }
            for (i in 16..63) {
                val s0 = w[i - 15].rotateRight(7) xor w[i - 15].rotateRight(18) xor (w[i - 15] ushr 3)
                val s1 = w[i - 2].rotateRight(17) xor w[i - 2].rotateRight(19) xor (w[i - 2] ushr 10)
                w[i] = w[i - 16] + s0 + w[i - 7] + s1
            }

            var a = h0
            var b = h1
            var c = h2
            var d = h3
            var e = h4
            var f = h5
            var g = h6
            var h = h7

            for (i in 0..63) {
                val s1 = e.rotateRight(6) xor e.rotateRight(11) xor e.rotateRight(25)
                val ch = (e and f) xor (e.inv() and g)
                val temp1 = h + s1 + ch + K[i] + w[i]
                val s0 = a.rotateRight(2) xor a.rotateRight(13) xor a.rotateRight(22)
                val maj = (a and b) xor (a and c) xor (b and c)
                val temp2 = s0 + maj

                h = g
                g = f
                f = e
                e = d + temp1
                d = c
                c = b
                b = a
                a = temp1 + temp2
            }

            h0 += a
            h1 += b
            h2 += c
            h3 += d
            h4 += e
            h5 += f
            h6 += g
            h7 += h

            offset += 64
        }

        val out = ByteArray(32)
        writeIntBigEndian(out, 0, h0)
        writeIntBigEndian(out, 4, h1)
        writeIntBigEndian(out, 8, h2)
        writeIntBigEndian(out, 12, h3)
        writeIntBigEndian(out, 16, h4)
        writeIntBigEndian(out, 20, h5)
        writeIntBigEndian(out, 24, h6)
        writeIntBigEndian(out, 28, h7)
        return out
    }

    private fun writeIntBigEndian(dst: ByteArray, offset: Int, value: Int) {
        dst[offset] = ((value ushr 24) and 0xFF).toByte()
        dst[offset + 1] = ((value ushr 16) and 0xFF).toByte()
        dst[offset + 2] = ((value ushr 8) and 0xFF).toByte()
        dst[offset + 3] = (value and 0xFF).toByte()
    }
}
