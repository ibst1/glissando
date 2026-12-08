package se.glissando.phone

import android.os.Handler
import android.os.Looper
import android.os.SystemClock

/**
 * Clicks, the wheel and keys from the PC's window onto the phone's picture, played by [GlissandoService] (the
 * accessibility service: only it may tap anywhere). A press-move-release is gathered and replayed on release as
 * one tap, long press or swipe with the hand's own timing, as for the phone's own pointer.
 */
class MirrorInput(private val mirror: MirrorService) {
    private val main = Handler(Looper.getMainLooper())
    private val stroke = ArrayList<Triple<Float, Float, Long>>()
    private var down = false

    /** On the connection's thread. */
    fun handle(f: Frame) {
        when (f.type) {
            FrameType.MIRROR_TOUCH -> if (f.payload.size >= 5) {
                val (x, y) = mirror.toScreen(f.u16(1), f.u16(3))
                val t = SystemClock.uptimeMillis()
                when (f.payload[0].toInt()) {
                    0 -> { down = true; stroke.clear(); stroke.add(Triple(x, y, t)) }
                    1 -> if (down) { val last = stroke.lastOrNull(); if (last == null || t - last.third >= 12) stroke.add(Triple(x, y, t)) }
                    2 -> if (down) {
                        down = false
                        stroke.add(Triple(x, y, t))
                        val pts = ArrayList(stroke)
                        stroke.clear()
                        main.post { GlissandoService.instance?.playStroke(pts) }
                    }
                }
            }
            FrameType.MIRROR_SCROLL -> if (f.payload.size >= 8) {
                val (x, y) = mirror.toScreen(f.u16(0), f.u16(2))
                val v = f.i16(4); val h = f.i16(6)
                main.post { GlissandoService.instance?.scrollAt(x, y, v, h) }
            }
            FrameType.MIRROR_BUTTON -> if (f.payload.isNotEmpty()) {
                val b = f.payload[0].toInt()
                main.post { GlissandoService.instance?.mirrorButton(b) }
            }
            FrameType.PHONE_KEY -> if (f.payload.size >= 3) {
                val flags = f.payload[2].toInt()
                if ((flags and 1) == 0) {
                    val vk = f.u16(0)
                    val text = String(f.payload, 3, f.payload.size - 3, Charsets.UTF_8)
                    main.post { GlissandoService.instance?.mirrorKey(vk, flags, text) }
                }
            }
        }
    }
}
