"""Frame types shared with the Windows side (src/Glissando/Protocol.cs, FrameType) - the subset a screen
satellite speaks. A frame on the wire (inside the encryption) is type(1) || payload."""
from __future__ import annotations

import struct
from dataclasses import dataclass

HELLO_ACK = 2       # peer nonce(16)
PING = 3            # timestamp(8)
MOUSE_MOVE = 4      # dx(i16) dy(i16)
MOUSE_BUTTON = 5    # button(1: 1=left 2=right 3=middle 4=x1 5=x2) down(1)
MOUSE_WHEEL = 6     # delta(i16, 120 a notch) horizontal(1)
LEAVE = 9
PONG = 12
CONTROL_ALIVE = 15
BYE = 25
PHONE_HELLO = 60    # version(1) nonce(16) [satellite: width(u16) height(u16)] name(UTF-8)
PHONE_ENTER = 61    # along(u16: 0..65535 along the edge) dir(1: the PC cursor's travel direction)
PHONE_RETURN = 62   # along(u16) dir(1: the travel direction back toward the PC)
PHONE_KEY = 63      # vk(u16) flags(1: bit0 up, bit1 ctrl, bit2 alt, bit3 shift, bit4 win) text(UTF-8)
PHONE_LAYOUT = 74   # PC->satellite: pcSide(1: dir, 255 unknown) beyond(1: dir, 255 none) flags(1: bit0 plain pointer, bit1 pair now)
PHONE_LAYOUT_STATE = 75  # satellite->PC: flags(1: bit0 the computer beyond is connected, bit1 pairing open, bit2 one is paired)

# Travel directions, as Glissando's Dir enum.
LEFT, RIGHT, UP, DOWN = 0, 1, 2, 3


def opposite(d: int) -> int:
    return {LEFT: RIGHT, RIGHT: LEFT, UP: DOWN}.get(d, UP)


@dataclass
class Frame:
    type: int
    payload: bytes = b""

    def encode(self) -> bytes:
        return bytes([self.type]) + self.payload

    @staticmethod
    def decode(plain: bytes) -> "Frame | None":
        return Frame(plain[0], bytes(plain[1:])) if plain else None

    def i16(self, o: int) -> int:
        return struct.unpack_from("<h", self.payload, o)[0]

    def u16(self, o: int) -> int:
        return struct.unpack_from("<H", self.payload, o)[0]


def u16(v: int) -> bytes:
    return struct.pack("<H", max(0, min(65535, int(v))))


VERSION = 2


def hello(nonce: bytes, width: int, height: int, device_id: bytes, name: str) -> Frame:
    """Version 2: version(1) nonce(16) width(u16) height(u16) id(8) name(UTF-8)."""
    n = name.encode("utf-8")[:40]
    return Frame(PHONE_HELLO, bytes([VERSION]) + nonce + u16(width) + u16(height) + device_id[:8].ljust(8, b"\0") + n)
