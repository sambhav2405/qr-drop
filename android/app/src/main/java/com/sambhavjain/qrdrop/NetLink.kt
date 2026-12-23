package com.sambhavjain.qrdrop

import android.annotation.SuppressLint
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.Service
import android.content.Intent
import android.content.pm.ServiceInfo
import android.os.IBinder
import android.content.ContentValues
import android.content.Context
import android.net.Uri
import android.os.Handler
import android.os.Looper
import android.provider.MediaStore
import android.util.Base64
import android.webkit.JavascriptInterface
import android.webkit.WebView
import androidx.compose.runtime.mutableStateOf
import org.json.JSONArray
import org.json.JSONObject
import java.io.InputStream
import java.io.OutputStream
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicLong

/**
 * Internet transfer, used only when the laptop cannot be reached by Wi-Fi, hotspot, cable or Bluetooth.
 * The shared link engine (assets/p2p.html, WebRTC, end-to-end encrypted) runs in a WebView that is never shown.
 * Sending always waits for the person's OK; see [ask].
 */
object NetLink {
    /** true while the "send over the internet?" question should be on screen */
    val ask = mutableStateOf(false)

    private val main = Handler(Looper.getMainLooper())
    /** set by the tick box: this laptop's fingerprint, so this session is not asked again */
    @Volatile var always = ""
    @Volatile private var noDirect = false // the last try found no direct road: go to the relay sooner
    @Volatile private var relaying = false
    private var web: WebView? = null
    private var laptop: Laptop? = null
    @Volatile private var linked = false // true while the direct channel is open
    private lateinit var app: Context

    private class Job(val id: Long, val out: Out, val size: Long) { var stream: InputStream? = null; var at = 0L }
    private val jobs = ConcurrentHashMap<Long, Job>()
    private val ids = AtomicLong(System.currentTimeMillis())

    private class Incoming(val name: String, val kind: String, val uri: Uri?, val stream: OutputStream?) { val text = java.io.ByteArrayOutputStream() }
    private val incoming = ConcurrentHashMap<String, Incoming>()

    val busy get() = jobs.isNotEmpty() || incoming.isNotEmpty() || relaying

    /** The laptop is out of local reach: send what is waiting, asking first unless the person already said "always". */
    fun offline(context: Context, l: Laptop) {
        if (Drop.pending.isEmpty()) return
        if (always != l.fingerprint) { ask.value = true; return }
        val items = Drop.pending.toList()
        Drop.pending.clear()
        send(context, l, items)
    }

    /** Starts listening for this laptop. Uses almost no data until something is actually transferred. */
    @SuppressLint("SetJavaScriptEnabled", "AddJavascriptInterface")
    fun start(context: Context, l: Laptop) {
        if (l.relay.isEmpty()) return
        app = context.applicationContext
        main.post {
            if (web != null && laptop?.fingerprint == l.fingerprint && laptop?.relay == l.relay) return@post
            close()
            laptop = l
            val page = app.assets.open("p2p.html").bufferedReader().use { it.readText() }
            web = WebView(app).apply {
                settings.javaScriptEnabled = true
                addJavascriptInterface(Bridge(), "Android")
                // the page is our own bundled file; the https base gives it the browser's encryption functions
                setRendererPriorityPolicy(WebView.RENDERER_PRIORITY_IMPORTANT, false)
                loadDataWithBaseURL("https://qrdrop.invalid/p2p", page, "text/html", "utf-8", null)
                resumeTimers()
            }
        }
    }

    /** Stops listening, unless something is still on its way. */
    fun stopIfIdle() { main.post { if (!busy) close() } }

    private fun close() {
        web?.destroy()
        linked = false
        web = null
        laptop = null
        jobs.values.forEach { runCatching { it.stream?.close() } }
    }

    /** The person said OK: queue these and connect. */
    fun send(context: Context, l: Laptop, items: List<Out>) {
        app = context.applicationContext
        for (o in items) {
            val size = when {
                o.text != null -> o.text.toByteArray().size.toLong()
                o.size >= 0 -> o.size
                else -> runCatching { app.contentResolver.openFileDescriptor(o.uri!!, "r")!!.use { it.statSize } }.getOrDefault(-1L)
            }
            if (size < 0) { Drop.pending.add(o); continue }
            val id = ids.incrementAndGet()
            jobs[id] = Job(id, o, size)
        }
        Drop.status = "🌐 Connecting to the laptop over the internet… keep QR Drop open"
        start(context, l)
        // a foreground service keeps the transfer going when the app is closed
        runCatching { app.startForegroundService(Intent(app, NetService::class.java)) }
        main.postDelayed({ viaRelay(l) }, if (noDirect) 3_000 else 10_000)
    }

    /** Some mobile networks never allow a direct link. Small items then go through the encrypted relay instead. */
    private fun viaRelay(l: Laptop) {
        if (linked || jobs.isEmpty()) return
        noDirect = true
        relaying = true
        val waiting = jobs.values.sortedBy { it.id }.filter { jobs.remove(it.id) != null }
        Drop.status = "🌐 No direct road on this network, sending through the encrypted relay…"
        Thread {
            var sent = 0
            val left = mutableListOf<Out>()
            for (j in waiting) {
                if (j.size > Relay.MAX_BYTES || runCatching { Relay.send(app, l, j.out.copy(size = j.size)) }.isFailure) left.add(j.out) else sent++
            }
            main.post {
                relaying = false
                Drop.sending = ""
                Drop.pending.addAll(left)
                Drop.status = if (left.isEmpty()) "✔ Sent $sent over the internet (encrypted relay)"
                else "Your mobile network blocks a direct link. ${left.size} item(s) not sent: files over 12 MB need the same Wi-Fi / hotspot or a USB cable."
            }
        }.start()
    }

    private class Bridge {
        @JavascriptInterface fun config(): String {
            val l = laptop ?: return "{}"
            return JSONObject().put("fp", l.fingerprint).put("relay", l.relay).put("role", "client").put("id", Drop.deviceId(app)).toString()
        }

        @JavascriptInterface fun outbox(): String = JSONArray().apply {
            jobs.values.sortedBy { it.id }.forEach { j ->
                put(JSONObject().put("id", j.id.toString()).put("kind", if (j.out.text != null) "text" else "file")
                    .put("name", j.out.rel ?: j.out.label).put("size", j.size).put("text", j.out.text ?: ""))
            }
        }.toString()

        @JavascriptInterface fun read(id: String, off: Double, len: Int): String {
            val j = jobs[id.toLong()] ?: return ""
            val from = off.toLong()
            if (j.stream == null || from < j.at) {
                runCatching { j.stream?.close() }
                j.stream = app.contentResolver.openInputStream(j.out.uri!!)
                j.at = 0
            }
            val s = j.stream ?: return ""
            while (j.at < from) { val n = s.skip(from - j.at); if (n <= 0) return ""; j.at += n }
            val buf = ByteArray(len)
            var got = 0
            while (got < len) { val n = s.read(buf, got, len - got); if (n < 0) break; got += n }
            j.at += got
            return Base64.encodeToString(buf, 0, got, Base64.NO_WRAP)
        }

        @JavascriptInterface fun delivered(id: String) {
            val j = jobs.remove(id.toLong()) ?: return
            runCatching { j.stream?.close() }
            main.post { Drop.sending = ""; Drop.status = "✔ Sent ${j.out.label} over the internet (encrypted)" }
        }

        // size arrives as a JavaScript number
        @JavascriptInterface fun recvStart(name: String, size: Double, kind: String): String {
            val token = UUID.randomUUID().toString()
            if (kind == "text") {
                if (size > 1 shl 20) return ""
                incoming[token] = Incoming(name, kind, null, null)
                return token
            }
            val parts = name.replace('\\', '/').split('/').filter { it.isNotBlank() && it != "." && it != ".." }
            val file = parts.lastOrNull() ?: "file"
            val folder = (listOf("Download", "QRDrop") + parts.dropLast(1)).joinToString("/")
            val values = ContentValues().apply {
                put(MediaStore.Downloads.DISPLAY_NAME, file)
                put(MediaStore.Downloads.RELATIVE_PATH, folder)
                put(MediaStore.Downloads.IS_PENDING, 1)
            }
            val uri = app.contentResolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values) ?: return ""
            incoming[token] = Incoming(file, kind, uri, app.contentResolver.openOutputStream(uri))
            return token
        }

        @JavascriptInterface fun recvChunk(token: String, b64: String): Boolean {
            val f = incoming[token] ?: return false
            return runCatching {
                val bytes = Base64.decode(b64, Base64.DEFAULT)
                if (f.stream != null) f.stream.write(bytes) else f.text.write(bytes)
            }.isSuccess
        }

        @JavascriptInterface fun recvEnd(token: String, ok: Boolean) {
            val f = incoming.remove(token) ?: return
            runCatching { f.stream?.close() }
            val l = laptop
            if (f.uri == null) {
                if (ok && l != null) Inbox.deliverText(app, l, f.text.toString("UTF-8"))
                return
            }
            if (!ok) { app.contentResolver.delete(f.uri, null, null); return }
            app.contentResolver.update(f.uri, ContentValues().apply { put(MediaStore.Downloads.IS_PENDING, 0) }, null, null)
            if (l != null) Inbox.deliverFile(app, l, f.name, f.uri)
        }

        @JavascriptInterface fun status(text: String, f: Double) {
            main.post {
                when {
                    f == -2.0 -> { linked = true; noDirect = false; Drop.setLink(Link.RELAY, note = "via internet") }
                    f == -3.0 -> { linked = false; Drop.sending = "" }
                    f < 0 -> { Drop.sending = ""; Drop.status = "🌐 $text" }
                    f < 1 -> { Drop.sending = "🌐 $text"; Drop.fraction = f.toFloat() }
                    else -> Drop.sending = ""
                }
            }
        }
    }
}

/** Only there so Android does not end the process while an internet transfer is running. */
class NetService : Service() {
    private val main = Handler(Looper.getMainLooper())
    private val check = object : Runnable {
        override fun run() { if (NetLink.busy) main.postDelayed(this, 3000) else stopSelf() }
    }

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        getSystemService(NotificationManager::class.java)
            .createNotificationChannel(NotificationChannel("send", "Sending", NotificationManager.IMPORTANCE_LOW))
        val note = Notification.Builder(this, "send").setSmallIcon(R.drawable.ic_note).setContentTitle("QR Drop")
            .setContentText("Sending over the internet…").build()
        startForeground(3, note, ServiceInfo.FOREGROUND_SERVICE_TYPE_DATA_SYNC)
        main.removeCallbacks(check)
        main.postDelayed(check, 3000)
        return START_NOT_STICKY
    }
}
