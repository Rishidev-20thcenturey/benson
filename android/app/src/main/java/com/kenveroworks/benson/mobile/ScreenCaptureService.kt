package com.kenveroworks.benson.mobile

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Paint
import android.graphics.PixelFormat
import android.graphics.RectF
import android.hardware.display.DisplayManager
import android.hardware.display.VirtualDisplay
import android.media.Image
import android.media.ImageReader
import android.media.projection.MediaProjection
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Handler
import android.os.HandlerThread
import android.os.IBinder
import android.util.Base64
import android.util.DisplayMetrics
import android.view.WindowManager
import java.io.ByteArrayOutputStream
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit

/** Foreground, user-approved Android screen projection. It is stopped explicitly or by the system. */
class ScreenCaptureService : Service() {
    private var projection: MediaProjection? = null
    private var virtualDisplay: VirtualDisplay? = null
    private var reader: ImageReader? = null
    private var worker: HandlerThread? = null
    private var workerHandler: Handler? = null
    private val captureLock = Any()
    private var pendingCapture: ((String?) -> Unit)? = null

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (intent?.action == ACTION_STOP) {
            stopSelf()
            return START_NOT_STICKY
        }
        if (projection != null) return START_STICKY
        val resultCode = intent?.getIntExtra(EXTRA_RESULT_CODE, Int.MIN_VALUE) ?: Int.MIN_VALUE
        val resultData: Intent? = if (Build.VERSION.SDK_INT >= 33) {
            intent?.getParcelableExtra(EXTRA_RESULT_DATA, Intent::class.java)
        } else {
            @Suppress("DEPRECATION")
            intent?.getParcelableExtra<Intent>(EXTRA_RESULT_DATA)
        }
        if (resultCode == Int.MIN_VALUE || resultData == null) {
            stopSelf()
            return START_NOT_STICKY
        }
        startProjectionForeground()
        try {
            val manager = getSystemService(Context.MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
            projection = manager.getMediaProjection(resultCode, resultData)
            val p = projection ?: throw IllegalStateException("Screen sharing did not start")
            p.registerCallback(object : MediaProjection.Callback() {
                override fun onStop() { stopSelf() }
            }, Handler(mainLooper))
            startVirtualDisplay(p)
            current = this
        } catch (_: Exception) {
            stopSelf()
        }
        return START_NOT_STICKY
    }

    private fun startProjectionForeground() {
        val channelId = "benson_screen_sharing"
        if (Build.VERSION.SDK_INT >= 26) {
            val channel = NotificationChannel(channelId, "Benson screen sharing", NotificationManager.IMPORTANCE_LOW)
            (getSystemService(NOTIFICATION_SERVICE) as NotificationManager).createNotificationChannel(channel)
        }
        val stopIntent = PendingIntent.getService(
            this, 1, Intent(this, ScreenCaptureService::class.java).setAction(ACTION_STOP),
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )
        val notification = if (Build.VERSION.SDK_INT >= 26) {
            Notification.Builder(this, channelId)
        } else {
            @Suppress("DEPRECATION") Notification.Builder(this)
        }.setSmallIcon(android.R.drawable.ic_menu_view)
            .setContentTitle("Benson screen sharing is active")
            .setContentText("Tap Stop when you are done. Android shows a persistent screen-sharing indicator.")
            .setOngoing(true)
            .addAction(Notification.Action.Builder(
                android.graphics.drawable.Icon.createWithResource(this, android.R.drawable.ic_media_pause),
                "Stop", stopIntent
            ).build())
            .build()
        if (Build.VERSION.SDK_INT >= 29) {
            startForeground(NOTIFICATION_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION)
        } else {
            startForeground(NOTIFICATION_ID, notification)
        }
    }

    private fun startVirtualDisplay(p: MediaProjection) {
        val metrics = DisplayMetrics()
        @Suppress("DEPRECATION")
        (getSystemService(WINDOW_SERVICE) as WindowManager).defaultDisplay.getRealMetrics(metrics)
        val maxEdge = 1440
        val scale = minOf(1f, maxEdge.toFloat() / maxOf(metrics.widthPixels, metrics.heightPixels))
        val width = (metrics.widthPixels * scale).toInt().coerceAtLeast(1)
        val height = (metrics.heightPixels * scale).toInt().coerceAtLeast(1)
        val density = (metrics.densityDpi * scale).toInt().coerceAtLeast(1)
        worker = HandlerThread("BensonScreenFrames").apply { start() }
        workerHandler = Handler(worker!!.looper)
        reader = ImageReader.newInstance(width, height, PixelFormat.RGBA_8888, 3).also { imageReader ->
            imageReader.setOnImageAvailableListener({ source ->
                val image = try { source.acquireLatestImage() } catch (_: Exception) { null } ?: return@setOnImageAvailableListener
                val callback = synchronized(captureLock) { pendingCapture.also { pendingCapture = null } }
                if (callback != null) {
                    val encoded = try { image.toJpegBase64(width, height) } catch (_: Exception) { null }
                    callback(encoded)
                }
                image.close()
            }, workerHandler)
        }
        virtualDisplay = p.createVirtualDisplay(
            "BensonMobileScreen", width, height, density,
            DisplayManager.VIRTUAL_DISPLAY_FLAG_AUTO_MIRROR,
            reader!!.surface, null, workerHandler
        )
    }

    /** Wait for the next projected frame. Called from the networking worker, never the UI thread. */
    fun captureJpegBase64(timeoutSeconds: Long = 5): String? {
        if (projection == null || reader == null || BensonAccessibilityService.current() == null) return null
        if (BensonAccessibilityService.current()?.isPrivacyProtectedForeground() == true) return null
        val latch = CountDownLatch(1)
        var result: String? = null
        synchronized(captureLock) {
            if (pendingCapture != null) return null
            pendingCapture = { value -> result = value; latch.countDown() }
        }
        return try { if (latch.await(timeoutSeconds, TimeUnit.SECONDS)) result else null }
        finally { synchronized(captureLock) { if (latch.count > 0) pendingCapture = null } }
    }

    private fun Image.toJpegBase64(expectedWidth: Int, expectedHeight: Int): String {
        val plane = planes.first()
        val buffer = plane.buffer
        val pixelStride = plane.pixelStride
        val rowStride = plane.rowStride
        val paddedWidth = rowStride / pixelStride
        val paddedBitmap = Bitmap.createBitmap(paddedWidth, height, Bitmap.Config.ARGB_8888)
        buffer.rewind()
        paddedBitmap.copyPixelsFromBuffer(buffer)
        val cropped = Bitmap.createBitmap(paddedBitmap, 0, 0, minOf(width, expectedWidth), minOf(height, expectedHeight))
        val outputBitmap = if (cropped.width > 1280 || cropped.height > 1280) {
            val scale = minOf(1280f / cropped.width, 1280f / cropped.height)
            Bitmap.createScaledBitmap(cropped, (cropped.width * scale).toInt(), (cropped.height * scale).toInt(), true)
        } else cropped
        // Mask password / passcode / card-security fields before any frame leaves the device.
        val maskPaint = Paint().apply { color = android.graphics.Color.BLACK; style = Paint.Style.FILL }
        val canvas = Canvas(outputBitmap)
        BensonAccessibilityService.current()?.sensitiveBoundsNormalized()?.forEach { box: RectF ->
            val mask = RectF(box.left * outputBitmap.width, box.top * outputBitmap.height,
                box.right * outputBitmap.width, box.bottom * outputBitmap.height)
            val pad = maxOf(5f, outputBitmap.width * 0.008f)
            mask.inset(-pad, -pad)
            canvas.drawRect(mask, maskPaint)
        }
        val bytes = ByteArrayOutputStream()
        outputBitmap.compress(Bitmap.CompressFormat.JPEG, 68, bytes)
        if (outputBitmap !== cropped) outputBitmap.recycle()
        if (cropped !== paddedBitmap) cropped.recycle()
        paddedBitmap.recycle()
        return Base64.encodeToString(bytes.toByteArray(), Base64.NO_WRAP)
    }

    override fun onDestroy() {
        if (current === this) current = null
        synchronized(captureLock) { pendingCapture?.invoke(null); pendingCapture = null }
        virtualDisplay?.release(); virtualDisplay = null
        reader?.close(); reader = null
        projection?.stop(); projection = null
        worker?.quitSafely(); worker = null; workerHandler = null
        stopForeground(STOP_FOREGROUND_REMOVE)
        super.onDestroy()
    }

    companion object {
        const val EXTRA_RESULT_CODE = "screen_result_code"
        const val EXTRA_RESULT_DATA = "screen_result_data"
        const val ACTION_STOP = "com.kenveroworks.benson.mobile.STOP_SCREEN_SHARE"
        private const val NOTIFICATION_ID = 9012
        @Volatile private var current: ScreenCaptureService? = null
        fun isRunning(): Boolean = current?.projection != null
        fun captureJpegBase64(): String? = current?.captureJpegBase64()
    }
}
