package se.glissando.phone

import android.annotation.SuppressLint
import android.app.PendingIntent
import android.content.Intent
import android.graphics.drawable.Icon
import android.os.Build
import android.provider.Settings
import android.service.quicksettings.Tile
import android.service.quicksettings.TileService

/** The Glissando tile in the pull-down Quick Settings: on/off for the service. Switching off needs nothing;
 *  switching on needs WRITE_SECURE_SETTINGS (adb, once), otherwise the tile opens the accessibility settings. */
class GlissandoTile : TileService() {
    companion object {
        /** Ask the system to redraw the tile (it is only told while the panel is open). */
        fun update(ctx: android.content.Context) {
            try { requestListeningState(ctx, android.content.ComponentName(ctx, GlissandoTile::class.java)) } catch (e: Exception) {}
        }
    }

    override fun onStartListening() { refresh() }

    override fun onClick() {
        val svc = GlissandoService.instance
        if (svc != null) {
            svc.switchOff()
        } else {
            Prefs.setPausedForBankId(this, false)
            if (!Restarter.switchOn(this)) openSettings()
        }
        // The service connects or disconnects a moment later.
        qsTile?.let { it.state = if (svc != null) Tile.STATE_INACTIVE else Tile.STATE_ACTIVE; it.updateTile() }
    }

    @SuppressLint("StartActivityAndCollapseDeprecated")
    private fun openSettings() {
        val i = Intent(Settings.ACTION_ACCESSIBILITY_SETTINGS).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        if (Build.VERSION.SDK_INT >= 34)
            startActivityAndCollapse(PendingIntent.getActivity(this, 0, i, PendingIntent.FLAG_IMMUTABLE))
        else
            @Suppress("DEPRECATION") startActivityAndCollapse(i)
    }

    private fun refresh() {
        val t = qsTile ?: return
        val on = GlissandoService.instance != null
        t.label = "Glissando"
        t.icon = Icon.createWithResource(this, android.R.drawable.ic_menu_mylocation)
        t.state = if (on) Tile.STATE_ACTIVE else Tile.STATE_INACTIVE
        if (Build.VERSION.SDK_INT >= 29)
            t.subtitle = when {
                on -> "på"
                Prefs.pausedForBankId(this) -> "av för BankID"
                else -> "av"
            }
        t.updateTile()
    }
}
