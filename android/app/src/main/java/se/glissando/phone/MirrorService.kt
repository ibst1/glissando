package se.glissando.phone

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.hardware.display.DisplayManager
import android.hardware.display.VirtualDisplay
import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaFormat
import android.media.projection.MediaProjection
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.HandlerThread
import android.os.IBinder
import android.os.Looper
import android.os.SystemClock
import android.util.Log
import android.view.Surface
import java.io.DataInputStream
import java.io.EOFException
import java.io.OutputStream
import java.net.Inet4Address
import java.net.NetworkInterface
import java.net.ServerSocket
import java.net.Socket
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.concurrent.LinkedBlockingDeque
import java.util.concurrent.TimeUnit
import kotlin.math.max
import kotlin.math.min

/**
 * The phone's screen, or one app (Android 14+ lets the user pick in the system dialog), on the PC.
 *
 * MediaProjection mirrors the screen into a virtual display whose surface is the hardware H.264 encoder's input;
 * the encoder's output goes to the PC over TCP. This phone listens and the PC connects (a PC's firewall would ask
 * an administrator before letting a program listen). Where to connect, and a one-time token, go to the PC over
 * Bluetooth (PHONE_MIRROR_STATE). Every TCP frame is sealed with the passphrase's key on channel 3. Clicks, the
 * wheel and keys in the PC's window come back the same way and are played by [GlissandoService].
 *
 * The picture is encoded at the size the PC's window shows it (MIRROR_SIZE), so the PC draws it 1:1. A still screen
 * costs almost nothing: the encoder repeats the last frame ten times a second, a few bytes each.
 */
class MirrorService : Service() {
    companion object {
        const val EXTRA_CODE = "code"
        const val EXTRA_DATA = "data"
        const val ACTION_STOP = "se.glissando.phone.STOP_MIRROR"
        const val STATE_OFF = 0
        const val STATE_READY = 1
        const val STATE_DECLINED = 2
        const val STATE_FAILED = 3
        private const val TAG = "GlissandoMirror"
        private const val CHANNEL_ID = "mirror"
        private const val NOTIFICATION = 7
        private const val DEFAULT_BOX = 1600
        /** Stop sharing when no PC has been connected for this long. */
        private const val IDLE_STOP_MS = 60_000L

        @Volatile var instance: MirrorService? = null
            private set

        fun stop(ctx: Context) {
            instance?.let { s -> s.handler.post { s.shutdown("stopped") } }
        }
    }

    private lateinit var thread: HandlerThread
    lateinit var handler: Handler
        private set
    private val main = Handler(Looper.getMainLooper())

    private var projection: MediaProjection? = null
    private var display: VirtualDisplay? = null
    private var codec: MediaCodec? = null
    private var surface: Surface? = null
    private var server: ServerSocket? = null
    private val token = Crypto.nonce16()
    private var stopped = false

    // sizes, all touched on [handler]
    private var contentW = 0
    private var contentH = 0
    private var boxW = DEFAULT_BOX
    private var boxH = DEFAULT_BOX
    private var encW = 0
    private var encH = 0
    private var config: ByteArray? = null
    @Volatile private var needKey = true
    private var lastKeyRequest = 0L

    // the PC connected now
    @Volatile private var client: Client? = null
    private var lastClient = SystemClock.uptimeMillis()

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        instance = this
        thread = HandlerThread("GlissandoMirror").also { it.start() }
        handler = Handler(thread.looper)
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (intent?.action == ACTION_STOP) { handler.post { shutdown("stopped on the phone") }; return START_NOT_STICKY }
        // Android 14+: the foreground service must run, typed as media projection, before the projection is taken.
        try {
            if (Build.VERSION.SDK_INT >= 29) startForeground(NOTIFICATION, notification(), ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION)
            else startForeground(NOTIFICATION, notification())
        } catch (e: Exception) {
            Log.w(TAG, "foreground: ${e.message}")
            GlissandoService.instance?.sendMirrorState(STATE_FAILED)
            stopSelf()
            return START_NOT_STICKY
        }
        if (projection != null) { handler.post { announce() }; return START_NOT_STICKY }   // already sharing
        val code = intent?.getIntExtra(EXTRA_CODE, 0) ?: 0
        @Suppress("DEPRECATION")
        val data: Intent? = if (Build.VERSION.SDK_INT >= 33) intent?.getParcelableExtra(EXTRA_DATA, Intent::class.java) else intent?.getParcelableExtra(EXTRA_DATA)
        intent?.getIntExtra(MirrorActivity.EXTRA_MAX_W, 0)?.let { if (it > 0) boxW = it }
        intent?.getIntExtra(MirrorActivity.EXTRA_MAX_H, 0)?.let { if (it > 0) boxH = it }
        val ssid = intent?.getStringExtra(MirrorActivity.EXTRA_SSID) ?: ""
        val pass = intent?.getStringExtra(MirrorActivity.EXTRA_PASS) ?: ""
        handler.post { begin(code, data); joinWifi(ssid, pass) }
        return START_NOT_STICKY
    }

    override fun onDestroy() {
        instance = null
        handler.post { shutdown("service destroyed") }
        thread.quitSafely()
        super.onDestroy()
    }

    // ---- start and stop (on [handler]) ----

    private fun begin(code: Int, data: Intent?) {
        val mpm = getSystemService(MediaProjectionManager::class.java)!!
        val p = try { if (data != null) mpm.getMediaProjection(code, data) else null } catch (e: Exception) { Log.w(TAG, "projection: ${e.message}"); null }
        if (p == null) { fail("no projection"); return }
        projection = p
        p.registerCallback(projectionCallback, handler)
        val size = screenSize()
        contentW = size.first; contentH = size.second
        if (Build.VERSION.SDK_INT < 34) {
            // No content-resize callback before Android 14: follow the screen's rotation ourselves.
            getSystemService(DisplayManager::class.java)!!.registerDisplayListener(displayListener, handler)
        }
        try {
            server = ServerSocket(0).also { s -> Thread({ acceptLoop(s) }, "GlissandoMirrorAccept").start() }
        } catch (e: Exception) { fail("listen: ${e.message}"); return }
        if (!startEncoder()) return
        Status.set("delar skärmen, väntar på datorn")
        announce()
        handler.postDelayed(idleCheck, 5_000)
    }

    /** Tell the PC (over Bluetooth) where to connect. Sent again whenever the PC asks or the addresses change. */
    fun announce() {
        val port = server?.localPort ?: return
        GlissandoService.instance?.sendMirrorState(STATE_READY, port, token, addresses())
    }

    private fun fail(why: String) {
        Log.w(TAG, "failed: $why")
        GlissandoService.instance?.sendMirrorState(STATE_FAILED)
        shutdown(why)
    }

    fun shutdown(why: String) {
        if (stopped) return
        stopped = true
        Log.i(TAG, "stop: $why")
        handler.removeCallbacks(idleCheck)
        client?.close(); client = null
        try { server?.close() } catch (_: Exception) {}
        server = null
        stopEncoder()
        try { display?.release() } catch (_: Exception) {}
        display = null
        try { projection?.unregisterCallback(projectionCallback) } catch (_: Exception) {}
        try { projection?.stop() } catch (_: Exception) {}
        projection = null
        if (Build.VERSION.SDK_INT < 34) try { getSystemService(DisplayManager::class.java)!!.unregisterDisplayListener(displayListener) } catch (_: Exception) {}
        leaveWifi()
        GlissandoService.instance?.sendMirrorState(STATE_OFF)
        main.post { Status.set(GlissandoService.instance?.statusLine() ?: "delningen av skärmen är slut") }
        try { if (Build.VERSION.SDK_INT >= 24) stopForeground(STOP_FOREGROUND_REMOVE) else @Suppress("DEPRECATION") stopForeground(true) } catch (_: Exception) {}
        stopSelf()
    }

    private val idleCheck = object : Runnable {
        override fun run() {
            if (stopped) return
            if (client == null && SystemClock.uptimeMillis() - lastClient > IDLE_STOP_MS) { shutdown("no PC for a minute"); return }
            handler.postDelayed(this, 5_000)
        }
    }

    private val projectionCallback = object : MediaProjection.Callback() {
        override fun onStop() { handler.post { shutdown("sharing ended (system)") } }

        // Android 14+: what is shared changed size (rotation, or the shared app's window changed).
        override fun onCapturedContentResize(width: Int, height: Int) {
            handler.post {
                if (width <= 0 || height <= 0 || (width == contentW && height == contentH)) return@post
                Log.i(TAG, "content ${width}x$height")
                contentW = width; contentH = height
                startEncoder()
            }
        }

        override fun onCapturedContentVisibilityChanged(isVisible: Boolean) {
            Log.i(TAG, "shared content visible: $isVisible")
        }
    }

    private val displayListener = object : DisplayManager.DisplayListener {
        override fun onDisplayAdded(displayId: Int) {}
        override fun onDisplayRemoved(displayId: Int) {}
        override fun onDisplayChanged(displayId: Int) {
            val (w, h) = screenSize()
            if (w == contentW && h == contentH) return
            contentW = w; contentH = h
            startEncoder()
        }
    }

    // ---- the PC's Wi-Fi Direct network (on [handler]) ----

    private var wifiCallback: android.net.ConnectivityManager.NetworkCallback? = null
    private var wifiSsid = ""

    /** Join the Wi-Fi network the PC starts for the phone (Windows' Wi-Fi Direct group in legacy mode), beside the
     *  phone's own Wi-Fi and mobile data: a network for Glissando alone, without internet. Android asks the user
     *  the first time and remembers the answer for this exact network. Then the PC is told the new address. */
    fun joinWifi(ssid: String, pass: String) {
        if (stopped || ssid.isEmpty() || Build.VERSION.SDK_INT < 29) return
        if (ssid == wifiSsid && wifiCallback != null) return
        leaveWifi()
        val cm = getSystemService(android.net.ConnectivityManager::class.java)!!
        val spec = android.net.wifi.WifiNetworkSpecifier.Builder().setSsid(ssid).apply { if (pass.isNotEmpty()) setWpa2Passphrase(pass) }.build()
        val req = android.net.NetworkRequest.Builder()
            .addTransportType(android.net.NetworkCapabilities.TRANSPORT_WIFI)
            .removeCapability(android.net.NetworkCapabilities.NET_CAPABILITY_INTERNET)
            .setNetworkSpecifier(spec)
            .build()
        val cb = object : android.net.ConnectivityManager.NetworkCallback() {
            override fun onAvailable(network: android.net.Network) {
                Log.i(TAG, "joined $ssid")
                // The address comes a moment after the network; announce now and once more shortly after.
                handler.postDelayed({ announce() }, 300)
                handler.postDelayed({ announce() }, 2_000)
            }
            override fun onUnavailable() { Log.i(TAG, "could not join $ssid") }
            override fun onLost(network: android.net.Network) { Log.i(TAG, "left $ssid") }
        }
        try {
            cm.requestNetwork(req, cb, handler)
            wifiCallback = cb
            wifiSsid = ssid
            Log.i(TAG, "asking to join $ssid")
        } catch (e: Exception) { Log.w(TAG, "join $ssid: ${e.message}") }
    }

    private fun leaveWifi() {
        val cb = wifiCallback ?: return
        wifiCallback = null
        wifiSsid = ""
        try { getSystemService(android.net.ConnectivityManager::class.java)!!.unregisterNetworkCallback(cb) } catch (_: Exception) {}
    }

    // ---- the encoder (on [handler]) ----

    /** The encoder's size: the content scaled to fit the PC's window, never above the content's own size, and a
     *  multiple of 16 each way (what every H.264 encoder and decoder handles without cropping). */
    private fun fit(): Pair<Int, Int> {
        val cw = max(1, contentW); val ch = max(1, contentH)
        val s = min(1.0, min(boxW.toDouble() / cw, boxH.toDouble() / ch))
        val w = max(64, ((cw * s).toInt() / 16) * 16)
        val h = max(64, ((ch * s).toInt() / 16) * 16)
        return w to h
    }

    private fun startEncoder(): Boolean {
        val p = projection ?: return false
        val (w, h) = fit()
        if (codec != null && w == encW && h == encH) return true
        val fmt = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, w, h).apply {
            setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
            // About a tenth of a bit per pixel at 60 fps: sharp text on a phone screen, 4-12 Mbit/s.
            setInteger(MediaFormat.KEY_BIT_RATE, (w.toLong() * h * 6).coerceIn(4_000_000L, 12_000_000L).toInt())
            setInteger(MediaFormat.KEY_FRAME_RATE, 60)
            setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 10)          // key frames on demand (MIRROR_KEYFRAME) besides
            setLong(MediaFormat.KEY_REPEAT_PREVIOUS_FRAME_AFTER, 100_000)   // a still screen: a tiny frame every 100 ms
            setInteger(MediaFormat.KEY_PRIORITY, 0)                  // real time
            if (Build.VERSION.SDK_INT >= 29) setInteger(MediaFormat.KEY_MAX_B_FRAMES, 0)
            if (Build.VERSION.SDK_INT >= 30) setInteger(MediaFormat.KEY_LATENCY, 1)
            // What the PC's decoder assumes (H264Decoder.Nv12ToBgra): BT.709, limited range.
            if (Build.VERSION.SDK_INT >= 24) {
                setInteger(MediaFormat.KEY_COLOR_STANDARD, MediaFormat.COLOR_STANDARD_BT709)
                setInteger(MediaFormat.KEY_COLOR_RANGE, MediaFormat.COLOR_RANGE_LIMITED)
                setInteger(MediaFormat.KEY_COLOR_TRANSFER, MediaFormat.COLOR_TRANSFER_SDR_VIDEO)
            }
        }
        val c: MediaCodec
        val s: Surface
        try {
            c = MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_VIDEO_AVC)
            c.setCallback(EncoderCallback(c), handler)
            c.configure(fmt, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
            s = c.createInputSurface()
            c.start()
        } catch (e: Exception) { fail("encoder ${w}x$h: ${e.message}"); return false }
        val dpi = resources.displayMetrics.densityDpi
        val d = display
        if (d == null) {
            display = try {
                p.createVirtualDisplay("Glissando", w, h, dpi, DisplayManager.VIRTUAL_DISPLAY_FLAG_AUTO_MIRROR, s, null, handler)
            } catch (e: Exception) { c.release(); s.release(); fail("virtual display: ${e.message}"); return false }
        } else {
            d.resize(w, h, dpi)
            d.surface = s
        }
        stopEncoder()
        codec = c; surface = s; encW = w; encH = h
        config = null
        needKey = true
        Log.i(TAG, "encoding ${w}x$h for content ${contentW}x$contentH in box ${boxW}x$boxH")
        return true
    }

    private fun stopEncoder() {
        val c = codec ?: return
        codec = null
        try { c.stop() } catch (_: Exception) {}
        try { c.release() } catch (_: Exception) {}
        try { surface?.release() } catch (_: Exception) {}
        surface = null
    }

    private fun requestKey() {
        val now = SystemClock.uptimeMillis()
        if (now - lastKeyRequest < 250) return
        lastKeyRequest = now
        try { codec?.setParameters(Bundle().apply { putInt(MediaCodec.PARAMETER_KEY_REQUEST_SYNC_FRAME, 0) }) } catch (_: Exception) {}
    }

    private inner class EncoderCallback(private val mine: MediaCodec) : MediaCodec.Callback() {
        override fun onInputBufferAvailable(codec: MediaCodec, index: Int) {}   // input is the surface

        override fun onOutputBufferAvailable(codec: MediaCodec, index: Int, info: MediaCodec.BufferInfo) {
            if (mine !== this@MirrorService.codec) { try { codec.releaseOutputBuffer(index, false) } catch (_: Exception) {}; return }
            try {
                val buf = codec.getOutputBuffer(index)
                if (buf != null && info.size > 0) {
                    val data = ByteArray(info.size)
                    buf.position(info.offset)
                    buf.get(data)
                    if ((info.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG) != 0) config = data
                    else emit(data, (info.flags and MediaCodec.BUFFER_FLAG_KEY_FRAME) != 0)
                }
                codec.releaseOutputBuffer(index, false)
            } catch (e: Exception) { Log.w(TAG, "output: ${e.message}") }
        }

        override fun onError(codec: MediaCodec, e: MediaCodec.CodecException) {
            Log.w(TAG, "encoder error: ${e.message}")
            if (mine === this@MirrorService.codec) { stopEncoder(); encW = 0; startEncoder() }
        }

        override fun onOutputFormatChanged(codec: MediaCodec, format: MediaFormat) {}
    }

    /** One encoded frame to the PC. A key frame carries the stream's SPS/PPS in front, so the PC can start (or
     *  start over) at any key frame. While the PC falls behind, frames are dropped up to the next key frame. */
    private fun emit(data: ByteArray, key: Boolean) {
        val c = client ?: return
        if (needKey && !key) { requestKey(); return }
        val cfg = if (key) config ?: ByteArray(0) else ByteArray(0)
        val p = ByteArray(5 + cfg.size + data.size)
        p[0] = if (key) 1 else 0
        Frame.u16Bytes(encW).copyInto(p, 1)
        Frame.u16Bytes(encH).copyInto(p, 3)
        cfg.copyInto(p, 5)
        data.copyInto(p, 5 + cfg.size)
        if (!c.offer(Frame(FrameType.MIRROR_VIDEO, p))) {
            needKey = true
            requestKey()
        } else if (key) needKey = false
    }

    // ---- the PC's connection ----

    private fun acceptLoop(s: ServerSocket) {
        while (!stopped) {
            val sock = try { s.accept() } catch (e: Exception) { if (!stopped) Log.w(TAG, "accept: ${e.message}"); return }
            Thread({ serve(sock) }, "GlissandoMirrorClient").start()
        }
    }

    private fun serve(sock: Socket) {
        val crypto = GlissandoService.instance?.mirrorCrypto()
        if (crypto == null) { try { sock.close() } catch (_: Exception) {}; return }
        val c = Client(sock, crypto)
        try {
            sock.tcpNoDelay = true
            sock.soTimeout = 5_000
            val hello = c.read() ?: return
            if (hello.type != FrameType.MIRROR_HELLO || hello.payload.size < 36 ||
                !hello.payload.copyOfRange(0, 16).contentEquals(token)) { Log.w(TAG, "a connection without the right hello"); return }
            sock.soTimeout = 0
            val nonce = hello.payload.copyOfRange(16, 32)
            val w = hello.u16(32); val h = hello.u16(34)
            Log.i(TAG, "PC connected from ${sock.inetAddress.hostAddress}, window ${w}x$h")
            client?.close()
            client = c
            c.startWriter()
            c.offer(Frame(FrameType.MIRROR_HELLO_ACK, nonce))
            handler.post {
                lastClient = SystemClock.uptimeMillis()
                if (w > 0 && h > 0) { boxW = w; boxH = h }
                needKey = true
                startEncoder()
                requestKey()
                main.post { Status.set("visar skärmen på datorn") }
            }
            val input = MirrorInput(this)
            while (!stopped) {
                val f = c.read() ?: break
                when (f.type) {
                    FrameType.MIRROR_SIZE -> if (f.payload.size >= 4) {
                        val bw = f.u16(0); val bh = f.u16(2)
                        handler.post { if (bw > 0 && bh > 0) { boxW = bw; boxH = bh; startEncoder() } }
                    }
                    FrameType.MIRROR_KEYFRAME -> handler.post { needKey = true; requestKey() }
                    else -> input.handle(f)
                }
            }
        } catch (e: EOFException) {
        } catch (e: Exception) {
            if (!stopped) Log.i(TAG, "PC connection: ${e.message}")
        } finally {
            c.close()
            if (client === c) {
                client = null
                handler.post { lastClient = SystemClock.uptimeMillis() }
                if (!stopped) main.post { Status.set("delar skärmen, väntar på datorn") }
            }
        }
    }

    /** Map a point given over the picture (0..65535 each way) to the phone's screen, in real pixels. */
    fun toScreen(x: Int, y: Int): Pair<Float, Float> {
        val (sw, sh) = screenSize()
        // The virtual display letterboxes the content into the encoder's size; undo that, then scale the content
        // (the whole screen, or a full-screen app) onto the screen.
        val ew = max(1, encW).toFloat(); val eh = max(1, encH).toFloat()
        val cw = max(1, contentW).toFloat(); val ch = max(1, contentH).toFloat()
        val s = min(ew / cw, eh / ch)
        val ox = (ew - cw * s) / 2; val oy = (eh - ch * s) / 2
        val px = x / 65535f * ew; val py = y / 65535f * eh
        val cx = ((px - ox) / s).coerceIn(0f, cw - 1); val cy = ((py - oy) / s).coerceIn(0f, ch - 1)
        return (cx * sw / cw).coerceIn(0f, sw - 1f) to (cy * sh / ch).coerceIn(0f, sh - 1f)
    }

    private fun screenSize(): Pair<Int, Int> {
        val wm = getSystemService(android.view.WindowManager::class.java)!!
        if (Build.VERSION.SDK_INT >= 30) {
            val b = wm.maximumWindowMetrics.bounds
            return b.width() to b.height()
        }
        val p = android.graphics.Point()
        @Suppress("DEPRECATION")
        wm.defaultDisplay.getRealSize(p)
        return p.x to p.y
    }

    /** This phone's IPv4 addresses on Wi-Fi, Wi-Fi Direct and the like; never the mobile network's. */
    private fun addresses(): List<ByteArray> {
        val out = ArrayList<ByteArray>()
        try {
            for (nic in NetworkInterface.getNetworkInterfaces()) {
                if (!nic.isUp || nic.isLoopback) continue
                val n = nic.name.lowercase()
                if (n.startsWith("rmnet") || n.startsWith("ccmni") || n.startsWith("v4-") || n.startsWith("dummy") || n.startsWith("clat")) continue
                for (a in nic.inetAddresses) if (a is Inet4Address && !a.isLoopbackAddress && !a.isLinkLocalAddress) out.add(a.address)
            }
        } catch (e: Exception) { Log.w(TAG, "addresses: ${e.message}") }
        return out.take(8)
    }

    private fun notification(): Notification {
        val nm = getSystemService(NotificationManager::class.java)!!
        if (Build.VERSION.SDK_INT >= 26 && nm.getNotificationChannel(CHANNEL_ID) == null)
            nm.createNotificationChannel(NotificationChannel(CHANNEL_ID, "Skärmen på datorn", NotificationManager.IMPORTANCE_LOW))
        val stop = PendingIntent.getService(this, 0, Intent(this, MirrorService::class.java).setAction(ACTION_STOP),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)
        val b = if (Build.VERSION.SDK_INT >= 26) Notification.Builder(this, CHANNEL_ID) else @Suppress("DEPRECATION") Notification.Builder(this)
        return b.setSmallIcon(android.R.drawable.ic_menu_mylocation)
            .setContentTitle("Glissando visar skärmen på datorn")
            .setContentText("Tryck på Stoppa för att sluta dela.")
            .setOngoing(true)
            .addAction(Notification.Action.Builder(null as android.graphics.drawable.Icon?, "Stoppa", stop).build())
            .build()
    }

    /** One TCP connection from the PC: frames are length(u32, little-endian) + a sealed packet. */
    private class Client(val sock: Socket, val crypto: Crypto) {
        private val input = DataInputStream(sock.getInputStream().buffered(64 * 1024))
        private val out: OutputStream = sock.getOutputStream()
        private val queue = LinkedBlockingDeque<Frame>()
        @Volatile private var closed = false

        fun read(): Frame? {
            val len = Integer.reverseBytes(input.readInt())
            if (len < Crypto.OVERHEAD || len > 4 * 1024 * 1024) throw java.io.IOException("bad length $len")
            val packet = ByteArray(len)
            input.readFully(packet)
            val plain = crypto.open(packet) ?: throw java.io.IOException("a frame that does not open")
            return Frame.decode(plain)
        }

        /** Queue a frame; false when the PC is too far behind (the queue is then emptied). */
        fun offer(f: Frame): Boolean {
            if (closed) return true
            if (f.type == FrameType.MIRROR_VIDEO && queue.size >= 6) { queue.removeIf { it.type == FrameType.MIRROR_VIDEO }; return false }
            queue.offer(f)
            return true
        }

        fun startWriter() {
            Thread({
                try {
                    val head = ByteBuffer.allocate(4).order(ByteOrder.LITTLE_ENDIAN)
                    while (!closed) {
                        val f = queue.poll(1, TimeUnit.SECONDS) ?: continue
                        val packet = crypto.seal(f.encode())
                        head.clear(); head.putInt(packet.size)
                        out.write(head.array()); out.write(packet); out.flush()
                    }
                } catch (e: Exception) { close() }
            }, "GlissandoMirrorWriter").start()
        }

        fun close() {
            closed = true
            try { sock.close() } catch (_: Exception) {}
        }
    }
}
