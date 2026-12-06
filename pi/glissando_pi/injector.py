"""Input made through the kernel's uinput: a virtual absolute pointer (like a VM's USB tablet) and a virtual
keyboard. Works the same under Wayland (labwc, wayfire, GNOME, KDE), X11 and the console, with no help from
the desktop. Needs write access to /dev/uinput (root, or a udev rule - see install.sh)."""
from __future__ import annotations

import logging

from evdev import AbsInfo, UInput, ecodes as e

from . import keymap
from .satellite import BUTTONS

log = logging.getLogger("glissando")


class UinputInjector:
    def __init__(self, width: int, height: int):
        self._keyboard = UInput({e.EV_KEY: sorted(keymap.all_keys())}, name="Glissando keyboard")
        self._pointer: UInput | None = None
        self._size = (0, 0)
        self.resize(width, height)

    def resize(self, width: int, height: int) -> None:
        if (width, height) == self._size and self._pointer:
            return
        if self._pointer:
            self._pointer.close()
        caps = {
            e.EV_KEY: sorted(BUTTONS.values()),
            e.EV_REL: [e.REL_WHEEL, e.REL_HWHEEL],
            e.EV_ABS: [(e.ABS_X, AbsInfo(0, 0, max(1, width - 1), 0, 0, 0)),
                       (e.ABS_Y, AbsInfo(0, 0, max(1, height - 1), 0, 0, 0))],
        }
        self._pointer = UInput(caps, name="Glissando pointer")
        self._size = (width, height)
        log.info("virtual pointer %dx%d", width, height)

    def move_to(self, x: int, y: int) -> None:
        u = self._pointer
        u.write(e.EV_ABS, e.ABS_X, x)
        u.write(e.EV_ABS, e.ABS_Y, y)
        u.syn()

    def button(self, code: int, down: bool) -> None:
        self._pointer.write(e.EV_KEY, code, 1 if down else 0)
        self._pointer.syn()

    def wheel(self, notches: int, horizontal: bool) -> None:
        self._pointer.write(e.EV_REL, e.REL_HWHEEL if horizontal else e.REL_WHEEL, notches)
        self._pointer.syn()

    def key(self, code: int, down: bool) -> None:
        self._keyboard.write(e.EV_KEY, code, 1 if down else 0)
        self._keyboard.syn()

    def close(self) -> None:
        for u in (self._pointer, self._keyboard):
            if u:
                u.close()
