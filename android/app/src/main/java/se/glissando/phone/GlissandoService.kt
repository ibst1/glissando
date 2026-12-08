package se.glissando.phone

import android.Manifest
import android.accessibilityservice.AccessibilityService
import android.accessibilityservice.GestureDescription
import android.content.pm.PackageManager
import android.graphics.Path
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import android.util.Log
import android.view.KeyEvent
import android.view.accessibility.AccessibilityEvent
import android.view.accessibility.AccessibilityNodeInfo
import kotlin.math.abs
import kotlin.math.hypot
import kotlin.math.min

/**
 * The whole phone side. Runs as an accessibility service because that is what may draw over every app,
 * perform taps and swipes anywhere, and (Android 13+) type into the focused field without being the keyboard.
 * Everything happens on the main thread; Bluetooth callbacks are posted here.
 */
class GlissandoService : AccessibilityService() {
    companion object {
        private const val TAG = "Glissando"
        /** Apps that refuse to run while a service like this one is switched on (Swedish BankID). */
        val PAUSE_FOR = setOf("com.bankid.bus")
        @Volatile var instance: GlissandoService? = null
            private set
    }

    private lateinit var main: Handler
    private lateinit var pointer: PointerOverlay
    private var ble: BlePeripheral? = null
    private var crypto: LinkCrypto? = null
    private var generation = 0

    // handshake
    private var myNonce = Crypto.nonce16()
    private var authenticated = false
    private var acked = false     // the PC answered our hello
    private var heard = false     // the PC's own hello arrived (and with it, from version 2, the link key)
    private var pcName = ""
    private var lastFromPc = 0L
    private var lastHello = 0L

    // control
    private var active = false
    private var x = 0f
    private var y = 0f
    private var w = 1
    private var h = 1
    private var homeDir = Dir.LEFT

    // left button held: the path, replayed as one gesture on release
    private val stroke = ArrayList<Triple<Float, Float, Long>>()
    private var leftDown = false

    // wheel: notches gathered for a moment, then one swipe
    private var wheelV = 0
    private var wheelH = 0
    private var wheelPending = false

    override fun onServiceConnected() {
        instance = this
        main = Handler(Looper.getMainLooper())
        Restarter.clearNote(this)
        // Switched back on while BankID is still in front: off again, and try once more in a minute.
        val front = try { rootInActiveWindow?.packageName?.toString() } catch (e: Exception) { null }
        if (front != null && front in PAUSE_FOR && Prefs.pauseForBankId(this)) {
            pausedFor = front
            Prefs.setPausedForBankId(this, true)
            Restarter.schedule(this)
            main.post { disableSelf(); Restarter.hideService(this, true) }
            return
        }
        Prefs.setPausedForBankId(this, false)
        GlissandoTile.update(this)
        pointer = PointerOverlay(this)
        restartLink()
        main.postDelayed(watchdog, 500)
    }

    override fun onAccessibilityEvent(event: AccessibilityEvent?) {
        if (event?.eventType != AccessibilityEvent.TYPE_WINDOW_STATE_CHANGED) return
        val pkg = event.packageName?.toString() ?: return
        if (pkg in PAUSE_FOR && Prefs.pauseForBankId(this)) pauseFor(pkg)
    }
    override fun onInterrupt() {}

    private var pausedFor: String? = null

    /** BankID will not identify anyone while an accessibility service that can tap and read the screen is on, so
     *  the service switches itself off: the pointer goes back to the PC, the link closes, and the user turns it
     *  on again afterwards (Tillgänglighet, or the accessibility shortcut if one is set for Glissando). */
    private fun pauseFor(pkg: String) {
        if (pausedFor != null) return
        pausedFor = pkg
        Log.i(TAG, "$pkg in front: switching the service off")
        if (active && authenticated) {
            val along = if (homeDir == Dir.LEFT || homeDir == Dir.RIGHT) y / (h - 1) else x / (w - 1)
            send(FrameType.PHONE_RETURN, Frame.u16Bytes((along.coerceIn(0f, 1f) * 65535).toInt()) + byteArrayOf(homeDir.toByte()))
        }
        if (authenticated) send(FrameType.BYE)
        leave()
        Prefs.setPausedForBankId(this, true)
        Restarter.schedule(this)
        val back = if (Restarter.canSwitchOn(this)) "Den slås på igen om en minut." else "Om en minut får du en notis för att slå på den igen."
        try {
            android.widget.Toast.makeText(this, "Glissando är avstängd så att BankID fungerar. $back", android.widget.Toast.LENGTH_LONG).show()
        } catch (e: Exception) { Log.w(TAG, "toast: ${e.message}") }
        // Give the goodbye a moment to leave over Bluetooth before everything is torn down.
        main.postDelayed({ disableSelf(); Restarter.hideService(this, true) }, 150)
    }

    /** Off by hand (the Quick Settings tile): pointer home, goodbye, and no restart. */
    fun switchOff() {
        Prefs.setPausedForBankId(this, false)
        if (active && authenticated) {
            val along = if (homeDir == Dir.LEFT || homeDir == Dir.RIGHT) y / (h - 1) else x / (w - 1)
            send(FrameType.PHONE_RETURN, Frame.u16Bytes((along.coerceIn(0f, 1f) * 65535).toInt()) + byteArrayOf(homeDir.toByte()))
        }
        if (authenticated) send(FrameType.BYE)
        leave()
        main.postDelayed({ disableSelf() }, 150)
    }

    override fun onDestroy() {
        instance = null
        stopLink()
        if (::pointer.isInitialized) pointer.hide()
        GlissandoTile.update(this)
        Status.set(if (pausedFor != null) (if (Restarter.canSwitchOn(this)) "avstängd för BankID, slås på igen om en minut" else "avstängd för BankID: slå på igen under Tillgänglighet") else "tjänsten är avstängd")
        super.onDestroy()
    }

    // ---- link ----

    fun hasBluetoothPermission(): Boolean = Build.VERSION.SDK_INT < 31 ||
        (checkSelfPermission(Manifest.permission.BLUETOOTH_ADVERTISE) == PackageManager.PERMISSION_GRANTED &&
            checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT) == PackageManager.PERMISSION_GRANTED)

    /** (Re)start with the current passphrase. Called at start and when the settings screen saves. */
    fun restartLink() {
        if (!::main.isInitialized) return
        stopLink()
        val pass = Passphrases.normalize(Prefs.passphrase(this))
        if (pass.isEmpty()) { Status.set("skriv in lösenfrasen från Glissando på datorn"); return }
        if (!hasBluetoothPermission()) { Status.set("ge appen Bluetooth-behörighet"); return }
        val gen = ++generation
        Status.set("förbereder nyckeln…")
        Thread {
            val c = LinkCrypto(Crypto.deriveKey(pass))   // 200 000 rounds of PBKDF2: a second or so
            main.post {
                if (gen != generation) return@post
                crypto = c
                ble = BlePeripheral(this, main, ::onPacket, ::onLink, Status::set).also { it.start() }
            }
        }.start()
    }

    private fun stopLink() {
        generation++
        leave()
        authenticated = false
        ble?.stop()
        ble = null
    }

    private fun onLink(up: Boolean) {
        authenticated = false
        acked = false
        heard = false
        crypto?.endSession()
        leave()
        if (up) {
            myNonce = Crypto.nonce16()
            sendHello()
            Status.set("ansluten, loggar in…")
        } else Status.set("väntar på datorn")
    }

    private fun send(type: Int, payload: ByteArray = ByteArray(0)) {
        val c = crypto ?: return
        ble?.send(c.seal(Frame(type, payload).encode()))
    }

    private fun sendHello() {
        lastHello = SystemClock.uptimeMillis()
        val size = pointer.screenSize()
        val name = (Build.MANUFACTURER + " " + Build.MODEL).trim().toByteArray(Charsets.UTF_8).let { if (it.size > 40) it.copyOf(40) else it }
        send(FrameType.PHONE_HELLO, byteArrayOf(2) + myNonce + Frame.u16Bytes(size.x) + Frame.u16Bytes(size.y) + Prefs.deviceId(this) + name)
    }

    private fun onPacket(packet: ByteArray) {
        val plain = crypto?.open(packet) ?: return
        val f = Frame.decode(plain) ?: return
        lastFromPc = SystemClock.uptimeMillis()
        when (f.type) {
            FrameType.PHONE_HELLO -> {
                if (f.payload.size < 17 || f.payload[0].toInt() < 1) return
                pcName = String(f.payload, 17, f.payload.size - 17, Charsets.UTF_8)
                send(FrameType.HELLO_ACK, f.payload.copyOfRange(1, 17))
                if (f.payload[0].toInt() >= 2 && crypto?.session == null) crypto?.startSession(f.payload.copyOfRange(1, 17), myNonce)
                heard = true
                checkLoggedIn()
            }
            FrameType.HELLO_ACK -> if (f.payload.contentEquals(myNonce)) {
                acked = true
                checkLoggedIn()
            }
            FrameType.PING -> send(FrameType.PONG, f.payload)
            FrameType.BYE -> { leave(); authenticated = false; Status.set("$pcName har stängt av") }
            else -> if (authenticated) control(f)
        }
    }

    private fun checkLoggedIn() {
        if (authenticated || !acked || !heard) return
        authenticated = true
        Status.set("ihopkopplad med $pcName")
        // Sharing the screen already (the link dropped and came back): tell the PC where again.
        MirrorService.instance?.let { m -> m.handler.post { m.announce() } }
    }

    private val watchdog = object : Runnable {
        override fun run() {
            // The PC sends ControlAlive twice a second while it drives the phone; silence means it is gone.
            if (active && SystemClock.uptimeMillis() - lastFromPc > 2500) { Log.i(TAG, "PC silent: releasing"); leave() }
            // Not logged in yet: say hello again, in case the PC missed the first one.
            if (!authenticated && ble?.linked == true && SystemClock.uptimeMillis() - lastHello > 2000) sendHello()
            main.postDelayed(this, 500)
        }
    }

    // ---- control ----

    private fun control(f: Frame) {
        when (f.type) {
            FrameType.PHONE_ENTER -> if (f.payload.size >= 3) enter(f.u16(0) / 65535f, f.payload[2].toInt())
            FrameType.PHONE_MIRROR -> if (f.payload.isNotEmpty()) {
                if (f.payload[0].toInt() == 0) MirrorService.stop(this)
                else {
                    val p = f.payload
                    var ssid = ""; var pass = ""
                    if (p.size >= 6) {
                        val n = p[5].toInt() and 0xFF
                        if (p.size >= 7 + n) {
                            ssid = String(p, 6, n, Charsets.UTF_8)
                            val m = p[6 + n].toInt() and 0xFF
                            if (p.size >= 7 + n + m) pass = String(p, 7 + n, m, Charsets.UTF_8)
                        }
                    }
                    startMirror(if (p.size >= 5) f.u16(1) else 0, if (p.size >= 5) f.u16(3) else 0, ssid, pass)
                }
            }
            FrameType.LEAVE -> leave()
            FrameType.MOUSE_MOVE -> if (active && f.payload.size >= 4) move(f.i16(0), f.i16(2))
            FrameType.MOUSE_BUTTON -> if (active && f.payload.size >= 2) button(f.payload[0].toInt(), f.payload[1].toInt() != 0)
            FrameType.MOUSE_WHEEL -> if (active && f.payload.size >= 3) wheel(f.i16(0), f.payload[2].toInt() != 0)
            FrameType.PHONE_KEY -> if (active && f.payload.size >= 3) {
                val flags = f.payload[2].toInt()
                if ((flags and 1) == 0) key(f.u16(0), flags, String(f.payload, 3, f.payload.size - 3, Charsets.UTF_8))
            }
        }
    }

    private fun enter(along: Float, dir: Int) {
        val size = pointer.screenSize()
        w = size.x; h = size.y
        homeDir = Dir.opposite(dir)
        when (dir) {
            Dir.RIGHT -> { x = 0f; y = along * (h - 1) }
            Dir.LEFT -> { x = (w - 1).toFloat(); y = along * (h - 1) }
            Dir.DOWN -> { y = 0f; x = along * (w - 1) }
            else -> { y = (h - 1).toFloat(); x = along * (w - 1) }
        }
        active = true
        leftDown = false
        stroke.clear()
        pointer.moveTo(x, y)
        Status.set("styrs från $pcName")
    }

    private fun leave() {
        if (!active) return
        active = false
        leftDown = false
        stroke.clear()
        pointer.hide()
        if (authenticated) Status.set("ihopkopplad med $pcName")
    }

    private fun move(dx: Int, dy: Int) {
        // A touch of acceleration: slow hand movements stay precise, fast ones cross the dense screen quickly.
        val speed = Prefs.speed(this) * (1f + min(hypot(dx.toFloat(), dy.toFloat()), 30f) / 30f)
        val nx = x + dx * speed
        val ny = y + dy * speed
        val out = when (homeDir) {
            Dir.LEFT -> nx < 0 && dx < 0
            Dir.RIGHT -> nx > w - 1 && dx > 0
            Dir.UP -> ny < 0 && dy < 0
            else -> ny > h - 1 && dy > 0
        }
        if (out && !leftDown) {
            val along = if (homeDir == Dir.LEFT || homeDir == Dir.RIGHT) y / (h - 1) else x / (w - 1)
            send(FrameType.PHONE_RETURN, Frame.u16Bytes((along.coerceIn(0f, 1f) * 65535).toInt()) + byteArrayOf(homeDir.toByte()))
            leave()
            return
        }
        x = nx.coerceIn(0f, (w - 1).toFloat())
        y = ny.coerceIn(0f, (h - 1).toFloat())
        pointer.moveTo(x, y)
        if (leftDown) {
            val now = SystemClock.uptimeMillis()
            val last = stroke.lastOrNull()
            if (last == null || now - last.third >= 12) stroke.add(Triple(x, y, now))
        }
    }

    private fun button(b: Int, down: Boolean) {
        when (b) {
            1 -> if (down) {
                leftDown = true
                stroke.clear()
                stroke.add(Triple(x, y, SystemClock.uptimeMillis()))
            } else if (leftDown) {
                leftDown = false
                stroke.add(Triple(x, y, SystemClock.uptimeMillis()))
                replay(ArrayList(stroke))
                stroke.clear()
            }
            2, 4 -> if (!down) performGlobalAction(GLOBAL_ACTION_BACK)
            3 -> if (!down) performGlobalAction(GLOBAL_ACTION_HOME)
            5 -> if (!down) performGlobalAction(GLOBAL_ACTION_RECENTS)
        }
    }

    /** A press-and-release becomes a tap (or a long press if held), a press-move-release a swipe or drag with the
     *  hand's own timing. Replayed after the release: a live gesture cannot be continued reliably. */
    private fun replay(pts: List<Triple<Float, Float, Long>>) {
        val first = pts.first()
        val held = (pts.last().third - first.third)
        val moved = pts.any { hypot(it.first - first.first, it.second - first.second) > 12 }
        val path = Path()
        path.moveTo(first.first, first.second)
        val duration: Long
        if (!moved) {
            path.lineTo(first.first + 1, first.second)
            duration = if (held < 400) 40 else min(held, 3000)
        } else {
            for (p in pts.drop(1)) path.lineTo(p.first, p.second)
            duration = held.coerceIn(60, 8000)
        }
        gesture(path, duration)
    }

    private fun gesture(path: Path, duration: Long) {
        try {
            val g = GestureDescription.Builder().addStroke(GestureDescription.StrokeDescription(path, 0, duration)).build()
            dispatchGesture(g, null, null)
        } catch (e: Exception) { Log.w(TAG, "gesture: ${e.message}") }
    }

    private fun wheel(delta: Int, horizontal: Boolean) {
        if (horizontal) wheelH += delta else wheelV += delta
        if (wheelPending) return
        wheelPending = true
        main.postDelayed({
            wheelPending = false
            val v = wheelV; val hz = wheelH
            wheelV = 0; wheelH = 0
            if (!active) return@postDelayed
            // One notch (120) moves the content about an eighth of the screen. Wheel up = content down = finger down.
            val path = Path()
            if (v != 0) {
                val d = (v / 120f * h / 8f).coerceIn(-h * 0.6f, h * 0.6f)
                val y0 = (y - d / 2).coerceIn(2f, h - 3f)
                path.moveTo(x, y0); path.lineTo(x, (y0 + d).coerceIn(2f, h - 3f))
            } else if (hz != 0) {
                val d = (hz / 120f * w / 6f).coerceIn(-w * 0.6f, w * 0.6f)
                val x0 = (x + d / 2).coerceIn(2f, w - 3f)
                path.moveTo(x0, y); path.lineTo((x0 - d).coerceIn(2f, w - 3f), y)
            } else return@postDelayed
            gesture(path, 220)
        }, 40)
    }

    // ---- the screen on the PC (MirrorService) ----

    /** The PC asked for the screen: Android's sharing dialog comes up (an accessibility service may open it from
     *  the background). Already sharing: just say where to connect again. */
    fun startMirror(maxW: Int, maxH: Int, ssid: String = "", pass: String = "") {
        val m = MirrorService.instance
        if (m != null) { m.handler.post { m.joinWifi(ssid, pass); m.announce() }; return }
        try {
            startActivity(android.content.Intent(this, MirrorActivity::class.java)
                .addFlags(android.content.Intent.FLAG_ACTIVITY_NEW_TASK or android.content.Intent.FLAG_ACTIVITY_NO_ANIMATION)
                .putExtra(MirrorActivity.EXTRA_MAX_W, maxW)
                .putExtra(MirrorActivity.EXTRA_MAX_H, maxH)
                .putExtra(MirrorActivity.EXTRA_SSID, ssid)
                .putExtra(MirrorActivity.EXTRA_PASS, pass))
            Status.set("tryck på Starta för att visa skärmen på datorn")
        } catch (e: Exception) {
            Log.w(TAG, "mirror dialog: ${e.message}")
            sendMirrorState(MirrorService.STATE_FAILED)
        }
    }

    /** Any thread. */
    fun sendMirrorState(state: Int, port: Int = 0, token: ByteArray? = null, addresses: List<ByteArray> = emptyList()) {
        var p = byteArrayOf(state.toByte())
        if (state == MirrorService.STATE_READY && token != null) {
            p += Frame.u16Bytes(port) + token + byteArrayOf(addresses.size.toByte())
            for (a in addresses) p += a
        }
        main.post { if (authenticated) send(FrameType.PHONE_MIRROR_STATE, p) }
    }

    /** The link's key on channel 3, for the screen's TCP connection. */
    fun mirrorCrypto(): Crypto? = crypto?.onChannel(3)

    fun statusLine(): String = if (authenticated) "ihopkopplad med $pcName" else "väntar på datorn"

    fun playStroke(pts: List<Triple<Float, Float, Long>>) { if (pts.isNotEmpty()) replay(pts) }

    /** The wheel over the PC's picture of the phone: a swipe at that point, as [wheel] does at the pointer. */
    fun scrollAt(px: Float, py: Float, v: Int, hz: Int) {
        if (!::pointer.isInitialized) return
        val size = pointer.screenSize()
        val sw = size.x; val sh = size.y
        val path = Path()
        if (v != 0) {
            val d = (v / 120f * sh / 8f).coerceIn(-sh * 0.6f, sh * 0.6f)
            val y0 = (py - d / 2).coerceIn(2f, sh - 3f)
            path.moveTo(px, y0); path.lineTo(px, (y0 + d).coerceIn(2f, sh - 3f))
        } else if (hz != 0) {
            val d = (hz / 120f * sw / 6f).coerceIn(-sw * 0.6f, sw * 0.6f)
            val x0 = (px + d / 2).coerceIn(2f, sw - 3f)
            path.moveTo(x0, py); path.lineTo((x0 - d).coerceIn(2f, sw - 3f), py)
        } else return
        gesture(path, 220)
    }

    fun mirrorButton(b: Int) {
        when (b) {
            1 -> performGlobalAction(GLOBAL_ACTION_BACK)
            2 -> performGlobalAction(GLOBAL_ACTION_HOME)
            3 -> performGlobalAction(GLOBAL_ACTION_RECENTS)
        }
    }

    fun mirrorKey(vk: Int, flags: Int, text: String) = key(vk, flags, text)

    // ---- keyboard ----

    private fun key(vk: Int, flags: Int, text: String) {
        val ctrl = (flags and 2) != 0
        val alt = (flags and 4) != 0
        val shift = (flags and 8) != 0
        val win = (flags and 16) != 0
        when {
            vk == 0x1B -> { performGlobalAction(GLOBAL_ACTION_BACK); return }
            vk == 0x5B || vk == 0x5C -> { performGlobalAction(GLOBAL_ACTION_HOME); return }
            win || alt -> return
        }
        if (ctrl) { shortcut(vk); return }
        if (text.isNotEmpty()) { type(text); return }
        val code = when (vk) {
            0x08 -> KeyEvent.KEYCODE_DEL
            0x2E -> KeyEvent.KEYCODE_FORWARD_DEL
            0x0D -> KeyEvent.KEYCODE_ENTER
            0x09 -> KeyEvent.KEYCODE_TAB
            0x25 -> KeyEvent.KEYCODE_DPAD_LEFT
            0x26 -> KeyEvent.KEYCODE_DPAD_UP
            0x27 -> KeyEvent.KEYCODE_DPAD_RIGHT
            0x28 -> KeyEvent.KEYCODE_DPAD_DOWN
            0x24 -> KeyEvent.KEYCODE_MOVE_HOME
            0x23 -> KeyEvent.KEYCODE_MOVE_END
            0x21 -> KeyEvent.KEYCODE_PAGE_UP
            0x22 -> KeyEvent.KEYCODE_PAGE_DOWN
            else -> return
        }
        special(code, if (shift) KeyEvent.META_SHIFT_ON or KeyEvent.META_SHIFT_LEFT_ON else 0)
    }

    private fun type(text: String) {
        if (Build.VERSION.SDK_INT >= 33) {
            val ic = inputMethod?.currentInputConnection
            if (ic != null) { ic.commitText(text, 1, null); return }
        }
        editFocused { cur, s, e -> Triple(cur.substring(0, s) + text + cur.substring(e), s + text.length, true) }
    }

    private fun special(code: Int, meta: Int) {
        if (Build.VERSION.SDK_INT >= 33) {
            val ic = inputMethod?.currentInputConnection
            if (ic != null) {
                val t = SystemClock.uptimeMillis()
                ic.sendKeyEvent(KeyEvent(t, t, KeyEvent.ACTION_DOWN, code, 0, meta))
                ic.sendKeyEvent(KeyEvent(t, t, KeyEvent.ACTION_UP, code, 0, meta))
                return
            }
        }
        // Before Android 13 (the Boox): edit the focused field's text directly.
        when (code) {
            KeyEvent.KEYCODE_DEL -> editFocused { cur, s, e ->
                if (s != e) Triple(cur.substring(0, s) + cur.substring(e), s, true)
                else if (s > 0) Triple(cur.substring(0, s - 1) + cur.substring(e), s - 1, true) else null
            }
            KeyEvent.KEYCODE_FORWARD_DEL -> editFocused { cur, s, e ->
                if (s != e) Triple(cur.substring(0, s) + cur.substring(e), s, true)
                else if (e < cur.length) Triple(cur.substring(0, s) + cur.substring(e + 1), s, true) else null
            }
            KeyEvent.KEYCODE_ENTER -> editFocused { cur, s, e ->
                if (isMultiLine) Triple(cur.substring(0, s) + "\n" + cur.substring(e), s + 1, true) else null
            }
            KeyEvent.KEYCODE_DPAD_LEFT -> editFocused { cur, s, e -> Triple(cur, if (s != e) s else (s - 1).coerceAtLeast(0), false) }
            KeyEvent.KEYCODE_DPAD_RIGHT -> editFocused { cur, s, e -> Triple(cur, if (s != e) e else (e + 1).coerceAtMost(cur.length), false) }
            KeyEvent.KEYCODE_MOVE_HOME -> editFocused { cur, _, _ -> Triple(cur, 0, false) }
            KeyEvent.KEYCODE_MOVE_END -> editFocused { cur, _, _ -> Triple(cur, cur.length, false) }
        }
    }

    private fun shortcut(vk: Int) {
        val id = when (vk) {
            0x41 -> android.R.id.selectAll
            0x43 -> android.R.id.copy
            0x58 -> android.R.id.cut
            0x56 -> android.R.id.paste
            else -> 0
        }
        if (Build.VERSION.SDK_INT >= 33) {
            val ic = inputMethod?.currentInputConnection
            if (ic != null) {
                if (id != 0) ic.performContextMenuAction(id)
                else if (vk in 0x41..0x5A) {
                    val t = SystemClock.uptimeMillis()
                    val code = KeyEvent.KEYCODE_A + (vk - 0x41)
                    val meta = KeyEvent.META_CTRL_ON or KeyEvent.META_CTRL_LEFT_ON
                    ic.sendKeyEvent(KeyEvent(t, t, KeyEvent.ACTION_DOWN, code, 0, meta))
                    ic.sendKeyEvent(KeyEvent(t, t, KeyEvent.ACTION_UP, code, 0, meta))
                }
                return
            }
        }
        val node = focused() ?: return
        when (id) {
            android.R.id.copy -> node.performAction(AccessibilityNodeInfo.ACTION_COPY)
            android.R.id.cut -> node.performAction(AccessibilityNodeInfo.ACTION_CUT)
            android.R.id.paste -> node.performAction(AccessibilityNodeInfo.ACTION_PASTE)
            android.R.id.selectAll -> editFocused { cur, _, _ -> null.also { select(node, 0, cur.length) } }
        }
    }

    private fun focused(): AccessibilityNodeInfo? = rootInActiveWindow?.findFocus(AccessibilityNodeInfo.FOCUS_INPUT)

    /** Rewrite the focused field: [f] gets its text and selection and returns the new text, caret, and whether
     *  the text changed; null leaves it alone. */
    private fun editFocused(f: AccessibilityNodeInfo.(String, Int, Int) -> Triple<String, Int, Boolean>?) {
        val node = focused() ?: return
        if (!node.isEditable) return
        val cur = if (Build.VERSION.SDK_INT >= 26 && node.isShowingHintText) "" else (node.text?.toString() ?: "")
        var s = node.textSelectionStart
        var e = node.textSelectionEnd
        if (s < 0 || e < 0) { s = cur.length; e = cur.length }
        if (s > e) { val t = s; s = e; e = t }
        s = s.coerceIn(0, cur.length); e = e.coerceIn(0, cur.length)
        val (text, caret, changed) = node.f(cur, s, e) ?: return
        if (changed) {
            val args = Bundle()
            args.putCharSequence(AccessibilityNodeInfo.ACTION_ARGUMENT_SET_TEXT_CHARSEQUENCE, text)
            node.performAction(AccessibilityNodeInfo.ACTION_SET_TEXT, args)
        }
        select(node, caret, caret)
    }

    private fun select(node: AccessibilityNodeInfo, s: Int, e: Int) {
        val args = Bundle()
        args.putInt(AccessibilityNodeInfo.ACTION_ARGUMENT_SELECTION_START_INT, s)
        args.putInt(AccessibilityNodeInfo.ACTION_ARGUMENT_SELECTION_END_INT, e)
        node.performAction(AccessibilityNodeInfo.ACTION_SET_SELECTION, args)
    }
}
