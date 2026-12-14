package com.sambhavjain.qrdrop

import android.app.Activity
import android.app.Dialog
import android.app.DownloadManager
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.Color
import android.graphics.Typeface
import android.graphics.drawable.ColorDrawable
import android.graphics.drawable.GradientDrawable
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.os.Handler
import android.os.Looper
import android.provider.Settings
import android.util.TypedValue
import android.view.Gravity
import android.view.View
import android.view.Window
import android.widget.LinearLayout
import android.widget.ProgressBar
import android.widget.ScrollView
import android.widget.TextView
import android.widget.Toast
import org.json.JSONObject
import java.net.HttpURLConnection
import java.net.URL
import java.util.concurrent.atomic.AtomicBoolean
import kotlin.concurrent.thread

/**
 * Checks GitHub releases whenever the app opens/resumes (max once per 10 min)
 * and shows a clean rounded update card with release notes and live download progress.
 */
object Updater {
    private const val OWNER = "sambhav2405"
    private const val EVERY = 10 * 60 * 1000L
    private const val SNOOZE = 12 * 60 * 60 * 1000L
    private val inFlight = AtomicBoolean(false)
    @Volatile private var dialogShowing = false

    fun check(activity: Activity, repo: String, asset: String, byHand: Boolean = false) {
        val app = activity.applicationContext
        val prefs = app.getSharedPreferences("updater", Context.MODE_PRIVATE)
        val now = System.currentTimeMillis()
        if (!byHand && now - prefs.getLong("asked", 0) < EVERY) return
        if (dialogShowing) return
        if (!inFlight.compareAndSet(false, true)) return
        if (byHand) Toast.makeText(app, "Checking for update…", Toast.LENGTH_SHORT).show()

        thread {
            try {
                val link = URL("https://api.github.com/repos/$OWNER/$repo/releases/latest").openConnection() as HttpURLConnection
                link.connectTimeout = 10_000
                link.readTimeout = 10_000
                link.setRequestProperty("Accept", "application/vnd.github+json")
                link.setRequestProperty("User-Agent", "app-updater")
                if (link.responseCode != 200) {
                    if (byHand) Handler(Looper.getMainLooper()).post { Toast.makeText(app, "Could not check (${link.responseCode})", Toast.LENGTH_SHORT).show() }
                    return@thread
                }
                val release = JSONObject(link.inputStream.bufferedReader().use { it.readText() })
                prefs.edit().putLong("asked", System.currentTimeMillis()).apply()
                val latest = release.getString("tag_name").removePrefix("v")
                val mine = app.packageManager.getPackageInfo(app.packageName, 0).versionName ?: return@thread
                if (!newer(latest, mine)) {
                    if (byHand) Handler(Looper.getMainLooper()).post { Toast.makeText(app, "You have the latest version (v$mine)", Toast.LENGTH_SHORT).show() }
                    return@thread
                }
                if (!byHand) {
                    val snoozedVer = prefs.getString("laterVer", "")
                    val snoozedAt = prefs.getLong("laterAt", 0L)
                    if (snoozedVer == latest && System.currentTimeMillis() - snoozedAt < SNOOZE) return@thread
                }
                val files = release.getJSONArray("assets")
                val url = (0 until files.length()).map { files.getJSONObject(it) }
                    .firstOrNull { it.getString("name") == asset }?.getString("browser_download_url") ?: return@thread
                val notes = cleanNotes(release.optString("body", ""))

                Handler(Looper.getMainLooper()).post {
                    if (activity.isFinishing || activity.isDestroyed || dialogShowing) return@post
                    showPopup(activity, prefs, latest, mine, url, "$latest-$asset", notes)
                }
            } catch (_: Exception) {
                if (byHand) Handler(Looper.getMainLooper()).post { Toast.makeText(app, "Could not check. Is internet on?", Toast.LENGTH_SHORT).show() }
            } finally {
                inFlight.set(false)
            }
        }
    }

    /** Background check: posts a system notification once per release when an update is ready. */
    fun notifyIfAvailable(ctx: Context, repo: String, asset: String) {
        val app = ctx.applicationContext
        val prefs = app.getSharedPreferences("updater", Context.MODE_PRIVATE)
        val now = System.currentTimeMillis()
        if (now - prefs.getLong("bgAsked", 0L) < 6 * 60 * 60 * 1000L) return
        if (Build.VERSION.SDK_INT >= 33 && app.checkSelfPermission(android.Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED) return
        if (!inFlight.compareAndSet(false, true)) return
        thread {
            try {
                val link = URL("https://api.github.com/repos/$OWNER/$repo/releases/latest").openConnection() as HttpURLConnection
                link.connectTimeout = 8_000
                link.readTimeout = 8_000
                link.setRequestProperty("Accept", "application/vnd.github+json")
                link.setRequestProperty("User-Agent", "app-updater")
                if (link.responseCode != 200) return@thread
                val release = JSONObject(link.inputStream.bufferedReader().use { it.readText() })
                prefs.edit().putLong("bgAsked", System.currentTimeMillis()).apply()
                val latest = release.getString("tag_name").removePrefix("v")
                val mine = app.packageManager.getPackageInfo(app.packageName, 0).versionName ?: return@thread
                if (!newer(latest, mine) || prefs.getString("notifiedVer", "") == latest) return@thread
                val files = release.getJSONArray("assets")
                val hasAsset = (0 until files.length()).any { files.getJSONObject(it).getString("name") == asset }
                if (!hasAsset) return@thread
                prefs.edit().putString("notifiedVer", latest).apply()
                val nm = app.getSystemService(NotificationManager::class.java)
                nm.createNotificationChannel(NotificationChannel("updates", "App updates", NotificationManager.IMPORTANCE_DEFAULT))
                val open = PendingIntent.getActivity(app, 707, Intent(app, MainActivity::class.java), PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE)
                val note = Notification.Builder(app, "updates")
                    .setSmallIcon(R.drawable.ic_note)
                    .setContentTitle("QR Drop v$latest available")
                    .setContentText("Tap to update in-app (currently v$mine)")
                    .setContentIntent(open)
                    .setAutoCancel(true)
                    .build()
                nm.notify(707, note)
            } catch (_: Exception) {
            } finally {
                inFlight.set(false)
            }
        }
    }

    private fun cleanNotes(raw: String): String {
        val cleaned = raw.lines()
            .map { it.trim().removePrefix("### ").removePrefix("## ").removePrefix("# ") }
            .filter { it.isNotEmpty() }
            .joinToString("\n")
        return if (cleaned.length > 360) cleaned.take(360) + "…" else cleaned
    }

    private fun newer(a: String, b: String): Boolean {
        val x = a.split('.').map { it.toIntOrNull() ?: 0 }
        val y = b.split('.').map { it.toIntOrNull() ?: 0 }
        for (i in 0 until maxOf(x.size, y.size)) {
            val d = x.getOrElse(i) { 0 } - y.getOrElse(i) { 0 }
            if (d != 0) return d > 0
        }
        return false
    }

    private fun showPopup(
        activity: Activity,
        prefs: android.content.SharedPreferences,
        latest: String,
        mine: String,
        url: String,
        apkName: String,
        notes: String
    ) {
        dialogShowing = true
        val app = activity.applicationContext
        val appLabel = runCatching { activity.applicationInfo.loadLabel(app.packageManager).toString() }.getOrDefault("App")
        val dm = activity.resources.displayMetrics
        fun dp(v: Int) = TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_DIP, v.toFloat(), dm).toInt()
        fun rounded(fill: Int, radiusDp: Int, strokeColor: Int = 0, strokeDp: Int = 0) = GradientDrawable().apply {
            setColor(fill)
            cornerRadius = dp(radiusDp).toFloat()
            if (strokeDp > 0) setStroke(dp(strokeDp), strokeColor)
        }

        val dlg = Dialog(activity)
        dlg.requestWindowFeature(Window.FEATURE_NO_TITLE)
        dlg.setCanceledOnTouchOutside(true)

        val root = LinearLayout(activity).apply {
            orientation = LinearLayout.VERTICAL
            background = rounded(Color.parseColor("#FFF8F1"), 26, Color.parseColor("#F5C7B8"), 1)
            setPadding(dp(22), dp(20), dp(22), dp(20))
        }

        root.addView(TextView(activity).apply {
            text = "✨"
            textSize = 30f
            gravity = Gravity.CENTER
        })

        root.addView(TextView(activity).apply {
            text = "New $appLabel Update"
            textSize = 20f
            setTypeface(null, Typeface.BOLD)
            setTextColor(Color.parseColor("#F2674A"))
            gravity = Gravity.CENTER
            setPadding(0, dp(4), 0, dp(8))
        })

        val verRow = LinearLayout(activity).apply { gravity = Gravity.CENTER }
        verRow.addView(TextView(activity).apply {
            text = "v$latest  •  Installed v$mine"
            textSize = 12f
            setTypeface(null, Typeface.BOLD)
            setTextColor(Color.parseColor("#114E40"))
            background = rounded(Color.parseColor("#CDF3E9"), 50)
            setPadding(dp(12), dp(5), dp(12), dp(5))
        })
        root.addView(verRow)

        if (notes.isNotEmpty()) {
            val noteBox = ScrollView(activity).apply {
                background = rounded(Color.parseColor("#FFF0E5"), 16)
                setPadding(dp(12), dp(10), dp(12), dp(10))
                addView(TextView(activity).apply {
                    text = notes
                    textSize = 12.5f
                    setTextColor(Color.parseColor("#4A2A22"))
                    setLineSpacing(dp(2).toFloat(), 1f)
                })
            }
            val lp = LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT).apply {
                topMargin = dp(12)
                height = minOf(dp(135), dm.heightPixels / 4)
            }
            root.addView(noteBox, lp)
        }

        val info = TextView(activity).apply {
            text = "Your data & settings stay completely safe."
            textSize = 12f
            setTextColor(Color.parseColor("#8A6A5E"))
            gravity = Gravity.CENTER
            setPadding(0, dp(10), 0, dp(6))
        }
        root.addView(info)

        val progBar = ProgressBar(activity, null, android.R.attr.progressBarStyleHorizontal).apply {
            max = 100
            progress = 0
            visibility = View.GONE
        }
        val progLp = LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, dp(8)).apply { topMargin = dp(4) }
        root.addView(progBar, progLp)

        val btnRow = LinearLayout(activity).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER
            setPadding(0, dp(14), 0, 0)
        }

        lateinit var btnLater: TextView
        lateinit var btnUpdate: TextView

        btnLater = TextView(activity).apply {
            text = "Later"
            textSize = 14f
            setTypeface(null, Typeface.BOLD)
            setTextColor(Color.parseColor("#4A2A22"))
            background = rounded(Color.parseColor("#FFDACE"), 50)
            gravity = Gravity.CENTER
            setPadding(dp(16), dp(11), dp(16), dp(11))
            setOnClickListener {
                prefs.edit().putString("laterVer", latest).putLong("laterAt", System.currentTimeMillis()).apply()
                dlg.dismiss()
            }
        }
        btnUpdate = TextView(activity).apply {
            text = "Update Now"
            textSize = 14f
            setTypeface(null, Typeface.BOLD)
            setTextColor(Color.WHITE)
            background = rounded(Color.parseColor("#F2674A"), 50)
            gravity = Gravity.CENTER
            setPadding(dp(18), dp(11), dp(18), dp(11))
            setOnClickListener {
                btnLater.isEnabled = false
                btnUpdate.isEnabled = false
                btnLater.alpha = 0.5f
                btnUpdate.text = "Starting…"
                progBar.visibility = View.VISIBLE
                dlg.setCancelable(false)
                download(activity, url, apkName, progBar, info, btnUpdate, dlg) {
                    btnLater.isEnabled = true
                    btnUpdate.isEnabled = true
                    btnLater.alpha = 1f
                    btnUpdate.text = "Retry"
                    dlg.setCancelable(true)
                }
            }
        }

        btnRow.addView(btnLater, LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f).apply { rightMargin = dp(8) })
        btnRow.addView(btnUpdate, LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1.3f))
        root.addView(btnRow)

        dlg.setContentView(root)
        dlg.setOnDismissListener { dialogShowing = false }
        dlg.window?.apply {
            setBackgroundDrawable(ColorDrawable(Color.TRANSPARENT))
            setLayout(minOf(dm.widthPixels - dp(40), dp(400)), LinearLayout.LayoutParams.WRAP_CONTENT)
        }
        dlg.show()
    }

    private fun download(
        activity: Activity,
        url: String,
        name: String,
        bar: ProgressBar,
        status: TextView,
        btn: TextView,
        dlg: Dialog,
        onError: () -> Unit
    ) {
        val app = activity.applicationContext
        val manager = app.getSystemService(Context.DOWNLOAD_SERVICE) as DownloadManager
        app.getExternalFilesDir(Environment.DIRECTORY_DOWNLOADS)?.listFiles()?.forEach { if (it.name.endsWith(".apk")) it.delete() }
        val id = manager.enqueue(
            DownloadManager.Request(Uri.parse(url))
                .setTitle(name)
                .setMimeType("application/vnd.android.package-archive")
                .setNotificationVisibility(DownloadManager.Request.VISIBILITY_VISIBLE_NOTIFY_COMPLETED)
                .setDestinationInExternalFilesDir(app, Environment.DIRECTORY_DOWNLOADS, name)
        )
        val handler = Handler(Looper.getMainLooper())
        handler.post(object : Runnable {
            override fun run() {
                val cursor = manager.query(DownloadManager.Query().setFilterById(id)) ?: return
                var st = DownloadManager.STATUS_FAILED
                var done = 0L
                var total = 0L
                cursor.use {
                    if (it.moveToFirst()) {
                        st = it.getInt(it.getColumnIndexOrThrow(DownloadManager.COLUMN_STATUS))
                        done = it.getLong(it.getColumnIndexOrThrow(DownloadManager.COLUMN_BYTES_DOWNLOADED_SO_FAR))
                        total = it.getLong(it.getColumnIndexOrThrow(DownloadManager.COLUMN_TOTAL_SIZE_BYTES))
                    }
                }
                when (st) {
                    DownloadManager.STATUS_SUCCESSFUL -> {
                        bar.progress = 100
                        status.text = "Download ready — opening installer…"
                        if (dlg.isShowing && !activity.isFinishing && !activity.isDestroyed) dlg.dismiss()
                        if (Build.VERSION.SDK_INT >= 26 && !app.packageManager.canRequestPackageInstalls()) {
                            Toast.makeText(app, "Allow 'Install unknown apps' for QR Drop, then tap Update Now again", Toast.LENGTH_LONG).show()
                            try {
                                activity.startActivity(Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, Uri.parse("package:${app.packageName}")))
                            } catch (_: Exception) { }
                            return
                        }
                        try {
                            activity.startActivity(
                                Intent(Intent.ACTION_VIEW)
                                    .setDataAndType(manager.getUriForDownloadedFile(id), "application/vnd.android.package-archive")
                                    .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
                            )
                        } catch (_: Exception) {
                            Toast.makeText(app, "Open the downloaded APK from Downloads to install", Toast.LENGTH_LONG).show()
                        }
                    }
                    DownloadManager.STATUS_FAILED -> {
                        status.text = "Download failed. Check internet & retry."
                        onError()
                    }
                    else -> {
                        val pct = if (total > 0) ((done * 100) / total).toInt().coerceIn(0, 99) else 0
                        bar.progress = pct
                        btn.text = if (pct > 0) "$pct%" else "Downloading…"
                        status.text = if (pct > 0) "Downloading update… $pct%" else "Connecting to GitHub…"
                        handler.postDelayed(this, 350)
                    }
                }
            }
        })
    }
}
