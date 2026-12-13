"""What this machine says to a computer it drives as a Bluetooth keyboard and mouse: the HID report map, the
reports, and Linux key codes turned into HID keyboard usages (USB HID Usage Tables, page 0x07).

Report 1 is the keyboard (modifiers, reserved, six keys), report 2 the pointer: buttons, x, y, wheel, pan.
The pointer is either absolute (x and y 0..32767 across the whole screen, like a virtual machine's tablet, so
this machine always knows where the other one's pointer is) or relative (an ordinary mouse). The other
computer keeps the report map from the first pairing, so a change of pointer kind needs pairing again."""
from __future__ import annotations

import struct

KEYBOARD_ID, POINTER_ID, LEDS_ID = 1, 2, 1
ABS_MAX = 32767

_KEYBOARD = bytes([
    0x05, 0x01, 0x09, 0x06, 0xA1, 0x01,             # Usage Page (Generic Desktop), Usage (Keyboard), Collection (App)
    0x85, KEYBOARD_ID,
    0x05, 0x07, 0x19, 0xE0, 0x29, 0xE7,             # modifiers: Left Ctrl .. Right GUI
    0x15, 0x00, 0x25, 0x01, 0x75, 0x01, 0x95, 0x08, 0x81, 0x02,
    0x75, 0x08, 0x95, 0x01, 0x81, 0x01,             # reserved byte
    0x05, 0x08, 0x19, 0x01, 0x29, 0x05,             # LEDs (output): Num, Caps, Scroll, Compose, Kana
    0x75, 0x01, 0x95, 0x05, 0x91, 0x02, 0x75, 0x03, 0x95, 0x01, 0x91, 0x01,
    0x05, 0x07, 0x19, 0x00, 0x2A, 0xFF, 0x00,       # six keys
    0x15, 0x00, 0x26, 0xFF, 0x00, 0x75, 0x08, 0x95, 0x06, 0x81, 0x00,
    0xC0,
])

_BUTTONS = bytes([
    0x05, 0x09, 0x19, 0x01, 0x29, 0x05, 0x15, 0x00, 0x25, 0x01, 0x75, 0x01, 0x95, 0x05, 0x81, 0x02,
    0x75, 0x03, 0x95, 0x01, 0x81, 0x01,
])
_WHEELS = bytes([
    0x09, 0x38, 0x15, 0x81, 0x25, 0x7F, 0x75, 0x08, 0x95, 0x01, 0x81, 0x06,                     # wheel
    0x05, 0x0C, 0x0A, 0x38, 0x02, 0x15, 0x81, 0x25, 0x7F, 0x75, 0x08, 0x95, 0x01, 0x81, 0x06,   # AC Pan
])
_ABS_XY = bytes([
    0x05, 0x01, 0x09, 0x30, 0x09, 0x31, 0x15, 0x00, 0x26, 0xFF, 0x7F, 0x75, 0x10, 0x95, 0x02, 0x81, 0x02,
])
_REL_XY = bytes([
    0x05, 0x01, 0x09, 0x30, 0x09, 0x31, 0x16, 0x01, 0x80, 0x26, 0xFF, 0x7F, 0x75, 0x10, 0x95, 0x02, 0x81, 0x06,
])


def report_map(absolute: bool) -> bytes:
    pointer = (bytes([0x05, 0x01, 0x09, 0x02, 0xA1, 0x01, 0x85, POINTER_ID, 0x09, 0x01, 0xA1, 0x00])
               + _BUTTONS + (_ABS_XY if absolute else _REL_XY) + bytes([0x05, 0x01]) + _WHEELS
               + bytes([0xC0, 0xC0]))
    return _KEYBOARD + pointer


def _i8(v: int) -> int:
    return max(-127, min(127, int(v)))


def pointer_abs(buttons: int, x: float, y: float, w: int, h: int, wheel: int = 0, pan: int = 0) -> bytes:
    """x, y in the other screen's pixels (0..w-1, 0..h-1)."""
    ax = round(max(0.0, min(1.0, x / max(1, w - 1))) * ABS_MAX)
    ay = round(max(0.0, min(1.0, y / max(1, h - 1))) * ABS_MAX)
    return struct.pack("<BHHbb", buttons & 0x1F, ax, ay, _i8(wheel), _i8(pan))


def pointer_rel(buttons: int, dx: int, dy: int, wheel: int = 0, pan: int = 0) -> bytes:
    c = lambda v: max(-32767, min(32767, int(v)))  # noqa: E731
    return struct.pack("<Bhhbb", buttons & 0x1F, c(dx), c(dy), _i8(wheel), _i8(pan))


# Linux key codes (linux/input-event-codes.h) -> HID keyboard usages.
_MODS = {29: 0x01, 42: 0x02, 56: 0x04, 125: 0x08, 97: 0x10, 54: 0x20, 100: 0x40, 126: 0x80}
_USAGE: dict[int, int] = {}
for _codes, _first in (
    ([30, 48, 46, 32, 18, 33, 34, 35, 23, 36, 37, 38, 50, 49, 24, 25, 16, 19, 31, 20, 22, 47, 17, 45, 21, 44], 0x04),  # A..Z
    ([2, 3, 4, 5, 6, 7, 8, 9, 10, 11], 0x1E),                    # 1..9 0
    ([28, 1, 14, 15, 57, 12, 13, 26, 27, 43], 0x28),             # Enter Esc Backspace Tab Space - = [ ] \
    ([39, 40, 41, 51, 52, 53, 58], 0x33),                        # ; ' ` , . / CapsLock
    ([59, 60, 61, 62, 63, 64, 65, 66, 67, 68, 87, 88], 0x3A),    # F1..F12
    ([99, 70, 119, 110, 102, 104, 111, 107, 109, 106, 105, 108, 103], 0x46),  # SysRq ScrollLock Pause Ins Home PgUp Del End PgDn Right Left Down Up
    ([69, 98, 55, 74, 78, 96, 79, 80, 81, 75, 76, 77, 71, 72, 73, 82, 83], 0x53),  # NumLock, keypad
    ([86, 127, 116, 117], 0x64),                                 # 102nd (<>), Compose/Menu, Power, KP=
    ([183, 184, 185, 186, 187, 188, 189, 190, 191, 192, 193, 194], 0x68),  # F13..F24
    ([113, 115, 114], 0x7F),                                     # Mute, VolumeUp, VolumeDown
):
    for _i, _c in enumerate(_codes):
        _USAGE[_c] = _first + _i


def modifier_bit(code: int) -> int:
    return _MODS.get(code, 0)


def usage(code: int) -> int | None:
    return _USAGE.get(code)


class Keyboard:
    """Which keys are down, as the next keyboard report."""

    def __init__(self):
        self.mods = 0
        self.keys: list[int] = []

    def key(self, code: int, down: bool) -> bool:
        """True when the report changed."""
        bit = modifier_bit(code)
        if bit:
            before = self.mods
            self.mods = self.mods | bit if down else self.mods & ~bit
            return self.mods != before
        u = usage(code)
        if u is None:
            return False
        if down and u not in self.keys:
            self.keys.append(u)
            return True
        if not down and u in self.keys:
            self.keys.remove(u)
            return True
        return False

    def report(self) -> bytes:
        keys = self.keys[:6] if len(self.keys) <= 6 else [0x01] * 6     # ErrorRollOver past six
        return bytes([self.mods, 0] + keys + [0] * (6 - len(keys)))

    def clear(self) -> bool:
        changed = bool(self.mods or self.keys)
        self.mods, self.keys = 0, []
        return changed
