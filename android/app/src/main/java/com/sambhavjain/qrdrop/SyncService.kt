package com.sambhavjain.qrdrop

import android.Manifest
import android.app.*
import android.content.ContentUris
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.content.pm.ServiceInfo
import android.database.ContentObserver
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.net.Uri
import android.os.*
import android.provider.MediaStore
import androidx.core.content.ContextCompat

/** Pure filter helper: never bounce Download/QRDrop or thumbnails back to the laptop. */
internal fun shouldSyncMedia(relPath: String, displayName: String, mode: String): Boolean {
    val rel = relPath.replace('\\', '/')
    if (rel.contains("qrdrop", ignoreCase = true) ||
        rel.contains(".thumbnails", ignoreCase = true) ||
        rel.contains(".trashed", ignoreCase = true) ||
        displayName.startsWith(".") ||
        displayName.startsWith(".pending", ignoreCase = true)
    ) return false

    val isScreenshot = rel.contains("screenshot", ignoreCase = true) || displayName.startsWith("Screenshot", ignoreCase = true)
    val isCamera = (rel.startsWith("dcim/", ignoreCase = true) || rel.contains("dcim/camera", ignoreCase = true)) && !isScreenshot
    val isPicture = rel.startsWith("pictures/", ignoreCase = true)

    return when (mode) {
        "screenshots" -> isScreenshot
        "camera" -> isCamera
        else -> isScreenshot || isCamera || isPicture
    }
}

class SyncService : Service() {
    private var workerThread: HandlerThread? = null
    private var worker: Handler? = null
    private var observer: ContentObserver? = null
    private var netCallback: ConnectivityManager.NetworkCallback? = null
    private val seenIds = LinkedHashSet<Long>()

    private val scanTask = Runnable { scanNewPhotos() }

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        Drop.load(this)
        Drop.loadAuto(this)
        workerThread = HandlerThread("qrdrop-sync").apply { start() }
        worker = Handler(workerThread!!.looper)
        val cm = getSystemService(ConnectivityManager::class.java)
        if (cm != null) {
            val cb = object : ConnectivityManager.NetworkCallback() {
                override fun onAvailable(network: Network) = Inbox.wake()
                override fun onLost(network: Network) = Inbox.wake()
            }
            netCallback = cb
            // any network change (Wi-Fi, hotspot, mobile data) can change how the laptop is reached, not only Wi-Fi
            runCatching { cm.registerDefaultNetworkCallback(cb) }
        }
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (intent?.action == ACTION_STOP) {
            Drop.setBgReceive(this, false)
            Drop.setPhotoSync(this, false)
            shutdown()
            return START_NOT_STICKY
        }

        Drop.load(this)
        Drop.loadAuto(this)
        val wantBg = Drop.bgReceiveState.value
        val wantPhoto = Drop.photoSyncState.value && hasPhotoPermission(this)
        val l = Drop.laptop

        if (l == null || (!wantBg && !wantPhoto)) {
            shutdown()
            return START_NOT_STICKY
        }

        val nm = getSystemService(NotificationManager::class.java)
        nm.createNotificationChannel(NotificationChannel("bg_sync", "Background sync", NotificationManager.IMPORTANCE_LOW))
        startForeground(NOTE_ID, buildNote(l.name, wantBg, wantPhoto), ServiceInfo.FOREGROUND_SERVICE_TYPE_DATA_SYNC)

        Inbox.setBackground(this, wantBg)
        if (wantPhoto) startObserver() else stopObserver()
        return START_STICKY
    }

    override fun onDestroy() {
        Inbox.setBackground(this, false)
        stopObserver()
        netCallback?.let { runCatching { getSystemService(ConnectivityManager::class.java)?.unregisterNetworkCallback(it) } }
        netCallback = null
        worker?.removeCallbacksAndMessages(null)
        workerThread?.quitSafely()
        super.onDestroy()
    }

    private fun shutdown() {
        Inbox.setBackground(this, false)
        stopObserver()
        stopForeground(STOP_FOREGROUND_REMOVE)
        stopSelf()
    }

    private fun buildNote(laptopName: String, bg: Boolean, photo: Boolean): Notification {
        val desc = when {
            bg && photo -> "Receiving files & syncing photos with $laptopName"
            bg -> "Receiving files in background from $laptopName"
            else -> "Auto-syncing new photos to $laptopName"
        }
        val open = PendingIntent.getActivity(this, 0, Intent(this, MainActivity::class.java), PendingIntent.FLAG_IMMUTABLE)
        val stopIntent = Intent(this, SyncService::class.java).setAction(ACTION_STOP)
        val stopPi = PendingIntent.getService(this, 1, stopIntent, PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE)
        return Notification.Builder(this, "bg_sync")
            .setSmallIcon(R.drawable.ic_note)
            .setContentTitle("QR Drop")
            .setContentText(desc)
            .setContentIntent(open)
            .setOngoing(true)
            .addAction(Notification.Action.Builder(null, "Turn off", stopPi).build())
            .build()
    }

    private fun startObserver() {
        val w = worker ?: return
        if (observer == null) {
            if (Drop.lastPhotoSec(this) == 0L) initPhotoWatermark(this)
            observer = object : ContentObserver(w) {
                override fun onChange(selfChange: Boolean, uri: Uri?) {
                    w.removeCallbacks(scanTask)
                    w.postDelayed(scanTask, 900L)
                }
            }
            runCatching {
                contentResolver.registerContentObserver(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, true, observer!!)
            }
        }
    }

    private fun stopObserver() {
        observer?.let { runCatching { contentResolver.unregisterContentObserver(it) } }
        observer = null
        worker?.removeCallbacks(scanTask)
    }

    private fun scanNewPhotos() {
        if (!Drop.photoSyncState.value || !hasPhotoPermission(this) || Drop.laptop == null) return
        val lastId = Drop.lastPhotoId(this)
        val sinceSec = Drop.lastPhotoSec(this)
        val mode = Drop.photoModeState.value

        val cols = arrayOf(
            MediaStore.Images.Media._ID,
            MediaStore.Images.Media.DISPLAY_NAME,
            MediaStore.Images.Media.RELATIVE_PATH,
            MediaStore.Images.Media.SIZE,
            MediaStore.Images.Media.DATE_ADDED,
            MediaStore.Images.Media.IS_PENDING
        )
        val out = mutableListOf<Out>()
        var safeMaxId = lastId
        var safeMaxSec = sinceSec
        var hitPending = false

        runCatching {
            contentResolver.query(
                MediaStore.Images.Media.EXTERNAL_CONTENT_URI,
                cols,
                "${MediaStore.Images.Media._ID} > ? AND ${MediaStore.Images.Media.DATE_ADDED} >= ?",
                arrayOf(lastId.toString(), sinceSec.toString()),
                "${MediaStore.Images.Media._ID} ASC"
            )?.use { c ->
                while (c.moveToNext()) {
                    val id = c.getLong(0)
                    val name = c.getString(1) ?: "photo.jpg"
                    val rel = c.getString(2) ?: ""
                    val size = c.getLong(3)
                    val added = c.getLong(4)
                    val pending = c.getInt(5)
                    if (pending != 0 || size <= 0L) {
                        hitPending = true
                        continue
                    }
                    if (!hitPending && id > safeMaxId) {
                        safeMaxId = id
                        if (added > safeMaxSec) safeMaxSec = added
                    }
                    if (!seenIds.add(id)) continue
                    if (seenIds.size > 250) {
                        val it = seenIds.iterator()
                        if (it.hasNext()) { it.next(); it.remove() }
                    }
                    if (!shouldSyncMedia(rel, name, mode)) continue
                    val uri = ContentUris.withAppendedId(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, id)
                    out += Out(name, uri = uri, size = size, ttl = 0)
                }
            }
        }
        if (safeMaxId > lastId) Drop.setPhotoWatermark(this, safeMaxId, safeMaxSec)
        if (hitPending) worker?.postDelayed(scanTask, 1200L)
        if (out.isNotEmpty()) {
            Handler(Looper.getMainLooper()).post {
                if (Drop.laptop != null) {
                    Drop.status = "📸 Auto-syncing ${out.size} new photo(s)…"
                    Drop.send(applicationContext, out)
                }
            }
        }
    }

    companion object {
        private const val NOTE_ID = 2
        private const val ACTION_STOP = "com.sambhavjain.qrdrop.STOP_SYNC"

        fun hasPhotoPermission(context: Context): Boolean {
            if (BuildConfig.IS_PLAY) return false
            val perm = if (Build.VERSION.SDK_INT >= 33) Manifest.permission.READ_MEDIA_IMAGES
            else Manifest.permission.READ_EXTERNAL_STORAGE
            return ContextCompat.checkSelfPermission(context, perm) == PackageManager.PERMISSION_GRANTED
        }

        fun initPhotoWatermark(context: Context) {
            var maxId = 0L
            val nowSec = System.currentTimeMillis() / 1000L
            if (hasPhotoPermission(context)) {
                runCatching {
                    context.contentResolver.query(
                        MediaStore.Images.Media.EXTERNAL_CONTENT_URI,
                        arrayOf(MediaStore.Images.Media._ID),
                        null, null,
                        "${MediaStore.Images.Media._ID} DESC"
                    )?.use { if (it.moveToFirst()) maxId = it.getLong(0) }
                }
            }
            Drop.setPhotoWatermark(context, maxId, nowSec)
        }

        fun sync(context: Context) {
            val need = Drop.laptop != null && (Drop.bgReceiveState.value || (Drop.photoSyncState.value && hasPhotoPermission(context)))
            val i = Intent(context, SyncService::class.java)
            if (need) {
                runCatching { context.startForegroundService(i) }
            } else {
                context.stopService(i)
            }
        }
    }
}
