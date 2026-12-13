package com.sambhavjain.qrdrop

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Handler
import android.os.Looper
import java.util.concurrent.atomic.AtomicInteger

/** Asks the laptop for new things while the app is on screen or Background Receive is turned on. */
object Inbox {
    private val main = Handler(Looper.getMainLooper())
    private val noteSeq = AtomicInteger(100)
    @Volatile private var visible = false
    @Volatile private var bgActive = false
    private var thread: Thread? = null

    @Synchronized
    fun start(context: Context) {
        visible = true
        ensureThread(context)
    }

    @Synchronized
    fun stop() {
        visible = false
    }

    @Synchronized
    fun setBackground(context: Context, on: Boolean) {
        bgActive = on
        if (on) ensureThread(context)
    }

    private fun ensureThread(context: Context) {
        if (thread?.isAlive == true) return
        val app = context.applicationContext
        thread = Thread { loop(app) }.also { it.start() }
    }

    private fun loop(context: Context) {
        var host: String? = null
        var key: Laptop? = null
        while (visible || bgActive) {
            val l = Drop.laptop
            try {
                if (l != null) {
                    if (l != key) { host = null; key = l }
                    val h = host ?: Net.reach(l).also { host = it }
                    collect(context, l, h)
                }
            } catch (e: SessionOver) {
                val trusted = if (l != null && Drop.autoReconnectState.value) Drop.isTrusted(l.fingerprint) else null
                var reconnected = false
                if (trusted != null) {
                    val res = runCatching { Net.reconnect(trusted, Drop.deviceId(context)) }
                    val refreshed = res.getOrNull()
                    if (refreshed != null) {
                        reconnected = true
                        host = refreshed.hosts.firstOrNull()
                        key = refreshed
                        main.post { Drop.connect(context, refreshed) }
                    } else if (res.exceptionOrNull() is TrustRevoked) {
                        main.post { Drop.removeTrusted(context, trusted.fingerprint) }
                    }
                }
                if (!reconnected) {
                    host = null
                    main.post { if (Drop.laptop == l) Drop.connect(context, null) }
                }
            } catch (e: Exception) {
                host = null // laptop asleep or out of range: try again quietly
            }
            Thread.sleep(if (host == null) 4000 else 1500)
        }
    }

    private fun collect(context: Context, l: Laptop, host: String) {
        val list = Net.inbox(l, host, Drop.lastIn(context))
        for (i in 0 until list.length()) {
            val o = list.getJSONObject(i)
            val id = o.getLong("id")
            if (o.getString("kind") == "text") {
                val text = o.getString("text")
                val inBg = !visible
                main.post {
                    runCatching {
                        context.getSystemService(ClipboardManager::class.java).setPrimaryClip(ClipData.newPlainText("QR Drop", text))
                    }
                    // do not send the laptop's own text back to it on the next scan
                    Drop.setLastAuto(context, text.hashCode())
                    Drop.remember(context, text)
                    Drop.received.add(0, In(text.take(80), text = text))
                    Drop.status = "✔ Text from laptop copied. Paste it anywhere"
                    if (inBg) notifyArrived(context, "Text from ${l.name}", text.take(120), null)
                }
            } else {
                val name = o.getString("name")
                val size = o.getLong("size")
                var last = 0L
                main.post { Drop.status = "⬇ Receiving $name" }
                val uri = Net.download(context, l, host, id, name, size) { done ->
                    val now = System.currentTimeMillis()
                    if (size > 0 && now - last > 300) {
                        last = now
                        val percent = (done * 100 / size).toInt()
                        main.post { Drop.status = "⬇ $name  $percent%" }
                    }
                }
                val inBg = !visible
                main.post {
                    if (uri == null) Drop.status = "$name is no longer on the laptop"
                    else {
                        Drop.received.add(0, In(name, uri = uri))
                        Drop.status = "✔ $name saved in Download/QRDrop"
                        if (inBg) notifyArrived(context, "Received from ${l.name}", "$name • Saved in Download/QRDrop", uri)
                    }
                }
            }
            Drop.setLastIn(context, id)
        }
    }

    private fun notifyArrived(context: Context, title: String, text: String, fileUri: Uri?) {
        val nm = context.getSystemService(NotificationManager::class.java) ?: return
        nm.createNotificationChannel(NotificationChannel("received", "Received files", NotificationManager.IMPORTANCE_DEFAULT))
        var targetIntent = Intent(context, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        if (fileUri != null) {
            val view = Intent(Intent.ACTION_VIEW)
                .setDataAndType(fileUri, context.contentResolver.getType(fileUri))
                .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_ACTIVITY_NEW_TASK)
            if (context.packageManager.resolveActivity(view, 0) != null) targetIntent = view
        }
        val pi = PendingIntent.getActivity(
            context, noteSeq.get(), targetIntent,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )
        val n = Notification.Builder(context, "received")
            .setSmallIcon(R.drawable.ic_note)
            .setContentTitle(title)
            .setContentText(text)
            .setAutoCancel(true)
            .setContentIntent(pi)
            .build()
        nm.notify(noteSeq.incrementAndGet(), n)
    }
}
