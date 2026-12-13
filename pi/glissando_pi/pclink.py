"""Driving a Glissando PC from this machine's mouse and keyboard. A PC with "Other Glissando PCs may add this PC
as a screen" ticked (Settings, More PCs) offers the same Bluetooth service as a phone or a Pi
(src/Glissando/Phone/SatelliteServer.cs); this machine connects to it as a PC would (PhoneLink.cs), logs in
with the shared passphrase, and sends it the pointer and the keys. Nothing changes on the PC.

PcLink is the protocol and PcTarget the Switch's view of it; both are free of Bluetooth so they can be tested
anywhere. The transport (pccentral.PcCentral) hands packets in and takes packets out."""
from __future__ import annotations

import logging
import struct
import time
from typing import Callable

from . import keymap
from . import protocol as p
from .crypto import LinkCrypto, nonce16
from .kvm import DOWN, LEFT, RIGHT, UP

log = logging.getLogger("glissando")

DIR = {LEFT: p.LEFT, RIGHT: p.RIGHT, UP: p.UP, DOWN: p.DOWN}
BUTTON = {0x110: 1, 0x111: 2, 0x112: 3, 0x113: 4, 0x114: 5}     # Linux button -> Glissando button


class PcLink:
    """The PC side of the satellite protocol, the way PhoneLink.cs speaks it: wait for the satellite's hello,
    answer it with our own, and both move to the link key."""
    QUIET_PING = 2.0
    QUIET_DROP = 8.0

    def __init__(self, crypto: LinkCrypto, send: Callable[[bytes], None], name: str,
                 clock: Callable[[], float] = time.monotonic):
        assert crypto.is_central
        self.crypto, self._send, self.name, self.clock = crypto, send, name, clock
        self.linked = self.authenticated = self.acked = self.heard = False
        self.nonce = b""
        self.peer_name = ""
        self.last_rx = 0.0
        self.on_return: Callable[[float], None] = lambda along: None
        self.on_state: Callable[[], None] = lambda: None
        self.on_drop: Callable[[], None] = lambda: None

    def send(self, f: p.Frame) -> None:
        if not self.linked:
            return
        if f.type not in (p.PHONE_HELLO, p.HELLO_ACK, p.PING, p.PONG) and not self.authenticated:
            return
        self._send(self.crypto.seal(f.encode()))

    def on_link(self, up: bool) -> None:
        was = self.authenticated
        self.linked = up
        self.authenticated = self.acked = self.heard = False
        self.nonce = b""
        self.crypto.end_session()
        self.last_rx = self.clock()
        if was:
            self.on_state()

    def on_packet(self, packet: bytes) -> None:
        plain = self.crypto.open(packet)
        f = p.Frame.decode(plain) if plain else None
        if f is None:
            return
        self.last_rx = self.clock()
        if f.type == p.PHONE_HELLO:
            self._hello(f)
        elif f.type == p.HELLO_ACK:
            if not self.acked and len(self.nonce) == 16 and f.payload == self.nonce:
                self.acked = True
                self._check()
        elif f.type == p.PHONE_RETURN:
            if self.authenticated and len(f.payload) >= 3:
                self.on_return(f.u16(0) / 65535)
        elif f.type == p.PING:
            self.send(p.Frame(p.PONG, f.payload))
        elif f.type == p.BYE:
            self.on_drop()

    def _hello(self, f: p.Frame) -> None:
        pl = f.payload
        if len(pl) < 21 or pl[0] < 1:
            return
        version = min(pl[0], p.VERSION)
        name_at = 29 if version >= 2 else 21
        if len(pl) < name_at:
            return
        self.peer_name = pl[name_at:].decode("utf-8", "replace")
        self.send(p.Frame(p.HELLO_ACK, pl[1:17]))
        if not self.nonce:
            self.nonce = nonce16()
        if not self.acked:
            n = self.name.encode("utf-8")[:40]
            self.send(p.Frame(p.PHONE_HELLO, bytes([version]) + self.nonce + n))
        if version >= 2 and self.crypto.session is None:
            self.crypto.start_session(self.nonce, pl[1:17])
        self.heard = True
        self._check()

    def _check(self) -> None:
        if not self.authenticated and self.acked and self.heard:
            self.authenticated = True
            log.info("linked to the PC %s: this machine can drive it", self.peer_name)
            self.on_state()

    def tick(self, driving: bool) -> None:
        """Twice a second."""
        if not self.linked:
            return
        if driving:
            self.send(p.Frame(p.CONTROL_ALIVE))
        quiet = self.clock() - self.last_rx
        if quiet > self.QUIET_PING:
            self.send(p.Frame(p.PING, struct.pack("<q", int(self.clock() * 1000))))
        if quiet > self.QUIET_DROP:
            log.warning("the PC %s is silent; reconnecting", self.peer_name or "")
            self.on_drop()


class PcTarget:
    """A Glissando PC beside this machine, as a target of the Switch."""
    is_pc = True

    def __init__(self, link: PcLink, layout: str = "se"):
        self.link, self.layout = link, layout
        self.on_back: Callable[[float], None] = lambda along: None
        link.on_return = lambda along: self.on_back(along)
        self.driving = False
        self.keys: dict[int, int] = {}       # Linux key -> vk held on the PC
        self.buttons: set[int] = set()
        self.mods = 0
        self._dx = self._dy = 0
        self._last_move = 0.0

    @property
    def connected(self) -> bool:
        return self.link.authenticated

    def enter(self, along: float, travel: str, centre: bool) -> None:
        self.driving = True
        self.keys.clear()
        self.buttons.clear()
        self.mods = 0
        self._dx = self._dy = 0
        self.link.send(p.Frame(p.PHONE_ENTER, p.u16(along * 65535) + bytes([DIR[travel]])))

    MIN_GAP = 0.008     # a fast mouse reports 1000 times a second; Bluetooth takes about one write per 7.5 ms

    def motion(self, dx: int, dy: int, accelerated: bool) -> None:
        # The PC moves its pointer by the counts with its own acceleration, as for its own mouse.
        self._dx += dx
        self._dy += dy

    def flush(self, force: bool = False) -> None:
        if not (self._dx or self._dy):
            return
        now = self.link.clock()
        if not force and now - self._last_move < self.MIN_GAP:
            return
        c = lambda v: max(-32768, min(32767, int(v)))  # noqa: E731
        self.link.send(p.Frame(p.MOUSE_MOVE, struct.pack("<hh", c(self._dx), c(self._dy))))
        self._dx = self._dy = 0
        self._last_move = now

    def button(self, code: int, down: bool) -> None:
        self.flush(force=True)
        b = BUTTON.get(code)
        if b is None:
            return
        if down:
            self.buttons.add(b)
        else:
            self.buttons.discard(b)
        self.link.send(p.Frame(p.MOUSE_BUTTON, bytes([b, 1 if down else 0])))

    def wheel(self, notches: int, horizontal: bool) -> None:
        self.link.send(p.Frame(p.MOUSE_WHEEL, struct.pack("<h", max(-32768, min(32767, notches * 120)))
                               + bytes([1 if horizontal else 0])))

    _MOD = {0xA0: 8, 0xA1: 8, 0xA2: 2, 0xA3: 2, 0xA4: 4, 0x5B: 16, 0x5C: 16}

    def key(self, code: int, down: bool) -> None:
        if down:
            vk = keymap.vk_for(code, self.layout)
            if vk is None:
                return
            self.keys[code] = vk
        else:
            vk = self.keys.pop(code, None)
            if vk is None:
                return
        bit = self._MOD.get(vk, 0)
        if bit:
            self.mods = self.mods | bit if down else self.mods & ~bit
        self.link.send(p.Frame(p.PHONE_KEY, struct.pack("<H", vk) + bytes([(0 if down else 1) | self.mods])))

    def leave(self) -> None:
        self._dx = self._dy = 0
        for code in list(self.keys):
            self.key(code, False)
        for b in list(self.buttons):
            self.link.send(p.Frame(p.MOUSE_BUTTON, bytes([b, 0])))
        self.buttons.clear()
        if self.driving:
            self.link.send(p.Frame(p.LEAVE))
        self.driving = False

