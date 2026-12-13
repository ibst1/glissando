import Foundation

/// Windows virtual keys and Mac key codes (kVK_*, which name physical positions), both ways.
///
/// Letters, digits, function and navigation keys mean the same on every layout. The punctuation keys
/// (VK_OEM_*) name a different physical key per Windows layout, so they go through the table of the layout the
/// keyboard uses, as pi/glissando_pi/keymap.py does. Physical positions are named as Linux names them (by
/// their place on a US keyboard). On an ISO Mac keyboard the key left of 1 and the key right of left Shift
/// swap their kVK codes, so that is handled here too.
public enum Keymap {
    public enum Mod { case shift, control, option, command }

    // Windows virtual keys of the modifiers
    public static let vkShift: UInt16 = 0x10, vkControl: UInt16 = 0x11, vkMenu: UInt16 = 0x12
    public static let vkLShift: UInt16 = 0xA0, vkRShift: UInt16 = 0xA1, vkLControl: UInt16 = 0xA2, vkRControl: UInt16 = 0xA3
    public static let vkLMenu: UInt16 = 0xA4, vkRMenu: UInt16 = 0xA5, vkLWin: UInt16 = 0x5B, vkRWin: UInt16 = 0x5C
    public static let vkCapital: UInt16 = 0x14

    /// The modifier a Windows virtual key is, as a Mac modifier. With swap, Windows' Ctrl is the Mac's
    /// Command and the Windows key its Control, so Ctrl+C copies on a Mac as it does on Windows.
    public static func mod(vk: UInt16, swap: Bool) -> Mod? {
        switch vk {
        case vkShift, vkLShift, vkRShift: return .shift
        case vkControl, vkLControl, vkRControl: return swap ? .command : .control
        case vkMenu, vkLMenu, vkRMenu: return .option
        case vkLWin, vkRWin: return swap ? .control : .command
        default: return nil
        }
    }

    // ---- positions ----

    static let common: [UInt16: String] = {
        var m: [UInt16: String] = [
            0x08: "BACKSPACE", 0x09: "TAB", 0x0D: "ENTER", 0x13: "PAUSE", 0x14: "CAPSLOCK", 0x1B: "ESC", 0x20: "SPACE",
            0x21: "PAGEUP", 0x22: "PAGEDOWN", 0x23: "END", 0x24: "HOME", 0x25: "LEFT", 0x26: "UP", 0x27: "RIGHT",
            0x28: "DOWN", 0x2C: "SYSRQ", 0x2D: "INSERT", 0x2E: "DELETE",
            0x10: "LEFTSHIFT", 0xA0: "LEFTSHIFT", 0xA1: "RIGHTSHIFT",
            0x11: "LEFTCTRL", 0xA2: "LEFTCTRL", 0xA3: "RIGHTCTRL",
            0x12: "LEFTALT", 0xA4: "LEFTALT", 0xA5: "RIGHTALT",
            0x5B: "LEFTMETA", 0x5C: "RIGHTMETA", 0x5D: "COMPOSE",
            0x60: "KP0", 0x61: "KP1", 0x62: "KP2", 0x63: "KP3", 0x64: "KP4", 0x65: "KP5", 0x66: "KP6", 0x67: "KP7",
            0x68: "KP8", 0x69: "KP9", 0x6A: "KPASTERISK", 0x6B: "KPPLUS", 0x6D: "KPMINUS", 0x6E: "KPDOT",
            0x6F: "KPSLASH", 0x90: "NUMLOCK", 0x91: "SCROLLLOCK",
            0xAD: "MUTE", 0xAE: "VOLUMEDOWN", 0xAF: "VOLUMEUP",
            0xBC: "COMMA", 0xBE: "DOT", 0xE2: "KEY_102ND",
        ]
        for i in 0..<10 { m[0x30 + UInt16(i)] = "D\(i)" }
        let letters = Array("ABCDEFGHIJKLMNOPQRSTUVWXYZ")
        for i in 0..<26 { m[0x41 + UInt16(i)] = String(letters[i]) }
        for i in 0..<20 { m[0x70 + UInt16(i)] = "F\(i + 1)" }
        return m
    }()

    static let oem: [String: [UInt16: String]] = {
        var t: [String: [UInt16: String]] = [
            "us": [0xBA: "SEMICOLON", 0xBB: "EQUAL", 0xBD: "MINUS", 0xBF: "SLASH", 0xC0: "GRAVE",
                   0xDB: "LEFTBRACE", 0xDC: "BACKSLASH", 0xDD: "RIGHTBRACE", 0xDE: "APOSTROPHE"],
            // Swedish and Finnish: § + ´ / å ¨ ' / ö ä / -
            "se": [0xDC: "GRAVE", 0xBB: "MINUS", 0xDB: "EQUAL", 0xDD: "LEFTBRACE", 0xBA: "RIGHTBRACE",
                   0xBF: "BACKSLASH", 0xC0: "SEMICOLON", 0xDE: "APOSTROPHE", 0xBD: "SLASH"],
            "no": [0xDC: "GRAVE", 0xBB: "MINUS", 0xDB: "EQUAL", 0xDD: "LEFTBRACE", 0xBA: "RIGHTBRACE",
                   0xBF: "BACKSLASH", 0xDE: "SEMICOLON", 0xC0: "APOSTROPHE", 0xBD: "SLASH"],
            "dk": [0xDC: "GRAVE", 0xBB: "MINUS", 0xDB: "EQUAL", 0xDD: "LEFTBRACE", 0xBA: "RIGHTBRACE",
                   0xBF: "BACKSLASH", 0xC0: "SEMICOLON", 0xDE: "APOSTROPHE", 0xBD: "SLASH"],
            "de": [0xDC: "GRAVE", 0xDB: "MINUS", 0xDD: "EQUAL", 0xBA: "LEFTBRACE", 0xBB: "RIGHTBRACE",
                   0xBF: "BACKSLASH", 0xC0: "SEMICOLON", 0xDE: "APOSTROPHE", 0xBD: "SLASH"],
        ]
        t["fi"] = t["se"]
        var gb = t["us"]!
        gb[0xDF] = "GRAVE"; gb[0xC0] = "APOSTROPHE"; gb[0xDE] = "BACKSLASH"; gb[0xDC] = "KEY_102ND"
        t["gb"] = gb
        return t
    }()

    public static var layouts: [String] { oem.keys.sorted() }

    /// Mac key codes by position. GRAVE and KEY_102ND are the ANSI codes; iso swaps them.
    static let mac: [String: UInt16] = [
        "A": 0x00, "S": 0x01, "D": 0x02, "F": 0x03, "H": 0x04, "G": 0x05, "Z": 0x06, "X": 0x07, "C": 0x08, "V": 0x09,
        "KEY_102ND": 0x0A, "B": 0x0B, "Q": 0x0C, "W": 0x0D, "E": 0x0E, "R": 0x0F, "Y": 0x10, "T": 0x11,
        "D1": 0x12, "D2": 0x13, "D3": 0x14, "D4": 0x15, "D6": 0x16, "D5": 0x17, "EQUAL": 0x18, "D9": 0x19, "D7": 0x1A,
        "MINUS": 0x1B, "D8": 0x1C, "D0": 0x1D, "RIGHTBRACE": 0x1E, "O": 0x1F, "U": 0x20, "LEFTBRACE": 0x21, "I": 0x22,
        "P": 0x23, "ENTER": 0x24, "L": 0x25, "J": 0x26, "APOSTROPHE": 0x27, "K": 0x28, "SEMICOLON": 0x29,
        "BACKSLASH": 0x2A, "COMMA": 0x2B, "SLASH": 0x2C, "N": 0x2D, "M": 0x2E, "DOT": 0x2F, "TAB": 0x30, "SPACE": 0x31,
        "GRAVE": 0x32, "BACKSPACE": 0x33, "ESC": 0x35, "RIGHTMETA": 0x36, "LEFTMETA": 0x37, "LEFTSHIFT": 0x38,
        "CAPSLOCK": 0x39, "LEFTALT": 0x3A, "LEFTCTRL": 0x3B, "RIGHTSHIFT": 0x3C, "RIGHTALT": 0x3D, "RIGHTCTRL": 0x3E,
        "F17": 0x40, "KPDOT": 0x41, "KPASTERISK": 0x43, "KPPLUS": 0x45, "NUMLOCK": 0x47, "VOLUMEUP": 0x48,
        "VOLUMEDOWN": 0x49, "MUTE": 0x4A, "KPSLASH": 0x4B, "KPMINUS": 0x4E, "F18": 0x4F, "F19": 0x50,
        "KP0": 0x52, "KP1": 0x53, "KP2": 0x54, "KP3": 0x55, "KP4": 0x56, "KP5": 0x57, "KP6": 0x58, "KP7": 0x59,
        "F20": 0x5A, "KP8": 0x5B, "KP9": 0x5C, "F5": 0x60, "F6": 0x61, "F7": 0x62, "F3": 0x63, "F8": 0x64, "F9": 0x65,
        "F11": 0x67, "F13": 0x69, "SYSRQ": 0x69, "F16": 0x6A, "F14": 0x6B, "SCROLLLOCK": 0x6B, "F10": 0x6D,
        "F12": 0x6F, "F15": 0x71, "PAUSE": 0x71, "INSERT": 0x72, "HOME": 0x73, "PAGEUP": 0x74, "DELETE": 0x75,
        "F4": 0x76, "END": 0x77, "F2": 0x78, "PAGEDOWN": 0x79, "F1": 0x7A, "LEFT": 0x7B, "RIGHT": 0x7C, "DOWN": 0x7D,
        "UP": 0x7E,
    ]

    /// Where a name and its alias share one code, the name to report back (F13 rather than SYSRQ).
    static let preferredName: [UInt16: String] = [0x69: "SYSRQ", 0x6B: "SCROLLLOCK", 0x71: "PAUSE"]

    static func macCode(_ name: String, iso: Bool) -> UInt16? {
        if iso && name == "GRAVE" { return 0x0A }
        if iso && name == "KEY_102ND" { return 0x32 }
        if !iso && name == "KEY_102ND" { return 0x0A }
        return mac[name]
    }

    static func name(macCode c: UInt16, iso: Bool) -> String? {
        if c == 0x0A { return iso ? "GRAVE" : "KEY_102ND" }
        if c == 0x32 { return iso ? "KEY_102ND" : "GRAVE" }
        if let p = preferredName[c] { return p }
        return mac.first(where: { $0.value == c })?.key
    }

    /// The Mac key at the position of a Windows virtual key, on a PC with the given layout.
    public static func macKey(vk: UInt16, layout: String, iso: Bool) -> UInt16? {
        guard let name = common[vk] ?? (oem[layout] ?? oem["us"]!)[vk] else { return nil }
        return macCode(name, iso: iso)
    }

    /// The Windows virtual key a PC with the given layout has on the position of a Mac key. With swap, the Mac's
    /// Command key is sent as Ctrl and its Control key as the Windows key.
    public static func vk(macKey c: UInt16, layout: String, iso: Bool, swap: Bool) -> UInt16? {
        switch c {
        case 0x37: return swap ? vkLControl : vkLWin       // Command
        case 0x36: return swap ? vkRControl : vkRWin       // right Command
        case 0x3B: return swap ? vkLWin : vkLControl       // Control
        case 0x3E: return swap ? vkRWin : vkRControl       // right Control
        case 0x38: return vkLShift
        case 0x3C: return vkRShift
        case 0x3A: return vkLMenu                          // Option
        case 0x3D: return vkRMenu                          // right Option (AltGr on Windows)
        case 0x4C: return 0x0D                             // keypad Enter
        case 0x51: return nil                              // keypad =
        default: break
        }
        guard let name = name(macCode: c, iso: iso) else { return nil }
        for (vk, n) in (oem[layout] ?? oem["us"]!) where n == name { return vk }
        // The lowest virtual key naming that position (VK_SHIFT and VK_LSHIFT both name LEFTSHIFT, ...).
        return common.filter { $0.value == name }.keys.min()
    }

    /// A key that types a character on every layout (a letter, a digit or a punctuation key).
    public static func isCharacterKey(vk: UInt16) -> Bool {
        (0x30...0x39).contains(vk) || (0x41...0x5A).contains(vk) || (0xBA...0xC0).contains(vk)
            || (0xDB...0xDF).contains(vk) || vk == 0xE2
    }

    /// The layout a Mac keyboard input source id stands for ("com.apple.keylayout.Swedish-Pro" -> "se").
    public static func layout(inputSourceId id: String) -> String {
        let s = id.lowercased()
        if s.contains("swedish") { return "se" }
        if s.contains("finnish") { return "fi" }
        if s.contains("norwegian") { return "no" }
        if s.contains("danish") { return "dk" }
        if s.contains("german") { return "de" }
        if s.contains("british") { return "gb" }
        return "us"
    }
}
