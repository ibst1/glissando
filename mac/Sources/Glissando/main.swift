import AppKit

// A menu-bar app: no Dock icon (LSUIElement in Info.plist), one status item, windows on demand.
let app = NSApplication.shared
let delegate = AppDelegate()
app.delegate = delegate
app.setActivationPolicy(.accessory)
app.run()
