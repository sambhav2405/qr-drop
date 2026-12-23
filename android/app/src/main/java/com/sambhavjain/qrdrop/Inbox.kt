package com.sambhavjain.qrdrop

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.net.Uri
import android.os.Handler
import android.os.Looper
import android.os.PowerManager
import java.net.Inet4Address
import java.net.NetworkInterface
import java.util.concurrent.atomic.AtomicInteger

/** Asks the laptop for new things while the app is on screen, or battery-smart when Background Receive is enabled. */
object Inbox {
    private val main = Handler(Looper.getMainLooper())
    private val noteSeq = AtomicInteger(100)
    private val gate = Object()
    @Volatile private var visible = false
    @Volatile private var bgActive = false
    private var thread: Thread? = null

    @Synchronized
    fun start(context: Context) {
        visible = true
        ensureThread(context)
        wake()
    }

    @Synchronized
    fun stop() {
        visible = false
        wake()
    }

    @Synchronized
    fun setBackground(context: Context, on: Boolean) {
        bgActive = on
        if (on) ensureThread(context)
        wake()
    }

    fun wake() {
        synchronized(gate) { gate.notifyAll() }
    }

    private fun ensureThread(context: Context) {
        if (thread?.isAlive == true) return
        val app = context.applicationContext
        thread = Thread { loop(app) }.also { it.start() }
    }

    private fun hasLocalNetwork(context: Context): Boolean {
        if (Net.isUsbPlugged(context)) return true
        val cm = context.getSystemService(ConnectivityManager::class.java)
        if (cm != null) {
            for (n in cm.allNetworks) {
                val cap = cm.getNetworkCapabilities(n) ?: continue
                if (cap.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) || cap.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET)) {
                    return true
                }
            }
        }
        // Fallback: covers phone acting as a Mobile Hotspot AP
        return runCatching {
            NetworkInterface.getNetworkInterfaces()?.asSequence()?.any { nic ->
                !nic.isLoopback && nic.isUp && nic.inetAddresses.asSequence().any { a ->
                    a is Inet4Address && !a.isLoopbackAddress && a.isSiteLocalAddress
                }
            } == true
        }.getOrDefault(true)
    }

    private fun loop(context: Context) {
        var host: String? = null
        var key: Laptop? = null
        var misses = 0
        while (visible || bgActive) {
            val inFg = visible
            if (!inFg && !BuildConfig.IS_PLAY) Updater.notifyIfAvailable(context, "qr-drop", "QRDrop.apk")
            val l = Drop.laptop
            val onLan = inFg || hasLocalNetwork(context)
            var relayUsed = false
            if (l != null && onLan) {
                try {
                    if (l != key) { host = null; key = l; misses = 0 }
                    if (host == null && Drop.link != Link.LIVE) main.post { if (Drop.laptop == l) Drop.setLink(Link.CHECKING) }
                    val h = host ?: Net.reach(l, context).also { host = it }
                    collect(context, l, h)
                    NetLink.stopIfIdle() // the laptop is close again: no need for the internet
                    if (inFg) {
                        val peers = Net.peers(l, h)
                        main.post { Drop.updatePeers(peers) }
                    }
                    misses = 0
                    val ms = Net.lastRttMs
                    main.post { if (Drop.laptop == l) Drop.setLink(Link.LIVE, h, ms) }
                } catch (e: SessionOver) {
                    val trusted = if (Drop.autoReconnectState.value) Drop.isTrusted(l.fingerprint) else null
                    var reconnected = false
                    if (trusted != null) {
                        val res = runCatching { Net.reconnect(trusted, Drop.deviceId(context), context = context) }
                        val refreshed = res.getOrNull()
                        if (refreshed != null) {
                            reconnected = true
                            host = refreshed.hosts.firstOrNull()
                            key = refreshed
                            misses = 0
                            main.post { Drop.connect(context, refreshed) }
                        } else if (res.exceptionOrNull() is TrustRevoked) {
                            main.post { Drop.removeTrusted(context, trusted.fingerprint) }
                        }
                    }
                    if (!reconnected) {
                        host = null
                        misses++
                        main.post { if (Drop.laptop == l) Drop.connect(context, null) }
                    } else main.post { Drop.setLink(Link.LIVE, host.orEmpty(), Net.lastRttMs) }
                } catch (e: Exception) {
                    host = null // laptop asleep or out of range
                    misses++
                    // wait there too, so the laptop can send over the internet after its owner said OK
                    if (inFg && misses >= 2) NetLink.start(context, l)
                    if (Drop.cloudRelayState.value && l.relay.isNotEmpty()) {
                        relayUsed = true
                        pollRelay(context, l)
                        main.post { if (Drop.laptop == l) Drop.setLink(Link.RELAY, note = "via internet") }
                    } else main.post { if (Drop.laptop == l) Drop.setLink(Link.OFFLINE, note = "laptop not reachable") }
                }
            } else {
                host = null
                if (!onLan) misses = (misses + 1).coerceAtMost(5)
                if (l != null && Drop.cloudRelayState.value && l.relay.isNotEmpty()) {
                    relayUsed = true
                    pollRelay(context, l)
                    main.post { if (Drop.laptop == l) Drop.setLink(Link.RELAY, note = "via internet") }
                } else if (l != null) main.post { if (Drop.laptop == l) Drop.setLink(Link.OFFLINE, note = "not on the same network") }
            }

            val delayMs = when {
                relayUsed -> {
                    val powerSave = context.getSystemService(PowerManager::class.java)?.isPowerSaveMode == true
                    when {
                        inFg -> 15_000L
                        powerSave -> 90_000L
                        else -> 45_000L
                    }
                }
                inFg -> if (host == null) 4000L else 1500L
                !onLan || l == null -> 120_000L // asleep until Wi-Fi or connect wakes us
                else -> {
                    val powerSave = context.getSystemService(PowerManager::class.java)?.isPowerSaveMode == true
                    val maxBackoff = if (powerSave) 120_000L else 60_000L
                    when {
                        host != null -> if (powerSave) 12_000L else 6_000L
                        else -> minOf(maxBackoff, 5_000L * (1L shl (misses - 1).coerceIn(0, 4)))
                    }
                }
            }
            synchronized(gate) {
                if (visible || bgActive) runCatching { gate.wait(delayMs) }
            }
        }
    }

    fun deliverText(context: Context, l: Laptop, text: String) {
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
            runCatching { DropWidget.updateAll(context) }
            if (inBg) notifyArrived(context, "Text from ${l.name}", text.take(120), null)
        }
    }

    fun deliverFile(context: Context, l: Laptop, name: String, uri: Uri?) {
        val inBg = !visible
        main.post {
            if (uri == null) Drop.status = "$name is no longer on the laptop"
            else {
                Drop.received.add(0, In(name, uri = uri))
                Drop.status = "✔ $name saved in Download/QRDrop"
                runCatching { DropWidget.updateAll(context) }
                if (inBg) notifyArrived(context, "Received from ${l.name}", "$name • Saved in Download/QRDrop", uri)
            }
        }
    }

    private fun pollRelay(context: Context, l: Laptop) {
        runCatching {
            Relay.poll(
                context,
                l,
                onText = { text -> deliverText(context, l, text) },
                onFile = { name, uri -> deliverFile(context, l, name, uri) }
            )
        }
    }

    private fun collect(context: Context, l: Laptop, host: String) {
        val list = Net.inbox(l, host, Drop.lastIn(context))
        for (i in 0 until list.length()) {
            val o = list.getJSONObject(i)
            val id = o.getLong("id")
            if (o.getString("kind") == "text") {
                deliverText(context, l, o.getString("text"))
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
                deliverFile(context, l, name, uri)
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
