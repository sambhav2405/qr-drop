package com.sambhavjain.qrdrop

import android.content.ContentValues
import android.content.Context
import android.net.Uri
import android.provider.MediaStore
import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.net.HttpURLConnection
import java.net.URL
import java.nio.ByteBuffer
import java.security.MessageDigest
import java.security.SecureRandom
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import javax.crypto.Cipher
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

/**
 * End-to-end encrypted (AES-256-GCM) relay for different Wi-Fi / 5G networks.
 * The relay only sees an opaque topic hash and encrypted binary bytes.
 */
object Relay {
    const val MAX_BYTES = 12L * 1024 * 1024
    private const val BASE = "https://ntfy.sh"
    private val seenIds = ConcurrentHashMap.newKeySet<String>()
    /** where polling stopped, kept across app restarts: without it every restart re-downloaded the last 12 hours of old files */
    @Volatile private var lastMsgId: String? = null

    private fun sha256(s: String): ByteArray =
        MessageDigest.getInstance("SHA-256").digest(s.toByteArray(Charsets.UTF_8))

    private fun hex32(bytes: ByteArray): String =
        bytes.joinToString("") { "%02x".format(it) }.take(32)

    fun derive(fingerprint: String, secret: String): Triple<String, String, ByteArray> {
        val up = "qd1_" + hex32(sha256("up|$fingerprint|$secret"))
        val down = "qd1_" + hex32(sha256("down|$fingerprint|$secret"))
        val key = sha256("key|$fingerprint|$secret")
        return Triple(up, down, key)
    }

    fun encryptFrame(key: ByteArray, kind: String, name: String, payload: ByteArray, ttl: Long = 0): ByteArray {
        val meta = JSONObject().apply {
            put("kind", kind)
            put("name", name)
            put("ttl", ttl)
            put("id", UUID.randomUUID().toString().replace("-", ""))
        }.toString().toByteArray(Charsets.UTF_8)

        val plain = ByteBuffer.allocate(4 + meta.size + payload.size).apply {
            putInt(meta.size)
            put(meta)
            put(payload)
        }.array()

        val iv = ByteArray(12).also { SecureRandom().nextBytes(it) }
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.ENCRYPT_MODE, SecretKeySpec(key, "AES"), GCMParameterSpec(128, iv))
        val sealed = cipher.doFinal(plain) // [ciphertext][16-byte tag]

        return ByteArray(1 + 12 + sealed.size).apply {
            this[0] = 1
            System.arraycopy(iv, 0, this, 1, 12)
            System.arraycopy(sealed, 0, this, 13, sealed.size)
        }
    }

    data class Decoded(val kind: String, val name: String, val ttl: Long, val msgId: String, val payload: ByteArray)

    fun decryptFrame(key: ByteArray, frame: ByteArray): Decoded? = runCatching {
        if (frame.size < 1 + 12 + 16 + 4 || frame[0] != 1.toByte()) return null
        val iv = frame.copyOfRange(1, 13)
        val sealed = frame.copyOfRange(13, frame.size)
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.DECRYPT_MODE, SecretKeySpec(key, "AES"), GCMParameterSpec(128, iv))
        val plain = cipher.doFinal(sealed)
        if (plain.size < 4) return null
        val metaLen = ByteBuffer.wrap(plain, 0, 4).int
        if (metaLen <= 0 || 4 + metaLen > plain.size) return null
        val obj = JSONObject(String(plain, 4, metaLen, Charsets.UTF_8))
        Decoded(
            obj.optString("kind", "file"),
            obj.optString("name", "file"),
            obj.optLong("ttl", 0L),
            obj.optString("id", ""),
            plain.copyOfRange(4 + metaLen, plain.size)
        )
    }.getOrNull()

    fun send(context: Context, l: Laptop, out: Out, onProgress: (Long) -> Unit = {}) {
        require(l.relay.isNotEmpty()) { "Relay key missing — scan QR again" }
        val payload = if (out.text != null) {
            out.text.toByteArray(Charsets.UTF_8)
        } else {
            val buf = ByteArrayOutputStream()
            context.contentResolver.openInputStream(out.uri!!)!!.use { src ->
                val chunk = ByteArray(1 shl 15)
                var total = 0L
                while (true) {
                    val n = src.read(chunk)
                    if (n < 0) break
                    total += n
                    if (total > MAX_BYTES) throw java.io.IOException("Over 12 MB needs same Wi-Fi or USB cable")
                    buf.write(chunk, 0, n)
                }
            }
            buf.toByteArray()
        }
        if (payload.size > MAX_BYTES) throw java.io.IOException("Over 12 MB needs same Wi-Fi or USB cable")

        val (up, _, key) = derive(l.fingerprint, l.relay)
        val frame = encryptFrame(key, if (out.text != null) "text" else "file", out.rel ?: out.label, payload, out.ttl)
        val c = (URL("$BASE/$up?filename=d.bin").openConnection() as HttpURLConnection).apply {
            requestMethod = "PUT"
            doOutput = true
            connectTimeout = 8000
            readTimeout = 35000
            setFixedLengthStreamingMode(frame.size)
        }
        try {
            c.outputStream.use { it.write(frame) }
            onProgress(out.size.coerceAtLeast(1L))
            val code = c.responseCode
            if (code !in 200..299) throw java.io.IOException("Relay failed ($code)")
        } finally {
            c.disconnect()
        }
    }

    private fun sincePref(context: Context) = context.getSharedPreferences("drop", Context.MODE_PRIVATE)

    fun poll(context: Context, l: Laptop, onText: (String) -> Unit, onFile: (String, Uri) -> Unit) {
        if (l.relay.isEmpty()) return
        val (_, down, key) = derive(l.fingerprint, l.relay)
        val topicKey = "relaySince_$down"
        // first ever poll on this phone: only the last 10 minutes, never the whole server cache
        val since = lastMsgId ?: sincePref(context).getString(topicKey, null) ?: ((System.currentTimeMillis() / 1000L) - 600L).toString()
        val c = (URL("$BASE/$down/json?poll=1&since=$since").openConnection() as HttpURLConnection).apply {
            connectTimeout = 6000
            readTimeout = 15000
        }
        val body = try {
            if (c.responseCode !in 200..299) return
            c.inputStream.bufferedReader().use { it.readText() }
        } finally {
            c.disconnect()
        }
        for (line in body.lineSequence()) {
            if (line.isBlank()) continue
            val root = runCatching { JSONObject(line) }.getOrNull() ?: continue
            root.optString("id").takeIf { it.isNotEmpty() }?.let { lastMsgId = it; sincePref(context).edit().putString(topicKey, it).apply() }
            if (root.optString("event") != "message") continue
            val attUrl = root.optJSONObject("attachment")?.optString("url") ?: continue
            if (!attUrl.startsWith("https://", ignoreCase = true)) continue

            val blob = (URL(attUrl).openConnection() as HttpURLConnection).let { dc ->
                dc.connectTimeout = 8000
                dc.readTimeout = 30000
                try {
                    if (dc.responseCode !in 200..299) null
                    else dc.inputStream.use { it.readBytes() }
                } finally { dc.disconnect() }
            } ?: continue
            val decoded = decryptFrame(key, blob) ?: continue
            if (decoded.msgId.isNotEmpty() && !seenIds.add(decoded.msgId)) continue
            if (seenIds.size > 400) seenIds.clear()

            if (decoded.kind == "text") {
                val txt = String(decoded.payload, Charsets.UTF_8)
                if (txt.isNotBlank()) onText(txt)
            } else {
                val uri = saveRelayFile(context, decoded.name, decoded.payload) ?: continue
                onFile(decoded.name.substringAfterLast('/'), uri)
            }
        }
    }

    private fun saveRelayFile(context: Context, rawName: String, bytes: ByteArray): Uri? {
        val rawPath = rawName.replace('\\', '/')
        val fileName = rawPath.substringAfterLast('/').ifBlank { "file" }
        val subDir = if ('/' in rawPath) rawPath.substringBeforeLast('/').split('/').filter { it.isNotBlank() && it != "." && it != ".." }.joinToString("/") else ""
        val relFolder = if (subDir.isEmpty()) "Download/QRDrop" else "Download/QRDrop/$subDir"
        val values = ContentValues().apply {
            put(MediaStore.Downloads.DISPLAY_NAME, fileName)
            put(MediaStore.Downloads.RELATIVE_PATH, relFolder)
            put(MediaStore.Downloads.IS_PENDING, 1)
        }
        val resolver = context.contentResolver
        val uri = resolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values) ?: return null
        var ok = false
        try {
            resolver.openOutputStream(uri)!!.use { it.write(bytes) }
            resolver.update(uri, ContentValues().apply { put(MediaStore.Downloads.IS_PENDING, 0) }, null, null)
            ok = true
            return uri
        } finally {
            if (!ok) resolver.delete(uri, null, null)
        }
    }
}
