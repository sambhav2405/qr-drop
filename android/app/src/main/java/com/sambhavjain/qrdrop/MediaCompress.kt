package com.sambhavjain.qrdrop

import android.content.Context
import android.graphics.Bitmap
import android.graphics.ImageDecoder
import android.media.MediaMetadataRetriever
import android.net.Uri
import android.os.Handler
import android.os.Looper
import androidx.media3.common.Effect
import androidx.media3.common.MediaItem
import androidx.media3.common.util.UnstableApi
import androidx.media3.effect.Presentation
import androidx.media3.transformer.Composition
import androidx.media3.transformer.DefaultEncoderFactory
import androidx.media3.transformer.EditedMediaItem
import androidx.media3.transformer.Effects
import androidx.media3.transformer.ExportException
import androidx.media3.transformer.ExportResult
import androidx.media3.transformer.Transformer
import androidx.media3.transformer.VideoEncoderSettings
import java.io.ByteArrayOutputStream
import java.io.File
import java.io.FileOutputStream
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicReference
import java.util.zip.Deflater
import java.util.zip.ZipEntry
import java.util.zip.ZipOutputStream

/**
 * Compresses photos, videos, or documents cleanly so they fit under 20 MB for sharing with AI Agents,
 * and builds clean folder-relative paths when the user chooses to save multiple items inside a folder.
 */
object MediaCompress {
    const val AGENT_MAX_BYTES = 18_500_000L

    fun sanitizeFolderName(raw: String): String {
        val cleaned = raw.trim().replace(Regex("[\\\\/:*?\"<>|]+"), " ").replace(Regex("\\s+"), " ").trim('.').take(48)
        return cleaned.ifBlank { "Shared Files" }
    }

    fun applyFolderRel(items: List<Out>, folderName: String): List<Out> {
        val safe = sanitizeFolderName(folderName)
        return items.map { it.copy(rel = "$safe/${it.label.substringAfterLast('/')}") }
    }

    fun targetVideoBitrate(durationMs: Long, targetBytes: Long): Int {
        val sec = (durationMs / 1000L).coerceAtLeast(1L)
        val totalBps = (targetBytes * 82L / 100L) * 8L / sec
        return (totalBps - 96_000L).coerceIn(320_000L, 4_500_000L).toInt()
    }

    fun compressAllForAgent(
        ctx: Context,
        items: List<Out>,
        maxBytes: Long = AGENT_MAX_BYTES,
        onStatus: (String) -> Unit = {}
    ): List<Out> {
        val dir = File(ctx.cacheDir, "agent_tmp").apply {
            mkdirs()
            listFiles()?.filter { System.currentTimeMillis() - it.lastModified() > 3_600_000L }?.forEach { it.delete() }
        }
        return items.mapIndexed { idx, out ->
            if (out.uri == null) out
            else {
                onStatus("Compressing ${idx + 1}/${items.size}: ${out.label.substringAfterLast('/')}…")
                compressOne(ctx, dir, out, maxBytes)
            }
        }
    }

    private fun mimeOf(ctx: Context, out: Out): String {
        val uri = out.uri ?: return ""
        val byResolver = runCatching { ctx.contentResolver.getType(uri) }.getOrNull().orEmpty()
        if (byResolver.isNotEmpty()) return byResolver.lowercase()
        val ext = out.label.substringAfterLast('.', "").lowercase()
        return when (ext) {
            "jpg", "jpeg", "png", "webp", "heic", "heif", "bmp" -> "image/$ext"
            "mp4", "mov", "mkv", "avi", "webm", "3gp", "m4v" -> "video/$ext"
            else -> ""
        }
    }

    private fun compressOne(ctx: Context, dir: File, out: Out, maxBytes: Long): Out {
        val uri = out.uri ?: return out
        val mime = mimeOf(ctx, out)
        return when {
            mime.startsWith("image/") -> compressImage(ctx, dir, out, uri, maxBytes)
            mime.startsWith("video/") -> compressVideo(ctx, dir, out, uri, maxBytes)
            else -> compressGeneric(ctx, dir, out, uri, maxBytes)
        }
    }

    private fun preserveRel(out: Out, newFileName: String): String? =
        out.rel?.let { old ->
            val parent = old.replace('\\', '/').substringBeforeLast('/', "")
            if (parent.isEmpty()) newFileName else "$parent/$newFileName"
        }

    private fun compressImage(ctx: Context, dir: File, out: Out, uri: Uri, maxBytes: Long): Out {
        // Keep tiny already-small JPEGs (< 1.5 MB) fast, otherwise optimize cleanly < 20 MB (aiming <= 3 MB for instant agent upload)
        val agentPhotoGoal = minOf(maxBytes, 3_500_000L)
        if (out.size in 1..agentPhotoGoal && out.label.lowercase().let { it.endsWith(".jpg") || it.endsWith(".jpeg") }) {
            return out
        }
        val bmp = runCatching {
            val src = ImageDecoder.createSource(ctx.contentResolver, uri)
            ImageDecoder.decodeBitmap(src) { decoder, info, _ ->
                decoder.allocator = ImageDecoder.ALLOCATOR_SOFTWARE
                val maxSide = maxOf(info.size.width, info.size.height)
                if (maxSide > 2048) {
                    val scale = 2048f / maxSide
                    decoder.setTargetSize((info.size.width * scale).toInt().coerceAtLeast(1), (info.size.height * scale).toInt().coerceAtLeast(1))
                }
            }
        }.getOrNull() ?: return out

        var curBmp = bmp
        return try {
            var encoded: ByteArray? = null
            for (scalePass in 0..2) {
                if (scalePass > 0) {
                    val nw = (curBmp.width * 0.72f).toInt().coerceAtLeast(320)
                    val nh = (curBmp.height * 0.72f).toInt().coerceAtLeast(320)
                    val scaled = Bitmap.createScaledBitmap(curBmp, nw, nh, true)
                    if (curBmp !== bmp) curBmp.recycle()
                    curBmp = scaled
                }
                for (q in listOf(84, 72, 58, 45)) {
                    val baos = ByteArrayOutputStream()
                    curBmp.compress(Bitmap.CompressFormat.JPEG, q, baos)
                    val bytes = baos.toByteArray()
                    encoded = bytes
                    if (bytes.size <= maxBytes && (bytes.size <= agentPhotoGoal || scalePass >= 1)) break
                }
                if (encoded != null && encoded.size <= maxBytes && encoded.size <= agentPhotoGoal) break
            }
            val finalBytes = encoded ?: return out
            if (out.size in 1..maxBytes && finalBytes.size >= out.size) return out
            val base = out.label.substringAfterLast('/').substringBeforeLast('.').ifBlank { "photo" }
            val newName = "${base}.jpg"
            val dest = File(dir, "ag_${System.nanoTime()}_$newName")
            dest.writeBytes(finalBytes)
            out.copy(
                label = out.rel?.let { preserveRel(out, newName) } ?: newName,
                uri = Uri.fromFile(dest),
                size = dest.length(),
                rel = preserveRel(out, newName)
            )
        } finally {
            if (curBmp !== bmp) curBmp.recycle()
            bmp.recycle()
        }
    }

    @androidx.annotation.OptIn(UnstableApi::class)
    private fun compressVideo(ctx: Context, dir: File, out: Out, uri: Uri, maxBytes: Long): Out {
        if (out.size in 1..maxBytes) return out
        var durationMs = 15_000L
        runCatching {
            val mmr = MediaMetadataRetriever()
            mmr.setDataSource(ctx, uri)
            durationMs = mmr.extractMetadata(MediaMetadataRetriever.METADATA_KEY_DURATION)?.toLongOrNull() ?: 15_000L
            mmr.release()
        }
        val bitrate = targetVideoBitrate(durationMs, maxBytes)
        val targetHeight = if (bitrate < 1_000_000) 480 else 720
        val base = out.label.substringAfterLast('/').substringBeforeLast('.').ifBlank { "video" }
        val newName = "${base}.mp4"
        val dest = File(dir, "ag_${System.nanoTime()}_$newName")

        val latch = CountDownLatch(1)
        val err = AtomicReference<Throwable?>(null)
        Handler(Looper.getMainLooper()).post {
            try {
                val videoSettings = VideoEncoderSettings.Builder().setBitrate(bitrate).build()
                val encoderFactory = DefaultEncoderFactory.Builder(ctx).setRequestedVideoEncoderSettings(videoSettings).build()
                val effects = listOf<Effect>(Presentation.createForHeight(targetHeight))
                val edited = EditedMediaItem.Builder(MediaItem.fromUri(uri))
                    .setEffects(Effects(emptyList(), effects))
                    .build()
                val transformer = Transformer.Builder(ctx)
                    .setEncoderFactory(encoderFactory)
                    .addListener(object : Transformer.Listener {
                        override fun onCompleted(composition: Composition, exportResult: ExportResult) {
                            latch.countDown()
                        }

                        override fun onError(composition: Composition, exportResult: ExportResult, exportException: ExportException) {
                            err.set(exportException)
                            latch.countDown()
                        }
                    })
                    .build()
                transformer.start(edited, dest.absolutePath)
            } catch (t: Throwable) {
                err.set(t)
                latch.countDown()
            }
        }
        latch.await(180, TimeUnit.SECONDS)
        if (err.get() != null || !dest.exists() || dest.length() == 0L) {
            dest.delete()
            return compressGeneric(ctx, dir, out, uri, maxBytes)
        }
        return if (dest.length() <= maxBytes) {
            out.copy(
                label = out.rel?.let { preserveRel(out, newName) } ?: newName,
                uri = Uri.fromFile(dest),
                size = dest.length(),
                rel = preserveRel(out, newName)
            )
        } else {
            // Keep smaller file even if tight
            if (out.size < 0 || dest.length() < out.size) {
                out.copy(
                    label = out.rel?.let { preserveRel(out, newName) } ?: newName,
                    uri = Uri.fromFile(dest),
                    size = dest.length(),
                    rel = preserveRel(out, newName)
                )
            } else {
                dest.delete()
                out
            }
        }
    }

    private fun compressGeneric(ctx: Context, dir: File, out: Out, uri: Uri, maxBytes: Long): Out {
        if (out.size in 1..maxBytes) return out
        val rawName = out.label.substringAfterLast('/')
        val zipName = "${rawName}.zip"
        val dest = File(dir, "ag_${System.nanoTime()}_$zipName")
        return try {
            ZipOutputStream(FileOutputStream(dest)).use { zos ->
                zos.setLevel(Deflater.BEST_COMPRESSION)
                zos.putNextEntry(ZipEntry(rawName))
                ctx.contentResolver.openInputStream(uri)!!.use { it.copyTo(zos) }
                zos.closeEntry()
            }
            if (dest.length() in 1..maxBytes || (out.size > 0 && dest.length() < out.size)) {
                out.copy(
                    label = out.rel?.let { preserveRel(out, zipName) } ?: zipName,
                    uri = Uri.fromFile(dest),
                    size = dest.length(),
                    rel = preserveRel(out, zipName)
                )
            } else {
                dest.delete()
                out
            }
        } catch (_: Throwable) {
            dest.delete()
            out
        }
    }
}
