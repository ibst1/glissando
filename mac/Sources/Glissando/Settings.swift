import Foundation
import GlissandoCore

/// Everything this Mac remembers, in ~/Library/Application Support/Glissando/settings.json (readable by this
/// user only). Nobody needs to edit it: the settings window sets all of it.
struct Settings: Codable {
    var passphrase = ""
    var deviceId = ""                 // 8 random bytes (hex): how other machines recognise this Mac
    var placed: [Placed] = []         // the machines beside this Mac's screens
    /// Sides learnt from machines that drove this Mac before this Mac knew them (name -> side).
    var learnt: [String: Dir] = [:]
    var syncClipboard = true
    var swapCommand = true            // Ctrl on a PC works as Command here, and Command here as Ctrl there
    var mayControlOthers = true
    var mayBeControlled = true
    var startAtLogin = true
    var pushPoints = 30.0             // how far to push against an edge to cross (as on Windows)
    var firstRunDone = false

    static let dir: URL = {
        let d = FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Library/Application Support/Glissando")
        try? FileManager.default.createDirectory(at: d, withIntermediateDirectories: true)
        return d
    }()
    static let url = dir.appendingPathComponent("settings.json")

    static func load() -> Settings {
        var s = (try? JSONDecoder().decode(Settings.self, from: Data(contentsOf: url))) ?? Settings()
        if s.deviceId.count != 16 {
            s.deviceId = KeyDerivation.randomBytes(8).hex
            s.save()
        }
        return s
    }

    func save() {
        let e = JSONEncoder()
        e.outputFormatting = [.prettyPrinted, .sortedKeys]
        guard let d = try? e.encode(self) else { return }
        try? d.write(to: Settings.url, options: .atomic)
        try? FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: Settings.url.path)
    }

    var deviceIdBytes: Data {
        var d = Data()
        var i = deviceId.startIndex
        while i < deviceId.endIndex, let j = deviceId.index(i, offsetBy: 2, limitedBy: deviceId.endIndex) {
            d.append(UInt8(deviceId[i..<j], radix: 16) ?? 0)
            i = j
        }
        return d
    }
}
