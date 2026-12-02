package com.lumacraft.gallery.sync

import java.security.SecureRandom
import java.util.Base64
import javax.crypto.Cipher
import javax.crypto.Mac
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

/**
 * P2P v3 MQTT 信令加密。
 *
 * signalKey = HMAC-SHA256(p2pKey, "LumaCraft-P2P-Signal-Key-v3")
 * 载荷 = [version=3][nonce 12][cipher][tag 16]，AES-256-GCM，AAD = UTF8(topic + "|3")。
 * Base64 后作为 MQTT body；broker 看不到候选地址明文。
 */
object P2PSignalCrypto {

    private const val VERSION = 3
    private const val NONCE_BYTES = 12
    private const val TAG_BYTES = 16
    private val random = SecureRandom()

    fun deriveSignalKey(p2pKeyHex: String): ByteArray {
        val p2pKey = SyncProtocol.hexToBytesStrict(p2pKeyHex)
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(SecretKeySpec(p2pKey, "HmacSHA256"))
        return mac.doFinal("LumaCraft-P2P-Signal-Key-v3".toByteArray(Charsets.UTF_8))
    }

    fun encrypt(signalKey: ByteArray, topic: String, json: String): String {
        val nonce = ByteArray(NONCE_BYTES).also { random.nextBytes(it) }
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(
            Cipher.ENCRYPT_MODE,
            SecretKeySpec(signalKey, "AES"),
            GCMParameterSpec(TAG_BYTES * 8, nonce)
        )
        cipher.updateAAD("$topic|$VERSION".toByteArray(Charsets.UTF_8))
        val sealed = cipher.doFinal(json.toByteArray(Charsets.UTF_8))
        val payload = ByteArray(1 + NONCE_BYTES + sealed.size)
        payload[0] = VERSION.toByte()
        nonce.copyInto(payload, 1)
        sealed.copyInto(payload, 1 + NONCE_BYTES)
        return Base64.getEncoder().encodeToString(payload)
    }

    fun decrypt(signalKey: ByteArray, topic: String, base64: String): String? {
        val payload = try {
            Base64.getDecoder().decode(base64)
        } catch (e: IllegalArgumentException) {
            return null
        }
        if (payload.size < 1 + NONCE_BYTES + TAG_BYTES ||
            (payload[0].toInt() and 0xFF) != VERSION
        ) {
            return null
        }
        val nonce = payload.copyOfRange(1, 1 + NONCE_BYTES)
        val sealed = payload.copyOfRange(1 + NONCE_BYTES, payload.size)
        return try {
            val cipher = Cipher.getInstance("AES/GCM/NoPadding")
            cipher.init(
                Cipher.DECRYPT_MODE,
                SecretKeySpec(signalKey, "AES"),
                GCMParameterSpec(TAG_BYTES * 8, nonce)
            )
            cipher.updateAAD("$topic|$VERSION".toByteArray(Charsets.UTF_8))
            String(cipher.doFinal(sealed), Charsets.UTF_8)
        } catch (e: Exception) {
            null
        }
    }
}
