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
    fun setSpeed(ctx: Context, v: Float) = ctx.getSharedPreferences(NAME, Context.MODE_PRIVATE).edit().putFloat("speed", v).apply()
}
