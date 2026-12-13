import AppKit
import GlissandoCore

final class AppDelegate: NSObject, NSApplicationDelegate, NSMenuDelegate {
    let engine = Engine()
    private var item: NSStatusItem!
    private var window: SettingsWindow?

    func applicationDidFinishLaunching(_ n: Notification) {
        let version = Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "dev"
        Log.info("Glissando for Mac \(version) starting on \(engine.name), macOS \(ProcessInfo.processInfo.operatingSystemVersionString)")
        item = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        let menu = NSMenu()
        menu.delegate = self
        item.menu = menu
        engine.onChange = { [weak self] in self?.refresh() }
        if !engine.settings.firstRunDone {
            engine.update { $0.firstRunDone = true }
            LoginItem.set(engine.settings.startAtLogin)
        }
        engine.start()
        refresh()
        if engine.settings.passphrase.isEmpty { openSettings() }
    }

    func applicationWillTerminate(_ n: Notification) {
        engine.capture.goLocal(at: nil)
    }

    private func refresh() {
        item.button?.image = Icon.make(linked: engine.anyLinked, remote: engine.current != nil, locked: engine.locked)
        item.button?.toolTip = "Glissando\n" + engine.statusLines.joined(separator: "\n")
        window?.refresh()
    }

    func menuNeedsUpdate(_ menu: NSMenu) {
        menu.removeAllItems()
        for l in engine.statusLines {
            let i = NSMenuItem(title: l, action: nil, keyEquivalent: "")
            i.isEnabled = false
            menu.addItem(i)
        }
        menu.addItem(.separator())
        let lock = NSMenuItem(title: "Keep the pointer on this Mac", action: #selector(toggleLock), keyEquivalent: "")
        lock.state = engine.locked ? .on : .off
        lock.target = self
        menu.addItem(lock)
        if !Permissions.accessibility || !Permissions.inputMonitoring {
            let p = NSMenuItem(title: "Give Glissando its permissions…", action: #selector(permissions), keyEquivalent: "")
            p.target = self
            menu.addItem(p)
        }
        add(menu, "Screens and settings…", #selector(openSettings))
        add(menu, "Open the log", #selector(openLog))
        menu.addItem(.separator())
        add(menu, "Quit Glissando", #selector(quit))
    }

    private func add(_ menu: NSMenu, _ title: String, _ action: Selector) {
        let i = NSMenuItem(title: title, action: action, keyEquivalent: "")
        i.target = self
        menu.addItem(i)
    }

    @objc func toggleLock() { engine.locked.toggle() }

    @objc func permissions() {
        if !Permissions.accessibility { Permissions.openAccessibility() } else { Permissions.openInputMonitoring() }
    }

    @objc func openSettings() {
        if window == nil { window = SettingsWindow(engine: engine) }
        NSApp.activate(ignoringOtherApps: true)
        window?.show()
    }

    @objc func openLog() { NSWorkspace.shared.open(Log.url) }

    @objc func quit() { NSApp.terminate(nil) }
}

/// The menu-bar icon, drawn here (a template image, so it follows light and dark menu bars): two screens
/// side by side with a glide between them; filled when linked, an arrow while driving another computer.
enum Icon {
    static func make(linked: Bool, remote: Bool, locked: Bool) -> NSImage {
        let img = NSImage(size: NSSize(width: 18, height: 18), flipped: false) { _ in
            NSColor.black.set()
            let left = NSBezierPath(roundedRect: NSRect(x: 1, y: 5, width: 7, height: 9), xRadius: 1.5, yRadius: 1.5)
            let right = NSBezierPath(roundedRect: NSRect(x: 10, y: 5, width: 7, height: 9), xRadius: 1.5, yRadius: 1.5)
            left.lineWidth = 1.4; right.lineWidth = 1.4
            if linked { left.fill() } else { left.stroke() }
            if remote { right.fill() } else { right.stroke() }
            let glide = NSBezierPath()
            glide.move(to: NSPoint(x: 3, y: 2.5)); glide.curve(to: NSPoint(x: 15, y: 2.5),
                                                               controlPoint1: NSPoint(x: 7, y: 0.5), controlPoint2: NSPoint(x: 11, y: 4.5))
            glide.lineWidth = 1.2
            glide.stroke()
            if locked {
                let bar = NSBezierPath(rect: NSRect(x: 8.4, y: 4, width: 1.2, height: 11))
                bar.fill()
            }
            return true
        }
        img.isTemplate = true
        return img
    }
}
