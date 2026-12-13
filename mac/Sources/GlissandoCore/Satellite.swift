import Foundation

/// What a satellite link needs from the machine to move its pointer and type: CGEvent on a Mac, a fake in tests.
public protocol Injector: AnyObject {
    func displays() -> [Display]
    func moveTo(_ x: Double, _ y: Double, dx: Double, dy: Double, buttons: Set<UInt8>, mods: Set<Keymap.Mod>)
    func button(_ b: UInt8, down: Bool, x: Double, y: Double, mods: Set<Keymap.Mod>)
    /// Windows' wheel units: 120 a notch, positive away from the user (up) or to the right.
    func wheel(_ delta: Int, horizontal: Bool, mods: Set<Keymap.Mod>)
    func key(_ macCode: UInt16, down: Bool, repeat: Bool, mods: Set<Keymap.Mod>)
    /// A character as such, whatever the keyboard layout here: å, @ and { come out as typed on the other machine.
    func type(_ text: String, macCode: UInt16, down: Bool, repeat: Bool)
}

/// This Mac as a screen of another Glissando machine (a Windows PC's SatelliteHub, or another Mac): one
/// instance per machine connected to it. Handshake, entering and leaving, the pointer, keys and the clipboard,
/// as pi/glissando_pi/satellite.py does it. Free of Bluetooth: the transport hands packets in and out.
public final class SatelliteLink {
    public static let controlTimeout = 2.5    // the driver sends ControlAlive twice a second while it drives
    public static let helloEvery = 2.0

    public let crypto: LinkCrypto
    let inj: Injector
    let sendPacket: (Data) -> Void
    let clock: () -> Double
    public var name: String
    public var deviceId: Data
    public var layout: String = "se"
    public var iso: Bool = true
    public var swapCommand: Bool = true
    public var syncClipboard: Bool = true
    public var readClipboard: () -> String? = { nil }
    public var writeClipboard: (String) -> Void = { _ in }
    /// Driven from the given side, by the named machine (it lies on that side of this Mac).
    public var onEnter: (_ driver: String, _ home: Dir) -> Void = { _, _ in }
    public var onLeave: () -> Void = {}
    public var onState: () -> Void = {}

    public private(set) var linked = false
    public private(set) var authenticated = false
    public private(set) var active = false
    public private(set) var driverName = ""
    public private(set) var driverVersion: UInt8 = 0
    private var acked = false, heard = false
    private var myNonce = Data()
    private var lastHello = 0.0
    private var lastFromDriver = 0.0
    private(set) public var x = 0.0, y = 0.0
    private var home: Dir = .left
    private var buttons: Set<UInt8> = []
    private var mods: Set<Keymap.Mod> = []
    private enum Held { case mod(Keymap.Mod), code(UInt16), text(String, UInt16) }
    private var held: [UInt16: Held] = [:]
    private var ctrlEaten = false
    private var sendsText = false
    private var lastSynced: String?
    private let assembler = ClipboardAssembler()
    private var clipId: UInt8 = 0

    public init(crypto: LinkCrypto, injector: Injector, name: String, deviceId: Data,
                clock: @escaping () -> Double = { ProcessInfo.processInfo.systemUptime },
                send: @escaping (Data) -> Void) {
        self.crypto = crypto
        inj = injector
        self.name = name
        self.deviceId = deviceId
        self.clock = clock
        sendPacket = send
    }

    func send(_ f: Frame) {
        if !LinkCrypto.handshake.contains(f.type) && !authenticated { return }
        sendPacket(crypto.seal(f))
    }

    // ---- link ----

    public func onLink(_ up: Bool) {
        linked = up
        authenticated = false; acked = false; heard = false
        crypto.endSession()
        leave()
        if up {
            myNonce = KeyDerivation.randomBytes(16)
            sendHello()
        }
        onState()
    }

    func sendHello() {
        lastHello = clock()
        let b = Rect.union(inj.displays().map { $0.bounds })
        send(Frame.satelliteHello(nonce: myNonce, width: Int(b.w), height: Int(b.h), id: deviceId, name: name))
    }

    public func onPacket(_ packet: Data) {
        guard let f = crypto.open(packet) else { return }
        lastFromDriver = clock()
        switch f.type {
        case FrameType.phoneHello:
            guard f.count >= 17, f.u8(0) >= 1 else { return }
            driverName = String(decoding: f.bytes(17), as: UTF8.self)
            driverVersion = f.u8(0)
            send(Frame(FrameType.helloAck, f.bytes(1, 17)))
            if f.u8(0) >= 2 && !crypto.hasSession {
                crypto.startSession(centralNonce: f.bytes(1, 17), peripheralNonce: myNonce)
            }
            heard = true
            checkLoggedIn()
        case FrameType.helloAck:
            if f.payload == myNonce { acked = true; checkLoggedIn() }
        case FrameType.ping:
            send(Frame(FrameType.pong, f.payload))
        case FrameType.bye:
            leave()
            authenticated = false
            onState()
        default:
            if authenticated { control(f) }
        }
    }

    func checkLoggedIn() {
        if !authenticated && acked && heard {
            authenticated = true
            onState()
        }
    }

    /// Every half second.
    public func tick() {
        let now = clock()
        if active && now - lastFromDriver > SatelliteLink.controlTimeout { leave() }
        if linked && !authenticated && now - lastHello > SatelliteLink.helloEvery { sendHello() }
    }

    // ---- control ----

    func control(_ f: Frame) {
        let n = f.count
        switch f.type {
        case FrameType.phoneEnter where n >= 3:
            if let d = Dir(rawValue: f.u8(2)) { enter(Double(f.u16(0)) / 65535, d) }
        case FrameType.leave:
            leave()
        case FrameType.clipboard:
            if let text = assembler.add(f), syncClipboard {
                lastSynced = text
                writeClipboard(text)
            }
        case FrameType.mouseMove where active && n >= 4:
            move(Double(f.i16(0)), Double(f.i16(2)))
        case FrameType.mouseButton where active && n >= 2:
            button(f.u8(0), down: f.u8(1) != 0)
        case FrameType.mouseWheel where active && n >= 3:
            inj.wheel(Int(f.i16(0)), horizontal: f.u8(2) != 0, mods: mods)
        case FrameType.phoneKey where active && n >= 3:
            key(vk: f.u16(0), flags: f.u8(2), text: String(decoding: f.bytes(3), as: UTF8.self))
        default:
            break
        }
    }

    /// The pointer was moved here by hand while driven: carry on from there.
    public func syncPosition(_ px: Double, _ py: Double) { x = px; y = py }

    /// Whoever else drove this Mac lets go when one machine enters (the app calls this on the others).
    public func yield() { if active { leave() } }

    func enter(_ along: Double, _ d: Dir) {
        let b = Rect.union(inj.displays().map { $0.bounds })
        home = d.opposite
        switch d {
        case .right: (x, y) = (b.x, b.y + along * (b.h - 1))
        case .left: (x, y) = (b.maxX - 1, b.y + along * (b.h - 1))
        case .down: (x, y) = (b.x + along * (b.w - 1), b.y)
        case .up: (x, y) = (b.x + along * (b.w - 1), b.maxY - 1)
        }
        (x, y) = clamp(x, y, near: nil)
        active = true
        inj.moveTo(x, y, dx: 0, dy: 0, buttons: buttons, mods: mods)
        onEnter(driverName, home)
        onState()
    }

    /// Let go of everything held, so no key or button sticks here.
    public func leave() {
        for (_, h) in held {
            switch h {
            case .code(let c): inj.key(c, down: false, repeat: false, mods: [])
            case .text(let s, let c): inj.type(s, macCode: c, down: false, repeat: false)
            case .mod: break
            }
        }
        held.removeAll()
        mods.removeAll()
        ctrlEaten = false
        for b in buttons { inj.button(b, down: false, x: x, y: y, mods: []) }
        buttons.removeAll()
        if active {
            active = false
            onLeave()
            onState()
        }
    }

    func clamp(_ px: Double, _ py: Double, near: (Double, Double)?) -> (Double, Double) {
        let ds = inj.displays()
        if ds.contains(where: { $0.bounds.contains(px, py) }) { return (px, py) }
        // The display the pointer was on, else the nearest one.
        let ref = near ?? (px, py)
        let target = ds.first(where: { $0.bounds.contains(ref.0, ref.1) })
            ?? ds.min(by: { dist($0.bounds, ref) < dist($1.bounds, ref) })
        guard let r = target?.bounds else { return (px, py) }
        return (min(max(px, r.x), r.maxX - 1), min(max(py, r.y), r.maxY - 1))
    }

    func dist(_ r: Rect, _ p: (Double, Double)) -> Double {
        let cx = min(max(p.0, r.x), r.maxX), cy = min(max(p.1, r.y), r.maxY)
        return (cx - p.0) * (cx - p.0) + (cy - p.1) * (cy - p.1)
    }

    func move(_ dx: Double, _ dy: Double) {
        let nx = x + dx, ny = y + dy
        let ds = inj.displays()
        let inside = ds.contains(where: { $0.bounds.contains(nx, ny) })
        let toward: Bool
        switch home {
        case .left: toward = dx < 0
        case .right: toward = dx > 0
        case .up: toward = dy < 0
        case .down: toward = dy > 0
        }
        if !inside && toward && buttons.isEmpty, let cur = ds.first(where: { $0.bounds.contains(x, y) }) {
            // Leaving through the home side of the display, with no display of this Mac beyond it.
            let (bx, by) = Placement.beyond(cur.bounds, home, x, y)
            let onHomeEdge: Bool
            switch home {
            case .left: onHomeEdge = nx < cur.bounds.x
            case .right: onHomeEdge = nx >= cur.bounds.maxX
            case .up: onHomeEdge = ny < cur.bounds.y
            case .down: onHomeEdge = ny >= cur.bounds.maxY
            }
            if onHomeEdge && !ds.contains(where: { $0.bounds.contains(bx, by) }) {
                let all = Rect.union(ds.map { $0.bounds })
                let along = home.horizontal ? (y - all.y) / max(1, all.h - 1) : (x - all.x) / max(1, all.w - 1)
                sendClipboardIfChanged()
                send(Frame.crossing(FrameType.phoneReturn, along: along, dir: home))
                leave()
                return
            }
        }
        (x, y) = clamp(nx, ny, near: (x, y))
        inj.moveTo(x, y, dx: dx, dy: dy, buttons: buttons, mods: mods)
    }

    func sendClipboardIfChanged() {
        guard syncClipboard, driverVersion >= Frame.clipboardVersion, let text = readClipboard(), !text.isEmpty, text != lastSynced else { return }
        lastSynced = text
        clipId &+= 1
        for f in ClipboardFrames.frames(id: clipId, text: text) { send(f) }
    }

    func button(_ b: UInt8, down: Bool) {
        guard (1...5).contains(b) else { return }
        if down { buttons.insert(b) } else if buttons.remove(b) == nil { return }
        inj.button(b, down: down, x: x, y: y, mods: mods)
    }

    static func printable(_ s: String) -> Bool {
        !s.isEmpty && s.unicodeScalars.allSatisfy { $0.value >= 0x20 && $0.value != 0x7F }
    }

    func key(vk: UInt16, flags: UInt8, text: String) {
        let up = flags & KeyFlags.up != 0
        if up {
            if vk == Keymap.vkLControl && ctrlEaten { ctrlEaten = false; return }
            guard let h = held.removeValue(forKey: vk) else { return }
            switch h {
            case .mod(let m):
                if !held.values.contains(where: { if case .mod(let o) = $0 { return o == m }; return false }) { mods.remove(m) }
            case .code(let c): inj.key(c, down: false, repeat: false, mods: mods)
            case .text(let s, let c): inj.type(s, macCode: c, down: false, repeat: false)
            }
            return
        }
        if vk == Keymap.vkRMenu, case .mod(let m)? = held[Keymap.vkLControl] {
            // Windows presses a fake left Ctrl in front of AltGr; it is no Ctrl (nor Command) here.
            held[Keymap.vkLControl] = nil
            mods.remove(m)
            ctrlEaten = true
        }
        if let m = Keymap.mod(vk: vk, swap: swapCommand) {
            held[vk] = .mod(m)
            mods.insert(m)
            return
        }
        if vk == Keymap.vkCapital { return }   // the typed text carries the case
        if !text.isEmpty { sendsText = true }   // a PC or a Mac does; a Pi sends virtual keys only
        let repeating = held[vk] != nil
        let code = Keymap.macKey(vk: vk, layout: layout, iso: iso) ?? 0xFFFF
        // A character with no shortcut modifier: typed as that character. Ctrl+Alt is AltGr on Windows.
        let ctrl = flags & KeyFlags.ctrl != 0, alt = flags & KeyFlags.alt != 0, win = flags & KeyFlags.win != 0
        if SatelliteLink.printable(text) && !win && (!ctrl || alt) {
            held[vk] = .text(text, code == 0xFFFF ? 0 : code)
            inj.type(text, macCode: code == 0xFFFF ? 0 : code, down: true, repeat: repeating)
            return
        }
        guard code != 0xFFFF else { return }
        // A character key that typed nothing over there, with no shortcut modifier, was a dead key (´ ¨ ^):
        // its accent comes with the next key's text, so pressing it here too would add a second one.
        if text.isEmpty && sendsText && !ctrl && !alt && !win && Keymap.isCharacterKey(vk: vk) { return }
        held[vk] = .code(code)
        inj.key(code, down: true, repeat: repeating, mods: mods)
    }
}
