package uk.co.adamkhattab.pcconnect

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import uk.co.adamkhattab.pcconnect.data.PasswordVerifier
import java.util.Base64
import javax.crypto.SecretKeyFactory
import javax.crypto.spec.PBEKeySpec

class PasswordVerifierCompatTests {

    @Test
    fun `pure Kotlin PBKDF2-HMAC-SHA256 matches javax crypto bit-for-bit`() {
        val candidatePassphrase = "CorrectHorseBatteryStaple!"
        val salt = byteArrayOf(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16)
        val iterations = 120_000

        val kmpDerived = PasswordVerifier.pbkdf2HmacSha256(
            password = candidatePassphrase.encodeToByteArray(),
            salt = salt,
            iterations = iterations,
            dkLen = 32,
        )

        val spec = PBEKeySpec(candidatePassphrase.toCharArray(), salt, iterations, 256)
        val jvmDerived = SecretKeyFactory.getInstance("PBKDF2WithHmacSHA256").generateSecret(spec).encoded

        assertArrayEquals(jvmDerived, kmpDerived)

        // Verify a JVM-generated verifier string validates via KMP PasswordVerifier
        val encoder = Base64.getEncoder()
        val jvmEncoded = "$iterations:${encoder.encodeToString(salt)}:${encoder.encodeToString(jvmDerived)}"
        assertTrue(PasswordVerifier.verify(candidatePassphrase, jvmEncoded))
    }
}
