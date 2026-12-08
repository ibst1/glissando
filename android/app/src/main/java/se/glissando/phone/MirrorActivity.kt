package se.glissando.phone

import android.app.Activity
import android.content.Intent
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Bundle
import android.util.Log

/**
 * Asks Android for leave to share the screen (or one app: Android 14 and later offer the choice in the same
 * dialog), then hands the answer to [MirrorService]. Invisible apart from the system dialog. Android asks again
 * every time; no app can skip it.
 */
class MirrorActivity : Activity() {
    companion object {
        const val EXTRA_MAX_W = "maxW"
        const val EXTRA_MAX_H = "maxH"
        const val EXTRA_SSID = "ssid"
        const val EXTRA_PASS = "pass"
        private const val REQUEST = 1
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        if (savedInstanceState != null) return   // recreated while the dialog is up: the result still comes
        val mpm = getSystemService(MediaProjectionManager::class.java)!!
        try {
            startActivityForResult(mpm.createScreenCaptureIntent(), REQUEST)
        } catch (e: Exception) {
            Log.w("Glissando", "screen capture dialog: ${e.message}")
            GlissandoService.instance?.sendMirrorState(MirrorService.STATE_FAILED)
            finish()
        }
    }

    @Deprecated("Deprecated in Java")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        super.onActivityResult(requestCode, resultCode, data)
        if (requestCode != REQUEST) return
        if (resultCode == RESULT_OK && data != null) {
            val i = Intent(this, MirrorService::class.java)
                .putExtra(MirrorService.EXTRA_CODE, resultCode)
                .putExtra(MirrorService.EXTRA_DATA, data)
                .putExtra(EXTRA_MAX_W, intent.getIntExtra(EXTRA_MAX_W, 0))
                .putExtra(EXTRA_MAX_H, intent.getIntExtra(EXTRA_MAX_H, 0))
                .putExtra(EXTRA_SSID, intent.getStringExtra(EXTRA_SSID) ?: "")
                .putExtra(EXTRA_PASS, intent.getStringExtra(EXTRA_PASS) ?: "")
            if (Build.VERSION.SDK_INT >= 26) startForegroundService(i) else startService(i)
        } else {
            Status.set("delning av skärmen avböjd")
            GlissandoService.instance?.sendMirrorState(MirrorService.STATE_DECLINED)
        }
        finish()
    }
}
