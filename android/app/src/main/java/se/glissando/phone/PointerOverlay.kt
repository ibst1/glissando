package se.glissando.phone

import android.content.Context
import android.graphics.Canvas
import android.graphics.Paint
import android.graphics.Path
import android.graphics.PixelFormat
import android.graphics.Point
import android.os.Build
import android.view.Gravity
import android.view.View
import android.view.WindowManager

/** The PC's cursor on the phone: an arrow in an accessibility overlay that lets every touch through. */
class PointerOverlay(private val ctx: Context) {
    private val wm = ctx.getSystemService(Context.WINDOW_SERVICE) as WindowManager
    private val scale = ctx.resources.displayMetrics.density * 0.9f
    private val view = ArrowView(ctx, scale)
    private val size = (44 * scale).toInt()
    private var shown = false
    private val lp = WindowManager.LayoutParams(
        size, size,
        WindowManager.LayoutParams.TYPE_ACCESSIBILITY_OVERLAY,
        WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE or WindowManager.LayoutParams.FLAG_NOT_TOUCHABLE or
            WindowManager.LayoutParams.FLAG_LAYOUT_IN_SCREEN or WindowManager.LayoutParams.FLAG_LAYOUT_NO_LIMITS,
        PixelFormat.TRANSLUCENT,
    ).apply {
        gravity = Gravity.TOP or Gravity.START
        if (Build.VERSION.SDK_INT >= 28) layoutInDisplayCutoutMode = WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES
        title = "Glissando pointer"
    }

    /** The whole screen in real pixels, the space gestures are given in. */
    fun screenSize(): Point {
        if (Build.VERSION.SDK_INT >= 30) {
            val b = wm.maximumWindowMetrics.bounds
            return Point(b.width(), b.height())
        }
        val p = Point()
        @Suppress("DEPRECATION")
        wm.defaultDisplay.getRealSize(p)
        return p
    }

    fun moveTo(x: Float, y: Float) {
        lp.x = (x - ArrowView.TIP * scale).toInt()
        lp.y = (y - ArrowView.TIP * scale).toInt()
        try {
            if (!shown) { wm.addView(view, lp); shown = true } else wm.updateViewLayout(view, lp)
        } catch (_: Exception) {}
    }

    fun hide() {
        if (!shown) return
        shown = false
        try { wm.removeView(view) } catch (_: Exception) {}
    }

    private class ArrowView(ctx: Context, private val s: Float) : View(ctx) {
        companion object { const val TIP = 2f }
        private val fill = Paint(Paint.ANTI_ALIAS_FLAG).apply { color = 0xFFFFFFFF.toInt(); style = Paint.Style.FILL }
        private val edge = Paint(Paint.ANTI_ALIAS_FLAG).apply { color = 0xFF000000.toInt(); style = Paint.Style.STROKE; strokeWidth = 1.6f * s; strokeJoin = Paint.Join.ROUND }
        private val path = Path().apply {
            val pts = floatArrayOf(0f, 0f, 0f, 30f, 7f, 23.5f, 12f, 34f, 17f, 32f, 12f, 21.5f, 21.5f, 21.5f)
            moveTo((pts[0] + TIP) * s, (pts[1] + TIP) * s)
            var i = 2
            while (i < pts.size) { lineTo((pts[i] + TIP) * s, (pts[i + 1] + TIP) * s); i += 2 }
            close()
        }
        override fun onDraw(c: Canvas) { c.drawPath(path, fill); c.drawPath(path, edge) }
    }
}
