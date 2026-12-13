import Foundation

/// Clipboard text over a satellite link: FrameType.clipboard frames, id(1) index(1) total(1) + a UTF-8 chunk,
/// as the PC-to-PC link sends it (Frame.ClipboardText in Protocol.cs). A satellite link is a plain BLE
/// write or notification of at most about 180 bytes, so the chunks are smaller than the PCs' 400.
public enum ClipboardFrames {
    public static let satelliteChunk = 140
    /// More than this is not worth a Bluetooth link's time (about 250 writes).
    public static let maxBytes = 255 * satelliteChunk

    public static func frames(id: UInt8, text: String, chunk: Int = satelliteChunk) -> [Frame] {
        var bytes = Array(text.utf8)
        if bytes.count > 255 * chunk {
            // Cut on a character boundary.
            var n = 255 * chunk
            while n > 0 && (bytes[n] & 0xC0) == 0x80 { n -= 1 }
            bytes = Array(bytes[0..<n])
        }
        let total = max(1, (bytes.count + chunk - 1) / chunk)
        return (0..<total).map { i in
            var p = Data([id, UInt8(i), UInt8(total)])
            p.append(contentsOf: bytes[(i * chunk)..<min(bytes.count, (i + 1) * chunk)])
            return Frame(FrameType.clipboard, p)
        }
    }
}

/// Puts the chunks of one clipboard text together, whatever order they come in.
public final class ClipboardAssembler {
    private var parts: [UInt8: (total: Int, chunks: [Data?])] = [:]

    public init() {}

    /// The whole text once its last chunk is in, else nil.
    public func add(_ f: Frame) -> String? {
        guard f.type == FrameType.clipboard, f.count >= 3 else { return nil }
        let id = f.u8(0), index = Int(f.u8(1)), total = Int(f.u8(2))
        guard total > 0, index < total else { return nil }
        var e = parts[id] ?? (total, Array(repeating: nil, count: total))
        if e.total != total { e = (total, Array(repeating: nil, count: total)) }
        e.chunks[index] = f.bytes(3)
        if e.chunks.contains(where: { $0 == nil }) { parts[id] = e; return nil }
        parts[id] = nil
        var all = Data()
        for c in e.chunks { all.append(c!) }
        return String(decoding: all, as: UTF8.self)
    }
}
