package se.glissando.phone

import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.security.SecureRandom
import javax.crypto.Cipher
import javax.crypto.Mac
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

/** Frame types shared with the Windows side (src/Glissando/Protocol.cs, FrameType). */
object FrameType {
    const val HELLO_ACK = 2       // peer nonce(16)
    const val PING = 3            // timestamp(8)
    const val MOUSE_MOVE = 4      // dx(i16) dy(i16)
    const val MOUSE_BUTTON = 5    // button(1) down(1)
    const val MOUSE_WHEEL = 6     // delta(i16) horizontal(1)
    const val LEAVE = 9
    const val PONG = 12
    const val CONTROL_ALIVE = 15
    const val BYE = 25
    const val PHONE_HELLO = 60    // version(1) nonce(16) [phone: width(u16) height(u16) (v2: id(8))] name(UTF-8)
    const val PHONE_ENTER = 61    // along(u16: 0..65535 along the edge) dir(1: the PC cursor's travel direction)
    const val PHONE_RETURN = 62   // along(u16) dir(1: the travel direction back toward the PC)
    const val PHONE_KEY = 63      // vk(u16) flags(1: bit0 up, bit1 ctrl, bit2 alt, bit3 shift, bit4 win) text(UTF-8)

    // The phone's screen on the PC (MirrorService). Started and found over Bluetooth; the picture and the input in
    // its window travel over TCP (Wi-Fi Direct or a home network), sealed with the link's key on channel 3.
    const val PHONE_MIRROR = 64        // PC->phone (BLE): op(1: 1 start, 0 stop) [start: maxW(u16) maxH(u16) n(1) Wi-Fi Direct name, n(1) its password]
    const val PHONE_MIRROR_STATE = 65  // phone->PC (BLE): state(1: 0 off, 1 ready, 2 declined, 3 failed) [ready: port(u16) token(16) n(1) ipv4(4)*n]
    const val MIRROR_HELLO = 66        // PC->phone (TCP): token(16) nonce(16) maxW(u16) maxH(u16)
    const val MIRROR_HELLO_ACK = 67    // phone->PC (TCP): nonce(16)
    const val MIRROR_VIDEO = 68        // phone->PC (TCP): flags(1: bit0 key frame) w(u16) h(u16) + H.264 Annex B
    const val MIRROR_TOUCH = 69        // PC->phone (TCP): action(1: 0 down, 1 move, 2 up) x(u16) y(u16), 0..65535 over the picture
    const val MIRROR_SCROLL = 70       // PC->phone (TCP): x(u16) y(u16) vertical(i16) horizontal(i16), 120 per wheel notch
    const val MIRROR_BUTTON = 71       // PC->phone (TCP): 1 back, 2 home, 3 recent apps
    const val MIRROR_SIZE = 72         // PC->phone (TCP): maxW(u16) maxH(u16): the viewer's window; the picture is re-encoded to fit
    const val MIRROR_KEYFRAME = 73     // PC->phone (TCP): empty: send a key frame now
}

/** Travel directions, as Glissando's Dir enum. */
object Dir {
    const val LEFT = 0
    const val RIGHT = 1
    const val UP = 2
    const val DOWN = 3
    fun opposite(d: Int) = when (d) { LEFT -> RIGHT; RIGHT -> LEFT; UP -> DOWN; else -> UP }
}

class Frame(val type: Int, val payload: ByteArray) {
    fun encode(): ByteArray = ByteArray(1 + payload.size).also { it[0] = type.toByte(); payload.copyInto(it, 1) }
    private fun le() = ByteBuffer.wrap(payload).order(ByteOrder.LITTLE_ENDIAN)
    fun i16(o: Int): Int = le().getShort(o).toInt()
    fun u16(o: Int): Int = le().getShort(o).toInt() and 0xFFFF

    companion object {
        fun decode(plain: ByteArray): Frame? =
            if (plain.isEmpty()) null else Frame(plain[0].toInt() and 0xFF, plain.copyOfRange(1, plain.size))

        fun u16Bytes(v: Int) = byteArrayOf((v and 0xFF).toByte(), ((v shr 8) and 0xFF).toByte())
    }
}

/**
 * The passphrase as the PCs normalise it (Passphrases.Normalize): a generated Crockford code is upper-cased, its
 * dashes and spaces dropped and regrouped by four; anything else is only trimmed.
 */
object Passphrases {
    private const val ALPHABET = "0123456789ABCDEFGHJKMNPQRSTVWXYZ"
    private const val CHARS = 24

    fun normalize(typed: String): String {
        val t = typed.trim()
        val c = StringBuilder()
        for (ch in t.uppercase()) {
            if (ch == '-' || ch == ' ' || ch == '\t') continue
            val d = when (ch) { 'O' -> '0'; 'I', 'L' -> '1'; else -> ch }
            if (ALPHABET.indexOf(d) < 0) return t
            c.append(d)
        }
        if (c.length != CHARS) return t
        return c.chunked(4).joinToString("-")
    }
}

/**
 * AES-GCM framing, byte for byte as the PCs do it (Protocol.cs, Crypto): packet = counter(8, big-endian) ||
 * ciphertext || tag(16); nonce = direction(1) || channel(1) || 0(2) || counter(8). The PC is the BLE central
 * (direction 1), the phone the peripheral (2), and the phone link is channel 2, so its nonces never meet the
 * PC-to-PC link's under the same key.
 */
class Crypto(rawKey: ByteArray, private val channel: Byte = 2) {
    constructor(passphrase: String, channel: Byte = 2) : this(deriveKey(passphrase), channel)

    private val key = SecretKeySpec(rawKey, "AES")
    private var sendCounter = System.currentTimeMillis() shl 12
    private var highest = -1L
    private var window = 0UL

    @Synchronized
    fun seal(plain: ByteArray): ByteArray {
        val counter = ++sendCounter
        val c = Cipher.getInstance("AES/GCM/NoPadding")
        c.init(Cipher.ENCRYPT_MODE, key, GCMParameterSpec(128, nonce(DIR_SEND, counter)))
        val out = c.doFinal(plain)
        return ByteBuffer.allocate(8 + out.size).putLong(counter).put(out).array()
    }

    @Synchronized
    fun open(packet: ByteArray): ByteArray? {
        if (packet.size < 24) return null
        val counter = ByteBuffer.wrap(packet).long
        val behind = highest - counter
        if (highest >= 0 && behind >= 64) return null
        if (highest >= 0 && behind >= 0 && ((window shr behind.toInt()) and 1UL) != 0UL) return null
        val body = try {
            val c = Cipher.getInstance("AES/GCM/NoPadding")
            c.init(Cipher.DECRYPT_MODE, key, GCMParameterSpec(128, nonce(DIR_RECV, counter)))
            c.doFinal(packet, 8, packet.size - 8)
        } catch (e: Exception) { return null }
        if (highest < 0 || behind < 0) {
            val shift = if (highest < 0) 64L else -behind
            window = if (shift >= 64) 0UL else window shl shift.toInt()
            window = window or 1UL
            highest = counter
        } else window = window or (1UL shl behind.toInt())
        return body
    }

    private fun nonce(dir: Byte, counter: Long): ByteArray {
        val n = ByteArray(12)
        n[0] = dir; n[1] = channel
        ByteBuffer.wrap(n, 4, 8).putLong(counter)
        return n
    }

    companion object {
        const val OVERHEAD = 8 + 16
        private const val DIR_SEND: Byte = 2
        private const val DIR_RECV: Byte = 1
        private val random = SecureRandom()
        fun nonce16(): ByteArray = ByteArray(16).also { random.nextBytes(it) }

        fun deriveKey(passphrase: String): ByteArray =
            pbkdf2(passphrase.toByteArray(Charsets.UTF_8), "Glissando-v1".toByteArray(Charsets.US_ASCII), 200_000)

        /** PBKDF2-HMAC-SHA256 over the passphrase's UTF-8 bytes, as .NET's Rfc2898DeriveBytes.Pbkdf2 does it. */
        fun pbkdf2(password: ByteArray, salt: ByteArray, iterations: Int): ByteArray {
            val mac = Mac.getInstance("HmacSHA256")
            mac.init(SecretKeySpec(password, "HmacSHA256"))
            mac.update(salt)
            mac.update(byteArrayOf(0, 0, 0, 1))
            var u = mac.doFinal()
            val t = u.copyOf()
            for (i in 1 until iterations) {
                u = mac.doFinal(u)
                for (j in t.indices) t[j] = (t[j].toInt() xor u[j].toInt()).toByte()
            }
            return t
        }
    }
}

/**
 * As LinkCrypto on the PC (Protocol.cs): once both hellos are known (version 2), the link moves to a key of its own,
 * HMAC-SHA256(passphrase key, "Glissando-link-v2" || PC's nonce || phone's nonce), so several phones, Pis and PCs
 * sharing one passphrase never reuse a GCM nonce under the same key. The handshake (hellos, acks, pings) stays
 * under the passphrase's key; nothing else is taken under it once the link key is in use.
 */
class LinkCrypto(private val key: ByteArray) {
    private val base = Crypto(key)
    @Volatile var session: Crypto? = null
        private set
    @Volatile private var sessionKey: ByteArray? = null

    /** The link's key (the session's once there is one) on another channel, with counters of its own: the screen's
     *  TCP connection (MirrorService) uses channel 3. */
    fun onChannel(ch: Byte): Crypto = Crypto(sessionKey ?: key, ch)

    fun startSession(pcNonce: ByteArray, myNonce: ByteArray) {
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(SecretKeySpec(key, "HmacSHA256"))
        mac.update("Glissando-link-v2".toByteArray(Charsets.US_ASCII))
        mac.update(pcNonce)
        mac.update(myNonce)
        val k = mac.doFinal()
        sessionKey = k
        session = Crypto(k)
    }

    fun endSession() { session = null; sessionKey = null }

    fun seal(plain: ByteArray): ByteArray {
        val s = session
        return if (s != null && plain.isNotEmpty() && !isHandshake(plain[0].toInt() and 0xFF)) s.seal(plain) else base.seal(plain)
    }

    fun open(packet: ByteArray): ByteArray? {
        val s = session
        if (s != null) s.open(packet)?.let { return it }
        val plain = base.open(packet) ?: return null
        if (s != null && (plain.isEmpty() || !isHandshake(plain[0].toInt() and 0xFF))) return null
        return plain
    }

    companion object {
        fun isHandshake(type: Int) = type == FrameType.PHONE_HELLO || type == FrameType.HELLO_ACK ||
            type == FrameType.PING || type == FrameType.PONG
    }
}
