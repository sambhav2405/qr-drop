package com.sambhavjain.qrdrop

import android.app.PendingIntent
import android.appwidget.AppWidgetManager
import android.appwidget.AppWidgetProvider
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.widget.RemoteViews

/** Home screen widget: connection status, sync flags aur 1-tap Scan / Send Clip / Files / Reconnect */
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
            val badge = when {
                laptop != null -> "● ${laptop.name}"
                trustedFirst != null -> "Saved: ${trustedFirst.name}"
                else -> "Offline"
            }

            val flags = buildList {
                if (Drop.bgReceiveState.value) add("Bg Receive On")
                if (Drop.photoSyncState.value) add("Photo Sync On")
                if (Drop.autoClipState.value) add("Auto-Clip On")
            }
            val info = if (flags.isNotEmpty()) flags.joinToString("  •  ") else "Tap Scan QR or send files to laptop"

            val thirdLabel = if (laptop == null && trustedFirst != null) "⚡ Connect" else "📄 Files"
            val thirdAction = if (laptop == null && trustedFirst != null) "reconnect" else "files"

            val views = RemoteViews(context.packageName, R.layout.widget_drop)
            views.setTextViewText(R.id.drop_widget_badge, badge)
            views.setTextViewText(R.id.drop_widget_info, info)
            views.setTextViewText(R.id.drop_btn_third, thirdLabel)

            fun act(req: Int, action: String?): PendingIntent {
                val i = Intent(context, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TOP)
                if (action != null) i.putExtra("widgetAction", action)
                return PendingIntent.getActivity(context, req, i, PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE)
            }
            views.setOnClickPendingIntent(R.id.drop_widget_root, act(0, null))
            views.setOnClickPendingIntent(R.id.drop_btn_scan, act(1, "scan"))
            views.setOnClickPendingIntent(R.id.drop_btn_clip, act(2, "clip"))
            views.setOnClickPendingIntent(R.id.drop_btn_third, act(3, thirdAction))
            manager.updateAppWidget(id, views)
        }
    }
}
