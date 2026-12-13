package com.sambhavjain.qrdrop

import android.content.Context
import android.net.Uri
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.widget.Toast
import androidx.activity.ComponentActivity
import androidx.activity.result.contract.ActivityResultContracts
import com.google.mlkit.vision.barcode.common.Barcode
import com.google.mlkit.vision.codescanner.GmsBarcodeScannerOptions
import com.google.mlkit.vision.codescanner.GmsBarcodeScanning

/**
 * Translucent home-screen widget dispatcher:
 * runs Scan / Clipboard Send / Pick Files / Reconnect directly without opening MainActivity.
 */
class WidgetActionActivity : ComponentActivity() {
    private val main = Handler(Looper.getMainLooper())
    private var action: String? = null
    private var clipHandled = false

    private val pickFiles = registerForActivityResult(ActivityResultContracts.OpenMultipleDocuments()) { uris: List<Uri> ->
        if (uris.isEmpty()) {
            finishDone()
            return@registerForActivityResult
        }
        val app = applicationContext
        val added = uris.mapNotNull { Drop.fileOut(app, it, 0L) }
        if (added.isEmpty()) {
            showToast(app, "Could not read selected file(s)")
            finishDone()
            return@registerForActivityResult
        }
        sendDirect(app, added, "${added.size} file(s)")
        finishDone()
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        Drop.load(this)
        Drop.loadAuto(this)
        action = intent.getStringExtra("widgetAction")
        when (action) {
            "files" -> pickFiles.launch(arrayOf("*/*"))
            "scan" -> launchScanner()
            "reconnect" -> {
                val app = applicationContext
                val t = Drop.trusted.firstOrNull()
                if (t == null) {
                    showToast(app, "No saved laptop — tap Scan first")
                } else {
                    reconnectOnly(app, t)
                }
                finishDone()
            }
            "clip" -> Unit // handled in onWindowFocusChanged once Android grants clipboard focus
            else -> finishDone()
        }
    }

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (!hasFocus || action != "clip" || clipHandled) return
        clipHandled = true
        window.decorView.post {
            val app = applicationContext
            val clip = Drop.readClipboard(this)
            if (clip == null) {
                showToast(app, "Clipboard is empty")
                finishDone()
                return@post
            }
            val (text, uri) = clip
            val key = (text ?: uri.toString()).hashCode()
            val out = if (text != null) Out(text.take(60), text = text) else Drop.fileOut(app, uri!!, 0L)
            if (out == null) {
                showToast(app, "Could not read clipboard item")
                finishDone()
                return@post
            }
            if (text != null) Drop.remember(app, text)
            Drop.setLastAuto(app, key)
            sendDirect(app, listOf(out), if (text != null) "clipboard" else "file")
            finishDone()
        }
    }

    private fun launchScanner() {
        val app = applicationContext
        val options = GmsBarcodeScannerOptions.Builder()
            .setBarcodeFormats(Barcode.FORMAT_QR_CODE)
            .enableAutoZoom()
            .build()
        GmsBarcodeScanning.getClient(this, options).startScan()
            .addOnSuccessListener { code ->
                val l = Laptop.parse(code.rawValue ?: "")
                if (l == null) {
                    showToast(app, "Not a QR Drop code")
                    finishDone()
                    return@addOnSuccessListener
                }
                Drop.connect(app, l)
                DropWidget.updateAll(app)
                Thread {
                    val reachable = runCatching { Net.reach(l, app) }.isSuccess
                    main.post {
                        showToast(app, if (reachable) "✔ Connected to ${l.name}" else "Saved ${l.name} — check Wi-Fi / USB")
                        DropWidget.updateAll(app)
                    }
                }.start()
                finishDone()
            }
            .addOnFailureListener { e ->
                showToast(app, "Scanner unavailable: ${e.message ?: "error"}")
                finishDone()
            }
            .addOnCanceledListener { finishDone() }
    }

    private fun reconnectOnly(app: Context, t: TrustedLaptop) {
        Thread {
            try {
                val refreshed = Net.reconnect(t, Drop.deviceId(app), allowSubnetScan = false, context = app)
                main.post {
                    Drop.connect(app, refreshed)
                    DropWidget.updateAll(app)
                    showToast(app, "✔ Connected to ${refreshed.name}")
                }
            } catch (_: TrustRevoked) {
                main.post {
                    Drop.removeTrusted(app, t.fingerprint)
                    DropWidget.updateAll(app)
                    showToast(app, "${t.name} revoked trust — scan QR again")
                }
            } catch (_: Exception) {
                main.post { showToast(app, "${t.name} offline — check Wi-Fi or USB") }
            }
        }.start()
    }

    private fun sendDirect(app: Context, items: List<Out>, label: String) {
        val active = Drop.laptop
        if (active != null) {
            Drop.send(app, items)
            DropWidget.updateAll(app)
            showToast(app, "✔ Sending $label to ${active.name}")
            return
        }
        val first = Drop.trusted.firstOrNull()
        if (first == null) {
            Drop.pending.addAll(items)
            showToast(app, "Tap Scan on widget to pair laptop")
            return
        }
        Thread {
            try {
                val refreshed = Net.reconnect(first, Drop.deviceId(app), allowSubnetScan = false, context = app)
                main.post {
                    Drop.connect(app, refreshed)
                    Drop.send(app, items)
                    DropWidget.updateAll(app)
                    showToast(app, "✔ Sending $label to ${refreshed.name}")
                }
            } catch (_: TrustRevoked) {
                main.post {
                    Drop.removeTrusted(app, first.fingerprint)
                    DropWidget.updateAll(app)
                    showToast(app, "${first.name} revoked trust — tap Scan")
                }
            } catch (_: Exception) {
                main.post {
                    Drop.pending.addAll(items)
                    showToast(app, "Laptop offline — queued for next connect")
                }
            }
        }.start()
    }

    private fun showToast(app: Context, msg: String) {
        main.post { Toast.makeText(app, msg, Toast.LENGTH_SHORT).show() }
    }

    private fun finishDone() {
        runCatching { finishAndRemoveTask() }.onFailure { finish() }
        overridePendingTransition(0, 0)
    }
}
