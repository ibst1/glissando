import AppKit
import ApplicationServices
import CoreGraphics

/// macOS asks once for each: Accessibility (to move the pointer and type, and to catch the mouse at an edge)
/// and Input Monitoring (to read the keyboard while another computer is driven). Bluetooth asks by itself.
enum Permissions {
    static var accessibility: Bool { AXIsProcessTrusted() }

    static var inputMonitoring: Bool {
        if #available(macOS 10.15, *) { return CGPreflightListenEventAccess() }
        return true
    }

    /// Shows macOS's own requests for whatever is missing (each only once; after that macOS stays quiet).
    static func prompt() {
        if !accessibility {
            let opts = [kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String: true] as CFDictionary
            _ = AXIsProcessTrustedWithOptions(opts)
        }
        if #available(macOS 10.15, *), !CGPreflightListenEventAccess() { _ = CGRequestListenEventAccess() }
    }

    static func openAccessibility() {
        NSWorkspace.shared.open(URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility")!)
    }

    static func openInputMonitoring() {
        NSWorkspace.shared.open(URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_ListenEvent")!)
    }
}

/// Starting with the Mac: a LaunchAgent of this user's pointing at this app.
enum LoginItem {
    static let label = "se.glissando.mac"
    static var url: URL {
        FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Library/LaunchAgents/\(label).plist")
    }

    static func set(_ on: Bool) {
        if !on { try? FileManager.default.removeItem(at: url); return }
        guard let exe = Bundle.main.executablePath else { return }
        let plist: [String: Any] = ["Label": label, "ProgramArguments": [exe], "RunAtLoad": true,
                                    "ProcessType": "Interactive", "LimitLoadToSessionType": "Aqua"]
        try? FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        if let d = try? PropertyListSerialization.data(fromPropertyList: plist, format: .xml, options: 0) {
            try? d.write(to: url, options: .atomic)
        }
    }
}
