package com.sambhavjain.qrdrop

import android.Manifest
import android.content.ClipDescription
import android.content.ClipboardManager
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.text.format.Formatter
import androidx.activity.ComponentActivity
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.shadow
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.google.mlkit.vision.barcode.common.Barcode
import com.google.mlkit.vision.codescanner.GmsBarcodeScannerOptions
import com.google.mlkit.vision.codescanner.GmsBarcodeScanning

private val Back = Color(0xFFFFEEDE)
private val Card = Color(0xFFFFF8F1)
private val Ink = Color(0xFF4A2A22)
private val Mute = Color(0xFF8A6A5E)
private val Coral = Color(0xFFF2674A)
private val Teal = Color(0xFF22B59A)
private val Peach = Color(0xFFFFDACE)
private val Mint = Color(0xFFCDF3E9)
private val Sun = Color(0xFFFFE3A3)

private val TIMERS = listOf("Never" to 0L, "10 min" to 600L, "1 hour" to 3600L, "1 day" to 86400L, "7 days" to 604800L)

class MainActivity : ComponentActivity() {
    private var ttl by mutableLongStateOf(0L)
    private var confirm by mutableStateOf<Laptop?>(null)
    private var clipWanted = false
    @Volatile private var autoReconnecting = false
    private val clipListener = ClipboardManager.OnPrimaryClipChangedListener {
        if (hasWindowFocus() && Drop.autoClipState.value && Drop.laptop != null) {
            readClip()?.let { (text, _) -> if (text != null) Drop.remember(this, text) }
            autoSend()
        }
    }

    override fun onCreate(state: Bundle?) {
        super.onCreate(state)
        Updater.check(this, "qr-drop", "QRDrop.apk")
        enableEdgeToEdge()
        Drop.load(this)
        Drop.loadAuto(this)
        if (state == null) take(intent)
        setContent {
            MaterialTheme(colorScheme = lightColorScheme(primary = Coral, secondary = Teal, background = Back, surface = Card, onSurface = Ink, onBackground = Ink, surfaceContainerHigh = Card)) {
                Surface(color = Back, contentColor = Ink) { Screen() }
            }
        }
    }

    override fun onStart() {
        super.onStart()
        Inbox.start(this)
        SyncService.sync(this)
        runCatching { getSystemService(ClipboardManager::class.java).addPrimaryClipChangedListener(clipListener) }
        if (Drop.laptop == null && Drop.autoReconnectState.value && Drop.trusted.isNotEmpty() && !autoReconnecting) {
            autoReconnecting = true
            val first = Drop.trusted.first()
            Thread {
                try {
                    val refreshed = Net.reconnect(first, Drop.deviceId(this))
                    runOnUiThread {
                        if (Drop.laptop == null) {
                            Drop.connect(this, refreshed)
                            Drop.status = "✔ Reconnected to ${refreshed.name}"
                        }
                    }
                } catch (_: TrustRevoked) {
                    runOnUiThread { Drop.removeTrusted(this, first.fingerprint) }
                } catch (_: Exception) {
                } finally {
                    autoReconnecting = false
                }
            }.start()
        }
    }

    override fun onStop() {
        runCatching { getSystemService(ClipboardManager::class.java).removePrimaryClipChangedListener(clipListener) }
        Inbox.stop()
        super.onStop()
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        take(intent)
    }

    // Android lets an app read the clipboard only while its window has focus.
    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (!hasFocus) return
        window.decorView.post {
            readClip()?.let { (text, _) -> if (text != null) Drop.remember(this, text) }
            if (clipWanted || (Drop.autoClipState.value && Drop.laptop != null)) {
                clipWanted = false
                autoSend()
            }
        }
    }

    /** The current clipboard as (text) or (file uri). Passwords marked sensitive are ignored. */
    private fun readClip(): Pair<String?, Uri?>? {
        val cm = getSystemService(ClipboardManager::class.java)
        val clip = runCatching { cm.primaryClip }.getOrNull() ?: return null
        if (Build.VERSION.SDK_INT >= 33 && clip.description.extras?.getBoolean(ClipDescription.EXTRA_IS_SENSITIVE) == true) return null
        if (clip.itemCount == 0) return null
        val item = clip.getItemAt(0)
        item.uri?.takeIf { it.scheme == "content" }?.let { return null to it }
        val text = item.text?.toString()
        return if (text.isNullOrBlank()) null else text to null
    }

    private fun autoSend() {
        val waiting = Drop.pending.map { it.copy(ttl = ttl) }
        Drop.pending.clear()
        val items = waiting.toMutableList()
        if (Drop.autoClipState.value) readClip()?.let { (text, uri) ->
            val key = (text ?: uri.toString()).hashCode()
            if (key != Drop.lastAuto(this)) {
                val out = if (text != null) Out(text.take(60), text = text) else Drop.fileOut(this, uri!!, ttl)
                if (out != null && items.none { it.text == out.text && it.uri == out.uri }) {
                    items.add(0, out)
                    Drop.setLastAuto(this, key)
                }
            }
        }
        Drop.send(this, items)
    }

    private fun take(intent: Intent) {
        if (intent.flags and Intent.FLAG_ACTIVITY_LAUNCHED_FROM_HISTORY != 0) return
        when (intent.action) {
            // a link from outside the app is not trusted until the person says yes
            Intent.ACTION_VIEW -> confirm = Laptop.parse(intent.dataString ?: "")
            Intent.ACTION_SEND, Intent.ACTION_SEND_MULTIPLE -> {
                @Suppress("DEPRECATION")
                val uris: List<Uri> = if (intent.action == Intent.ACTION_SEND)
                    listOfNotNull(intent.getParcelableExtra(Intent.EXTRA_STREAM))
                else intent.getParcelableArrayListExtra<Uri>(Intent.EXTRA_STREAM).orEmpty()
                val files = uris.mapNotNull { Drop.fileOut(this, it) }
                Drop.pending.addAll(files)
                if (files.isEmpty()) intent.getCharSequenceExtra(Intent.EXTRA_TEXT)?.toString()?.let { addText(linkIn(it)) }
            }
            Intent.ACTION_PROCESS_TEXT -> intent.getCharSequenceExtra(Intent.EXTRA_PROCESS_TEXT)?.toString()?.let { addText(it) }
        }
    }

    /** Apps often share "title + link": send just the link so the laptop can open it. */
    private fun linkIn(text: String): String {
        val links = Regex("https?://\\S+").findAll(text).toList()
        return if (links.size == 1 && text.trim().endsWith(links[0].value)) links[0].value else text
    }

    private fun addText(text: String) {
        if (text.isBlank()) return
        Drop.remember(this, text)
        Drop.pending.add(Out(text.take(80), text = text))
    }

    private fun connected(l: Laptop) {
        Drop.connect(this, l)
        Drop.status = "Connecting…"
        Thread {
            val result = runCatching { Net.reach(l) }
            runOnUiThread {
                if (result.isSuccess) {
                    Drop.status = "✔ Connected to ${l.name}"
                    clipWanted = true
                    if (hasWindowFocus()) { clipWanted = false; autoSend() }
                } else {
                    Drop.status = "Could not reach the laptop. Use the same Wi-Fi or hotspot, and allow QR Drop in Windows Firewall."
                }
            }
        }.start()
    }

    private fun trustLaptop(l: Laptop) {
        Drop.status = "Check ${l.name} screen & tap Yes…"
        Thread {
            try {
                val host = Net.reach(l)
                val key = Net.newPairKey()
                Net.pair(l, host, Drop.deviceId(this), Drop.deviceName(), key)
                runOnUiThread {
                    Drop.saveTrusted(this, l, key)
                    Drop.status = "✔ ${l.name} saved as trusted (quick reconnect ready)"
                }
            } catch (_: TrustRevoked) {
                runOnUiThread { Drop.status = "${l.name} declined quick reconnect" }
            } catch (_: SessionOver) {
                runOnUiThread {
                    Drop.connect(this, null)
                    Drop.status = "Code expired. Scan QR again"
                }
            } catch (e: Exception) {
                runOnUiThread { Drop.status = "Could not trust laptop: ${e.message ?: e.javaClass.simpleName}" }
            }
        }.start()
    }

    private fun reconnectTrusted(t: TrustedLaptop, scanSubnet: Boolean = false) {
        Drop.status = if (scanSubnet) "Searching Wi-Fi for ${t.name}…" else "Reconnecting to ${t.name}…"
        Thread {
            try {
                val refreshed = Net.reconnect(t, Drop.deviceId(this), allowSubnetScan = scanSubnet, context = this)
                runOnUiThread {
                    Drop.connect(this, refreshed)
                    Drop.status = "✔ Reconnected to ${refreshed.name}"
                    clipWanted = true
                    if (hasWindowFocus()) { clipWanted = false; autoSend() }
                }
            } catch (_: TrustRevoked) {
                runOnUiThread {
                    Drop.removeTrusted(this, t.fingerprint)
                    Drop.status = "${t.name} removed trust — scan QR again"
                }
            } catch (e: Exception) {
                runOnUiThread {
                    Drop.status = if (scanSubnet) "Not found on this Wi-Fi. Open QR Drop on ${t.name}." else "Saved address offline — try “Find on Wi-Fi”"
                }
            }
        }.start()
    }

    private fun scan() {
        val options = GmsBarcodeScannerOptions.Builder().setBarcodeFormats(Barcode.FORMAT_QR_CODE).enableAutoZoom().build()
        GmsBarcodeScanning.getClient(this, options).startScan()
            .addOnSuccessListener { code ->
                val l = Laptop.parse(code.rawValue ?: "")
                if (l == null) Drop.status = "This is not a QR Drop code" else connected(l)
            }
            .addOnFailureListener { Drop.status = "Scanner did not open (it downloads once from the internet): ${it.message}" }
    }

    @Composable
    private fun Clay(color: Color = Card, onClick: (() -> Unit)? = null, content: @Composable ColumnScope.() -> Unit) {
        val shape = RoundedCornerShape(24.dp)
        Column(
            Modifier.fillMaxWidth().shadow(6.dp, shape, ambientColor = Color(0xFFB25C42), spotColor = Color(0xFFB25C42))
                .background(color, shape).then(if (onClick != null) Modifier.clickable(onClick = onClick) else Modifier).padding(16.dp),
            content = content,
        )
    }

    @Composable
    private fun Pill(text: String, color: Color, ink: Color = Ink, modifier: Modifier = Modifier, onClick: () -> Unit) {
        Button(onClick, modifier, shape = RoundedCornerShape(50), colors = ButtonDefaults.buttonColors(color, ink), contentPadding = PaddingValues(horizontal = 16.dp, vertical = 8.dp)) {
            Text(text, fontWeight = FontWeight.Bold)
        }
    }

    @OptIn(ExperimentalLayoutApi::class)
    @Composable
    private fun Screen() {
        val context = LocalContext.current
        val askNotes = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) {}
        LaunchedEffect(Unit) { if (Build.VERSION.SDK_INT >= 33) askNotes.launch(Manifest.permission.POST_NOTIFICATIONS) }
        val askPhotos = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { granted ->
            if (granted) {
                SyncService.initPhotoWatermark(context)
                Drop.setPhotoSync(context, true)
                SyncService.sync(context)
                Drop.status = "✔ Auto photo/screenshot sync enabled"
            } else {
                Drop.status = "Photos permission needed for auto-sync"
            }
        }
        val pick = rememberLauncherForActivityResult(ActivityResultContracts.OpenMultipleDocuments()) { uris ->
            Drop.pending.addAll(uris.mapNotNull { Drop.fileOut(context, it) })
        }
        val pickFolder = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocumentTree()) { tree ->
            if (tree != null) {
                Drop.status = "Reading folder…"
                Thread {
                    val items = Drop.folderOut(context, tree, ttl)
                    runOnUiThread {
                        if (items.isEmpty()) Drop.status = "That folder is empty"
                        else if (Drop.laptop != null) Drop.send(context, items)
                        else { Drop.pending.addAll(items); Drop.status = "Added ${items.size} files from folder" }
                    }
                }.start()
            }
        }
        val laptop = Drop.laptop

        LazyColumn(
            Modifier.fillMaxSize().safeDrawingPadding(), verticalArrangement = Arrangement.spacedBy(14.dp),
            contentPadding = PaddingValues(18.dp),
        ) {
            item {
                Text("QR Drop", fontSize = 34.sp, fontWeight = FontWeight.Black, color = Coral)
                Text("Phone and laptop, both ways, no Bluetooth", color = Mute)
            }
            item {
                Clay(Coral, onClick = { scan() }) {
                    Text("▣  Scan QR", fontSize = 24.sp, fontWeight = FontWeight.Black, color = Color.White)
                    Text(
                        if (laptop == null) "Press Ctrl+Alt+Q on the laptop" else "Connected: ${laptop.name} · tap to scan again",
                        color = Color.White,
                    )
                }
                val photo = androidx.activity.compose.rememberLauncherForActivityResult(
                    androidx.activity.result.contract.ActivityResultContracts.GetContent()
                ) { uri ->
                    if (uri != null) {
                        val found = readQrPicture(this@MainActivity, uri)?.let { Laptop.parse(it) }
                        if (found != null) confirm = found else Drop.status = "No QR Drop code found in that picture"
                    }
                }
                Spacer(Modifier.height(10.dp))
                Clay(Mint, onClick = { photo.launch("image/*") }) { Text("Scan from a photo", fontWeight = FontWeight.Black) }
            }
            if (laptop != null) item {
                val trustedEntry = Drop.isTrusted(laptop.fingerprint)
                Clay {
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        Column(Modifier.weight(1f)) {
                            Text(if (trustedEntry != null) "🔐 Trusted: ${laptop.name}" else "Connected to ${laptop.name}", fontWeight = FontWeight.Bold)
                            Text(
                                if (trustedEntry != null) "Quick reconnect enabled on this Wi-Fi" else "Save this laptop for safe quick reconnect after timeout",
                                color = Mute, fontSize = 12.sp
                            )
                        }
                        if (trustedEntry == null) {
                            Pill("Trust", Teal, Color.White) { trustLaptop(laptop) }
                        } else {
                            TextButton({ Drop.removeTrusted(context, laptop.fingerprint) }) { Text("Forget", color = Mute) }
                        }
                        TextButton({ Drop.connect(context, null); Drop.status = "Disconnected" }) { Text("✕", color = Coral, fontWeight = FontWeight.Black) }
                    }
                }
            }
            if (laptop == null && Drop.trusted.isNotEmpty()) item {
                Clay(Sun) {
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        Text("🔐 Trusted laptops", Modifier.weight(1f), fontWeight = FontWeight.Black, fontSize = 17.sp)
                        Row(verticalAlignment = Alignment.CenterVertically) {
                            Text("Auto ", fontSize = 12.sp, color = Mute)
                            Switch(Drop.autoReconnectState.value, { Drop.setAutoReconnect(context, it) })
                        }
                    }
                    Drop.trusted.toList().forEach { t ->
                        Spacer(Modifier.height(8.dp))
                        Column(Modifier.fillMaxWidth().background(Card, RoundedCornerShape(14.dp)).padding(12.dp)) {
                            Row(verticalAlignment = Alignment.CenterVertically) {
                                Column(Modifier.weight(1f)) {
                                    Text(t.name, fontWeight = FontWeight.Bold)
                                    Text(t.hosts.firstOrNull().orEmpty(), color = Mute, fontSize = 12.sp)
                                }
                                TextButton({ Drop.removeTrusted(context, t.fingerprint) }) { Text("✕", color = Ink) }
                            }
                            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                Pill("⚡ Reconnect", Teal, Color.White) { reconnectTrusted(t, scanSubnet = false) }
                                Pill("🔍 Find on Wi-Fi", Peach, Ink) { reconnectTrusted(t, scanSubnet = true) }
                            }
                        }
                    }
                }
            }
            if (Drop.status.isNotEmpty()) item { Clay(Mint) { Text(Drop.status, fontWeight = FontWeight.Bold) } }
            if (Drop.sending.isNotEmpty()) item {
                Clay {
                    Text("⬆ ${Drop.sending}", fontWeight = FontWeight.Bold, maxLines = 1, overflow = TextOverflow.Ellipsis)
                    Spacer(Modifier.height(8.dp))
                    if (Drop.fraction >= 0) LinearProgressIndicator({ Drop.fraction }, Modifier.fillMaxWidth())
                    else LinearProgressIndicator(Modifier.fillMaxWidth())
                }
            }
            if (Drop.received.isNotEmpty()) item {
                Clay(Peach) {
                    Text("💻 From laptop", fontWeight = FontWeight.Black, fontSize = 18.sp)
                    Drop.received.take(8).forEach { got ->
                        Row(verticalAlignment = Alignment.CenterVertically) {
                            Text(got.name, Modifier.weight(1f), maxLines = 1, overflow = TextOverflow.Ellipsis)
                            if (got.text != null) TextButton({
                                getSystemService(ClipboardManager::class.java).setPrimaryClip(android.content.ClipData.newPlainText("QR Drop", got.text))
                            }) { Text("Copy", color = Ink, fontWeight = FontWeight.Bold) }
                            else TextButton({
                                val view = Intent(Intent.ACTION_VIEW).setDataAndType(got.uri, contentResolver.getType(got.uri!!))
                                    .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
                                runCatching { startActivity(view) }.onFailure { Drop.status = "No app can open this file" }
                            }) { Text("Open", color = Ink, fontWeight = FontWeight.Bold) }
                        }
                    }
                }
            }
            item {
                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    Pill("📄 Files", Teal, Color.White, Modifier.weight(1f)) { pick.launch(arrayOf("*/*")) }
                    Pill("📁 Folder", Peach, Ink, Modifier.weight(1f)) { pickFolder.launch(null) }
                    Pill("📋 Copied", Sun, Ink, Modifier.weight(1f)) {
                        val clip = readClip()
                        val out = clip?.let { (text, uri) -> if (text != null) Out(text.take(80), text = text) else Drop.fileOut(context, uri!!, ttl) }
                        when {
                            out == null -> Drop.status = "Clipboard is empty"
                            laptop == null -> { Drop.pending.add(out); scan() }
                            else -> Drop.send(context, listOf(out))
                        }
                    }
                }
            }
            item {
                Clay {
                    Text("⏳ Delete from laptop after", fontWeight = FontWeight.Bold)
                    FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        for ((name, secs) in TIMERS) Pill(name, if (ttl == secs) Coral else Peach, if (ttl == secs) Color.White else Ink) { ttl = secs }
                    }
                }
            }
            item {
                Clay(if (Drop.copyPathState.value) Mint else Card) {
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        Column(Modifier.weight(1f)) {
                            Text("📍 Copy file location on laptop", fontWeight = FontWeight.Bold)
                            Text("After sending, Ctrl+V pastes where the file was saved", color = Mute, fontSize = 13.sp)
                        }
                        Switch(Drop.copyPathState.value, { Drop.setCopyPath(context, it) })
                    }
                }
            }
            if (Drop.pending.isNotEmpty()) {
                item {
                    Clay(Sun) {
                        Text("Ready to send (${Drop.pending.size})", fontWeight = FontWeight.Black, fontSize = 18.sp)
                        Drop.pending.toList().forEach { out ->
                            Row(verticalAlignment = Alignment.CenterVertically) {
                                Column(Modifier.weight(1f)) {
                                    Text(out.label, maxLines = 1, overflow = TextOverflow.Ellipsis)
                                    if (out.size >= 0) Text(Formatter.formatShortFileSize(context, out.size), color = Mute, fontSize = 12.sp)
                                }
                                TextButton({ Drop.pending.remove(out) }) { Text("✕", color = Ink) }
                            }
                        }
                        Pill("➤ Send to laptop", Coral, Color.White, Modifier.fillMaxWidth()) {
                            if (Drop.laptop == null) scan() else {
                                val items = Drop.pending.map { it.copy(ttl = ttl) }
                                Drop.pending.clear()
                                Drop.send(context, items)
                            }
                        }
                    }
                }
            }
            item {
                Clay {
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        Column(Modifier.weight(1f)) {
                            Text("Auto-sync clipboard", fontWeight = FontWeight.Bold)
                            Text("Copies sync automatically when connected", color = Mute, fontSize = 13.sp)
                        }
                        Switch(Drop.autoClipState.value, { Drop.setAuto(context, it) })
                    }
                }
            }
            item {
                Clay(if (Drop.bgReceiveState.value) Mint else Card) {
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        Column(Modifier.weight(1f)) {
                            Text("Background receive (Notification)", fontWeight = FontWeight.Bold)
                            Text("Save files in Download/QRDrop & notify even when app is closed", color = Mute, fontSize = 13.sp)
                        }
                        Switch(Drop.bgReceiveState.value, {
                            Drop.setBgReceive(context, it)
                            SyncService.sync(context)
                        })
                    }
                }
            }
            item {
                Clay(if (Drop.photoSyncState.value) Mint else Card) {
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        Column(Modifier.weight(1f)) {
                            Text("Auto screenshot / photo sync", fontWeight = FontWeight.Bold)
                            Text("Send new screenshots & photos automatically to laptop Received", color = Mute, fontSize = 13.sp)
                        }
                        Switch(Drop.photoSyncState.value, { on ->
                            if (on) {
                                if (SyncService.hasPhotoPermission(context)) {
                                    SyncService.initPhotoWatermark(context)
                                    Drop.setPhotoSync(context, true)
                                    SyncService.sync(context)
                                } else {
                                    val perm = if (Build.VERSION.SDK_INT >= 33) Manifest.permission.READ_MEDIA_IMAGES else Manifest.permission.READ_EXTERNAL_STORAGE
                                    askPhotos.launch(perm)
                                }
                            } else {
                                Drop.setPhotoSync(context, false)
                                SyncService.sync(context)
                            }
                        })
                    }
                    if (Drop.photoSyncState.value) {
                        Spacer(Modifier.height(8.dp))
                        FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                            listOf("both" to "Both", "screenshots" to "Screenshots only", "camera" to "Camera photos").forEach { (key, label) ->
                                val active = Drop.photoModeState.value == key
                                Pill(label, if (active) Coral else Peach, if (active) Color.White else Ink) {
                                    Drop.setPhotoMode(context, key)
                                }
                            }
                        }
                    }
                }
            }
            item {
                Text("Copy history", fontWeight = FontWeight.Black, fontSize = 20.sp)
                Text("Android does not share old clipboard items. This list has what was copied while QR Drop was open, or what you sent to it (select text → QR Drop).", color = Mute, fontSize = 12.sp)
                Spacer(Modifier.height(8.dp))
                Pill("Check for update (v1.6)", Card, Mute) { Updater.check(this@MainActivity, "qr-drop", "QRDrop.apk", byHand = true) }
            }
            itemsIndexed(Drop.history.toList()) { _, text ->
                Clay {
                    Text(text, maxLines = 3, overflow = TextOverflow.Ellipsis)
                    Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        Pill("Send", Teal, Color.White) {
                            val out = Out(text.take(80), text = text)
                            if (laptop == null) { Drop.pending.add(out); scan() } else Drop.send(context, listOf(out))
                        }
                        Pill("Remove", Peach) { Drop.history.remove(text); Drop.saveHistory(context) }
                    }
                }
            }
        }

        confirm?.let { l ->
            AlertDialog(
                onDismissRequest = { confirm = null },
                title = { Text("Connect to this laptop?") },
                text = { Text("${l.name}\n${l.hosts.joinToString()}\n\nSay yes only if you scanned this QR yourself.") },
                confirmButton = { TextButton({ confirm = null; connected(l) }) { Text("Connect") } },
                dismissButton = { TextButton({ confirm = null }) { Text("Cancel") } },
            )
        }
    }
}
