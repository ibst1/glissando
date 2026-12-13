"""Which computer the mouse and keyboard drive: this one, or one of the computers beside it. Free of evdev and
Bluetooth so it can be tested anywhere.

Input comes from this machine's own mice and keyboards, and from a Glissando PC while it drives this machine as
a screen. Either way the pointer position on this machine is kept here (its real mice are taken over and their
motion replayed through a virtual absolute pointer), so it is known exactly when the pointer leaves through an
edge. An edge can lead to a target:

- a computer this machine reaches as a Bluetooth keyboard and mouse (HidTarget: a Chromebook, a Mac, a tablet),
- a Glissando PC that offers itself as a screen (pclink.PcTarget).

Pushing back through the same edge there returns to this machine. While a PC drives this machine, pushing
through the edge it came from hands the pointer back to that PC, as before. A switch key (Scroll Lock by
default) jumps between this machine and the first target and back."""
from __future__ import annotations

from typing import Callable, Protocol as _P

from . import hidreport as hr

LEFT, RIGHT, UP, DOWN = "left", "right", "up", "down"
SIDES = (LEFT, RIGHT, UP, DOWN)
OPPOSITE = {LEFT: RIGHT, RIGHT: LEFT, UP: DOWN, DOWN: UP}

# Linux button codes -> HID button bits
HID_BUTTON = {0x110: 0x01, 0x111: 0x02, 0x112: 0x04, 0x113: 0x08, 0x114: 0x10}
KEY_SCROLLLOCK = 70

LOCAL, PC = "local", "pc"       # where the input comes from


class LocalPointer(_P):
    def move_to(self, x: int, y: int) -> None: ...
    def button(self, code: int, down: bool) -> None: ...
    def wheel(self, notches: int, horizontal: bool) -> None: ...


class Target(_P):
    """A computer beside this one. The Switch sets `on_back(along)`; the target calls it when the pointer comes
    back through the edge (along: 0..1 along that edge). `is_pc`: a Glissando PC."""
    on_back: Callable[[float], None]
    is_pc: bool

    @property
    def connected(self) -> bool: ...
    def enter(self, along: float, travel: str, centre: bool) -> None: ...
    def motion(self, dx: int, dy: int, accelerated: bool) -> None: ...
    def button(self, code: int, down: bool) -> None: ...
    def wheel(self, notches: int, horizontal: bool) -> None: ...
    def key(self, code: int, down: bool) -> None: ...
    def leave(self) -> None: ...
    def flush(self) -> None: ...


def accel(d: float, gain: float) -> float:
    """A gentle pointer acceleration, as the desktop would add: slow moves stay precise, fast ones go further."""
    a = abs(d)
    return d * (1.0 + gain * min(2.0, max(0.0, a - 2.0) / 10.0))


def _along(side: str, x: float, y: float, w: int, h: int) -> float:
    return y / max(1, h - 1) if side in (LEFT, RIGHT) else x / max(1, w - 1)


class HidTarget:
    """A computer this machine drives as a Bluetooth keyboard and mouse."""
    is_pc = False

    def __init__(self, send: Callable[[int, bytes], None], other: tuple[int, int], absolute: bool = True,
                 speed: float = 1.0, gain: float = 1.0, is_connected: Callable[[], bool] = lambda: True):
        self._send, self.absolute, self.speed, self.gain = send, absolute, speed, gain
        self.ow, self.oh = other
        self._is_connected = is_connected
        self.on_back: Callable[[float], None] = lambda along: None
        self.side = RIGHT
        self.ox, self.oy = self.ow / 2, self.oh / 2
        self.buttons = 0
        self.kb = hr.Keyboard()
        self._wheel = self._pan = 0
        self._dx = self._dy = 0.0
        self._dirty = False

    @property
    def connected(self) -> bool:
        return self._is_connected()

    def enter(self, along: float, travel: str, centre: bool) -> None:
        self.side = travel
        self.buttons = 0
        self._wheel = self._pan = 0
        if centre:
            self.ox, self.oy = self.ow / 2, self.oh / 2
        else:
            self.ox = {RIGHT: 0.0, LEFT: self.ow - 1.0}.get(travel, along * (self.ow - 1))
            self.oy = {DOWN: 0.0, UP: self.oh - 1.0}.get(travel, along * (self.oh - 1))
        if self.absolute:
            self._dirty = True
        else:
            # The other pointer is wherever it was left: push it hard against the near edge first.
            push = (0, 0) if centre else {RIGHT: (-30000, 0), LEFT: (30000, 0), DOWN: (0, -30000), UP: (0, 30000)}[travel]
            self._send(hr.POINTER_ID, hr.pointer_rel(0, *push))
            self._dx = self._dy = 0.0
        self.flush()

    def motion(self, dx: int, dy: int, accelerated: bool) -> None:
        if self.absolute:
            fx = (dx if accelerated else accel(dx, self.gain)) * self.speed
            fy = (dy if accelerated else accel(dy, self.gain)) * self.speed
        else:
            # The other computer accelerates relative motion itself; follow it with a plain estimate.
            fx, fy = dx * self.speed, dy * self.speed
            self._dx += dx
            self._dy += dy
        nx, ny = self.ox + fx, self.oy + fy
        back = {RIGHT: nx < 0, LEFT: nx > self.ow - 1, DOWN: ny < 0, UP: ny > self.oh - 1}[self.side]
        self.ox = max(0.0, min(self.ow - 1.0, nx))
        self.oy = max(0.0, min(self.oh - 1.0, ny))
        if back and not self.buttons:
            self.on_back(_along(self.side, self.ox, self.oy, self.ow, self.oh))
            return
        self._dirty = True

    def button(self, code: int, down: bool) -> None:
        bit = HID_BUTTON.get(code, 0)
        self.buttons = self.buttons | bit if down else self.buttons & ~bit
        self._dirty = True
        self.flush()

    def wheel(self, notches: int, horizontal: bool) -> None:
        if horizontal:
            self._pan += notches
        else:
            self._wheel += notches
        self._dirty = True
        self.flush()

    def key(self, code: int, down: bool) -> None:
        if self.kb.key(code, down):
            self._send(hr.KEYBOARD_ID, self.kb.report())

    def leave(self) -> None:
        if self.kb.clear():
            self._send(hr.KEYBOARD_ID, self.kb.report())
        if self.buttons:
            self.buttons = 0
            self._dirty = True
        self.flush()

    def flush(self) -> None:
        """Send the pointer report, if anything changed; the motion of one burst of events goes as one report."""
        if not self._dirty:
            return
        self._dirty = False
        if self.absolute:
            r = hr.pointer_abs(self.buttons, self.ox, self.oy, self.ow, self.oh, self._wheel, self._pan)
        else:
            dx, dy = round(self._dx), round(self._dy)
            self._dx -= dx
            self._dy -= dy
            r = hr.pointer_rel(self.buttons, dx, dy, self._wheel, self._pan)
        self._wheel = self._pan = 0
        self._send(hr.POINTER_ID, r)


class Switch:
    def __init__(self, local: LocalPointer, grab_keyboards: Callable[[bool], None], size: tuple[int, int],
                 speed: float = 1.0, gain: float = 1.0, switch_key: int | None = KEY_SCROLLLOCK,
                 status: Callable[[str], None] = print):
        self.local, self._grab, self.status = local, grab_keyboards, status
        self.w, self.h = size
        self.speed, self.gain, self.switch_key = speed, gain, switch_key
        self.x, self.y = self.w / 2, self.h / 2
        self.targets: dict[str, Target] = {}
        self.away: str | None = None              # the side of the target being driven
        self.source = LOCAL
        self.pc_home: str | None = None           # while a PC drives this machine: the side it is on
        self.on_pc_return: Callable[[float, str], None] = lambda along, side: None
        self.local_buttons: set[int] = set()

    # ---- the layout ----

    def place(self, side: str | None, target: Target) -> None:
        """Put a target at an edge (None: nowhere). A target already at that edge makes way."""
        if self.away and self.targets.get(self.away) is target and side != self.away:
            self._come_back(None)
        for s, t in list(self.targets.items()):
            if t is target:
                del self.targets[s]
        if side in SIDES:
            self.targets[side] = target
            target.on_back = lambda along, t=target: self._back_from(t, along)

    def side_of(self, target: Target) -> str | None:
        return next((s for s, t in self.targets.items() if t is target), None)

    def resize(self, size: tuple[int, int]) -> None:
        if size != (self.w, self.h):
            self.w, self.h = size
            self.x, self.y = min(self.x, self.w - 1), min(self.y, self.h - 1)

    def target_lost(self, target: Target) -> None:
        """A target's link went down: if it is being driven, the pointer comes back here."""
        if self.away and self.targets.get(self.away) is target:
            self._come_back(None)

    def _usable(self, t: Target | None) -> bool:
        # A PC driving this machine is never handed on to a PC: that is itself, or one it reaches directly.
        return t is not None and t.connected and not (self.source == PC and t.is_pc)

    # ---- a PC driving this machine as a screen ----

    def pc_enter(self, along: float, home: str) -> None:
        """A PC's pointer came in through the `home` edge."""
        if self.away:
            self._come_back(None)
        self.source, self.pc_home = PC, home
        self.x = {LEFT: 0.0, RIGHT: self.w - 1.0}.get(home, along * (self.w - 1))
        self.y = {UP: 0.0, DOWN: self.h - 1.0}.get(home, along * (self.h - 1))
        self.local.move_to(round(self.x), round(self.y))

    def pc_leave(self) -> None:
        """The PC stopped driving this machine (it took its pointer back, or went quiet)."""
        if self.source != PC:
            return
        if self.away:
            self._come_back(None)
        self.source, self.pc_home = LOCAL, None

    # ---- input, from this machine's devices (source LOCAL) or from the PC driving it (source PC) ----

    def motion(self, dx: int, dy: int, source: str = LOCAL) -> None:
        if source == LOCAL and self.source == PC and not self.away:
            self.source, self.pc_home = LOCAL, None       # this machine's own mouse takes over
        if self.away:
            self.targets[self.away].motion(dx, dy, accelerated=source == PC)
            return
        if source == PC:
            nx, ny = self.x + dx * self.speed, self.y + dy * self.speed
        else:
            nx, ny = self.x + accel(dx, self.gain) * self.speed, self.y + accel(dy, self.gain) * self.speed
        side = RIGHT if nx > self.w - 1 else LEFT if nx < 0 else DOWN if ny > self.h - 1 else UP if ny < 0 else None
        cx, cy = max(0.0, min(self.w - 1.0, nx)), max(0.0, min(self.h - 1.0, ny))
        if side and not self.local_buttons:
            if source == PC and side == self.pc_home:
                self.source, self.pc_home = LOCAL, None
                self.on_pc_return(_along(side, cx, cy, self.w, self.h), side)
                return
            if self._usable(self.targets.get(side)):
                self._go_over(side, _along(side, cx, cy, self.w, self.h), centre=False)
                return
        self.x, self.y = cx, cy
        self.local.move_to(round(self.x), round(self.y))

    def button(self, code: int, down: bool) -> None:
        if self.away:
            self.targets[self.away].button(code, down)
            return
        if down:
            self.local_buttons.add(code)
        else:
            self.local_buttons.discard(code)
        self.local.button(code, down)

    def wheel(self, notches: int, horizontal: bool) -> None:
        if self.away:
            self.targets[self.away].wheel(notches, horizontal)
            return
        self.local.wheel(notches, horizontal)

    def key(self, code: int, down: bool) -> bool:
        """A key from this machine's keyboards (which the desktop here also has while they are not grabbed) or
        from the PC. True when it was taken here (sent to a target, or the switch key); False: it belongs here."""
        if self.switch_key is not None and code == self.switch_key:
            if down:
                self.toggle()
            return True
        if self.away:
            self.targets[self.away].key(code, down)
            return True
        return False

    def flush(self) -> None:
        if self.away:
            self.targets[self.away].flush()

    def toggle(self) -> None:
        if self.away:
            self._come_back(None)
            return
        for side in SIDES:
            if self._usable(self.targets.get(side)):
                self._go_over(side, 0.5, centre=True)
                return

    # ---- switching ----

    def _go_over(self, side: str, along: float, centre: bool) -> None:
        self.away = side
        self._grab(True)
        self.targets[side].enter(along, side, centre)
        self.status(f"driving the computer to the {side}")

    def _back_from(self, target: Target, along: float) -> None:
        if self.away and self.targets.get(self.away) is target:
            self._come_back(along)

    def _come_back(self, along: float | None) -> None:
        side = self.away
        if side is None:
            return
        self.targets[side].leave()
        self.away = None
        self._grab(False)
        if along is not None:
            self.x = {RIGHT: self.w - 2.0, LEFT: 1.0}.get(side, along * (self.w - 1))
            self.y = {DOWN: self.h - 2.0, UP: 1.0}.get(side, along * (self.h - 1))
        self.local.move_to(round(self.x), round(self.y))
        self.status("back on this computer")
