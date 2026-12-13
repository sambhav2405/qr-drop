package com.sambhavjain.qrdrop

import android.app.PendingIntent
import android.appwidget.AppWidgetManager
import android.appwidget.AppWidgetProvider
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.widget.RemoteViews

/** 4x2 home screen widget: live status, sync summary & direct Scan / Clip / Files actions without opening app. */
class DropWidget : AppWidgetProvider() {
    override fun onUpdate(context: Context, manager: AppWidgetManager, ids: IntArray) {
        for (id in ids) render(context, manager, id)
    }

    companion object {
        fun updateAll(context: Context) {
            val manager = AppWidgetManager.getInstance(context) ?: return
            val ids = manager.getAppWidgetIds(ComponentName(context, DropWidget::class.java))
            if (ids.isEmpty()) return
            for (id in ids) render(context, manager, id)
        }

        private fun render(context: Context, manager: AppWidgetManager, id: Int) {
            Drop.load(context)
            Drop.loadAuto(context)
            val laptop = Drop.laptop
            val trustedFirst = Drop.trusted.firstOrNull()
            val usbOn = Net.isUsbPlugged(context)

            val badge = when {
                laptop != null && usbOn -> "🔌 ${laptop.name}"
                laptop != null -> "● ${laptop.name}"
                trustedFirst != null -> "⚡ ${trustedFirst.name}"
                else -> "Offline"
            }

            val flags = buildList {
                if (usbOn) add("USB Ready")
                if (Drop.cloudRelayState.value) add("Relay On")
                if (Drop.bgReceiveState.value) add("Bg Receive")
                if (Drop.photoSyncState.value) add("Photo Sync")
            }
            val info = when {
                flags.isNotEmpty() -> flags.joinToString("  •  ")
                laptop != null -> "Tap Clip to paste & send, or Files to upload"
                else -> "Tap Scan to pair laptop  •  Clip sends right away"
            }

            val views = RemoteViews(context.packageName, R.layout.widget_drop)
            views.setTextViewText(R.id.drop_widget_badge, badge)
            views.setTextViewText(R.id.drop_widget_info, info)

            fun openApp(req: Int): PendingIntent {
                val i = Intent(context, MainActivity::class.java)
                    .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TOP)
                return PendingIntent.getActivity(context, req, i, PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE)
            }

            fun direct(req: Int, action: String): PendingIntent {
                val i = Intent(context, WidgetActionActivity::class.java)
                    .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TOP or Intent.FLAG_ACTIVITY_NO_ANIMATION)
                    .putExtra("widgetAction", action)
                return PendingIntent.getActivity(context, req, i, PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE)
            }

            views.setOnClickPendingIntent(R.id.drop_widget_root, openApp(0))
            views.setOnClickPendingIntent(
                R.id.drop_widget_badge,
                if (laptop == null && trustedFirst != null) direct(4, "reconnect") else openApp(5)
            )
            views.setOnClickPendingIntent(R.id.drop_btn_scan, direct(1, "scan"))
            views.setOnClickPendingIntent(R.id.drop_btn_clip, direct(2, "clip"))
            views.setOnClickPendingIntent(R.id.drop_btn_third, direct(3, "files"))
            manager.updateAppWidget(id, views)
        }
    }
}
