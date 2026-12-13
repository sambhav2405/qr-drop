package com.sambhavjain.qrdrop

import android.app.Activity
import android.app.AlertDialog
import android.app.DownloadManager
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Environment
import android.os.Handler
import android.os.Looper
import android.widget.Toast
import org.json.JSONObject
import java.net.HttpURLConnection
import java.net.URL
import kotlin.concurrent.thread

/**
 * Updates for an app that is not on the Play Store. Now and then it asks GitHub for the newest release of this app;
 * if it is newer than the installed one, the person is asked, the APK is downloaded and Android's installer opens.
 * Android only accepts it if it is signed with the same key as the installed app. Nothing about the phone is sent.
 */
object Updater {
    private const val OWNER = "sambhav2405"
    private const val EVERY = 6 * 60 * 60 * 1000L

    fun check(activity: Activity, repo: String, asset: String, byHand: Boolean = false) {
        val app = activity.applicationContext
        val prefs = app.getSharedPreferences("updater", Context.MODE_PRIVATE)
        if (!byHand && System.currentTimeMillis() - prefs.getLong("asked", 0) < EVERY) return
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
                    if (byHand) Handler(Looper.getMainLooper()).post { Toast.makeText(app, "You have the latest version ($mine)", Toast.LENGTH_SHORT).show() }
                    return@thread
                }
                val files = release.getJSONArray("assets")
                val url = (0 until files.length()).map { files.getJSONObject(it) }
                    .firstOrNull { it.getString("name") == asset }?.getString("browser_download_url") ?: return@thread
                Handler(Looper.getMainLooper()).post {
                    if (activity.isFinishing || activity.isDestroyed) return@post
                    AlertDialog.Builder(activity, android.R.style.Theme_DeviceDefault_Dialog_Alert)
                        .setTitle("Update available")
                        .setMessage("Version $latest is ready (you have $mine). Your data stays as it is.")
                        .setPositiveButton("Update") { _, _ -> download(activity, url, "$latest-$asset") }
                        .setNegativeButton("Later", null)
                        .show()
                }
            } catch (_: Exception) {
                if (byHand) Handler(Looper.getMainLooper()).post { Toast.makeText(app, "Could not check. Is internet on?", Toast.LENGTH_SHORT).show() }
            }
        }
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

    private fun download(activity: Activity, url: String, name: String) {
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
        Toast.makeText(app, "Downloading the update…", Toast.LENGTH_LONG).show()
        val handler = Handler(Looper.getMainLooper())
        handler.post(object : Runnable {
            override fun run() {
                val cursor = manager.query(DownloadManager.Query().setFilterById(id)) ?: return
                val status = cursor.use { if (it.moveToFirst()) it.getInt(it.getColumnIndexOrThrow(DownloadManager.COLUMN_STATUS)) else DownloadManager.STATUS_FAILED }
                when (status) {
                    DownloadManager.STATUS_SUCCESSFUL -> try {
                        activity.startActivity(
                            Intent(Intent.ACTION_VIEW)
                                .setDataAndType(manager.getUriForDownloadedFile(id), "application/vnd.android.package-archive")
                                .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
                        )
                    } catch (_: Exception) {
                        Toast.makeText(app, "Open the downloaded file from Downloads to install it", Toast.LENGTH_LONG).show()
                    }
                    DownloadManager.STATUS_FAILED -> Toast.makeText(app, "Download failed. Try again later.", Toast.LENGTH_LONG).show()
                    else -> handler.postDelayed(this, 800)
                }
            }
        })
    }
}
