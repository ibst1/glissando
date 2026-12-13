"""Windows virtual-key codes to Linux key codes (linux/input-event-codes.h, a stable ABI).

The PC sends the virtual key of each key press. Letters, digits, function and navigation keys mean the same on
every layout; the punctuation keys (VK_OEM_*) name a different physical key per Windows layout, so they are looked
up in the table for the PC's layout and sent as the physical key. The Linux device then types what its own layout
puts on that key, which is what the user expects when both use the same layout.
"""
from __future__ import annotations

# Linux key codes
KEY = dict(
    ESC=1, D1=2, D2=3, D3=4, D4=5, D5=6, D6=7, D7=8, D8=9, D9=10, D0=11, MINUS=12, EQUAL=13, BACKSPACE=14,
    TAB=15, Q=16, W=17, E=18, R=19, T=20, Y=21, U=22, I=23, O=24, P=25, LEFTBRACE=26, RIGHTBRACE=27, ENTER=28,
    LEFTCTRL=29, A=30, S=31, D=32, F=33, G=34, H=35, J=36, K=37, L=38, SEMICOLON=39, APOSTROPHE=40, GRAVE=41,
    LEFTSHIFT=42, BACKSLASH=43, Z=44, X=45, C=46, V=47, B=48, N=49, M=50, COMMA=51, DOT=52, SLASH=53,
    RIGHTSHIFT=54, KPASTERISK=55, LEFTALT=56, SPACE=57, CAPSLOCK=58, F1=59, F2=60, F3=61, F4=62, F5=63, F6=64,
    F7=65, F8=66, F9=67, F10=68, NUMLOCK=69, SCROLLLOCK=70, KP7=71, KP8=72, KP9=73, KPMINUS=74, KP4=75, KP5=76,
    KP6=77, KPPLUS=78, KP1=79, KP2=80, KP3=81, KP0=82, KPDOT=83, KEY_102ND=86, F11=87, F12=88,
    RIGHTCTRL=97, KPSLASH=98, SYSRQ=99, RIGHTALT=100, HOME=102, UP=103, PAGEUP=104, LEFT=105, RIGHT=106,
    END=107, DOWN=108, PAGEDOWN=109, INSERT=110, DELETE=111, MUTE=113, VOLUMEDOWN=114, VOLUMEUP=115, PAUSE=119,
    LEFTMETA=125, RIGHTMETA=126, COMPOSE=127, STOPCD=166, NEXTSONG=163, PLAYPAUSE=164, PREVIOUSSONG=165,
    F13=183, F14=184, F15=185, F16=186, F17=187, F18=188, F19=189, F20=190, F21=191, F22=192, F23=193, F24=194,
)

_COMMON: dict[int, str] = {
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
    0xAD: "MUTE", 0xAE: "VOLUMEDOWN", 0xAF: "VOLUMEUP", 0xB0: "NEXTSONG", 0xB1: "PREVIOUSSONG",
    0xB2: "STOPCD", 0xB3: "PLAYPAUSE",
    0xBC: "COMMA", 0xBE: "DOT", 0xE2: "KEY_102ND",
}
_COMMON.update({0x30 + i: f"D{i}" for i in range(10)})
_COMMON.update({0x41 + i: chr(ord("A") + i) for i in range(26)})
_COMMON.update({0x70 + i: f"F{i + 1}" for i in range(24)})

# VK_OEM_* by Windows layout: which physical key (named by its US position) carries that virtual key.
_OEM: dict[str, dict[int, str]] = {
    "us": {0xBA: "SEMICOLON", 0xBB: "EQUAL", 0xBD: "MINUS", 0xBF: "SLASH", 0xC0: "GRAVE",
           0xDB: "LEFTBRACE", 0xDC: "BACKSLASH", 0xDD: "RIGHTBRACE", 0xDE: "APOSTROPHE"},
    # Swedish and Finnish (kbdsw/kbdfi): § + ´ / å ¨ ' / ö ä / -
    "se": {0xDC: "GRAVE", 0xBB: "MINUS", 0xDB: "EQUAL", 0xDD: "LEFTBRACE", 0xBA: "RIGHTBRACE",
           0xBF: "BACKSLASH", 0xC0: "SEMICOLON", 0xDE: "APOSTROPHE", 0xBD: "SLASH"},
    # Norwegian (kbdno): | + \ / å ¨ ' / ø æ / -
    "no": {0xDC: "GRAVE", 0xBB: "MINUS", 0xDB: "EQUAL", 0xDD: "LEFTBRACE", 0xBA: "RIGHTBRACE",
           0xBF: "BACKSLASH", 0xDE: "SEMICOLON", 0xC0: "APOSTROPHE", 0xBD: "SLASH"},
    # Danish (kbdda): ½ + ´ / å ¨ ' / æ ø / -
    "dk": {0xDC: "GRAVE", 0xBB: "MINUS", 0xDB: "EQUAL", 0xDD: "LEFTBRACE", 0xBA: "RIGHTBRACE",
           0xBF: "BACKSLASH", 0xC0: "SEMICOLON", 0xDE: "APOSTROPHE", 0xBD: "SLASH"},
    # German (kbdgr): ^ ß ´ / ü + # / ö ä / -
    "de": {0xDC: "GRAVE", 0xDB: "MINUS", 0xDD: "EQUAL", 0xBA: "LEFTBRACE", 0xBB: "RIGHTBRACE",
           0xBF: "BACKSLASH", 0xC0: "SEMICOLON", 0xDE: "APOSTROPHE", 0xBD: "SLASH"},
}
_OEM["fi"] = _OEM["se"]
_OEM["gb"] = {**_OEM["us"], 0xDF: "GRAVE", 0xC0: "APOSTROPHE", 0xDE: "BACKSLASH", 0xDC: "KEY_102ND"}


def layouts() -> list[str]:
    return sorted(_OEM)


def linux_key(vk: int, layout: str = "se") -> int | None:
    name = _COMMON.get(vk) or _OEM.get(layout, _OEM["us"]).get(vk)
    return KEY[name] if name else None


def all_keys() -> set[int]:
    return set(KEY.values())


def guess_layout(path: str = "/etc/default/keyboard") -> str:
    """The device's own console layout (XKBLAYOUT), on the assumption that the PC uses the same one."""
    try:
        with open(path, encoding="utf-8") as f:
            for line in f:
                if line.strip().startswith("XKBLAYOUT="):
                    first = line.split("=", 1)[1].strip().strip('"').split(",")[0]
                    return first if first in _OEM else "us"
    except OSError:
        pass
    return "us"


# Preferred virtual key for a Linux key where several virtual keys name it (VK_SHIFT and VK_LSHIFT, ...).
_PREFER = {"LEFTSHIFT": 0xA0, "LEFTCTRL": 0xA2, "LEFTALT": 0xA4}


def vk_for(code: int, layout: str = "se") -> int | None:
    """The Windows virtual key a PC with the given keyboard layout has on this physical Linux key: the inverse of
    linux_key, for driving a PC from this machine's keyboard."""
    names = {v: k for k, v in KEY.items()}
    name = names.get(code)
    if name is None:
        return None
    if name in _PREFER:
        return _PREFER[name]
    for vk, n in _OEM.get(layout, _OEM["us"]).items():
        if n == name:
            return vk
    for vk, n in _COMMON.items():
        if n == name:
            return vk
    return None
