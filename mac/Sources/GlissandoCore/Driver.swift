import Foundation

/// This Mac driving another Glissando machine: a Windows PC with "Other Glissando PCs may add this PC as a
/// screen" on (Phone/SatelliteServer.cs), another Mac, a Raspberry Pi or a phone. This Mac is the central and
/// speaks as a PC does (Phone/PhoneLink.cs, pi/glissando_pi/pclink.py): wait for the peer's hello, answer
/// with its own, both move to the link key. Free of Bluetooth: the transport hands packets in and out.
public final class DriverLink {
    public static let quietPing = 2.0
    public static let quietDrop = 8.0
    public static let minGap = 0.008     // a fast mouse reports 1000 times a second; BLE takes a write every 7.5 ms or so

    public let crypto: LinkCrypto
    let sendPacket: (Data) -> Void
    let clock: () -> Double
    public var name: String
    public var layout: String = "se"
    public var iso: Bool = true
    public var swapCommand: Bool = true
    public var syncClipboard: Bool = true
    public var readClipboard: () -> String? = { nil }
    public var writeClipboard: (String) -> Void = { _ in }
    /// The pointer came back over the edge, at `along` (0...1).
    public var onReturn: (Double) -> Void = { _ in }
    public var onState: () -> Void = {}
    public var onDrop: () -> Void = {}

    public private(set) var linked = false
    public private(set) var authenticated = false
    public private(set) var driving = false
    public private(set) var peerName = ""
    public private(set) var peerVersion: UInt8 = 0
    public private(set) var peerId = ""          // hex of its 8-byte hello id; "v1:name" before version 2
    public private(set) var peerSize = (w: 0, h: 0)
    private var acked = false, heard = false
    private var nonce = Data()
    private var lastRx = 0.0
    private var lastAlive = 0.0
    private var dx = 0.0, dy = 0.0, lastMove = 0.0
    private var keys: [UInt16: UInt16] = [:]     // Mac key -> virtual key held over there
    private var buttons: Set<UInt8> = []
    private var modBits: UInt8 = 0
    private var lastSynced: String?
    private let assembler = ClipboardAssembler()
    private var clipId: UInt8 = 0

    public init(crypto: LinkCrypto, name: String,
                clock: @escaping () -> Double = { ProcessInfo.processInfo.systemUptime },
                send: @escaping (Data) -> Void) {
        precondition(crypto.isCentral)
        self.crypto = crypto
        self.name = name
        self.clock = clock
        sendPacket = send
    }

    func send(_ f: Frame) {
        guard linked else { return }
        if !LinkCrypto.handshake.contains(f.type) && !authenticated { return }
        sendPacket(crypto.seal(f))
    }

    public func onLink(_ up: Bool) {
        let was = authenticated
        linked = up
        authenticated = false; acked = false; heard = false
        nonce = Data()
        crypto.endSession()
        lastRx = clock()
        if !up { driving = false; keys.removeAll(); buttons.removeAll(); modBits = 0; heldAlt.removeAll(); sentAlt.removeAll() }
        if was || up { onState() }
    }

    public func onPacket(_ packet: Data) {
        guard let f = crypto.open(packet) else { return }
        lastRx = clock()
        switch f.type {
        case FrameType.phoneHello:
            hello(f)
        case FrameType.helloAck:
            if !acked && nonce.count == 16 && f.payload == nonce { acked = true; check() }
        case FrameType.phoneReturn:
            if authenticated && f.count >= 3 && driving {
                driving = false
                keys.removeAll(); buttons.removeAll(); modBits = 0; heldAlt.removeAll(); sentAlt.removeAll()
                onReturn(Double(f.u16(0)) / 65535)
            }
        case FrameType.clipboard:
            if authenticated, let text = assembler.add(f), syncClipboard {
                lastSynced = text
                writeClipboard(text)
            }
        case FrameType.ping:
            send(Frame(FrameType.pong, f.payload))
        case FrameType.bye:
            onDrop()
        default:
            break
        }
    }

    func hello(_ f: Frame) {
        guard f.count >= 21, f.u8(0) >= 1 else { return }
        let version = min(f.u8(0), Frame.version)
        peerVersion = version
        let nameAt = version >= 2 ? 29 : 21
        guard f.count >= nameAt else { return }
        peerName = String(decoding: f.bytes(nameAt), as: UTF8.self)
        peerSize = (Int(f.u16(17)), Int(f.u16(19)))
        peerId = version >= 2 ? f.bytes(21, 29).hex : "v1:" + peerName
        send(Frame(FrameType.helloAck, f.bytes(1, 17)))
        if nonce.isEmpty { nonce = KeyDerivation.randomBytes(16) }
        if !acked { send(Frame.driverHello(version: version, nonce: nonce, name: name)) }
        if version >= 2 && !crypto.hasSession { crypto.startSession(centralNonce: nonce, peripheralNonce: f.bytes(1, 17)) }
        heard = true
        check()
    }

    func check() {
        if !authenticated && acked && heard {
            authenticated = true
            onState()
        }
    }

    /// Twice a second.
    public func tick() {
        guard linked else { return }
        let now = clock()
        if driving && now - lastAlive >= 0.45 { lastAlive = now; send(Frame(FrameType.controlAlive)) }
        let quiet = now - lastRx
        if quiet > DriverLink.quietPing { send(Frame.ping(Int64(now * 1000))) }
        if quiet > DriverLink.quietDrop { onDrop() }
    }

    // ---- driving ----

    /// The pointer goes over: `along` 0...1 along the edge, `travel` the direction it moves.
    public func enter(along: Double, travel: Dir) {
        driving = true
        keys.removeAll(); buttons.removeAll(); modBits = 0; heldAlt.removeAll(); sentAlt.removeAll()
        dx = 0; dy = 0
        sendClipboardIfChanged()
        send(Frame.crossing(FrameType.phoneEnter, along: along, dir: travel))
        lastAlive = clock()
        send(Frame(FrameType.controlAlive))
    }

    func sendClipboardIfChanged() {
        guard syncClipboard, peerVersion >= Frame.clipboardVersion, let text = readClipboard(), !text.isEmpty, text != lastSynced else { return }
        lastSynced = text
        clipId &+= 1
        for f in ClipboardFrames.frames(id: clipId, text: text) { send(f) }
    }

    public func motion(_ mx: Double, _ my: Double) {
        dx += mx
        dy += my
        flush()
    }

    public func flush(force: Bool = false) {
        let ix = Int(dx.rounded(.towardZero)), iy = Int(dy.rounded(.towardZero))
        guard ix != 0 || iy != 0 else { return }
        let now = clock()
        if !force && now - lastMove < DriverLink.minGap { return }
        send(Frame.move(ix, iy))
        dx -= Double(ix); dy -= Double(iy)
        lastMove = now
    }

    public func button(_ b: UInt8, down: Bool) {
        flush(force: true)
        guard (1...5).contains(b) else { return }
        if down { buttons.insert(b) } else { buttons.remove(b) }
        send(Frame.button(b, down: down))
    }

    /// Windows' units: 120 a notch, positive away from the user or to the right.
    public func wheel(_ delta: Int, horizontal: Bool) {
        flush(force: true)
        send(Frame.wheel(delta, horizontal: horizontal))
    }

    static let modBit: [UInt16: UInt8] = [0xA0: KeyFlags.shift, 0xA1: KeyFlags.shift, 0xA2: KeyFlags.ctrl,
                                          0xA3: KeyFlags.ctrl, 0xA4: KeyFlags.alt, 0xA5: KeyFlags.alt,
                                          0x5B: KeyFlags.win, 0x5C: KeyFlags.win]

    /// A Mac key went down or up; `text` is what it types here (nothing for a dead key or a shortcut).
    /// Option is held back until a key needs it: a character typed with Option (@, {, ...) travels as text, and
    /// an Alt pressed and released around it would open the menu bar of a Windows program.
    public func key(macCode: UInt16, down: Bool, text: String = "") {
        flush(force: true)
        let vk: UInt16
        if down {
            guard let v = keys[macCode] ?? Keymap.vk(macKey: macCode, layout: layout, iso: iso, swap: swapCommand) else { return }
            vk = v
            keys[macCode] = v
        } else {
            guard let v = keys.removeValue(forKey: macCode) else { return }
            vk = v
        }
        let isAlt = vk == Keymap.vkLMenu || vk == Keymap.vkRMenu
        if isAlt {
            if down { heldAlt.insert(vk); return }
            heldAlt.remove(vk)
            if sentAlt.remove(vk) != nil { sendKey(vk, down: false, text: "") }
            return
        }
        if down && text.isEmpty {
            for a in heldAlt where !sentAlt.contains(a) { sentAlt.insert(a); sendKey(a, down: true, text: "") }
        }
        sendKey(vk, down: down, text: down ? text : "")
    }

    private var heldAlt: Set<UInt16> = []
    private var sentAlt: Set<UInt16> = []

    func sendKey(_ vk: UInt16, down: Bool, text: String) {
        if let bit = DriverLink.modBit[vk] {
            // Stays set while another key of the same bit is still down (both Shifts).
            let other = keys.values.contains { DriverLink.modBit[$0] == bit && $0 != vk } || (bit == KeyFlags.alt && !sentAlt.isEmpty && down)
            modBits = down || other ? modBits | bit : modBits & ~bit
        }
        var flags = modBits | (down ? 0 : KeyFlags.up)
        if !text.isEmpty { flags &= ~KeyFlags.alt }
        send(Frame.key(vk: vk, flags: flags, text: text))
    }

    /// Let go of everything held over there, and say the pointer has left.
    public func leave() {
        for (code, _) in keys { key(macCode: code, down: false) }
        heldAlt.removeAll(); sentAlt.removeAll()
        for b in buttons { send(Frame.button(b, down: false)) }
        buttons.removeAll()
        if driving { send(Frame(FrameType.leave)) }
        driving = false
    }

    public var isDown: (keys: Bool, buttons: Bool) { (!keys.isEmpty, !buttons.isEmpty) }
}
