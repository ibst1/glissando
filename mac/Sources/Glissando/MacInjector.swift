import AppKit
import CoreGraphics
import GlissandoCore

/// Moves the pointer and types on this Mac with CGEvent (needs Accessibility). Every event carries a mark, so
/// the event tap knows its own from the user's.
final class MacInjector: Injector {
    static let mark: Int64 = 0x476C_6973   // "Glis"

    private let source = CGEventSource(stateID: .hidSystemState)
    private var lastDown: (button: UInt8, time: TimeInterval, x: Double, y: Double, clicks: Int64)?
    private var wheelRest = (v: 0, h: 0)

    func displays() -> [Display] { MacInjector.activeDisplays() }

    static func activeDisplays() -> [Display] {
        var n: UInt32 = 0
        CGGetActiveDisplayList(0, nil, &n)
        var ids = [CGDirectDisplayID](repeating: 0, count: Int(n))
        CGGetActiveDisplayList(n, &ids, &n)
        return ids.prefix(Int(n)).map { id in
            let b = CGDisplayBounds(id)
            return Display(id: id, bounds: Rect(Double(b.origin.x), Double(b.origin.y), Double(b.width), Double(b.height)))
        }
    }

    static func flags(_ mods: Set<Keymap.Mod>) -> CGEventFlags {
        var f: CGEventFlags = []
        if mods.contains(.shift) { f.insert(.maskShift) }
        if mods.contains(.control) { f.insert(.maskControl) }
        if mods.contains(.option) { f.insert(.maskAlternate) }
        if mods.contains(.command) { f.insert(.maskCommand) }
        return f
    }

    private func post(_ e: CGEvent?) {
        guard let e = e else { return }
        e.setIntegerValueField(.eventSourceUserData, value: MacInjector.mark)
        e.post(tap: .cghidEventTap)
    }

    func moveTo(_ x: Double, _ y: Double, dx: Double, dy: Double, buttons: Set<UInt8>, mods: Set<Keymap.Mod>) {
        let type: CGEventType, button: CGMouseButton
        if buttons.contains(1) { type = .leftMouseDragged; button = .left }
        else if buttons.contains(2) { type = .rightMouseDragged; button = .right }
        else if !buttons.isEmpty { type = .otherMouseDragged; button = .center }
        else { type = .mouseMoved; button = .left }
        let e = CGEvent(mouseEventSource: source, mouseType: type, mouseCursorPosition: CGPoint(x: x, y: y), mouseButton: button)
        e?.setIntegerValueField(.mouseEventDeltaX, value: Int64(dx.rounded()))
        e?.setIntegerValueField(.mouseEventDeltaY, value: Int64(dy.rounded()))
        e?.flags = MacInjector.flags(mods)
        post(e)
    }

    func button(_ b: UInt8, down: Bool, x: Double, y: Double, mods: Set<Keymap.Mod>) {
        let type: CGEventType, button: CGMouseButton
        switch b {
        case 1: type = down ? .leftMouseDown : .leftMouseUp; button = .left
        case 2: type = down ? .rightMouseDown : .rightMouseUp; button = .right
        default: type = down ? .otherMouseDown : .otherMouseUp; button = .center
        }
        // Double and triple clicks: the system counts them only for real mice.
        let now = ProcessInfo.processInfo.systemUptime
        var clicks: Int64 = 1
        if down {
            if let l = lastDown, l.button == b, now - l.time < NSEvent.doubleClickInterval, abs(l.x - x) < 5, abs(l.y - y) < 5 {
                clicks = l.clicks + 1
            }
            lastDown = (b, now, x, y, clicks)
        } else if let l = lastDown, l.button == b {
            clicks = l.clicks
        }
        let e = CGEvent(mouseEventSource: source, mouseType: type, mouseCursorPosition: CGPoint(x: x, y: y), mouseButton: button)
        e?.setIntegerValueField(.mouseEventClickState, value: clicks)
        if b >= 3 { e?.setIntegerValueField(.mouseEventButtonNumber, value: Int64(b == 3 ? 2 : b - 1)) }
        e?.flags = MacInjector.flags(mods)
        post(e)
    }

    func wheel(_ delta: Int, horizontal: Bool, mods: Set<Keymap.Mod>) {
        // Whole lines, three a notch as on Windows; partial notches add up.
        var rest = horizontal ? wheelRest.h : wheelRest.v
        rest += delta * 3
        let lines = rest / 120
        rest -= lines * 120
        if horizontal { wheelRest.h = rest } else { wheelRest.v = rest }
        guard lines != 0 else { return }
        let e = horizontal
            ? CGEvent(scrollWheelEvent2Source: source, units: .line, wheelCount: 2, wheel1: 0, wheel2: Int32(-lines), wheel3: 0)
            : CGEvent(scrollWheelEvent2Source: source, units: .line, wheelCount: 1, wheel1: Int32(lines), wheel2: 0, wheel3: 0)
        e?.flags = MacInjector.flags(mods)
        post(e)
    }

    func key(_ macCode: UInt16, down: Bool, repeat: Bool, mods: Set<Keymap.Mod>) {
        let e = CGEvent(keyboardEventSource: source, virtualKey: macCode, keyDown: down)
        e?.flags = MacInjector.flags(mods)
        if `repeat` { e?.setIntegerValueField(.keyboardEventAutorepeat, value: 1) }
        post(e)
    }

    func type(_ text: String, macCode: UInt16, down: Bool, repeat: Bool) {
        let e = CGEvent(keyboardEventSource: source, virtualKey: macCode, keyDown: down)
        let u = Array(text.utf16)
        e?.keyboardSetUnicodeString(stringLength: u.count, unicodeString: u)
        e?.flags = []
        if `repeat` { e?.setIntegerValueField(.keyboardEventAutorepeat, value: 1) }
        post(e)
    }
}
