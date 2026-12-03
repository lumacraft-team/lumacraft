package com.lumacraft.gallery.sync

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.Service
import android.content.Context
import android.content.Intent
import android.os.Build
import android.os.IBinder
import androidx.core.app.NotificationCompat
import androidx.core.content.ContextCompat
import com.lumacraft.gallery.R

/**
 * 远程处理保活前台服务：P2P 连接与处理任务由 [P2pSessionHolder] 持有，
 * 本服务只负责把进程提升为前台，避免切到后台/锁屏后被系统回收。
 */
class P2pKeepAliveService : Service() {

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        createChannel()
        val notification: Notification = NotificationCompat.Builder(this, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_sync)
            .setContentTitle(getString(R.string.p2p_keepalive_title))
            .setContentText(getString(R.string.p2p_keepalive_text))
            .setOngoing(true)
            .setPriority(NotificationCompat.PRIORITY_LOW)
            .setCategory(NotificationCompat.CATEGORY_SERVICE)
            .build()
        startForeground(NOTIFICATION_ID, notification)
        return START_STICKY
    }

    override fun onBind(intent: Intent?): IBinder? = null

    private fun createChannel() {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.O) return
        val manager = getSystemService(NotificationManager::class.java) ?: return
        if (manager.getNotificationChannel(CHANNEL_ID) != null) return
        val channel = NotificationChannel(
            CHANNEL_ID,
            getString(R.string.p2p_keepalive_channel),
            NotificationManager.IMPORTANCE_LOW
        ).apply {
            description = getString(R.string.p2p_keepalive_text)
            setShowBadge(false)
        }
        manager.createNotificationChannel(channel)
    }

    companion object {
        private const val CHANNEL_ID = "lumacraft_p2p_keepalive"
        private const val NOTIFICATION_ID = 0x5031

        fun start(context: Context) {
            try {
                ContextCompat.startForegroundService(
                    context,
                    Intent(context, P2pKeepAliveService::class.java)
                )
            } catch (e: Exception) {
                // 系统限制前台服务时退化为普通进程保活。
            }
        }

        fun stop(context: Context) {
            try {
                context.stopService(Intent(context, P2pKeepAliveService::class.java))
            } catch (e: Exception) {
                // 忽略
            }
        }
    }
}
