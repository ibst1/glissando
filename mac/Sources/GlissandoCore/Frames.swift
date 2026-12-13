import Foundation

/// Frame types shared with the Windows side (src/Glissando/Protocol.cs, FrameType): the subset a screen-satellite
/// link speaks. On the wire, inside the encryption, a frame is type(1) || payload.
public enum FrameType {
    public static let helloAck: UInt8 = 2       // the peer's nonce(16)
    public static let ping: UInt8 = 3           // timestamp(8)
    public static let mouseMove: UInt8 = 4      // dx(i16) dy(i16)
    public static let mouseButton: UInt8 = 5    // button(1: 1 left 2 right 3 middle 4 x1 5 x2) down(1)
    public static let mouseWheel: UInt8 = 6     // delta(i16, 120 a notch) horizontal(1)
    public static let leave: UInt8 = 9
    public static let clipboard: UInt8 = 11     // id(1) index(1) total(1) UTF-8 chunk
    public static let pong: UInt8 = 12
    public static let controlAlive: UInt8 = 15
    public static let bye: UInt8 = 25
    public static let phoneHello: UInt8 = 60    // version(1) nonce(16) [satellite: width(u16) height(u16) id(8)] name(UTF-8)
    public static let phoneEnter: UInt8 = 61    // along(u16 0..65535) dir(1: the driver's travel direction)
    public static let phoneReturn: UInt8 = 62   // along(u16) dir(1: the travel direction back toward the driver)
    public static let phoneKey: UInt8 = 63      // vk(u16) flags(1: bit0 up, bit1 ctrl, bit2 alt, bit3 shift, bit4 win) text(UTF-8)
}

/// Travel directions, as Glissando's Dir enum.
public enum Dir: UInt8, Codable, CaseIterable {
    case left = 0, right = 1, up = 2, down = 3

    public var opposite: Dir {
        switch self {
        case .left: return .right
        case .right: return .left
        case .up: return .down
        case .down: return .up
        }
    }

    public var horizontal: Bool { self == .left || self == .right }
}

public enum KeyFlags {
    public static let up: UInt8 = 1, ctrl: UInt8 = 2, alt: UInt8 = 4, shift: UInt8 = 8, win: UInt8 = 16
}

public struct Frame: Equatable {
    public var type: UInt8
    public var payload: Data

    public init(_ type: UInt8, _ payload: Data = Data()) {
        self.type = type
        self.payload = Data(Array(payload))
    }

    public func encode() -> Data {
        var d = Data([type])
        d.append(payload)
        return d
    }

    public static func decode(_ plain: Data) -> Frame? {
        let p = Data(Array(plain))
        guard let t = p.first else { return nil }
        return Frame(t, p.dropFirst())
    }

    public var count: Int { payload.count }

    public func u8(_ o: Int) -> UInt8 { payload[payload.startIndex + o] }

    public func u16(_ o: Int) -> UInt16 {
        UInt16(payload[payload.startIndex + o]) | UInt16(payload[payload.startIndex + o + 1]) << 8
    }

    public func i16(_ o: Int) -> Int16 { Int16(bitPattern: u16(o)) }

    public func bytes(_ from: Int, _ to: Int? = nil) -> Data {
        let s = payload.startIndex
        return Data(payload[(s + from)..<(s + (to ?? payload.count))])
    }

    // ---- builders ----

    /// 3: takes clipboard text (and a PC types this Mac's characters as characters); 2: link keys.
    public static let version: UInt8 = 3
    public static let clipboardVersion: UInt8 = 3

    /// A satellite's hello, version 2: version(1) nonce(16) width(u16) height(u16) id(8) name(UTF-8, at most 40 bytes).
    public static func satelliteHello(nonce: Data, width: Int, height: Int, id: Data, name: String) -> Frame {
        var p = Data([version])
        p.append(nonce)
        p.appendU16(width)
        p.appendU16(height)
        var i = Data(id.prefix(8))
        while i.count < 8 { i.append(0) }
        p.append(i)
        p.append(Data(name.utf8.prefix(40)))
        return Frame(FrameType.phoneHello, p)
    }

    /// A driver's (a PC's) hello: version(1) nonce(16) name(UTF-8).
    public static func driverHello(version: UInt8, nonce: Data, name: String) -> Frame {
        var p = Data([version])
        p.append(nonce)
        p.append(Data(name.utf8.prefix(40)))
        return Frame(FrameType.phoneHello, p)
    }

    public static func crossing(_ type: UInt8, along: Double, dir: Dir) -> Frame {
        var p = Data()
        p.appendU16(Int((min(1, max(0, along)) * 65535).rounded()))
        p.append(dir.rawValue)
        return Frame(type, p)
    }

    public static func move(_ dx: Int, _ dy: Int) -> Frame {
        var p = Data()
        p.appendI16(dx)
        p.appendI16(dy)
        return Frame(FrameType.mouseMove, p)
    }

    public static func button(_ b: UInt8, down: Bool) -> Frame { Frame(FrameType.mouseButton, Data([b, down ? 1 : 0])) }

    public static func wheel(_ delta: Int, horizontal: Bool) -> Frame {
        var p = Data()
        p.appendI16(delta)
        p.append(horizontal ? 1 : 0)
        return Frame(FrameType.mouseWheel, p)
    }

    public static func key(vk: UInt16, flags: UInt8, text: String = "") -> Frame {
        var p = Data()
        p.appendU16(Int(vk))
        p.append(flags)
        p.append(Data(text.utf8))
        return Frame(FrameType.phoneKey, p)
    }

    public static func ping(_ ms: Int64) -> Frame {
        var v = ms.littleEndian
        return Frame(FrameType.ping, withUnsafeBytes(of: &v) { Data($0) })
    }
}

extension Data {
    mutating func appendU16(_ v: Int) {
        let c = UInt16(clamping: Swift.max(0, Swift.min(65535, v)))
        append(UInt8(c & 0xFF))
        append(UInt8(c >> 8))
    }

    mutating func appendI16(_ v: Int) {
        let c = UInt16(bitPattern: Int16(clamping: v))
        append(UInt8(c & 0xFF))
        append(UInt8(c >> 8))
    }

    public var hex: String { map { String(format: "%02x", $0) }.joined() }
}
