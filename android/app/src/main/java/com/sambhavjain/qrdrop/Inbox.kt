package com.sambhavjain.qrdrop

import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.os.Handler
import android.os.Looper

/** Asks the laptop for new things while the app is on screen. */
object Inbox {
    private val main = Handler(Looper.getMainLooper())
    @Volatile private var visible = false
    private var thread: Thread? = null

    @Synchronized
    fun start(context: Context) {
        visible = true
        if (thread?.isAlive == true) return
        val app = context.applicationContext
        thread = Thread { loop(app) }.also { it.start() }
    }

    fun stop() {
        visible = false
    }

    private fun loop(context: Context) {
        var host: String? = null
        var key: Laptop? = null
        while (visible) {
            val l = Drop.laptop
            try {
                if (l != null) {
                    if (l != key) { host = null; key = l }
                    val h = host ?: Net.reach(l).also { host = it }
                    collect(context, l, h)
                }
            } catch (e: SessionOver) {
                main.post { if (Drop.laptop == l) Drop.connect(context, null) }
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
                main.post {
                    context.getSystemService(ClipboardManager::class.java).setPrimaryClip(ClipData.newPlainText("QR Drop", text))
                    // do not send the laptop's own text back to it on the next scan
                    Drop.setLastAuto(context, text.hashCode())
                    Drop.remember(context, text)
                    Drop.received.add(0, In(text.take(80), text = text))
                    Drop.status = "✔ Text from laptop copied. Paste it anywhere"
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
                main.post {
                    if (uri == null) Drop.status = "$name is no longer on the laptop"
                    else {
                        Drop.received.add(0, In(name, uri = uri))
                        Drop.status = "✔ $name saved in Download/QRDrop"
                    }
                }
            }
            Drop.setLastIn(context, id)
        }
    }
}
