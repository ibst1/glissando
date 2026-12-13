"""A Glissando PC driving this machine as a screen, with the pointer and keys going through the Switch, so the PC's
mouse can carry on through this machine to a computer beside it (a Chromebook reached as a Bluetooth keyboard
and mouse) and come back. The handshake and the key translation are the plain satellite's."""
from __future__ import annotations

from . import protocol as p
from .kvm import DOWN, LEFT, PC, RIGHT, UP, Switch
from .satellite import Satellite

SIDE = {p.LEFT: LEFT, p.RIGHT: RIGHT, p.UP: UP, p.DOWN: DOWN}
DIR = {v: k for k, v in SIDE.items()}


class _Router:
    """The satellite's injector: buttons, wheel and keys go where the Switch says."""

    def __init__(self, switch: Switch, local):
        self.switch, self.local = switch, local

    def move_to(self, x: int, y: int) -> None:
        self.local.move_to(x, y)

    def button(self, code: int, down: bool) -> None:
        self.switch.button(code, down)

    def wheel(self, notches: int, horizontal: bool) -> None:
        self.switch.wheel(notches, horizontal)

    def key(self, code: int, down: bool) -> None:
        if not self.switch.key(code, down):
            self.local.key(code, down)


class RoutedSatellite(Satellite):
    def __init__(self, switch: Switch, local, *args, on_home=lambda side: None, **kw):
        super().__init__(*args, injector=_Router(switch, local), **kw)
        self.switch = switch
        self.on_home = on_home          # the side the PC is on, learnt each time it comes in
        switch.on_pc_return = self._returned

    def enter(self, along: float, d: int) -> None:
        self.home = p.opposite(d)
        self.active = True
        side = SIDE[self.home]
        self.on_home(side)
        self.switch.pc_enter(along, side)
        self.status(f"controlled from {self.pc_name}")

    def move(self, dx: int, dy: int) -> None:
        self.switch.motion(dx, dy, source=PC)
        self.switch.flush()

    def _returned(self, along: float, side: str) -> None:
        self.send(p.Frame(p.PHONE_RETURN, p.u16(min(1.0, max(0.0, along)) * 65535) + bytes([DIR[side]])))
        super().leave()

    def leave(self) -> None:
        super().leave()
        self.switch.pc_leave()
