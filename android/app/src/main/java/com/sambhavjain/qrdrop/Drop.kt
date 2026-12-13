package com.sambhavjain.qrdrop

import android.app.*
import android.content.ClipData
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.net.Uri
import android.os.IBinder
import android.provider.OpenableColumns
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateListOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import org.json.JSONArray
import org.json.JSONObject
import java.net.URL
import java.security.MessageDigest
import java.security.cert.X509Certificate
import java.util.concurrent.ConcurrentLinkedQueue
import javax.net.ssl.HttpsURLConnection
import javax.net.ssl.SSLContext
import javax.net.ssl.X509TrustManager

data class Laptop(val hosts: List<String>, val port: Int, val token: String, val fingerprint: String, val name: String) {
    fun link() = Uri.Builder().scheme("qrdrop").authority("c").appendQueryParameter("h", hosts.joinToString(","))
        .appendQueryParameter("p", port.toString()).appendQueryParameter("t", token)
        .appendQueryParameter("f", fingerprint).appendQueryParameter("n", name).build().toString()

    companion object {
        private val private4 = Regex("^(10\\.|192\\.168\\.|172\\.(1[6-9]|2\\d|3[01])\\.|100\\.(6[4-9]|[7-9]\\d|1[01]\\d|12[0-7])\\.|127\\.)[0-9.]+$")

        /** Only local-network addresses are accepted. */
        fun parse(text: String): Laptop? = runCatching {
            val u = Uri.parse(text)
            require(u.scheme == "qrdrop")
            val hosts = u.getQueryParameter("h")!!.split(",").filter { private4.matches(it) }
            val fp = u.getQueryParameter("f")!!
            require(hosts.isNotEmpty() && fp.length == 64)
            Laptop(hosts, u.getQueryParameter("p")!!.toInt(), u.getQueryParameter("t")!!, fp, u.getQueryParameter("n") ?: "Laptop")
        }.getOrNull()
    }
}

/** Something waiting to be sent: either text or a file uri. */
data class Out(val label: String, val text: String? = null, val uri: Uri? = null, val size: Long = -1, val ttl: Long = 0, val loc: String? = null, val rel: String? = null)

class SessionOver : Exception()

/** Something that came from the laptop. */
data class In(val name: String, val text: String? = null, val uri: Uri? = null)

object Net {
    private fun open(l: Laptop, host: String, path: String): HttpsURLConnection {
        // trust exactly the certificate whose hash was in the QR code, nothing else
        val trust = object : X509TrustManager {
            override fun checkClientTrusted(chain: Array<X509Certificate>, type: String) = throw java.security.cert.CertificateException()
            override fun checkServerTrusted(chain: Array<X509Certificate>, type: String) {
                val hash = MessageDigest.getInstance("SHA-256").digest(chain[0].encoded).joinToString("") { "%02x".format(it) }
                if (hash != l.fingerprint) throw java.security.cert.CertificateException("wrong laptop")
            }
            override fun getAcceptedIssuers() = arrayOf<X509Certificate>()
        }
        val tls = SSLContext.getInstance("TLS").apply { init(null, arrayOf(trust), null) }
        return (URL("https://$host:${l.port}$path").openConnection(java.net.Proxy.NO_PROXY) as HttpsURLConnection).apply {
            sslSocketFactory = tls.socketFactory
            setHostnameVerifier { _, _ -> true } // the pinned hash above is the identity check
            connectTimeout = 3000
            readTimeout = 60000
            setRequestProperty("X-Token", l.token)
        }
    }

    /** First address that answers. */
    fun reach(l: Laptop): String {
        var last: Exception = java.io.IOException("no address")
        for (host in l.hosts) {
            try {
                val c = open(l, host, "/hello")
                val code = c.responseCode
                c.disconnect()
                if (code == 401) throw SessionOver()
                if (code == 200) return host
            } catch (e: SessionOver) {
                throw e
            } catch (e: Exception) {
                last = e
            }
        }
        throw last
    }

    fun inbox(l: Laptop, host: String, after: Long): JSONArray {
        val c = open(l, host, "/inbox?after=$after")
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
        val c = open(l, host, "/file?id=$id")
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

    fun send(context: Context, l: Laptop, host: String, out: Out, progress: (Long) -> Unit) {
        val path = if (out.text != null) "/text?ttl=${out.ttl}" else "/upload?ttl=${out.ttl}&name=${Uri.encode(out.label)}" +
            (out.rel?.let { "&rel=${Uri.encode(it)}" } ?: "") + (out.loc?.let { "&loc=$it" } ?: "")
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

/** App state shared by the screen and the sending service. */
object Drop {
    var laptop by mutableStateOf<Laptop?>(null)
    var status by mutableStateOf("")
    var sending by mutableStateOf("")
    var fraction by mutableStateOf(-1f)
    val pending = mutableStateListOf<Out>()
    val history = mutableStateListOf<String>()
    val received = mutableStateListOf<In>()
    fun lastIn(c: Context) = prefs(c).getLong("lastIn", 0)
    fun setLastIn(c: Context, v: Long) = prefs(c).edit().putLong("lastIn", v).apply()
    val queue = ConcurrentLinkedQueue<Out>()
    private var loaded = false

    private fun prefs(c: Context) = c.getSharedPreferences("drop", Context.MODE_PRIVATE)

    fun load(c: Context) {
        if (loaded) return
        loaded = true
        laptop = prefs(c).getString("laptop", null)?.let { Laptop.parse(it) }
        val a = JSONArray(prefs(c).getString("history", "[]"))
        for (i in 0 until a.length()) history.add(a.getString(i))
    }

    fun connect(c: Context, l: Laptop?) {
        laptop = l
        prefs(c).edit().putString("laptop", l?.link()).apply()
    }

    fun remember(c: Context, text: String) {
        if (text.isBlank() || text.length > 100_000 || history.firstOrNull() == text) return
        history.remove(text)
        history.add(0, text)
        while (history.size > 40) history.removeAt(history.lastIndex)
        saveHistory(c)
    }

    fun saveHistory(c: Context) = prefs(c).edit().putString("history", JSONArray(history.toList()).toString()).apply()

    var autoClip: Boolean = true
        private set
    var autoClipState = mutableStateOf(true)
    fun loadAuto(c: Context) {
        autoClipState.value = prefs(c).getBoolean("auto", true)
        copyPathState.value = prefs(c).getBoolean("copyPath", false)
    }
    fun setAuto(c: Context, v: Boolean) { autoClipState.value = v; prefs(c).edit().putBoolean("auto", v).apply() }
    fun lastAuto(c: Context) = prefs(c).getInt("lastAuto", 0)
    fun setLastAuto(c: Context, v: Int) = prefs(c).edit().putInt("lastAuto", v).apply()

    val copyPathState = mutableStateOf(false)
    fun setCopyPath(c: Context, v: Boolean) { copyPathState.value = v; prefs(c).edit().putBoolean("copyPath", v).apply() }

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
        val uris = items.mapNotNull { it.uri }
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
        var host: String? = null
        var error: String? = null
        while (true) {
            val out = Drop.queue.poll() ?: break
            val l = Drop.laptop ?: run { error = "Scan the QR first"; null } ?: break
            try {
                if (host == null) host = Net.reach(l)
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
            } catch (e: SessionOver) {
                main.post { Drop.connect(this, null) }
                error = "Code expired. Press Ctrl+Alt+Q on the laptop and scan again"
                main.post { Drop.pending.add(out) }
                break
            } catch (e: Exception) {
                error = "Not sent: ${out.label}. Same Wi-Fi? (${e.message ?: e.javaClass.simpleName})"
                main.post { Drop.pending.add(out) }
                break
            }
        }
        // whatever is left goes back to the waiting list
        while (true) { val o = Drop.queue.poll() ?: break; main.post { Drop.pending.add(o) } }
        val result = error ?: "✔ Sent $sent to laptop"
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
