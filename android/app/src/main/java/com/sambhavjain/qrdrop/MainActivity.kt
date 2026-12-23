package com.sambhavjain.qrdrop

import android.Manifest
import android.content.ClipData
import android.content.ClipDescription
import android.content.ClipboardManager
import android.content.Intent
import android.widget.Toast
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.text.format.Formatter
import androidx.activity.ComponentActivity
import androidx.activity.compose.BackHandler
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.PickVisualMediaRequest
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.Crossfade
import androidx.compose.animation.animateContentSize
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.shadow
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalHapticFeedback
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
    private var batchPrompt by mutableStateOf<Pair<List<Out>, Boolean>?>(null)
    private var widgetAction by mutableStateOf<String?>(null)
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
        if (!BuildConfig.IS_PLAY) Updater.check(this, "qr-drop", "QRDrop.apk")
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
    private fun readClip(): Pair<String?, Uri?>? = Drop.readClipboard(this)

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
        intent.getStringExtra("widgetAction")?.let { act ->
            when (act) {
                "scan" -> scan()
                "clip" -> clipWanted = true
                "reconnect" -> Drop.trusted.firstOrNull()?.let { reconnectTrusted(it, scanSubnet = false) }
                "files" -> widgetAction = "files"
            }
        }
        when (intent.action) {
            // a link from outside the app is not trusted until the person says yes
            Intent.ACTION_VIEW -> confirm = Laptop.parse(intent.dataString ?: "")
            Intent.ACTION_SEND, Intent.ACTION_SEND_MULTIPLE -> {
                @Suppress("DEPRECATION")
                val uris: List<Uri> = if (intent.action == Intent.ACTION_SEND)
                    listOfNotNull(intent.getParcelableExtra(Intent.EXTRA_STREAM))
                else intent.getParcelableArrayListExtra<Uri>(Intent.EXTRA_STREAM).orEmpty()
                val files = uris.mapNotNull { Drop.fileOut(this, it) }
                if (files.size >= 2) batchPrompt = files to false
                else Drop.pending.addAll(files)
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

    /**
     * When the laptop cannot be reached any other way, hand the waiting items to Android's own sharing,
     * which carries them over Bluetooth, Nearby / Quick Share, NFC tap, e-mail or any chat app.
     */
    private fun shareVia(items: List<Out>) {
        if (items.isEmpty()) { Toast.makeText(this, "Nothing waiting to send", Toast.LENGTH_SHORT).show(); return }
        val uris = ArrayList(items.mapNotNull { it.uri }.filter { it.scheme == "content" })
        val text = items.mapNotNull { it.text }.joinToString("\n")
        val i = when {
            uris.size > 1 -> Intent(Intent.ACTION_SEND_MULTIPLE).setType("*/*").putParcelableArrayListExtra(Intent.EXTRA_STREAM, uris)
            uris.size == 1 -> Intent(Intent.ACTION_SEND).setType(contentResolver.getType(uris[0]) ?: "*/*").putExtra(Intent.EXTRA_STREAM, uris[0])
            else -> Intent(Intent.ACTION_SEND).setType("text/plain")
        }
        if (text.isNotEmpty()) i.putExtra(Intent.EXTRA_TEXT, text)
        if (uris.isNotEmpty()) {
            val clip = ClipData.newRawUri("files", uris[0])
            uris.drop(1).forEach { clip.addItem(ClipData.Item(it)) }
            i.clipData = clip
            i.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
        }
        runCatching { startActivity(Intent.createChooser(i, "Send via Bluetooth, Nearby, apps…")) }
            .onFailure { Toast.makeText(this, "No app can send these", Toast.LENGTH_LONG).show() }
    }

    /** Re-checks the real connection right now, so the screen never shows a stale "Connected". */
    private fun checkNow() {
        val l = Drop.laptop ?: return
        Drop.setLink(Link.CHECKING)
        Thread {
            val r = runCatching { Net.reach(l, this) }
            runOnUiThread {
                val h = r.getOrNull()
                if (h != null) Drop.setLink(Link.LIVE, h, Net.lastRttMs)
                else Drop.setLink(Link.OFFLINE, note = r.exceptionOrNull()?.message?.take(60) ?: "laptop not reachable")
            }
            Inbox.wake()
        }.start()
    }

    /** asks once for Bluetooth, so the laptop can also be reached over Bluetooth when there is no Wi-Fi */
    private fun askBluetoothOnce() {
        if (Build.VERSION.SDK_INT < 31 || BtProxy.hasPermission(this)) return
        val p = getSharedPreferences("drop", MODE_PRIVATE)
        if (p.getBoolean("btAsked", false)) return
        p.edit().putBoolean("btAsked", true).apply()
        runCatching { requestPermissions(arrayOf(android.Manifest.permission.BLUETOOTH_CONNECT), 77) }
    }

    private fun connected(l: Laptop) {
        Drop.connect(this, l)
        askBluetoothOnce()
        Drop.status = "Connecting…"
        Thread {
            val result = runCatching { Net.reach(l) }
            runOnUiThread {
                if (result.isSuccess) {
                    Drop.setLink(Link.LIVE, result.getOrNull().orEmpty(), Net.lastRttMs)
                    Drop.status = "✔ Connected to ${l.name}"
                    clipWanted = true
                    if (hasWindowFocus()) { clipWanted = false; autoSend() }
                } else {
                    Drop.setLink(Link.OFFLINE, note = "laptop not reachable")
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
    private fun Clay(
        color: Color = Card,
        modifier: Modifier = Modifier,
        onClick: (() -> Unit)? = null,
        padding: PaddingValues = PaddingValues(16.dp),
        content: @Composable ColumnScope.() -> Unit
    ) {
        val haptics = LocalHapticFeedback.current
        val shape = RoundedCornerShape(22.dp)
        Column(
            modifier.fillMaxWidth()
                .shadow(5.dp, shape, ambientColor = Color(0xFFB25C42), spotColor = Color(0xFFB25C42))
                .clip(shape)
                .background(color, shape)
                .then(if (onClick != null) Modifier.clickable { haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove); onClick() } else Modifier)
                .padding(padding),
            content = content,
        )
    }

    @Composable
    private fun Pill(text: String, color: Color, ink: Color = Ink, modifier: Modifier = Modifier, onClick: () -> Unit) {
        val haptics = LocalHapticFeedback.current
        Button(
            { haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove); onClick() },
            modifier, shape = RoundedCornerShape(50),
            colors = ButtonDefaults.buttonColors(color, ink),
            contentPadding = PaddingValues(horizontal = 15.dp, vertical = 8.dp),
        ) {
            Text(text, fontWeight = FontWeight.Bold, maxLines = 1, overflow = TextOverflow.Ellipsis)
        }
    }

    @Composable
    private fun ActionTile(emoji: String, title: String, sub: String, color: Color, ink: Color = Ink, modifier: Modifier = Modifier, onClick: () -> Unit) {
        Clay(color, modifier.heightIn(min = 96.dp), onClick = onClick, padding = PaddingValues(14.dp)) {
            Text(emoji, fontSize = 22.sp)
            Spacer(Modifier.height(6.dp))
            Text(title, fontWeight = FontWeight.Black, fontSize = 15.sp, color = ink, maxLines = 1)
            Text(sub, fontSize = 11.sp, color = ink.copy(alpha = 0.75f), maxLines = 1, overflow = TextOverflow.Ellipsis)
        }
    }

    @Composable
    private fun ToggleCard(title: String, sub: String, checked: Boolean, activeTint: Color = Mint, onChecked: (Boolean) -> Unit, extra: (@Composable ColumnScope.() -> Unit)? = null) {
        val haptics = LocalHapticFeedback.current
        Clay(if (checked) activeTint else Card, Modifier.animateContentSize()) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                Column(Modifier.weight(1f).padding(end = 8.dp)) {
                    Text(title, fontWeight = FontWeight.Bold, fontSize = 15.sp)
                    Text(sub, color = Mute, fontSize = 12.sp)
                }
                Switch(checked, {
                    haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                    onChecked(it)
                })
            }
            if (extra != null) extra()
        }
    }

    @OptIn(ExperimentalLayoutApi::class)
    @Composable
    private fun Screen() {
        val context = LocalContext.current
        val haptics = LocalHapticFeedback.current
        var tab by rememberSaveable { mutableIntStateOf(0) }
        var showComposer by rememberSaveable { mutableStateOf(false) }
        var draft by rememberSaveable { mutableStateOf("") }
        var showConnectionDialog by remember { mutableStateOf(false) }

        var alwaysNet by remember { mutableStateOf(false) }
        if (NetLink.ask.value && Drop.pending.isNotEmpty() && Drop.laptop != null) {
            AlertDialog(
                onDismissRequest = { NetLink.ask.value = false },
                title = { Text("🌐 Send over the internet?") },
                text = { Column { Text("Your laptop is not connected by the same Wi-Fi or hotspot, a cable or Bluetooth. QR Drop can send ${Drop.pending.size} item(s) over the internet instead, encrypted, straight to the laptop.\n\nThis uses your internet speed and data. Keep QR Drop running on both devices.")
                    Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.clickable { alwaysNet = !alwaysNet }) {
                        Checkbox(checked = alwaysNet, onCheckedChange = { alwaysNet = it })
                        Text("Don't ask again in this session")
                    } } },
                confirmButton = {
                    TextButton(onClick = {
                        NetLink.ask.value = false
                        if (alwaysNet) NetLink.always = Drop.laptop?.fingerprint ?: ""
                        val items = Drop.pending.toList()
                        Drop.pending.clear()
                        Drop.laptop?.let { NetLink.send(context, it, items) }
                    }) { Text("OK, send") }
                },
                dismissButton = { TextButton(onClick = { NetLink.ask.value = false }) { Text("Not now") } }
            )
        }

        BackHandler(enabled = tab != 0 || showComposer) {
            if (showComposer) showComposer = false else tab = 0
        }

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
        fun sendOrQueue(rawItems: List<Out>, asFolder: String?, forAgent: Boolean) {
            val baseItems = (if (asFolder != null) MediaCompress.applyFolderRel(rawItems, asFolder) else rawItems)
                .map { it.copy(ttl = ttl) }
            if (!forAgent) {
                if (Drop.laptop != null) Drop.send(context, baseItems)
                else { Drop.pending.addAll(baseItems); Drop.status = "Ready to send ${baseItems.size} file(s) — connect to laptop" }
                return
            }
            Drop.sending = "🤖 Compressing for Agent (<20 MB)…"
            Drop.fraction = -1f
            Thread {
                val maxBytes = if (Drop.laptop != null && Drop.laptop!!.hosts.isEmpty() && Drop.cloudRelayState.value) {
                    11_000_000L
                } else MediaCompress.AGENT_MAX_BYTES
                val compressed = MediaCompress.compressAllForAgent(context, baseItems, maxBytes) { msg ->
                    runOnUiThread { Drop.sending = msg }
                }
                runOnUiThread {
                    Drop.sending = ""
                    val oversized = compressed.count { it.size > maxBytes }
                    if (Drop.laptop != null) Drop.send(context, compressed)
                    else {
                        Drop.pending.addAll(compressed)
                        Drop.status = if (oversized > 0) "Ready (some files still > ${maxBytes / 1_000_000} MB)"
                        else "✔ Compressed < 20 MB & queued — connect to send"
                    }
                }
            }.start()
        }
        val pickPhotos = rememberLauncherForActivityResult(ActivityResultContracts.PickMultipleVisualMedia()) { uris ->
            val added = uris.mapNotNull { Drop.fileOut(context, it, ttl) }
            if (added.size >= 2) batchPrompt = added to false
            else if (added.size == 1) sendOrQueue(added, null, forAgent = false)
        }
        val pick = rememberLauncherForActivityResult(ActivityResultContracts.OpenMultipleDocuments()) { uris ->
            val added = uris.mapNotNull { Drop.fileOut(context, it, ttl) }
            if (added.size >= 2) batchPrompt = added to false
            else if (added.size == 1) sendOrQueue(added, null, forAgent = false)
        }
        val pickAgent = rememberLauncherForActivityResult(ActivityResultContracts.OpenMultipleDocuments()) { uris ->
            val added = uris.mapNotNull { Drop.fileOut(context, it, ttl) }
            if (added.size >= 2) batchPrompt = added to true
            else if (added.size == 1) sendOrQueue(added, null, forAgent = true)
        }
        LaunchedEffect(widgetAction) {
            if (widgetAction == "files") {
                widgetAction = null
                pick.launch(arrayOf("*/*"))
            }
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
        val photo = rememberLauncherForActivityResult(ActivityResultContracts.GetContent()) { uri ->
            if (uri != null) {
                val found = readQrPicture(this@MainActivity, uri)?.let { Laptop.parse(it) }
                if (found != null) confirm = found else Drop.status = "No QR Drop code found in that picture"
            }
        }

        val laptop = Drop.laptop
        val syncActive = Drop.bgReceiveState.value || Drop.photoSyncState.value || Drop.autoClipState.value

        Scaffold(
            containerColor = Back,
            contentColor = Ink,
            topBar = {
                Column(Modifier.fillMaxWidth().statusBarsPadding().padding(horizontal = 18.dp, vertical = 10.dp)) {
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        Column(Modifier.weight(1f)) {
                            Text("QR Drop", fontSize = 26.sp, fontWeight = FontWeight.Black, color = Coral)
                            Text(
                                if (laptop == null) "Phone & laptop, both ways" else when (Drop.link) {
                                    Link.LIVE -> "Connected · ${Drop.linkHost}" + (if (Drop.linkMs >= 0) " · ${Drop.linkMs} ms" else "")
                                    Link.RELAY -> "Via internet (encrypted relay)"
                                    Link.OFFLINE -> "Not connected · ${Drop.linkNote.ifEmpty { "laptop not reachable" }}"
                                    else -> "Checking connection…"
                                },
                                fontSize = 12.sp, color = if (laptop != null && Drop.link == Link.OFFLINE) Coral else Mute, maxLines = 1, overflow = TextOverflow.Ellipsis
                            )
                        }
                        if (laptop != null) {
                            val isTr = Drop.isTrusted(laptop.fingerprint) != null
                            Row(
                                Modifier.clip(RoundedCornerShape(50))
                                    .background(if (Drop.link == Link.OFFLINE) Peach else Mint)
                                    .clickable {
                                        haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                        showConnectionDialog = true
                                    }
                                    .padding(horizontal = 12.dp, vertical = 7.dp),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Box(Modifier.size(8.dp).clip(CircleShape).background(when (Drop.link) { Link.LIVE, Link.RELAY -> Teal; Link.OFFLINE -> Coral; else -> Sun }))
                                Spacer(Modifier.width(6.dp))
                                Text("${laptop.name}${if (isTr) " 🔐" else ""}", fontWeight = FontWeight.Bold, fontSize = 12.sp, maxLines = 1, overflow = TextOverflow.Ellipsis)
                            }
                        } else if (Drop.trusted.isNotEmpty()) {
                            Pill("⚡ Reconnect", Teal, Color.White) { reconnectTrusted(Drop.trusted.first(), scanSubnet = false) }
                        } else {
                            Pill("▣ Scan QR", Coral, Color.White) { scan() }
                        }
                    }

                    AnimatedVisibility(Drop.status.isNotEmpty()) {
                        Row(
                            Modifier.fillMaxWidth().padding(top = 8.dp)
                                .clip(RoundedCornerShape(16.dp)).background(Mint)
                                .padding(horizontal = 12.dp, vertical = 8.dp),
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Text(Drop.status, Modifier.weight(1f), fontWeight = FontWeight.SemiBold, fontSize = 13.sp)
                            Text("✕", Modifier.clickable { Drop.status = "" }.padding(start = 8.dp), fontWeight = FontWeight.Black, color = Mute)
                        }
                    }

                    AnimatedVisibility(Drop.sending.isNotEmpty()) {
                        val animFrac by animateFloatAsState(if (Drop.fraction >= 0) Drop.fraction.coerceIn(0f, 1f) else 0f, label = "progress")
                        Column(Modifier.fillMaxWidth().padding(top = 8.dp).clip(RoundedCornerShape(16.dp)).background(Card).padding(12.dp)) {
                            Text("⬆ ${Drop.sending}", fontWeight = FontWeight.Bold, fontSize = 13.sp, maxLines = 1, overflow = TextOverflow.Ellipsis)
                            Spacer(Modifier.height(6.dp))
                            if (Drop.fraction >= 0) LinearProgressIndicator({ animFrac }, Modifier.fillMaxWidth().clip(RoundedCornerShape(4.dp)), color = Coral, trackColor = Peach)
                            else LinearProgressIndicator(Modifier.fillMaxWidth().clip(RoundedCornerShape(4.dp)), color = Coral, trackColor = Peach)
                        }
                    }
                }
            },
            bottomBar = {
                Box(Modifier.fillMaxWidth().navigationBarsPadding().padding(horizontal = 18.dp, vertical = 10.dp)) {
                    Row(
                        Modifier.fillMaxWidth()
                            .shadow(8.dp, RoundedCornerShape(28.dp), ambientColor = Color(0xFFB25C42), spotColor = Color(0xFFB25C42))
                            .clip(RoundedCornerShape(28.dp))
                            .background(Card)
                            .padding(6.dp),
                        horizontalArrangement = Arrangement.spacedBy(6.dp)
                    ) {
                        val items = listOf(
                            Triple(0, "🏠 Drop", false),
                            Triple(1, if (syncActive) "⚡ Sync •" else "⚡ Sync", false),
                            Triple(2, if (Drop.history.isNotEmpty()) "🕘 History (${Drop.history.size})" else "🕘 History", false)
                        )
                        items.forEach { (idx, label, _) ->
                            val selected = tab == idx
                            Box(
                                Modifier.weight(1f)
                                    .clip(RoundedCornerShape(22.dp))
                                    .background(if (selected) Coral else Color.Transparent)
                                    .clickable {
                                        haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                        tab = idx
                                    }
                                    .padding(vertical = 11.dp),
                                contentAlignment = Alignment.Center
                            ) {
                                Text(label, fontWeight = FontWeight.Bold, fontSize = 13.sp, color = if (selected) Color.White else Mute, maxLines = 1)
                            }
                        }
                    }
                }
            }
        ) { innerPadding ->
            Crossfade(tab, Modifier.padding(innerPadding).fillMaxSize(), label = "tab") { activeTab ->
                when (activeTab) {
                    0 -> LazyColumn(
                        Modifier.fillMaxSize(),
                        verticalArrangement = Arrangement.spacedBy(12.dp),
                        contentPadding = PaddingValues(horizontal = 18.dp, vertical = 8.dp),
                    ) {
                        if (laptop == null) {
                            item {
                                Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                                    ActionTile("▣", "Scan QR", "Ctrl+Alt+Q on laptop", Coral, Color.White, Modifier.weight(1.35f)) { scan() }
                                    ActionTile("🖼", "QR Photo", "Pick saved code", Mint, Ink, Modifier.weight(1f)) { photo.launch("image/*") }
                                }
                            }
                            if (Drop.trusted.isNotEmpty()) item {
                                Clay(Sun) {
                                    Row(verticalAlignment = Alignment.CenterVertically) {
                                        Text("🔐 Saved laptops", Modifier.weight(1f), fontWeight = FontWeight.Black, fontSize = 16.sp)
                                        Text("Auto ${if (Drop.autoReconnectState.value) "On" else "Off"}", Modifier.clickable { tab = 1 }, fontSize = 12.sp, color = Coral, fontWeight = FontWeight.Bold)
                                    }
                                    Drop.trusted.toList().forEach { t ->
                                        Spacer(Modifier.height(8.dp))
                                        Row(Modifier.fillMaxWidth().clip(RoundedCornerShape(14.dp)).background(Card).padding(10.dp), verticalAlignment = Alignment.CenterVertically) {
                                            Column(Modifier.weight(1f)) {
                                                Text(t.name, fontWeight = FontWeight.Bold, fontSize = 14.sp)
                                                Text(t.hosts.firstOrNull().orEmpty(), color = Mute, fontSize = 11.sp)
                                            }
                                            Pill("⚡ Connect", Teal, Color.White) { reconnectTrusted(t, scanSubnet = false) }
                                            Spacer(Modifier.width(6.dp))
                                            Pill("🔍", Peach, Ink) { reconnectTrusted(t, scanSubnet = true) }
                                        }
                                    }
                                }
                            }
                        }

                        if (laptop != null && Drop.otherPhones.isNotEmpty()) item {
                            // Appears automatically ONLY when 2+ phones are connected to the same laptop (zero clutter!)
                            Row(
                                Modifier.fillMaxWidth().clip(RoundedCornerShape(18.dp)).background(Card).padding(horizontal = 10.dp, vertical = 8.dp),
                                horizontalArrangement = Arrangement.spacedBy(8.dp),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Text("To:", fontSize = 12.sp, fontWeight = FontWeight.Black, color = Mute, modifier = Modifier.padding(start = 4.dp))
                                androidx.compose.foundation.lazy.LazyRow(horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                                    item {
                                        val act = Drop.sendTarget.isEmpty()
                                        Pill("Laptop", if (act) Teal else Peach, if (act) Color.White else Ink) { Drop.sendTarget = "" }
                                    }
                                    item {
                                        val act = Drop.sendTarget == "all"
                                        Pill("Everyone", if (act) Coral else Peach, if (act) Color.White else Ink) { Drop.sendTarget = "all" }
                                    }
                                    items(Drop.otherPhones.size) { i ->
                                        val (pid, pname) = Drop.otherPhones[i]
                                        val act = Drop.sendTarget == pid
                                        Pill(pname, if (act) Teal else Mint, if (act) Color.White else Ink) { Drop.sendTarget = pid }
                                    }
                                }
                            }
                        }

                        item {
                            Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                                Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                                    ActionTile("📷", "Photos / Video", "Save folder or normal", Coral, Color.White, Modifier.weight(1f)) {
                                        pickPhotos.launch(PickVisualMediaRequest(ActivityResultContracts.PickVisualMedia.ImageAndVideo))
                                    }
                                    ActionTile("🤖", "For Agent", "Auto shrink < 20 MB", Teal, Color.White, Modifier.weight(1f)) {
                                        pickAgent.launch(arrayOf("*/*"))
                                    }
                                }
                                Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                                    ActionTile("📄", "Send Files", "Any document or file", Mint, Ink, Modifier.weight(1f)) { pick.launch(arrayOf("*/*")) }
                                    ActionTile("📁", "Send Folder", "Keep folder structure", Peach, Ink, Modifier.weight(1f)) { pickFolder.launch(null) }
                                }
                                Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                                    ActionTile("📋", "Clipboard", "Send copied text", Sun, Ink, Modifier.weight(1f)) {
                                        val clip = readClip()
                                        val out = clip?.let { (text, uri) -> if (text != null) Out(text.take(80), text = text) else Drop.fileOut(context, uri!!, ttl) }
                                        when {
                                            out == null -> Drop.status = "Clipboard is empty"
                                            laptop == null -> { Drop.pending.add(out); scan() }
                                            else -> Drop.send(context, listOf(out))
                                        }
                                    }
                                    ActionTile("✏️", "Type / Note", if (showComposer) "Hide box" else "Write or paste", Card, Ink, Modifier.weight(1f)) {
                                        showComposer = !showComposer
                                    }
                                }
                            }
                        }

                        item {
                            AnimatedVisibility(showComposer) {
                                Clay(Card) {
                                    Text("Quick message or link", fontWeight = FontWeight.Bold, fontSize = 14.sp)
                                    Spacer(Modifier.height(6.dp))
                                    OutlinedTextField(
                                        draft, { draft = it },
                                        Modifier.fillMaxWidth(),
                                        placeholder = { Text("Type or paste text / URL to send…", fontSize = 13.sp) },
                                        maxLines = 4,
                                        shape = RoundedCornerShape(14.dp),
                                        colors = OutlinedTextFieldDefaults.colors(focusedBorderColor = Coral, unfocusedBorderColor = Peach)
                                    )
                                    Spacer(Modifier.height(8.dp))
                                    Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                        Pill("Paste", Peach, Ink) {
                                            val clipText = readClip()?.first
                                            if (!clipText.isNullOrBlank()) draft = clipText else Drop.status = "Clipboard has no text"
                                        }
                                        Spacer(Modifier.weight(1f))
                                        Pill("➤ Send", Coral, Color.White) {
                                            val clean = draft.trim()
                                            if (clean.isEmpty()) Drop.status = "Write something first"
                                            else {
                                                Drop.remember(context, clean)
                                                val out = Out(clean.take(80), text = clean, ttl = ttl)
                                                draft = ""
                                                showComposer = false
                                                if (laptop == null) { Drop.pending.add(out); scan() } else Drop.send(context, listOf(out))
                                            }
                                        }
                                    }
                                }
                            }
                        }

                        if (Drop.pending.isNotEmpty()) {
                            item {
                                Clay(Sun) {
                                    Row(verticalAlignment = Alignment.CenterVertically) {
                                        Text("Ready to send (${Drop.pending.size})", Modifier.weight(1f), fontWeight = FontWeight.Black, fontSize = 16.sp)
                                        TextButton({ Drop.pending.clear() }) { Text("Clear", color = Mute) }
                                    }
                                    Drop.pending.toList().forEach { out ->
                                        Row(verticalAlignment = Alignment.CenterVertically) {
                                            Column(Modifier.weight(1f)) {
                                                Text(out.label, maxLines = 1, overflow = TextOverflow.Ellipsis, fontSize = 14.sp)
                                                if (out.size >= 0) Text(Formatter.formatShortFileSize(context, out.size), color = Mute, fontSize = 11.sp)
                                            }
                                            TextButton({ Drop.pending.remove(out) }) { Text("✕", color = Ink) }
                                        }
                                    }
                                    Spacer(Modifier.height(4.dp))
                                    Pill(if (laptop == null) "Scan QR & Send" else "➤ Send all to ${laptop.name}", Coral, Color.White, Modifier.fillMaxWidth()) {
                                        if (laptop == null) scan() else {
                                            val items = Drop.pending.map { it.copy(ttl = ttl) }
                                            Drop.pending.clear()
                                            Drop.send(context, items)
                                        }
                                    }
                                    Spacer(Modifier.height(6.dp))
                                    Pill("📡 Other ways: Bluetooth, Nearby, apps", Sun, Ink, Modifier.fillMaxWidth()) { shareVia(Drop.pending.toList()) }
                                    if (Drop.pending.any { it.uri != null }) {
                                        Spacer(Modifier.height(6.dp))
                                        Pill("🤖 Shrink < 20 MB & Send for Agent", Teal, Color.White, Modifier.fillMaxWidth()) {
                                            val items = Drop.pending.toList()
                                            Drop.pending.clear()
                                            sendOrQueue(items, asFolder = null, forAgent = true)
                                        }
                                    }
                                }
                            }
                        }

                        item {
                            Clay(padding = PaddingValues(horizontal = 14.dp, vertical = 10.dp)) {
                                Row(verticalAlignment = Alignment.CenterVertically) {
                                    Text("⏳ Auto-delete", fontWeight = FontWeight.Bold, fontSize = 13.sp, modifier = Modifier.padding(end = 10.dp))
                                    Row(Modifier.horizontalScroll(rememberScrollState()), horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                                        for ((name, secs) in TIMERS) {
                                            val active = ttl == secs
                                            Box(
                                                Modifier.clip(RoundedCornerShape(50))
                                                    .background(if (active) Coral else Peach)
                                                    .clickable {
                                                        haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                                        ttl = secs
                                                    }
                                                    .padding(horizontal = 12.dp, vertical = 6.dp)
                                            ) {
                                                Text(name, fontSize = 12.sp, fontWeight = FontWeight.Bold, color = if (active) Color.White else Ink)
                                            }
                                        }
                                    }
                                }
                            }
                        }

                        if (Drop.received.isNotEmpty()) {
                            item {
                                Clay(Peach) {
                                    Text("💻 From laptop (${Drop.received.size})", fontWeight = FontWeight.Black, fontSize = 16.sp)
                                    Spacer(Modifier.height(6.dp))
                                    Drop.received.take(10).forEach { got ->
                                        Row(Modifier.padding(vertical = 3.dp), verticalAlignment = Alignment.CenterVertically) {
                                            Text(got.name, Modifier.weight(1f), maxLines = 1, overflow = TextOverflow.Ellipsis, fontSize = 14.sp)
                                            if (got.text != null) Pill("Copy", Card, Ink) {
                                                getSystemService(ClipboardManager::class.java).setPrimaryClip(ClipData.newPlainText("QR Drop", got.text))
                                                Drop.status = "✔ Copied to clipboard"
                                            } else Pill("Open", Teal, Color.White) {
                                                val view = Intent(Intent.ACTION_VIEW).setDataAndType(got.uri, contentResolver.getType(got.uri!!))
                                                    .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
                                                runCatching { startActivity(view) }.onFailure { Drop.status = "No app can open this file" }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }

                    1 -> LazyColumn(
                        Modifier.fillMaxSize(),
                        verticalArrangement = Arrangement.spacedBy(12.dp),
                        contentPadding = PaddingValues(horizontal = 18.dp, vertical = 8.dp),
                    ) {
                        item {
                            if (laptop != null) {
                                val trustedEntry = Drop.isTrusted(laptop.fingerprint)
                                Clay(Mint) {
                                    Text("💻 ${laptop.name}", fontWeight = FontWeight.Black, fontSize = 18.sp)
                                    val sub = buildString {
                                        append(if (trustedEntry != null) "Trusted device · quick reconnect enabled" else "Temporary session · save as trusted to reconnect without scanning again")
                                        if (Net.isUsbPlugged(context)) append(" · 🔌 USB cable")
                                    }
                                    Text(sub, color = Mute, fontSize = 12.sp)
                                    Spacer(Modifier.height(10.dp))
                                    Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                        if (trustedEntry == null) Pill("🔐 Trust laptop", Teal, Color.White) { trustLaptop(laptop) }
                                        else Pill("Forget trust", Peach, Ink) { Drop.removeTrusted(context, laptop.fingerprint) }
                                        Pill("Scan other", Card, Ink) { scan() }
                                        Pill("Disconnect", Coral, Color.White) { Drop.connect(context, null); Drop.status = "Disconnected" }
                                    }
                                }
                            } else {
                                Clay(Card) {
                                    Text("Connect to a laptop", fontWeight = FontWeight.Black, fontSize = 17.sp)
                                    Spacer(Modifier.height(8.dp))
                                    Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                        Pill("▣ Scan QR", Coral, Color.White, Modifier.weight(1f)) { scan() }
                                        Pill("🖼 From Photo", Mint, Ink, Modifier.weight(1f)) { photo.launch("image/*") }
                                    }
                                }
                            }
                        }

                        item {
                            ToggleCard(
                                "Auto-sync clipboard",
                                "Automatically send copied text/links while connected",
                                Drop.autoClipState.value, Card, { Drop.setAuto(context, it) }
                            )
                        }

                        item {
                            ToggleCard(
                                "Background receive (Notification)",
                                "Save files when closed · battery-smart (pauses off Wi-Fi, slows down when laptop sleeps)",
                                Drop.bgReceiveState.value, Mint, {
                                    Drop.setBgReceive(context, it)
                                    SyncService.sync(context)
                                }
                            )
                        }

                        if (!BuildConfig.IS_PLAY) item {
                            ToggleCard(
                                "Auto screenshot / photo sync",
                                "Automatically upload new screenshots & photos to laptop Received",
                                Drop.photoSyncState.value, Mint, { on ->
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
                                }
                            ) {
                                if (Drop.photoSyncState.value) {
                                    Spacer(Modifier.height(10.dp))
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
                            ToggleCard(
                                "Copy file location on laptop",
                                "After sending files, Ctrl+V on laptop pastes their folder path",
                                Drop.copyPathState.value, Mint, { Drop.setCopyPath(context, it) }
                            )
                        }

                        item {
                            ToggleCard(
                                "Encrypted relay (different Wi-Fi / 5G)",
                                "End-to-end encrypted via cloud relay (≤12 MB) when USB/same Wi-Fi is off",
                                Drop.cloudRelayState.value, Sun, { Drop.setCloudRelay(context, it) }
                            )
                        }

                        if (Drop.trusted.isNotEmpty()) {
                            item {
                                Clay(Sun) {
                                    Row(verticalAlignment = Alignment.CenterVertically) {
                                        Text("🔐 Trusted laptops", Modifier.weight(1f), fontWeight = FontWeight.Black, fontSize = 16.sp)
                                        Text("Auto", fontSize = 12.sp, color = Mute, modifier = Modifier.padding(end = 6.dp))
                                        Switch(Drop.autoReconnectState.value, { Drop.setAutoReconnect(context, it) })
                                    }
                                    Drop.trusted.toList().forEach { t ->
                                        Spacer(Modifier.height(8.dp))
                                        Column(Modifier.fillMaxWidth().clip(RoundedCornerShape(14.dp)).background(Card).padding(12.dp)) {
                                            Row(verticalAlignment = Alignment.CenterVertically) {
                                                Column(Modifier.weight(1f)) {
                                                    Text(t.name, fontWeight = FontWeight.Bold)
                                                    Text(t.hosts.firstOrNull().orEmpty(), color = Mute, fontSize = 12.sp)
                                                }
                                                TextButton({ Drop.removeTrusted(context, t.fingerprint) }) { Text("Forget", color = Mute) }
                                            }
                                            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                                Pill("⚡ Reconnect", Teal, Color.White) { reconnectTrusted(t, scanSubnet = false) }
                                                Pill("🔍 Find on Wi-Fi", Peach, Ink) { reconnectTrusted(t, scanSubnet = true) }
                                            }
                                        }
                                    }
                                }
                            }
                        }

                        item {
                            Clay(Card) {
                                val verName = remember { runCatching { context.packageManager.getPackageInfo(context.packageName, 0).versionName ?: "2.5" }.getOrDefault("2.5") }
                                Row(verticalAlignment = Alignment.CenterVertically) {
                                    Column(Modifier.weight(1f)) {
                                        Text("QR Drop v$verName", fontWeight = FontWeight.Bold)
                                        Text("Made by Sambhav Jain", fontSize = 12.sp, color = Mute)
                                    }
                                    Pill(if (BuildConfig.IS_PLAY) "Google Play" else "Check update", Peach, Ink) {
                                        if (BuildConfig.IS_PLAY) Toast.makeText(this@MainActivity, "Updates are handled by Google Play.", Toast.LENGTH_SHORT).show()
                                        else Updater.check(this@MainActivity, "qr-drop", "QRDrop.apk", byHand = true)
                                    }
                                }
                                fun open(u: String, action: String = Intent.ACTION_VIEW) =
                                    runCatching { context.startActivity(Intent(action, Uri.parse(u))) }
                                Row(horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                                    TextButton({ open("mailto:jainsambhav877@gmail.com", Intent.ACTION_SENDTO) }) { Text("Email", fontSize = 12.sp) }
                                    TextButton({ open("https://sambhav2405.github.io/apps/") }) { Text("All apps", fontSize = 12.sp) }
                                    TextButton({ open("https://github.com/sambhav2405/qr-drop") }) { Text("Source", fontSize = 12.sp) }
                                }
                            }
                        }
                    }

                    else -> LazyColumn(
                        Modifier.fillMaxSize(),
                        verticalArrangement = Arrangement.spacedBy(12.dp),
                        contentPadding = PaddingValues(horizontal = 18.dp, vertical = 8.dp),
                    ) {
                        item {
                            Row(verticalAlignment = Alignment.CenterVertically) {
                                Column(Modifier.weight(1f)) {
                                    Text("Copy history", fontWeight = FontWeight.Black, fontSize = 20.sp)
                                    Text("Saved clips while QR Drop is open or shared to it", color = Mute, fontSize = 12.sp)
                                }
                                if (Drop.history.isNotEmpty()) Pill("Clear", Peach, Ink) { Drop.history.clear(); Drop.saveHistory(context) }
                            }
                        }
                        if (Drop.history.isEmpty()) {
                            item {
                                Clay(Card) {
                                    Text("No clipboard history yet", fontWeight = FontWeight.Bold)
                                    Text("Copy something while QR Drop is open, or select text anywhere → QR Drop.", fontSize = 13.sp, color = Mute)
                                }
                            }
                        }
                        itemsIndexed(Drop.history.toList()) { _, text ->
                            Clay {
                                Text(text, maxLines = 4, overflow = TextOverflow.Ellipsis, fontSize = 14.sp)
                                Spacer(Modifier.height(8.dp))
                                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                    Pill("➤ Send", Teal, Color.White) {
                                        val out = Out(text.take(80), text = text, ttl = ttl)
                                        if (laptop == null) { Drop.pending.add(out); scan() } else Drop.send(context, listOf(out))
                                    }
                                    Pill("Copy", Sun, Ink) {
                                        getSystemService(ClipboardManager::class.java).setPrimaryClip(ClipData.newPlainText("QR Drop", text))
                                        Drop.status = "✔ Copied to clipboard"
                                    }
                                    Pill("✕", Peach, Ink) { Drop.history.remove(text); Drop.saveHistory(context) }
                                }
                            }
                        }
                    }
                }
            }
        }

        if (showConnectionDialog && laptop != null) {
            val trustedEntry = Drop.isTrusted(laptop.fingerprint)
            AlertDialog(
                onDismissRequest = { showConnectionDialog = false },
                title = { Text(laptop.name, fontWeight = FontWeight.Black) },
                text = {
                    Column {
                        Text(
                            when (Drop.link) {
                                Link.LIVE -> "Connected via ${Drop.linkHost}" + (if (Drop.linkMs >= 0) " (${Drop.linkMs} ms)" else "")
                                Link.RELAY -> "Reachable only through the encrypted internet relay"
                                Link.OFFLINE -> "Not reachable right now: ${Drop.linkNote.ifEmpty { "laptop asleep, off, or on another network" }}"
                                else -> "Checking connection…"
                            },
                            fontWeight = FontWeight.Bold, color = if (Drop.link == Link.OFFLINE) Coral else Ink, fontSize = 13.sp
                        )
                        Spacer(Modifier.height(4.dp))
                        Text("Addresses: " + laptop.hosts.joinToString(", "), color = Mute, fontSize = 12.sp)
                        Spacer(Modifier.height(8.dp))
                        Text(if (trustedEntry != null) "This laptop is trusted for safe quick reconnect on your Wi-Fi." else "Tip: Save this laptop as trusted so you don’t have to scan QR after 30 minutes.")
                    }
                },
                confirmButton = {
                    if (trustedEntry == null) {
                        TextButton({ showConnectionDialog = false; trustLaptop(laptop) }) { Text("Trust laptop") }
                    } else {
                        TextButton({ showConnectionDialog = false; scan() }) { Text("Scan new QR") }
                    }
                },
                dismissButton = {
                    Row {
                        TextButton({ checkNow() }) { Text("Check now") }
                        TextButton({ showConnectionDialog = false; Drop.connect(context, null); Drop.status = "Disconnected" }) {
                            Text("Disconnect", color = Coral)
                        }
                    }
                }
            )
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

        batchPrompt?.let { (items, agentDefault) ->
            val defaultName = remember(items) {
                "Photos " + java.text.SimpleDateFormat("dd-MMM", java.util.Locale.ENGLISH).format(java.util.Date())
            }
            var folderName by remember(items) { mutableStateOf(defaultName) }
            var shrinkAgent by remember(items) { mutableStateOf(agentDefault) }
            val totalSize = remember(items) { items.filter { it.size > 0 }.sumOf { it.size } }
            AlertDialog(
                onDismissRequest = { batchPrompt = null },
                title = { Text("Send ${items.size} items", fontWeight = FontWeight.Black) },
                text = {
                    Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                        Text(
                            "How should the receiver save them?" +
                                if (totalSize > 0) " (${Formatter.formatShortFileSize(context, totalSize)})" else "",
                            fontSize = 13.sp, color = Mute
                        )
                        OutlinedTextField(
                            folderName, { folderName = it },
                            label = { Text("Folder name (when saving as folder)") },
                            singleLine = true,
                            shape = RoundedCornerShape(14.dp),
                        )
                        Row(Modifier.fillMaxWidth().clip(RoundedCornerShape(14.dp)).background(if (shrinkAgent) Mint else Peach).padding(horizontal = 12.dp, vertical = 6.dp),
                            verticalAlignment = Alignment.CenterVertically) {
                            Column(Modifier.weight(1f)) {
                                Text("🤖 Share for Agent (< 20 MB)", fontWeight = FontWeight.Bold, fontSize = 13.sp)
                                Text("Auto-compress photos/videos under 20 MB", fontSize = 11.sp, color = Mute)
                            }
                            Switch(shrinkAgent, { shrinkAgent = it })
                        }
                        Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                            Pill("📁 Save as Folder", Coral, Color.White, Modifier.fillMaxWidth()) {
                                batchPrompt = null
                                sendOrQueue(items, asFolder = folderName, forAgent = shrinkAgent)
                            }
                            Pill("📄 Send Normally (loose files)", Teal, Color.White, Modifier.fillMaxWidth()) {
                                batchPrompt = null
                                sendOrQueue(items, asFolder = null, forAgent = shrinkAgent)
                            }
                        }
                    }
                },
                confirmButton = {},
                dismissButton = { TextButton({ batchPrompt = null }) { Text("Cancel") } },
            )
        }
    }
}
