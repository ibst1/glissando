import AppKit
import Carbon
import CoreGraphics
import GlissandoCore

/// The event tap on this Mac's own mouse and keyboard (needs Accessibility, and Input Monitoring for keys).
/// At home it only watches the pointer against the edges; while another machine is driven it swallows
/// everything and hands it to the engine, with the pointer frozen and hidden.
final class Capture {
    enum Input {
        case move(x: Double, y: Double, dx: Double, dy: Double, dragging: Bool)
        case button(UInt8, down: Bool)
        case wheel(dy: Int, dx: Int)
        case key(code: UInt16, down: Bool, text: String, dead: Bool)
        case escape
    }

    /// At home: return true to swallow the event (the pointer crossed). Remote: everything is swallowed.
    var handler: (Input) -> Bool = { _ in false }
    private(set) var remote = false
    private var tap: CFMachPort?
    private var source: CFRunLoopSource?
    private var hidden = false
    private var deadState: UInt32 = 0
    private var wheelRest = (v: 0.0, h: 0.0)

    var running: Bool { tap != nil }

    /// Tries to install the tap; false until the user has given the permissions.
    @discardableResult
    func start() -> Bool {
        if tap != nil { return true }
        var mask: CGEventMask = 0
        let types: [CGEventType] = [.mouseMoved, .leftMouseDown, .leftMouseUp, .rightMouseDown, .rightMouseUp,
                                    .otherMouseDown, .otherMouseUp, .leftMouseDragged, .rightMouseDragged,
                                    .otherMouseDragged, .scrollWheel, .keyDown, .keyUp, .flagsChanged]
        for t in types { mask |= CGEventMask(1) << CGEventMask(t.rawValue) }
        let me = Unmanaged.passUnretained(self).toOpaque()
        guard let t = CGEvent.tapCreate(tap: .cgSessionEventTap, place: .headInsertEventTap, options: .defaultTap,
                                        eventsOfInterest: mask, callback: { _, type, event, info in
            let c = Unmanaged<Capture>.fromOpaque(info!).takeUnretainedValue()
            return c.handle(type, event)
        }, userInfo: me) else { return false }
        tap = t
        source = CFMachPortCreateRunLoopSource(nil, t, 0)
        CFRunLoopAddSource(CFRunLoopGetMain(), source, .commonModes)
        CGEvent.tapEnable(tap: t, enable: true)
        Log.info("event tap installed")
        return true
    }

    // ---- remote mode ----

    func goRemote() {
        guard !remote else { return }
        remote = true
        deadState = 0
        CGAssociateMouseAndMouseCursorPosition(0)
        Cursor.hide()
    }

    /// Back home, the pointer at (x, y).
    func goLocal(at p: CGPoint?) {
        guard remote else { return }
        remote = false
        if let p = p { CGWarpMouseCursorPosition(p) }
        CGAssociateMouseAndMouseCursorPosition(1)
        Cursor.show()
    }

    // ---- the tap ----

    private func handle(_ type: CGEventType, _ event: CGEvent) -> Unmanaged<CGEvent>? {
        if type == .tapDisabledByTimeout || type == .tapDisabledByUserInput {
            if let t = tap { CGEvent.tapEnable(tap: t, enable: true) }
            return Unmanaged.passUnretained(event)
        }
        if event.getIntegerValueField(.eventSourceUserData) == MacInjector.mark { return Unmanaged.passUnretained(event) }
        guard let input = translate(type, event) else { return remote ? nil : Unmanaged.passUnretained(event) }
        let swallow = handler(input)
        return remote || swallow ? nil : Unmanaged.passUnretained(event)
    }

    private func translate(_ type: CGEventType, _ e: CGEvent) -> Input? {
        switch type {
        case .mouseMoved, .leftMouseDragged, .rightMouseDragged, .otherMouseDragged:
            let p = e.location
            return .move(x: Double(p.x), y: Double(p.y), dx: Double(e.getIntegerValueField(.mouseEventDeltaX)),
                         dy: Double(e.getIntegerValueField(.mouseEventDeltaY)), dragging: type != .mouseMoved)
        case .leftMouseDown, .leftMouseUp:
            return .button(1, down: type == .leftMouseDown)
        case .rightMouseDown, .rightMouseUp:
            return .button(2, down: type == .rightMouseDown)
        case .otherMouseDown, .otherMouseUp:
            let n = e.getIntegerValueField(.mouseEventButtonNumber)   // 2 middle, 3 back, 4 forward
            return .button(n == 2 ? 3 : UInt8(clamping: min(5, max(3, n + 1))), down: type == .otherMouseDown)
        case .scrollWheel:
            guard remote else { return nil }
            // Lines as the app would scroll them (natural scrolling already applied), in Windows' 120 a notch
            // of three lines; positive up, and Windows' horizontal is positive to the right.
            wheelRest.v += e.getDoubleValueField(.scrollWheelEventFixedPtDeltaAxis1) * 40
            wheelRest.h += e.getDoubleValueField(.scrollWheelEventFixedPtDeltaAxis2) * 40
            let v = Int(wheelRest.v.rounded(.towardZero)), h = Int(wheelRest.h.rounded(.towardZero))
            wheelRest.v -= Double(v); wheelRest.h -= Double(h)
            return .wheel(dy: v, dx: -h)
        case .keyDown, .keyUp:
            guard remote else { return nil }
            let code = UInt16(e.getIntegerValueField(.keyboardEventKeycode))
            let down = type == .keyDown
            if down && code == 0x35 && e.flags.contains(.maskControl) && e.flags.contains(.maskAlternate) { return .escape }
            var text = "", dead = false
            if down && !e.flags.contains(.maskCommand) && !e.flags.contains(.maskControl) {
                (text, dead) = characters(code, e.flags, repeating: e.getIntegerValueField(.keyboardEventAutorepeat) != 0)
            }
            return .key(code: code, down: down, text: text, dead: dead)
        case .flagsChanged:
            guard remote else { return nil }
            let code = UInt16(e.getIntegerValueField(.keyboardEventKeycode))
            let raw = e.flags.rawValue
            // Device-dependent bits tell left from right (NX_DEVICE*KEYMASK).
            let bit: UInt64
            switch code {
            case 0x38: bit = 0x02          // left Shift
            case 0x3C: bit = 0x04          // right Shift
            case 0x3B: bit = 0x01          // left Control
            case 0x3E: bit = 0x2000        // right Control
            case 0x3A: bit = 0x20          // left Option
            case 0x3D: bit = 0x40          // right Option
            case 0x37: bit = 0x08          // left Command
            case 0x36: bit = 0x10          // right Command
            case 0x39:                     // Caps Lock: a press each time it toggles
                return .key(code: code, down: true, text: "", dead: false)
            default: return nil
            }
            return .key(code: code, down: raw & bit != 0, text: "", dead: false)
        default:
            return nil
        }
    }

    /// What the key types on this Mac's layout, with dead keys (´ then e is é) as an app here would see them.
    private func characters(_ code: UInt16, _ flags: CGEventFlags, repeating: Bool) -> (String, Bool) {
        guard let src = TISCopyCurrentKeyboardLayoutInputSource()?.takeRetainedValue(),
              let ptr = TISGetInputSourceProperty(src, kTISPropertyUnicodeKeyLayoutData) else { return ("", false) }
        let data = Unmanaged<CFData>.fromOpaque(ptr).takeUnretainedValue() as Data
        var mods: UInt32 = 0
        if flags.contains(.maskShift) { mods |= UInt32(shiftKey >> 8) }
        if flags.contains(.maskAlternate) { mods |= UInt32(optionKey >> 8) }
        if flags.contains(.maskAlphaShift) { mods |= UInt32(alphaLock >> 8) }
        var chars = [UniChar](repeating: 0, count: 8)
        var len = 0
        let status = data.withUnsafeBytes { (buf: UnsafeRawBufferPointer) -> OSStatus in
            let layout = buf.baseAddress!.assumingMemoryBound(to: UCKeyboardLayout.self)
            return UCKeyTranslate(layout, code, UInt16(kUCKeyActionDown), (mods & 0xFF), UInt32(LMGetKbdType()),
                                  0, &deadState, chars.count, &len, &chars)
        }
        guard status == noErr else { return ("", false) }
        if len == 0 && deadState != 0 { return ("", true) }
        let s = String(utf16CodeUnits: chars, count: len)
        return (s.unicodeScalars.allSatisfy({ $0.value >= 0x20 && $0.value != 0x7F }) ? s : "", false)
    }

    /// The keyboard here: its layout (as Windows names it) and whether it is ISO (§ top left, < > beside Shift).
    static func keyboard() -> (layout: String, iso: Bool) {
        var layout = "us"
        if let src = TISCopyCurrentKeyboardLayoutInputSource()?.takeRetainedValue(),
           let p = TISGetInputSourceProperty(src, kTISPropertyInputSourceID) {
            let id = Unmanaged<CFString>.fromOpaque(p).takeUnretainedValue() as String
            layout = Keymap.layout(inputSourceId: id)
        }
        let iso = KBGetLayoutType(Int16(LMGetKbdType())) == kKeyboardISO
        return (layout, iso)
    }
}

/// Hiding the pointer from an app that is not in front needs this connection property (as every KVM app does).
enum Cursor {
    private static var count = 0
    private typealias DefaultConnection = @convention(c) () -> Int32
    private typealias SetProperty = @convention(c) (Int32, Int32, CFString, CFTypeRef) -> Int32

    private static let allowed: Bool = {
        guard let h = dlopen(nil, RTLD_LAZY),
              let c = dlsym(h, "_CGSDefaultConnection"), let s = dlsym(h, "CGSSetConnectionProperty") else { return false }
        let conn = unsafeBitCast(c, to: DefaultConnection.self)()
        _ = unsafeBitCast(s, to: SetProperty.self)(conn, conn, "SetsCursorInBackground" as CFString, kCFBooleanTrue)
        return true
    }()

    static func hide() {
        _ = allowed
        if count == 0 { CGDisplayHideCursor(CGMainDisplayID()) }
        count += 1
    }

    static func show() {
        guard count > 0 else { return }
        count -= 1
        if count == 0 { CGDisplayShowCursor(CGMainDisplayID()) }
    }
}
