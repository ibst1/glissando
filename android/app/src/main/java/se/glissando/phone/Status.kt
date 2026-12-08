package se.glissando.phone

import android.content.Context

/** What the settings screen shows; set by the service, read by the activity. */
object Status {
    @Volatile var text: String = "tjänsten är inte påslagen"
        private set
    var listener: ((String) -> Unit)? = null

    fun set(t: String) { text = t; listener?.invoke(t) }
}

object Prefs {
    private const val NAME = "glissando"
    fun passphrase(ctx: Context) = ctx.getSharedPreferences(NAME, Context.MODE_PRIVATE).getString("passphrase", "") ?: ""
    fun setPassphrase(ctx: Context, v: String) = ctx.getSharedPreferences(NAME, Context.MODE_PRIVATE).edit().putString("passphrase", v).apply()
    /** Phone pixels per mouse count (a phone screen is dense: two to three times a PC monitor's pixels per cm). */
    fun speed(ctx: Context) = ctx.getSharedPreferences(NAME, Context.MODE_PRIVATE).getFloat("speed", 2.0f)
    /** Switch the service off while BankID is in front (it refuses to work otherwise). On by default. */
    fun pauseForBankId(ctx: Context) = ctx.getSharedPreferences(NAME, Context.MODE_PRIVATE).getBoolean("pauseForBankId", true)
    fun setPauseForBankId(ctx: Context, v: Boolean) = ctx.getSharedPreferences(NAME, Context.MODE_PRIVATE).edit().putBoolean("pauseForBankId", v).apply()
    /** The service last switched itself off for BankID (so the settings screen can say how to get it back). */
    fun pausedForBankId(ctx: Context) = ctx.getSharedPreferences(NAME, Context.MODE_PRIVATE).getBoolean("pausedForBankId", false)
    fun setPausedForBankId(ctx: Context, v: Boolean) = ctx.getSharedPreferences(NAME, Context.MODE_PRIVATE).edit().putBoolean("pausedForBankId", v).apply()
    fun setSpeed(ctx: Context, v: Float) = ctx.getSharedPreferences(NAME, Context.MODE_PRIVATE).edit().putFloat("speed", v).apply()
    /** Eight random bytes made once: how a PC knows this phone again, whatever Bluetooth address it shows. */
    fun deviceId(ctx: Context): ByteArray {
        val prefs = ctx.getSharedPreferences(NAME, Context.MODE_PRIVATE)
        prefs.getString("device_id", null)?.let { hex -> if (hex.length == 16) return ByteArray(8) { hex.substring(it * 2, it * 2 + 2).toInt(16).toByte() } }
        val id = Crypto.nonce16().copyOf(8)
        prefs.edit().putString("device_id", id.joinToString("") { "%02x".format(it) }).apply()
        return id
    }
}
