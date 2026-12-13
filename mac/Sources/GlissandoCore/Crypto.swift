import CommonCrypto
import CryptoKit
import Foundation

/// AES-GCM framing, byte for byte as the Windows side does it (src/Glissando/Protocol.cs, Crypto) and as
/// pi/glissando_pi/crypto.py and the Android app do.
///
/// Packet = counter(8, big-endian) || ciphertext || tag(16).
/// Nonce  = direction(1) || channel(1) || 0(2) || counter(8).
/// The central of a link is direction 1, the peripheral direction 2. Screen-satellite links use channel 2.
public final class Sealer {
    public static let overhead = 8 + 16
    private static let window: Int64 = 64

    private let key: SymmetricKey
    private let dirSend: UInt8, dirRecv: UInt8, channel: UInt8
    private var sendCounter: Int64
    private var highest: Int64 = -1
    private var bits: UInt64 = 0
    private let lock = NSLock()

    public init(key: Data, isCentral: Bool, channel: UInt8 = 2) {
        self.key = SymmetricKey(data: key)
        dirSend = isCentral ? 1 : 2
        dirRecv = isCentral ? 2 : 1
        self.channel = channel
        sendCounter = Int64(Date().timeIntervalSince1970 * 1000) << 12
    }

    private func nonce(_ direction: UInt8, _ counter: Int64) -> AES.GCM.Nonce {
        var n = Data([direction, channel, 0, 0])
        n.append(bigEndian: counter)
        return try! AES.GCM.Nonce(data: n)
    }

    public func seal(_ plain: Data) -> Data {
        lock.lock()
        sendCounter += 1
        let counter = sendCounter
        lock.unlock()
        return seal(plain, counter: counter)
    }

    /// With a given counter: for tests against the other implementations.
    public func seal(_ plain: Data, counter: Int64) -> Data {
        let box = try! AES.GCM.seal(plain, using: key, nonce: nonce(dirSend, counter))
        var out = Data()
        out.append(bigEndian: counter)
        out.append(box.ciphertext)
        out.append(box.tag)
        return out
    }

    public func open(_ packet: Data) -> Data? {
        let p = Data(Array(packet))
        guard p.count >= Sealer.overhead else { return nil }
        let counter = p.readInt64BE(0)
        lock.lock(); defer { lock.unlock() }
        let behind = highest - counter
        if highest >= 0 && behind >= Sealer.window { return nil }                 // too old
        if highest >= 0 && behind >= 0 && (bits >> UInt64(behind)) & 1 == 1 { return nil } // replay
        guard let box = try? AES.GCM.SealedBox(nonce: nonce(dirRecv, counter),
                                               ciphertext: p.subdata(in: 8..<(p.count - 16)),
                                               tag: p.subdata(in: (p.count - 16)..<p.count)),
              let body = try? AES.GCM.open(box, using: key) else { return nil }
        if highest < 0 || behind < 0 {
            let shift = highest < 0 ? Sealer.window : -behind
            bits = shift >= Sealer.window ? 0 : bits << UInt64(shift)
            bits |= 1
            highest = counter
        } else {
            bits |= 1 << UInt64(behind)
        }
        return body
    }
}

public enum KeyDerivation {
    public static let salt = Data("Glissando-v1".utf8)
    public static let iterations: UInt32 = 200_000

    /// PBKDF2-HMAC-SHA256 of the passphrase, 32 bytes: the key every Glissando machine derives from it.
    public static func key(passphrase: String) -> Data {
        let pw = Array(passphrase.utf8)
        var out = [UInt8](repeating: 0, count: 32)
        let s = Array(salt)
        _ = pw.withUnsafeBufferPointer { pwp in
            pwp.baseAddress!.withMemoryRebound(to: Int8.self, capacity: pw.count) { pwc in
                CCKeyDerivationPBKDF(CCPBKDFAlgorithm(kCCPBKDF2), pw.isEmpty ? "" : pwc, pw.count, s, s.count,
                                     CCPseudoRandomAlgorithm(kCCPRFHmacAlgSHA256), iterations, &out, out.count)
            }
        }
        return Data(out)
    }

    /// The link's own key once both hellos are known (version 2): HMAC-SHA256(key, "Glissando-link-v2" || central nonce || peripheral nonce).
    public static func sessionKey(_ key: Data, centralNonce: Data, peripheralNonce: Data) -> Data {
        var msg = Data("Glissando-link-v2".utf8)
        msg.append(centralNonce)
        msg.append(peripheralNonce)
        return Data(HMAC<SHA256>.authenticationCode(for: msg, using: SymmetricKey(data: key)))
    }

    public static func randomBytes(_ n: Int) -> Data {
        var d = Data(count: n)
        _ = d.withUnsafeMutableBytes { SecRandomCopyBytes(kSecRandomDefault, n, $0.baseAddress!) }
        return d
    }
}

/// As LinkCrypto in Protocol.cs: once both hellos are known the link moves to a key of its own; the handshake
/// stays under the passphrase's key, and nothing else is taken under it once the link key is in use.
public final class LinkCrypto {
    public static let handshake: Set<UInt8> = [FrameType.helloAck, FrameType.ping, FrameType.pong, FrameType.phoneHello]

    public let key: Data
    public let isCentral: Bool
    private let base: Sealer
    public private(set) var session: Sealer?

    public init(key: Data, isCentral: Bool) {
        self.key = key
        self.isCentral = isCentral
        base = Sealer(key: key, isCentral: isCentral)
    }

    public var hasSession: Bool { session != nil }

    public func startSession(centralNonce: Data, peripheralNonce: Data) {
        session = Sealer(key: KeyDerivation.sessionKey(key, centralNonce: centralNonce, peripheralNonce: peripheralNonce),
                         isCentral: isCentral)
    }

    public func endSession() { session = nil }

    public func seal(_ f: Frame) -> Data {
        let plain = f.encode()
        if let s = session, !LinkCrypto.handshake.contains(f.type) { return s.seal(plain) }
        return base.seal(plain)
    }

    public func open(_ packet: Data) -> Frame? {
        if let s = session, let plain = s.open(packet) { return Frame.decode(plain) }
        guard let plain = base.open(packet), let f = Frame.decode(plain) else { return nil }
        if session != nil && !LinkCrypto.handshake.contains(f.type) { return nil }
        return f
    }
}

public enum Passphrases {
    static let alphabet = Array("0123456789ABCDEFGHJKMNPQRSTVWXYZ")   // Crockford: no I, L, O, U
    static let chars = 24, group = 4
    public static let minCustomLength = 20

    public static func generate() -> String {
        var c: [Character] = []
        for _ in 0..<chars { c.append(alphabet[Int.random(in: 0..<alphabet.count)]) }
        return format(c)
    }

    /// As Passphrases.Normalize: a generated code typed by hand comes back canonical whatever its case, spacing
    /// or dashes (O read as 0, I and L as 1); anything else is only trimmed.
    public static func normalize(_ typed: String) -> String {
        let t = typed.trimmingCharacters(in: .whitespacesAndNewlines)
        var c: [Character] = []
        for ch in t.uppercased() {
            if ch == "-" || ch == " " || ch == "\t" { continue }
            let d: Character = ch == "O" ? "0" : (ch == "I" || ch == "L") ? "1" : ch
            if !alphabet.contains(d) { return t }
            c.append(d)
        }
        return c.count == chars ? format(c) : t
    }

    public static func isStrong(_ p: String) -> Bool {
        (p.count == chars + chars / group - 1 && normalize(p) == p) || p.count >= minCustomLength
    }

    private static func format(_ c: [Character]) -> String {
        stride(from: 0, to: c.count, by: group).map { String(c[$0..<min($0 + group, c.count)]) }.joined(separator: "-")
    }
}

extension Data {
    mutating func append(bigEndian v: Int64) {
        var b = v.bigEndian
        Swift.withUnsafeBytes(of: &b) { append(contentsOf: $0) }
    }

    func readInt64BE(_ o: Int) -> Int64 {
        var v: Int64 = 0
        for i in 0..<8 { v = (v << 8) | Int64(self[startIndex + o + i]) }
        return v
    }
}
