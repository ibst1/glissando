"""Which computer this machine's own mouse and keyboard drive: this one, or the one beside it that it reaches as a
Bluetooth keyboard and mouse. Free of evdev and Bluetooth so it can be tested anywhere.

This machine's pointer is moved by the service itself (its real mice are taken over and their motion is
replayed through a virtual absolute pointer), so its position is always known exactly. Pushing it through the
chosen edge carries the pointer over to the other computer at the matching point; pushing back through the
same edge there returns it. A switch key (Scroll Lock by default) jumps either way."""
from __future__ import annotations

from typing import Callable, Protocol as _P

from . import hidreport as hr

LEFT, RIGHT, UP, DOWN = "left", "right", "up", "down"
SIDES = (LEFT, RIGHT, UP, DOWN)

# Linux button codes -> HID button bits
HID_BUTTON = {0x110: 0x01, 0x111: 0x02, 0x112: 0x04, 0x113: 0x08, 0x114: 0x10}
KEY_SCROLLLOCK = 70


class LocalPointer(_P):
    def move_to(self, x: int, y: int) -> None: ...
    def button(self, code: int, down: bool) -> None: ...
    def wheel(self, notches: int, horizontal: bool) -> None: ...


def accel(d: float, gain: float) -> float:
    """A gentle pointer acceleration, as the desktop would add: slow moves stay precise, fast ones go further."""
    a = abs(d)
    return d * (1.0 + gain * min(2.0, max(0.0, a - 2.0) / 10.0))


class Switch:
    def __init__(self, local: LocalPointer, send: Callable[[int, bytes], None],
                 grab_keyboards: Callable[[bool], None], size: tuple[int, int], other: tuple[int, int],
                 side: str = RIGHT, absolute: bool = True, speed: float = 1.0, other_speed: float = 1.0,
                 gain: float = 1.0, switch_key: int | None = KEY_SCROLLLOCK, status: Callable[[str], None] = print):
        if side not in SIDES:
            raise ValueError(f"side must be one of {SIDES}")
        self.local, self._send, self._grab, self.status = local, send, grab_keyboards, status
        self.w, self.h = size
        self.ow, self.oh = other
        self.side, self.absolute = side, absolute
        self.speed, self.other_speed, self.gain = speed, other_speed, gain
        self.switch_key = switch_key
        self.x, self.y = self.w / 2, self.h / 2
        self.ox, self.oy = self.ow / 2, self.oh / 2
        self.away = False                # driving the other computer
        self.connected = False
        self.local_buttons: set[int] = set()
        self.remote_buttons = 0
        self.kb = hr.Keyboard()
        self._wheel = self._pan = 0
        self._dx = self._dy = 0.0        # relative motion not sent yet
        self._dirty = False

    # ---- the other computer's link ----

    def set_connected(self, up: bool) -> None:
        if up == self.connected:
            return
        self.connected = up
        self.status("the other computer connected" if up else "the other computer is not connected")
        if not up and self.away:
            self._come_back(None)

    def resize(self, size: tuple[int, int]) -> None:
        if size != (self.w, self.h):
            self.w, self.h = size
            self.x, self.y = min(self.x, self.w - 1), min(self.y, self.h - 1)

    # ---- input from this machine's own devices ----

    def motion(self, dx: int, dy: int) -> None:
        if self.away:
            self._motion_away(dx, dy)
            return
        nx = self.x + accel(dx, self.gain) * self.speed
        ny = self.y + accel(dy, self.gain) * self.speed
        if (self.connected and not self.local_buttons and self._through_edge(nx, ny)):
            self._go_over()
            return
        self.x = max(0.0, min(self.w - 1.0, nx))
        self.y = max(0.0, min(self.h - 1.0, ny))
        self.local.move_to(round(self.x), round(self.y))

    def _through_edge(self, nx: float, ny: float) -> bool:
        return {RIGHT: nx > self.w - 1, LEFT: nx < 0, DOWN: ny > self.h - 1, UP: ny < 0}[self.side]

    def _motion_away(self, dx: int, dy: int) -> None:
        if self.absolute:
            fx = accel(dx, self.gain) * self.other_speed
            fy = accel(dy, self.gain) * self.other_speed
        else:
            # The other computer accelerates relative motion itself; follow it with a plain estimate.
            fx, fy = dx * self.other_speed, dy * self.other_speed
            self._dx += dx
            self._dy += dy
        nx, ny = self.ox + fx, self.oy + fy
        back = {RIGHT: nx < 0, LEFT: nx > self.ow - 1, DOWN: ny < 0, UP: ny > self.oh - 1}[self.side]
        if back and not self.remote_buttons:
            self._come_back((nx, ny))
            return
        self.ox = max(0.0, min(self.ow - 1.0, nx))
        self.oy = max(0.0, min(self.oh - 1.0, ny))
        self._dirty = True

    def button(self, code: int, down: bool) -> None:
        if self.away:
            bit = HID_BUTTON.get(code, 0)
            self.remote_buttons = self.remote_buttons | bit if down else self.remote_buttons & ~bit
            self._dirty = True
            self.flush()
            return
        if down:
            self.local_buttons.add(code)
        else:
            self.local_buttons.discard(code)
        self.local.button(code, down)

    def wheel(self, notches: int, horizontal: bool) -> None:
        if self.away:
            if horizontal:
                self._pan += notches
            else:
                self._wheel += notches
            self._dirty = True
            self.flush()
            return
        self.local.wheel(notches, horizontal)

    def key(self, code: int, down: bool) -> None:
        """Keys reach here from every keyboard; while this machine is driven locally the desktop has them too,
        so only the switch key matters then."""
        if code == self.switch_key:
            if down:
                self.toggle()
            return
        if self.away and self.kb.key(code, down):
            self._send(hr.KEYBOARD_ID, self.kb.report())

    def toggle(self) -> None:
        if self.away:
            self._come_back(None)
        elif self.connected:
            self.ox, self.oy = self.ow / 2, self.oh / 2
            self._go_over(centre=True)

    # ---- switching ----

    def _go_over(self, centre: bool = False) -> None:
        self.away = True
        self.remote_buttons = 0
        self._wheel = self._pan = 0
        if not centre:
            fx, fy = self.x / max(1, self.w - 1), self.y / max(1, self.h - 1)
            self.ox = {RIGHT: 0.0, LEFT: self.ow - 1.0}.get(self.side, fx * (self.ow - 1))
            self.oy = {DOWN: 0.0, UP: self.oh - 1.0}.get(self.side, fy * (self.oh - 1))
        self._grab(True)
        if self.absolute:
            self._dirty = True
        else:
            # The other pointer is wherever it was left: push it hard against the near edge first.
            push = {RIGHT: (-30000, 0), LEFT: (30000, 0), DOWN: (0, -30000), UP: (0, 30000)}[self.side]
            if centre:
                push = (0, 0)
            self._send(hr.POINTER_ID, hr.pointer_rel(0, *push))
            self._dx = self._dy = 0.0
        self.flush()
        self.status("driving the other computer")

    def _come_back(self, at: tuple[float, float] | None) -> None:
        if self.kb.clear():
            self._send(hr.KEYBOARD_ID, self.kb.report())
        if self.remote_buttons:
            self.remote_buttons = 0
            self._dirty = True
        self.flush()
        self.away = False
        self._grab(False)
        if at is not None:
            fx =self.ox / max(1, self.ow - 1)
            fy = self.oy / max(1, self.oh - 1)
            self.x = {RIGHT: self.w - 2.0, LEFT: 1.0}.get(self.side, fx * (self.w - 1))
            self.y = {DOWN: self.h - 2.0, UP: 1.0}.get(self.side, fy * (self.h - 1))
        self.local.move_to(round(self.x), round(self.y))
        self.status("back on this computer")

    def flush(self) -> None:
        """Send the pointer report, if anything changed; the motion of one burst of events goes as one report."""
        if not self._dirty:
            return
        self._dirty = False
        if self.absolute:
            r = hr.pointer_abs(self.remote_buttons, self.ox, self.oy, self.ow, self.oh, self._wheel, self._pan)
        else:
            dx, dy = round(self._dx), round(self._dy)
            self._dx -= dx
            self._dy -= dy
            r = hr.pointer_rel(self.remote_buttons, dx, dy, self._wheel, self._pan)
        self._wheel = self._pan = 0
        self._send(hr.POINTER_ID, r)
