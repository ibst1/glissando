package se.glissando.phone

import android.Manifest
import android.app.AlarmManager
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.BroadcastReceiver
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Build
import android.os.SystemClock
import android.provider.Settings
import android.util.Log

/**
 * Turns the service back on a minute after it switched itself off for BankID. An app may only switch an
 * accessibility service on if it holds WRITE_SECURE_SETTINGS, which only adb can grant (once, from a computer).
 * Without it, the alarm posts a notification that opens the accessibility settings instead.
 */
class Restarter : BroadcastReceiver() {
    companion object {
        private const val TAG = "Glissando"
        private const val CHANNEL = "restart"
        private const val NOTE_ID = 1
        const val DELAY_MS = 60_000L

        fun component(ctx: Context) = ComponentName(ctx, GlissandoService::class.java).flattenToString()

        /** Some banking apps (BankID among them) refuse while an accessibility service from outside the Play Store
         *  is even installed, on or off. During the pause the service component is disabled, so it is not listed. */
        fun hideService(ctx: Context, hide: Boolean) {
            try {
                ctx.packageManager.setComponentEnabledSetting(ComponentName(ctx, GlissandoService::class.java),
                    if (hide) PackageManager.COMPONENT_ENABLED_STATE_DISABLED else PackageManager.COMPONENT_ENABLED_STATE_DEFAULT,
                    PackageManager.DONT_KILL_APP)
            } catch (e: Exception) { Log.w(TAG, "hide service: ${e.message}") }
        }

        fun canSwitchOn(ctx: Context) =
            ctx.checkSelfPermission(Manifest.permission.WRITE_SECURE_SETTINGS) == PackageManager.PERMISSION_GRANTED

        fun schedule(ctx: Context) {
            val am = ctx.getSystemService(AlarmManager::class.java) ?: return
            val pi = PendingIntent.getBroadcast(ctx, 0, Intent(ctx, Restarter::class.java), PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)
            // A window needs no exact-alarm permission and the phone is awake (BankID is on screen), so it fires on time.
            am.setWindow(AlarmManager.ELAPSED_REALTIME_WAKEUP, SystemClock.elapsedRealtime() + DELAY_MS, 10_000L, pi)
        }

        /** Switch the service on, if allowed. True when it was written. */
        fun switchOn(ctx: Context): Boolean {
            hideService(ctx, false)
            if (!canSwitchOn(ctx)) return false
            return try {
                val cr = ctx.contentResolver
                val me = component(ctx)
                val cur = Settings.Secure.getString(cr, Settings.Secure.ENABLED_ACCESSIBILITY_SERVICES) ?: ""
                val list = cur.split(':').filter { it.isNotBlank() && !it.equals(me, true) } + me
                Settings.Secure.putString(cr, Settings.Secure.ENABLED_ACCESSIBILITY_SERVICES, list.joinToString(":"))
                Settings.Secure.putInt(cr, Settings.Secure.ACCESSIBILITY_ENABLED, 1)
                true
            } catch (e: Exception) { Log.w(TAG, "switch on: ${e.message}"); false }
        }

        fun clearNote(ctx: Context) { ctx.getSystemService(NotificationManager::class.java)?.cancel(NOTE_ID) }
    }

    override fun onReceive(ctx: Context, intent: Intent?) {
        if (GlissandoService.instance != null || !Prefs.pausedForBankId(ctx)) return
        if (switchOn(ctx)) { Log.i(TAG, "switched back on after BankID"); return }
        // Not allowed: ask the user with a notification that opens the accessibility settings.
        val nm = ctx.getSystemService(NotificationManager::class.java) ?: return
        if (Build.VERSION.SDK_INT >= 33 && ctx.checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED) return
        nm.createNotificationChannel(NotificationChannel(CHANNEL, "Slå på igen efter BankID", NotificationManager.IMPORTANCE_DEFAULT))
        val open = PendingIntent.getActivity(ctx, 0,
            Intent(Settings.ACTION_ACCESSIBILITY_SETTINGS).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK), PendingIntent.FLAG_IMMUTABLE)
        nm.notify(NOTE_ID, Notification.Builder(ctx, CHANNEL)
            .setSmallIcon(android.R.drawable.ic_menu_mylocation)
            .setContentTitle("Slå på Glissando igen")
            .setContentText("Glissando stängdes av för BankID. Tryck här och slå på den under Tillgänglighet.")
            .setContentIntent(open)
            .setAutoCancel(true)
            .build())
    }
}
