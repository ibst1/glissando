"""The screen-satellite state machine: handshake, entering and leaving the screen, the pointer position, and
turning the PC's frames into input. Free of Bluetooth and of uinput so it can be tested on any machine; the
transport hands it decrypted-or-not packets and it hands back packets to send."""
from __future__ import annotations

import logging
import time
from typing import Callable, Protocol as _P

from . import keymap
from . import protocol as p
from .crypto import LinkCrypto, nonce16

log = logging.getLogger("glissando")

# Linux button codes for Glissando's buttons 1..5
BUTTONS = {1: 0x110, 2: 0x111, 3: 0x112, 4: 0x113, 5: 0x114}   # BTN_LEFT, RIGHT, MIDDLE, SIDE, EXTRA
ALTGR_VK, LCTRL_VK = 0xA5, 0xA2


class Injector(_P):
    def move_to(self, x: int, y: int) -> None: ...
    def button(self, code: int, down: bool) -> None: ...
    def wheel(self, notches: int, horizontal: bool) -> None: ...
    def key(self, code: int, down: bool) -> None: ...


class Satellite:
    CONTROL_TIMEOUT = 2.5    # the PC sends ControlAlive twice a second while it drives this screen
    HELLO_EVERY = 2.0

    def __init__(self, crypto: LinkCrypto, injector: Injector, send: Callable[[bytes], None],
                 screen: Callable[[], tuple[int, int]], name: str, device_id: bytes = b"\0" * 8, layout: str = "se",
                 speed: float = 1.0, clock: Callable[[], float] = time.monotonic,
                 status: Callable[[str], None] = lambda s: log.info(s)):
        self.crypto, self.inj, self._send, self.screen = crypto, injector, send, screen
        self.name, self.layout, self.speed, self.clock, self.status = name, layout, speed, clock, status
        self.device_id = device_id
        self.linked = False
        self.authenticated = False
        self.acked = False         # the PC answered our hello
        self.heard = False         # the PC's own hello arrived
        self.pc_name = ""
        self.my_nonce = nonce16()
        self.last_hello = 0.0
        self.last_from_pc = 0.0
        self.active = False
        self.x = self.y = 0.0
        self.w, self.h = screen()
        self.home = p.LEFT
        self.buttons: set[int] = set()
        self.keys: dict[int, int] = {}     # vk -> linux code currently held
        self.wheel_rest = {False: 0, True: 0}
        self.ctrl_eaten = False            # Windows' fake left Ctrl in front of AltGr, kept off Linux

    # ---- link ----

    def send(self, f: p.Frame) -> None:
        self._send(self.crypto.seal(f.encode()))

    def on_link(self, up: bool) -> None:
        self.linked = up
        self.authenticated = self.acked = self.heard = False
        self.crypto.end_session()
        self.leave()
        if up:
            self.my_nonce = nonce16()
            self.send_hello()
            self.status("connected, logging in")
        else:
            self.status("waiting for the PC")

    def send_hello(self) -> None:
        self.last_hello = self.clock()
        self.w, self.h = self.screen()
        self.send(p.hello(self.my_nonce, self.w, self.h, self.device_id, self.name))

    def on_packet(self, packet: bytes) -> None:
        plain = self.crypto.open(packet)
        if plain is None:
            return
        f = p.Frame.decode(plain)
        if f is None:
            return
        self.last_from_pc = self.clock()
        if f.type == p.PHONE_HELLO:
            if len(f.payload) < 17 or f.payload[0] < 1:
                return
            self.pc_name = f.payload[17:].decode("utf-8", "replace")
            self.send(p.Frame(p.HELLO_ACK, f.payload[1:17]))
            if f.payload[0] >= 2 and self.crypto.session is None:
                self.crypto.start_session(f.payload[1:17], self.my_nonce)
            self.heard = True
            self.check_logged_in()
        elif f.type == p.HELLO_ACK:
            if f.payload == self.my_nonce:
                self.acked = True
                self.check_logged_in()
        elif f.type == p.PING:
            self.send(p.Frame(p.PONG, f.payload))
        elif f.type == p.BYE:
            self.leave()
            self.authenticated = False
            self.status(f"{self.pc_name} has shut down")
        elif self.authenticated:
            self.control(f)

    def check_logged_in(self) -> None:
        # Both ways: the PC answered our hello, and we have its own (and with it the link key).
        if not self.authenticated and self.acked and self.heard:
            self.authenticated = True
            self.status(f"paired with {self.pc_name}")

    def tick(self) -> None:
        """Every half second."""
        now = self.clock()
        if self.active and now - self.last_from_pc > self.CONTROL_TIMEOUT:
            log.info("PC silent: releasing")
            self.leave()
        if self.linked and not self.authenticated and now - self.last_hello > self.HELLO_EVERY:
            self.send_hello()

    # ---- control ----

    def control(self, f: p.Frame) -> None:
        t, n = f.type, len(f.payload)
        if t == p.PHONE_ENTER and n >= 3:
            self.enter(f.u16(0) / 65535, f.payload[2])
        elif t == p.LEAVE:
            self.leave()
        elif not self.active:
            return
        elif t == p.MOUSE_MOVE and n >= 4:
            self.move(f.i16(0), f.i16(2))
        elif t == p.MOUSE_BUTTON and n >= 2:
            self.button(f.payload[0], f.payload[1] != 0)
        elif t == p.MOUSE_WHEEL and n >= 3:
            self.wheel(f.i16(0), f.payload[2] != 0)
        elif t == p.PHONE_KEY and n >= 3:
            self.key(f.u16(0), (f.payload[2] & 1) != 0)

    def enter(self, along: float, d: int) -> None:
        self.w, self.h = self.screen()
        self.home = p.opposite(d)
        if d == p.RIGHT:
            self.x, self.y = 0, along * (self.h - 1)
        elif d == p.LEFT:
            self.x, self.y = self.w - 1, along * (self.h - 1)
        elif d == p.DOWN:
            self.x, self.y = along * (self.w - 1), 0
        else:
            self.x, self.y = along * (self.w - 1), self.h - 1
        self.active = True
        self.inj.move_to(round(self.x), round(self.y))
        self.status(f"controlled from {self.pc_name}")

    def leave(self) -> None:
        """Let go of everything held, so no key or button sticks on this machine."""
        for vk, code in list(self.keys.items()):
            self.inj.key(code, False)
        self.keys.clear()
        self.ctrl_eaten = False
        for b in list(self.buttons):
            self.inj.button(BUTTONS[b], False)
        self.buttons.clear()
        self.wheel_rest = {False: 0, True: 0}
        if self.active:
            self.active = False
            if self.authenticated:
                self.status(f"paired with {self.pc_name}")

    def move(self, dx: int, dy: int) -> None:
        nx, ny = self.x + dx * self.speed, self.y + dy * self.speed
        w, h = self.w, self.h
        out = {p.LEFT: nx < 0 and dx < 0, p.RIGHT: nx > w - 1 and dx > 0,
               p.UP: ny < 0 and dy < 0, p.DOWN: ny > h - 1 and dy > 0}[self.home]
        if out and not self.buttons:
            along = self.y / max(1, h - 1) if self.home in (p.LEFT, p.RIGHT) else self.x / max(1, w - 1)
            self.send(p.Frame(p.PHONE_RETURN, p.u16(min(1.0, max(0.0, along)) * 65535) + bytes([self.home])))
            self.leave()
            return
        self.x = min(max(nx, 0), w - 1)
        self.y = min(max(ny, 0), h - 1)
        self.inj.move_to(round(self.x), round(self.y))

    def button(self, b: int, down: bool) -> None:
        if b not in BUTTONS:
            return
        if down:
            self.buttons.add(b)
        elif b in self.buttons:
            self.buttons.discard(b)
        else:
            return
        self.inj.button(BUTTONS[b], down)

    def wheel(self, delta: int, horizontal: bool) -> None:
        # Windows: 120 a notch, positive = away from the user / to the right; Linux REL_WHEEL/HWHEEL agree.
        total = self.wheel_rest[horizontal] + delta
        notches = int(total / 120)
        self.wheel_rest[horizontal] = total - notches * 120
        if notches:
            self.inj.wheel(notches, horizontal)

    def key(self, vk: int, up: bool) -> None:
        if up:
            if vk == LCTRL_VK and self.ctrl_eaten:
                self.ctrl_eaten = False
                return
            code = self.keys.pop(vk, None)
            if code is not None:
                self.inj.key(code, False)
            return
        if vk == ALTGR_VK and LCTRL_VK in self.keys:
            # Windows presses a fake left Ctrl in front of AltGr; on Linux Ctrl+AltGr types nothing.
            self.inj.key(self.keys.pop(LCTRL_VK), False)
            self.ctrl_eaten = True
        if vk in self.keys:
            return   # Windows' auto-repeat: the desktop here repeats a held key on its own
        code = keymap.linux_key(vk, self.layout)
        if code is None:
            log.debug("no Linux key for vk 0x%02X", vk)
            return
        self.keys[vk] = code
        self.inj.key(code, True)
