package com.sambhavjain.qrdrop

import android.app.*
import android.content.ClipData
import android.content.ClipDescription
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.net.ConnectivityManager
import android.net.Uri
import android.os.Build
import android.os.IBinder
import android.provider.OpenableColumns
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateListOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import org.json.JSONArray
import org.json.JSONObject
import java.net.Inet4Address
import java.net.URL
import java.security.MessageDigest
import java.security.SecureRandom
import java.security.cert.X509Certificate
import java.util.UUID
import java.util.concurrent.ConcurrentLinkedQueue
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec
import javax.net.ssl.HttpsURLConnection
import javax.net.ssl.SSLContext
import javax.net.ssl.X509TrustManager

data class Laptop(val hosts: List<String>, val port: Int, val token: String, val fingerprint: String, val name: String, val relay: String = "") {
    fun link(): String {
        val b = Uri.Builder().scheme("qrdrop").authority("c").appendQueryParameter("h", hosts.joinToString(","))
            .appendQueryParameter("p", port.toString()).appendQueryParameter("t", token)
            .appendQueryParameter("f", fingerprint).appendQueryParameter("n", name)
        if (relay.isNotEmpty()) b.appendQueryParameter("r", relay)
        return b.build().toString()
    }

    companion object {
        private val private4 = Regex("^(10\\.|192\\.168\\.|172\\.(1[6-9]|2\\d|3[01])\\.|100\\.(6[4-9]|[7-9]\\d|1[01]\\d|12[0-7])\\.|127\\.)[0-9.]+$")

        /** Accepts qrdrop://c?... or https://...#... web QR links; only local-network addresses or relay keys are kept. */
        fun parse(text: String): Laptop? = runCatching {
            val u = java.net.URI(text.trim())
            val okScheme = u.scheme.equals("qrdrop", ignoreCase = true) ||
                u.scheme.equals("https", ignoreCase = true) ||
                u.scheme.equals("http", ignoreCase = true)
            require(okScheme)
            val paramStr = u.rawFragment?.takeIf { it.isNotBlank() } ?: u.rawQuery ?: ""
            val q = paramStr.split('&').mapNotNull { part ->
                val i = part.indexOf('=')
                if (i <= 0) null else part.substring(0, i) to java.net.URLDecoder.decode(part.substring(i + 1), "UTF-8")
            }.toMap()
            val hosts = (q["h"] ?: "").split(",").filter { private4.matches(it) }
            val fp = q["f"]!!.lowercase()
            val relay = q["r"] ?: ""
            val port = q["p"]?.toIntOrNull() ?: 47821
            val token = q["t"] ?: ""
            require(fp.length == 64 && ((hosts.isNotEmpty() && token.isNotEmpty()) || relay.isNotEmpty()))
            Laptop(hosts, port, token, fp, q["n"]?.ifBlank { null } ?: "Laptop", relay)
        }.getOrNull()
    }
}

/** Something waiting to be sent: either text or a file uri. */
data class Out(val label: String, val text: String? = null, val uri: Uri? = null, val size: Long = -1, val ttl: Long = 0, val loc: String? = null, val rel: String? = null)

class SessionOver : Exception()
class TrustRevoked : Exception()

data class TrustedLaptop(
    val hosts: List<String>,
    val port: Int,
    val fingerprint: String,
    val name: String,
    val pairKey: String,
    val lastSeen: Long = System.currentTimeMillis(),
    val relay: String = ""
) {
    fun toLaptop(token: String, newHosts: List<String> = hosts) = Laptop(newHosts, port, token, fingerprint, name, relay)
    fun toJson() = JSONObject().apply {
        put("hosts", JSONArray(hosts))
        put("port", port)
        put("fp", fingerprint)
        put("name", name)
        put("key", pairKey)
        put("lastSeen", lastSeen)
        if (relay.isNotEmpty()) put("relay", relay)
    }
    companion object {
        fun fromJson(o: JSONObject): TrustedLaptop? = runCatching {
            val h = o.getJSONArray("hosts").let { a -> (0 until a.length()).map { a.getString(it) } }.filter { it.isNotBlank() }
            val fp = o.getString("fp")
            val key = o.getString("key")
            require(h.isNotEmpty() && fp.length == 64 && key.isNotBlank())
            TrustedLaptop(h, o.getInt("port"), fp, o.getString("name"), key, o.optLong("lastSeen", 0), o.optString("relay", ""))
        }.getOrNull()
    }
}

/** Something that came from the laptop. */
data class In(val name: String, val text: String? = null, val uri: Uri? = null)

object Net {
    private fun openHost(
        fingerprint: String, host: String, port: Int, path: String, token: String?,
        connectMs: Int = 3000, readMs: Int = 60000
    ): HttpsURLConnection {
        // trust exactly the certificate whose hash was in the QR code, nothing else
        val trust = object : X509TrustManager {
            override fun checkClientTrusted(chain: Array<X509Certificate>, type: String) = throw java.security.cert.CertificateException()
            override fun checkServerTrusted(chain: Array<X509Certificate>, type: String) {
                val hash = MessageDigest.getInstance("SHA-256").digest(chain[0].encoded).joinToString("") { "%02x".format(it) }
                if (hash != fingerprint) throw java.security.cert.CertificateException("wrong laptop")
            }
            override fun getAcceptedIssuers() = arrayOf<X509Certificate>()
        }
        val tls = SSLContext.getInstance("TLS").apply { init(null, arrayOf(trust), null) }
        return (URL("https://$host:$port$path").openConnection(java.net.Proxy.NO_PROXY) as HttpsURLConnection).apply {
            sslSocketFactory = tls.socketFactory
            setHostnameVerifier { _, _ -> true } // the pinned hash above is the identity check
            connectTimeout = connectMs
            readTimeout = readMs
            if (token != null) setRequestProperty("X-Token", token)
        }
    }

    private fun open(l: Laptop, host: String, path: String, readMs: Int = 60000): HttpsURLConnection =
        openHost(l.fingerprint, host, l.port, path, l.token, 3000, readMs)

    fun hmacSha256Hex(rawKey: ByteArray, msg: String): String {
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(SecretKeySpec(rawKey, "HmacSHA256"))
        return mac.doFinal(msg.toByteArray(Charsets.UTF_8)).joinToString("") { "%02x".format(it) }
    }

    fun decodeBase64Url(s: String): ByteArray =
        android.util.Base64.decode(s, android.util.Base64.URL_SAFE or android.util.Base64.NO_WRAP or android.util.Base64.NO_PADDING)

    fun encodeBase64Url(bytes: ByteArray): String =
        android.util.Base64.encodeToString(bytes, android.util.Base64.URL_SAFE or android.util.Base64.NO_WRAP or android.util.Base64.NO_PADDING)

    fun newPairKey(): String = ByteArray(32).also { SecureRandom().nextBytes(it) }.let(::encodeBase64Url)

    private fun postJson(c: HttpsURLConnection, body: JSONObject): Pair<Int, String> {
        try {
            c.requestMethod = "POST"
            c.doOutput = true
            c.setRequestProperty("Content-Type", "application/json")
            val bytes = body.toString().toByteArray(Charsets.UTF_8)
            c.setFixedLengthStreamingMode(bytes.size)
            c.outputStream.use { it.write(bytes) }
            val code = c.responseCode
            val stream = if (code in 200..299) c.inputStream else c.errorStream
            val text = stream?.bufferedReader()?.use { it.readText() }.orEmpty()
            return code to text
        } finally {
            c.disconnect()
        }
    }

    fun pair(l: Laptop, host: String, deviceId: String, deviceName: String, pairKey: String) {
        val c = open(l, host, "/pair", readMs = 45000)
        val (code, text) = postJson(c, JSONObject().apply {
            put("id", deviceId)
            put("name", deviceName)
            put("key", pairKey)
        })
        when (code) {
            200 -> Unit
            401 -> throw SessionOver()
            403 -> throw TrustRevoked()
            else -> throw java.io.IOException("Pair failed ($code): $text")
        }
    }

    private fun localSubnetCandidates(context: Context): List<String> {
        val cm = context.getSystemService(ConnectivityManager::class.java) ?: return emptyList()
        val net = cm.activeNetwork ?: return emptyList()
        val lp = cm.getLinkProperties(net) ?: return emptyList()
        val v4 = lp.linkAddresses.firstOrNull { it.address is Inet4Address && !it.address.isLoopbackAddress } ?: return emptyList()
        val ip = v4.address.hostAddress ?: return emptyList()
        val parts = ip.split('.')
        if (parts.size != 4) return emptyList()
        val prefix = "${parts[0]}.${parts[1]}.${parts[2]}."
        val selfLast = parts[3].toIntOrNull()
        return (1..254).filter { it != selfLast }.map { "$prefix$it" }
    }

    fun isUsbPlugged(context: Context?): Boolean {
        if (context == null) return false
        return runCatching {
            val bm = context.registerReceiver(null, android.content.IntentFilter(android.content.Intent.ACTION_BATTERY_CHANGED))
            val plugged = bm?.getIntExtra(android.os.BatteryManager.EXTRA_PLUGGED, 0) ?: 0
            (plugged and android.os.BatteryManager.BATTERY_PLUGGED_USB) != 0
        }.getOrDefault(false)
    }

    private val badUntil = java.util.concurrent.ConcurrentHashMap<String, Long>()
    fun markBad(host: String?) { if (!host.isNullOrEmpty()) badUntil[host] = System.currentTimeMillis() + 30_000 }
    @Volatile var devId = ""
    @Volatile var devName = android.os.Build.MODEL ?: "Phone"
    private fun who() = if (devId.isEmpty()) "" else "&d=" + java.net.URLEncoder.encode(devId, "UTF-8") + "&dn=" + java.net.URLEncoder.encode(devName, "UTF-8")

    private fun hostOrder(base: List<String>, context: Context?): List<String> {
        val all = buildList {
            addAll(base)
            if (isUsbPlugged(context) && "127.0.0.1" !in this) add("127.0.0.1")
            if (BtProxy.active) add(BtProxy.HOST)
        }
        val now = System.currentTimeMillis()
        val (bad, good) = all.partition { (badUntil[it] ?: 0L) > now }
        return good + bad
    }

    fun findPinnedHost(t: TrustedLaptop, context: Context? = null, allowSubnetScan: Boolean = false): String {
        for (h in hostOrder(t.hosts, context)) {
            runCatching {
                val c = openHost(t.fingerprint, h, t.port, "/challenge", null, connectMs = 1500, readMs = 3000)
                val (code, _) = postJson(c, JSONObject().put("id", ""))
                if (code == 200 || code == 403 || code == 400) return h
            }
        }
        if (!allowSubnetScan || context == null) throw java.io.IOException("Laptop not found on saved Wi-Fi address")
        val candidates = localSubnetCandidates(context).filter { it !in t.hosts }
        if (candidates.isEmpty()) throw java.io.IOException("No local Wi-Fi network")
        val found = java.util.concurrent.atomic.AtomicReference<String?>(null)
        val pool = Executors.newFixedThreadPool(24)
        try {
            val futures = candidates.map { h ->
                pool.submit {
                    if (found.get() != null) return@submit
                    runCatching {
                        val c = openHost(t.fingerprint, h, t.port, "/challenge", null, connectMs = 350, readMs = 1200)
                        val (code, _) = postJson(c, JSONObject().put("id", ""))
                        if (code == 200 || code == 403 || code == 400) found.compareAndSet(null, h)
                    }
                }
            }
            for (f in futures) {
                if (found.get() != null) break
                runCatching { f.get(4, TimeUnit.SECONDS) }
            }
        } finally {
            pool.shutdownNow()
        }
        return found.get() ?: throw java.io.IOException("Laptop not reachable on this Wi-Fi")
    }

    fun reconnect(t: TrustedLaptop, deviceId: String, allowSubnetScan: Boolean = false, context: Context? = null): Laptop {
        val host = findPinnedHost(t, context, allowSubnetScan)
        val (cCode, cBody) = postJson(openHost(t.fingerprint, host, t.port, "/challenge", null, 3000, 10000), JSONObject().put("id", deviceId))
        if (cCode == 403) throw TrustRevoked()
        if (cCode != 200) throw java.io.IOException("Challenge failed ($cCode)")
        val nonce = JSONObject(cBody).getString("nonce")
        val keyBytes = decodeBase64Url(t.pairKey)
        val sig = hmacSha256Hex(keyBytes, "$nonce|$deviceId|${t.fingerprint}")
        val (rCode, rBody) = postJson(openHost(t.fingerprint, host, t.port, "/reconnect", null, 3000, 10000), JSONObject().apply {
            put("id", deviceId)
            put("nonce", nonce)
            put("sig", sig)
        })
        if (rCode == 403) throw TrustRevoked()
        if (rCode != 200) throw java.io.IOException("Reconnect failed ($rCode)")
        val o = JSONObject(rBody)
        val token = o.getString("token")
        val name = o.optString("name", t.name)
        val hostsArr = o.optJSONArray("hosts")
        val updatedHosts = buildList {
            add(host)
            if (hostsArr != null) for (i in 0 until hostsArr.length()) {
                val h = hostsArr.getString(i)
                if (h !in this) add(h)
            }
            for (h in t.hosts) if (h !in this) add(h)
        }
        return Laptop(updatedHosts, t.port, token, t.fingerprint, name, o.optString("relay", t.relay))
    }

    /** How long the last successful probe took, in ms (-1 = unknown). Shown as the link speed hint. */
    @Volatile var lastRttMs = -1L

    /**
     * Asks every address of the laptop at the same time (Wi-Fi, hotspot, Tailscale, USB cable 127.0.0.1)
     * and uses the one that answers first, which is the fastest path right now.
     * One dead address (a VPN or virtual adapter) no longer holds everything up for 3 seconds each.
     */
    fun reach(l: Laptop, context: Context? = null): String {
        if (context != null) {
            devId = Drop.deviceId(context)
            BtProxy.ensure(context, l.name, l.port)
        }
        val hosts = hostOrder(l.hosts, context).distinct()
        if (hosts.isEmpty()) throw java.io.IOException("no address")
        val pool = Executors.newFixedThreadPool(minOf(hosts.size, 8))
        val done = java.util.concurrent.ExecutorCompletionService<Pair<String, Long>>(pool)
        try {
            for (h in hosts) done.submit(java.util.concurrent.Callable {
                val t0 = android.os.SystemClock.elapsedRealtime()
                val slow = h == BtProxy.HOST // Bluetooth needs a few seconds to open and negotiate
                val c = openHost(l.fingerprint, h, l.port, "/hello" + (if (devId.isEmpty()) "" else "?" + who().drop(1)), l.token,
                    connectMs = if (slow) 9000 else 2000, readMs = if (slow) 12000 else 3000)
                try {
                    when (val code = c.responseCode) {
                        200 -> h to (android.os.SystemClock.elapsedRealtime() - t0)
                        401 -> throw SessionOver()
                        else -> throw java.io.IOException("laptop answered $code")
                    }
                } finally { c.disconnect() }
            })
            var last: Exception = java.io.IOException("no address")
            for (n in hosts.indices) {
                val f = done.poll(if (BtProxy.active) 14L else 6L, TimeUnit.SECONDS) ?: break
                try {
                    val (h, ms) = f.get()
                    lastRttMs = ms
                    return h
                } catch (e: java.util.concurrent.ExecutionException) {
                    val cause = e.cause
                    if (cause is SessionOver) throw cause
                    if (cause is Exception) last = cause
                }
            }
            throw last
        } finally {
            pool.shutdownNow()
        }
    }

    fun inbox(l: Laptop, host: String, after: Long): JSONArray {
        val c = open(l, host, "/inbox?after=$after" + who())
        try {
            val code = c.responseCode
            if (code == 401) throw SessionOver()
            if (code != 200) throw java.io.IOException("laptop refused ($code)")
            return JSONArray(c.inputStream.bufferedReader().readText())
        } finally {
            c.disconnect()
        }
    }

    /** Saves into Download/QRDrop. Returns null when the laptop no longer has the file. */
    fun download(context: Context, l: Laptop, host: String, id: Long, name: String, size: Long, progress: (Long) -> Unit): Uri? {
        val c = open(l, host, "/file?id=$id" + who())
        try {
            val code = c.responseCode
            if (code == 401) throw SessionOver()
            if (code == 404) return null
            if (code != 200) throw java.io.IOException("laptop refused ($code)")
            val rawPath = name.replace('\\', '/')
            val fileName = rawPath.substringAfterLast('/')
            val subDir = if ('/' in rawPath) rawPath.substringBeforeLast('/').split('/').filter { it.isNotBlank() && it != "." && it != ".." }.joinToString("/") else ""
            val relFolder = if (subDir.isEmpty()) "Download/QRDrop" else "Download/QRDrop/$subDir"
            val values = android.content.ContentValues().apply {
                put(android.provider.MediaStore.Downloads.DISPLAY_NAME, fileName)
                put(android.provider.MediaStore.Downloads.RELATIVE_PATH, relFolder)
                put(android.provider.MediaStore.Downloads.IS_PENDING, 1)
            }
            val resolver = context.contentResolver
            val uri = resolver.insert(android.provider.MediaStore.Downloads.EXTERNAL_CONTENT_URI, values)!!
            var complete = false
            try {
                var done = 0L
                resolver.openOutputStream(uri)!!.use { sink ->
                    c.inputStream.use { src ->
                        val buf = ByteArray(1 shl 17)
                        while (true) {
                            val n = src.read(buf)
                            if (n < 0) break
                            sink.write(buf, 0, n)
                            done += n
                            progress(done)
                        }
                    }
                }
                if (done != size && c.contentLengthLong != done) throw java.io.IOException("file was cut")
                resolver.update(uri, android.content.ContentValues().apply { put(android.provider.MediaStore.Downloads.IS_PENDING, 0) }, null, null)
                complete = true
                return uri
            } finally {
                if (!complete) resolver.delete(uri, null, null) // only the half file we just made
            }
        } finally {
            c.disconnect()
        }
    }

    fun peers(l: Laptop, host: String): List<Pair<String, String>> {
        val c = open(l, host, "/peers" + (if (devId.isEmpty()) "" else "?" + who().drop(1)), readMs = 3000)
        return try {
            if (c.responseCode != 200) return emptyList()
            val arr = JSONArray(c.inputStream.bufferedReader().readText())
            buildList {
                for (i in 0 until arr.length()) {
                    val o = arr.optJSONObject(i) ?: continue
                    val id = o.optString("id"); val name = o.optString("name", "Phone")
                    if (id.isNotEmpty()) add(id to name)
                }
            }
        } catch (_: Exception) {
            emptyList()
        } finally {
            c.disconnect()
        }
    }

    private fun uploadOffset(l: Laptop, host: String, resumeId: String): Long {
        val c = open(l, host, "/upload/status?id=$resumeId" + who(), readMs = 3000)
        return try {
            if (c.responseCode != 200) return 0L
            JSONObject(c.inputStream.bufferedReader().readText()).optLong("offset", 0L).coerceAtLeast(0L)
        } catch (_: Exception) { 0L } finally { c.disconnect() }
    }

    private fun resumeIdFor(out: Out): String {
        val raw = "${out.label}|${out.size}|${out.uri}"
        val digest = MessageDigest.getInstance("SHA-256").digest(raw.toByteArray(Charsets.UTF_8))
        return digest.joinToString("") { "%02x".format(it) }.take(24)
    }

    private fun sendChunked(context: Context, l: Laptop, host: String, out: Out, targetParam: String, progress: (Long) -> Unit) {
        val rid = resumeIdFor(out)
        val chunkSize = 4L * 1024L * 1024L
        var offset = uploadOffset(l, host, rid).coerceIn(0L, out.size)
        val buf = ByteArray(1 shl 17)
        while (offset < out.size) {
            val len = minOf(chunkSize, out.size - offset)
            val path = "/upload?ttl=${out.ttl}&name=${Uri.encode(out.label)}" +
                (out.rel?.let { "&rel=${Uri.encode(it)}" } ?: "") +
                (out.loc?.let { "&loc=$it" } ?: "") +
                "&id=$rid&offset=$offset&total=${out.size}" + targetParam + who()
            var ok = false
            var lastErr: Exception? = null
            for (attempt in 1..2) {
                val c = open(l, host, path, readMs = 60_000)
                try {
                    c.requestMethod = "POST"
                    c.doOutput = true
                    c.setFixedLengthStreamingMode(len)
                    c.outputStream.use { sink ->
                        context.contentResolver.openInputStream(out.uri!!)!!.use { src ->
                            var skipLeft = offset
                            while (skipLeft > 0) {
                                val s = src.skip(skipLeft)
                                if (s <= 0) {
                                    if (src.read() < 0) break
                                    skipLeft--
                                } else skipLeft -= s
                            }
                            var rem = len
                            var doneHere = 0L
                            while (rem > 0) {
                                val n = src.read(buf, 0, minOf(buf.size.toLong(), rem).toInt())
                                if (n < 0) break
                                sink.write(buf, 0, n)
                                rem -= n; doneHere += n
                                progress(offset + doneHere)
                            }
                        }
                    }
                    when (val code = c.responseCode) {
                        200 -> { ok = true; offset += len; break }
                        401 -> throw SessionOver()
                        409 -> { offset = uploadOffset(l, host, rid).coerceIn(0L, out.size); ok = true; break }
                        507 -> throw java.io.IOException("not enough space on laptop")
                        else -> lastErr = java.io.IOException("laptop refused ($code)")
                    }
                } catch (e: SessionOver) { throw e }
                catch (e: Exception) { lastErr = e; offset = uploadOffset(l, host, rid).coerceIn(0L, out.size) }
                finally { c.disconnect() }
            }
            if (!ok) throw (lastErr ?: java.io.IOException("upload interrupted"))
        }
    }

    fun send(context: Context, l: Laptop, host: String, out: Out, progress: (Long) -> Unit) {
        val toId = Drop.sendTarget
        val targetParam = if (toId.isNotEmpty()) "&to=${Uri.encode(toId)}" else ""
        // Invisible chunked resume for large files (>8 MB) over LAN/USB
        if (out.text == null && out.uri != null && out.size > 8L * 1024L * 1024L && host != BtProxy.HOST) {
            sendChunked(context, l, host, out, targetParam, progress)
            return
        }
        val path = if (out.text != null) "/text?ttl=${out.ttl}$targetParam${who()}"
        else "/upload?ttl=${out.ttl}&name=${Uri.encode(out.label)}" +
            (out.rel?.let { "&rel=${Uri.encode(it)}" } ?: "") + (out.loc?.let { "&loc=$it" } ?: "") + targetParam + who()
        val c = open(l, host, path)
        try {
            c.requestMethod = "POST"
            c.doOutput = true
            val bytes = out.text?.toByteArray()
            when {
                bytes != null -> c.setFixedLengthStreamingMode(bytes.size)
                out.size >= 0 -> c.setFixedLengthStreamingMode(out.size)
                else -> c.setChunkedStreamingMode(1 shl 16)
            }
            c.outputStream.use { sink ->
                if (bytes != null) sink.write(bytes)
                else context.contentResolver.openInputStream(out.uri!!)!!.use { src ->
                    val buf = ByteArray(1 shl 17)
                    var done = 0L
                    while (true) {
                        val n = src.read(buf)
                        if (n < 0) break
                        sink.write(buf, 0, n)
                        done += n
                        progress(done)
                    }
                }
            }
            when (val code = c.responseCode) {
                200 -> Unit
                401 -> throw SessionOver()
                507 -> throw java.io.IOException("not enough space on laptop")
                else -> throw java.io.IOException("laptop refused ($code)")
            }
        } finally {
            c.disconnect()
        }
    }
}

/** What the phone really knows about the laptop right now (not just "a QR was scanned once"). */
enum class Link { NONE, CHECKING, LIVE, OFFLINE, RELAY }

/** App state shared by the screen and the sending service. */
object Drop {
    var laptop by mutableStateOf<Laptop?>(null)
    var link by mutableStateOf(Link.NONE)
    var linkHost by mutableStateOf("")
    var linkMs by mutableStateOf(-1L)
    var linkNote by mutableStateOf("")
    var otherPhones by mutableStateOf<List<Pair<String, String>>>(emptyList())
    var sendTarget by mutableStateOf("") // "" = Laptop only, "all" = All phones + Laptop, else phone id
    fun updatePeers(list: List<Pair<String, String>>) {
        otherPhones = list
        if (sendTarget.isNotEmpty() && sendTarget != "all" && list.none { it.first == sendTarget }) sendTarget = ""
        if (list.isEmpty() && sendTarget.isNotEmpty()) sendTarget = ""
    }
    fun setLink(state: Link, host: String = "", ms: Long = -1L, note: String = "") {
        link = state; linkHost = host; linkMs = ms; linkNote = note
    }
    var status by mutableStateOf("")
    var sending by mutableStateOf("")
    var fraction by mutableStateOf(-1f)
    val pending = mutableStateListOf<Out>()
    val history = mutableStateListOf<String>()
    val received = mutableStateListOf<In>()
    val trusted = mutableStateListOf<TrustedLaptop>()
    fun lastIn(c: Context) = prefs(c).getLong("lastIn", 0)
    fun setLastIn(c: Context, v: Long) = prefs(c).edit().putLong("lastIn", v).apply()
    val queue = ConcurrentLinkedQueue<Out>()
    private var loaded = false

    private fun prefs(c: Context) = c.getSharedPreferences("drop", Context.MODE_PRIVATE)

    fun deviceId(c: Context): String {
        val p = prefs(c)
        return p.getString("deviceId", null) ?: UUID.randomUUID().toString().also { p.edit().putString("deviceId", it).apply() }
    }

    fun deviceName(): String = Build.MODEL?.takeIf { it.isNotBlank() } ?: "Android phone"

    fun load(c: Context) {
        if (loaded) return
        loaded = true
        laptop = prefs(c).getString("laptop", null)?.let { Laptop.parse(it) }
        val a = JSONArray(prefs(c).getString("history", "[]"))
        for (i in 0 until a.length()) history.add(a.getString(i))
        val tr = runCatching { JSONArray(prefs(c).getString("trusted", "[]")) }.getOrNull() ?: JSONArray()
        for (i in 0 until tr.length()) TrustedLaptop.fromJson(tr.getJSONObject(i))?.let { trusted.add(it) }
    }

    fun connect(c: Context, l: Laptop?) {
        laptop = l
        setLink(if (l == null) Link.NONE else Link.CHECKING)
        prefs(c).edit().putString("laptop", l?.link()).apply()
        if (l != null) {
            val idx = trusted.indexOfFirst { it.fingerprint == l.fingerprint }
            if (idx >= 0) {
                trusted[idx] = trusted[idx].copy(
                    hosts = l.hosts, name = l.name, lastSeen = System.currentTimeMillis(),
                    relay = l.relay.ifEmpty { trusted[idx].relay }
                )
                saveTrustedList(c)
            }
        }
        SyncService.sync(c)
        runCatching { DropWidget.updateAll(c) }
    }

    fun isTrusted(fingerprint: String): TrustedLaptop? = trusted.firstOrNull { it.fingerprint == fingerprint }

    fun saveTrusted(c: Context, l: Laptop, pairKey: String) {
        trusted.removeAll { it.fingerprint == l.fingerprint }
        trusted.add(0, TrustedLaptop(l.hosts, l.port, l.fingerprint, l.name, pairKey, System.currentTimeMillis(), l.relay))
        saveTrustedList(c)
    }

    fun removeTrusted(c: Context, fingerprint: String) {
        if (trusted.removeAll { it.fingerprint == fingerprint }) saveTrustedList(c)
    }

    private fun saveTrustedList(c: Context) {
        val arr = JSONArray()
        trusted.forEach { arr.put(it.toJson()) }
        prefs(c).edit().putString("trusted", arr.toString()).apply()
        runCatching { DropWidget.updateAll(c) }
    }

    fun remember(c: Context, text: String) {
        if (text.isBlank() || text.length > 100_000 || history.firstOrNull() == text) return
        history.remove(text)
        history.add(0, text)
        while (history.size > 40) history.removeAt(history.lastIndex)
        saveHistory(c)
    }

    fun saveHistory(c: Context) = prefs(c).edit().putString("history", JSONArray(history.toList()).toString()).apply()

    var autoClipState = mutableStateOf(true)
    val copyPathState = mutableStateOf(false)
    val bgReceiveState = mutableStateOf(false)
    val photoSyncState = mutableStateOf(false)
    val photoModeState = mutableStateOf("both") // both, screenshots, camera
    val autoReconnectState = mutableStateOf(true)
    val cloudRelayState = mutableStateOf(false)

    fun loadAuto(c: Context) {
        val p = prefs(c)
        autoClipState.value = p.getBoolean("auto", true)
        copyPathState.value = p.getBoolean("copyPath", false)
        bgReceiveState.value = p.getBoolean("bgReceive", false)
        photoSyncState.value = p.getBoolean("photoSync", false)
        photoModeState.value = p.getString("photoMode", "both") ?: "both"
        autoReconnectState.value = p.getBoolean("autoReconnect", true)
        cloudRelayState.value = p.getBoolean("cloudRelay", false)
    }
    fun setAuto(c: Context, v: Boolean) { autoClipState.value = v; prefs(c).edit().putBoolean("auto", v).apply(); runCatching { DropWidget.updateAll(c) } }
    fun lastAuto(c: Context) = prefs(c).getInt("lastAuto", 0)
    fun setLastAuto(c: Context, v: Int) = prefs(c).edit().putInt("lastAuto", v).apply()

    fun readClipboard(c: Context): Pair<String?, Uri?>? {
        val cm = c.getSystemService(ClipboardManager::class.java) ?: return null
        val clip = runCatching { cm.primaryClip }.getOrNull() ?: return null
        if (Build.VERSION.SDK_INT >= 33 && clip.description.extras?.getBoolean(ClipDescription.EXTRA_IS_SENSITIVE) == true) return null
        if (clip.itemCount == 0) return null
        val item = clip.getItemAt(0)
        item.uri?.takeIf { it.scheme == "content" }?.let { return null to it }
        val text = item.text?.toString()
        return if (text.isNullOrBlank()) null else text to null
    }

    fun setCopyPath(c: Context, v: Boolean) { copyPathState.value = v; prefs(c).edit().putBoolean("copyPath", v).apply() }
    fun setBgReceive(c: Context, v: Boolean) { bgReceiveState.value = v; prefs(c).edit().putBoolean("bgReceive", v).apply(); runCatching { DropWidget.updateAll(c) } }
    fun setPhotoSync(c: Context, v: Boolean) { photoSyncState.value = v; prefs(c).edit().putBoolean("photoSync", v).apply(); runCatching { DropWidget.updateAll(c) } }
    fun setPhotoMode(c: Context, v: String) { photoModeState.value = v; prefs(c).edit().putString("photoMode", v).apply() }
    fun setAutoReconnect(c: Context, v: Boolean) { autoReconnectState.value = v; prefs(c).edit().putBoolean("autoReconnect", v).apply() }
    fun setCloudRelay(c: Context, v: Boolean) { cloudRelayState.value = v; prefs(c).edit().putBoolean("cloudRelay", v).apply(); runCatching { DropWidget.updateAll(c) }; Inbox.wake() }

    fun lastPhotoId(c: Context) = prefs(c).getLong("lastPhotoId", 0L)
    fun lastPhotoSec(c: Context) = prefs(c).getLong("lastPhotoSec", 0L)
    fun setPhotoWatermark(c: Context, id: Long, sec: Long) {
        prefs(c).edit().putLong("lastPhotoId", id).putLong("lastPhotoSec", sec).apply()
    }

    fun fileOut(c: Context, uri: Uri, ttl: Long = 0): Out? {
        // only content handed to us by another app; never a path into our own private files
        if (uri.scheme != "content") return null
        var name = uri.lastPathSegment ?: "file"
        var size = -1L
        runCatching {
            c.contentResolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE), null, null, null)?.use {
                if (it.moveToFirst()) {
                    it.getString(0)?.let { n -> name = n }
                    if (!it.isNull(1)) size = it.getLong(1)
                }
            }
        }
        if (!name.contains('.')) {
            val ext = android.webkit.MimeTypeMap.getSingleton().getExtensionFromMimeType(c.contentResolver.getType(uri))
            if (ext != null) name = "$name.$ext"
        }
        // some providers report a wrong size; use the real length when it is known
        runCatching { c.contentResolver.openAssetFileDescriptor(uri, "r")?.use { if (it.length >= 0) size = it.length else size = -1L } }
        return Out(name, uri = uri, size = size, ttl = ttl)
    }

    fun folderOut(c: Context, treeUri: Uri, ttl: Long = 0): List<Out> {
        val resolver = c.contentResolver
        val rootId = android.provider.DocumentsContract.getTreeDocumentId(treeUri)
        val rootDocUri = android.provider.DocumentsContract.buildDocumentUriUsingTree(treeUri, rootId)
        var rootName = rootId.substringAfterLast(':').substringAfterLast('/').ifBlank { "Folder" }
        runCatching {
            resolver.query(rootDocUri, arrayOf(android.provider.DocumentsContract.Document.COLUMN_DISPLAY_NAME), null, null, null)?.use {
                if (it.moveToFirst() && !it.getString(0).isNullOrBlank()) rootName = it.getString(0)
            }
        }
        val out = mutableListOf<Out>()
        val cols = arrayOf(
            android.provider.DocumentsContract.Document.COLUMN_DOCUMENT_ID,
            android.provider.DocumentsContract.Document.COLUMN_DISPLAY_NAME,
            android.provider.DocumentsContract.Document.COLUMN_MIME_TYPE,
            android.provider.DocumentsContract.Document.COLUMN_SIZE
        )
        fun walk(dirId: String, prefix: String) {
            if (out.size >= 2000) return
            val childrenUri = android.provider.DocumentsContract.buildChildDocumentsUriUsingTree(treeUri, dirId)
            runCatching {
                resolver.query(childrenUri, cols, null, null, null)?.use { cur ->
                    while (cur.moveToNext() && out.size < 2000) {
                        val id = cur.getString(0) ?: continue
                        val name = cur.getString(1) ?: "file"
                        val mime = cur.getString(2) ?: ""
                        val size = if (cur.isNull(3)) -1L else cur.getLong(3)
                        val rel = "$prefix/$name"
                        if (mime == android.provider.DocumentsContract.Document.MIME_TYPE_DIR) {
                            walk(id, rel)
                        } else {
                            val docUri = android.provider.DocumentsContract.buildDocumentUriUsingTree(treeUri, id)
                            out += Out(rel, uri = docUri, size = size, ttl = ttl, rel = rel)
                        }
                    }
                }
            }
        }
        walk(rootId, rootName)
        return out
    }

    fun send(c: Context, items: List<Out>) {
        if (items.isEmpty()) return
        val batch = System.currentTimeMillis().toString()
        queue.addAll(items.map { it.copy(loc = if (copyPathState.value && it.uri != null) batch else null) })
        val intent = Intent(c, SendService::class.java)
        val uris = items.mapNotNull { it.uri }.filter { it.scheme == "content" }
        if (uris.isNotEmpty()) {
            val clip = ClipData.newRawUri("files", uris[0])
            uris.drop(1).forEach { clip.addItem(ClipData.Item(it)) }
            intent.clipData = clip
            intent.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
        }
        try {
            c.startForegroundService(intent)
        } catch (e: SecurityException) {
            intent.clipData = null
            intent.flags = 0
            c.startForegroundService(intent)
        }
    }
}

class SendService : Service() {
    private var running = false
    private val main = android.os.Handler(android.os.Looper.getMainLooper())

    override fun onBind(intent: Intent?): IBinder? = null

    private fun note(text: String, percent: Int): Notification {
        val open = PendingIntent.getActivity(this, 0, Intent(this, MainActivity::class.java), PendingIntent.FLAG_IMMUTABLE)
        return Notification.Builder(this, "send").setSmallIcon(R.drawable.ic_note).setContentTitle("QR Drop")
            .setContentText(text).setContentIntent(open).setOnlyAlertOnce(true)
            .apply { if (percent >= 0) setProgress(100, percent, false) }.build()
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        getSystemService(NotificationManager::class.java)
            .createNotificationChannel(NotificationChannel("send", "Sending", NotificationManager.IMPORTANCE_LOW))
        startForeground(1, note("Sending…", -1), ServiceInfo.FOREGROUND_SERVICE_TYPE_DATA_SYNC)
        if (!running) {
            running = true
            Thread { work() }.start()
        }
        return START_NOT_STICKY
    }

    private fun work() {
        var sent = 0
        var viaRelay = false
        var host: String? = null
        var error: String? = null
        var retriedTrust = false
        var switched = false
        while (true) {
            val out = Drop.queue.poll() ?: break
            var l = Drop.laptop ?: run { error = "Scan the QR first"; null } ?: break
            try {
                if (host == null) host = Net.reach(l, this)
                main.post { Drop.sending = out.label; Drop.fraction = -1f }
                var last = 0L
                Net.send(this, l, host, out) { done ->
                    val now = System.currentTimeMillis()
                    if (out.size > 0 && now - last > 300) {
                        last = now
                        val f = done.toFloat() / out.size
                        main.post { Drop.fraction = f }
                        getSystemService(NotificationManager::class.java).notify(1, note(out.label, (f * 100).toInt()))
                    }
                }
                sent++
                retriedTrust = false
                switched = false
                val liveHost = host.orEmpty()
                main.post { Drop.setLink(Link.LIVE, liveHost, Net.lastRttMs) }
            } catch (e: SessionOver) {
                val trusted = if (!retriedTrust && Drop.autoReconnectState.value) Drop.isTrusted(l.fingerprint) else null
                if (trusted != null) {
                    retriedTrust = true
                    val renewed = runCatching { Net.reconnect(trusted, Drop.deviceId(this), context = this) }
                    val refreshed = renewed.getOrNull()
                    if (refreshed != null) {
                        main.post { Drop.connect(this, refreshed) }
                        host = null
                        Drop.queue.add(out)
                        continue
                    }
                    if (renewed.exceptionOrNull() is TrustRevoked) {
                        main.post { Drop.removeTrusted(this, trusted.fingerprint) }
                    }
                }
                main.post { Drop.connect(this, null) }
                error = "Code expired. Tap Reconnect or press Ctrl+Alt+Q on the laptop"
                main.post { Drop.pending.add(out) }
                break
            } catch (e: Exception) {
                // the road we used broke (Wi-Fi left, cable pulled): remember it, ask again and try the next best road once
                Net.markBad(host)
                if (host != null && !switched) {
                    switched = true
                    host = null
                    Drop.queue.add(out)
                    continue
                }
                if (l.relay.isNotEmpty()) {
                    // no local road: ask before using internet data (the dialog is in MainActivity)
                    error = "Laptop is not on this network. Open QR Drop to send over the internet."
                    val app = applicationContext
                    main.postDelayed({ NetLink.offline(app, l) }, 500)
                } else {
                    error = "Not sent: ${out.label}. Use the same Wi-Fi / hotspot / USB cable, or tap “Other ways” for Bluetooth / Nearby. (${e.message ?: e.javaClass.simpleName})"
                }
                main.post { Drop.setLink(Link.OFFLINE, note = "send failed") }
                main.post { Drop.pending.add(out) }
                break
            }
        }
        // whatever is left goes back to the waiting list
        while (true) { val o = Drop.queue.poll() ?: break; main.post { Drop.pending.add(o) } }
        val result = error ?: if (viaRelay) "✔ Sent $sent via E2EE relay" else "✔ Sent $sent to laptop"
        main.post {
            Drop.sending = ""
            Drop.status = result
            running = false
            if (Drop.queue.isEmpty()) {
                stopForeground(STOP_FOREGROUND_REMOVE)
                stopSelf()
            } else {
                running = true
                Thread { work() }.start()
            }
        }
    }
}
