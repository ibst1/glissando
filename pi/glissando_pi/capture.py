"""This machine's own mice and keyboards, read through evdev. Mice are taken over (grabbed) for good and their
motion replayed through the virtual pointer, so the service always knows where this machine's pointer is.
Keyboards are only read while they type here, and grabbed while they type on the other computer. New
devices are picked up as they are plugged in or connect."""
from __future__ import annotations

import asyncio
import logging

from evdev import InputDevice, ecodes as e, list_devices

from .kvm import Switch

log = logging.getLogger("glissando")

MOUSE_BUTTONS = set(range(0x110, 0x118))


def kind(dev: InputDevice) -> str | None:
    if dev.name.startswith("Glissando"):
        return None
    caps = dev.capabilities()
    keys = set(caps.get(e.EV_KEY, []))
    rel = set(caps.get(e.EV_REL, []))
    if e.REL_X in rel and e.REL_Y in rel and e.BTN_LEFT in keys:
        return "mouse"
    if e.KEY_A in keys and e.KEY_SPACE in keys and e.KEY_ENTER in keys:
        return "keyboard"
    return None


class Capture:
    def __init__(self, switch: Switch, local_keyboard):
        self.switch, self.local_keyboard = switch, local_keyboard
        self.devices: dict[str, tuple[InputDevice, str]] = {}
        self.want_grab = False
        self.grabbed: set[str] = set()

    def grab_keyboards(self, on: bool) -> None:
        self.want_grab = on
        if not on:
            for path in list(self.grabbed):
                dev = self.devices.get(path)
                if dev:
                    try:
                        dev[0].ungrab()
                    except OSError:
                        pass
            self.grabbed.clear()
        self._grab_pending()

    def _grab_pending(self) -> None:
        """A keyboard is grabbed once no key is down on it, so the desktop here never misses a release (the
        switch key's own, for one)."""
        if not self.want_grab:
            return
        for path, (dev, k) in self.devices.items():
            if k == "keyboard" and path not in self.grabbed:
                try:
                    if not dev.active_keys():
                        dev.grab()
                        self.grabbed.add(path)
                except OSError:
                    pass

    def scan(self) -> None:
        for path in list_devices():
            if path in self.devices:
                continue
            try:
                dev = InputDevice(path)
                k = kind(dev)
                if not k:
                    dev.close()
                    continue
                if k == "mouse":
                    dev.grab()
            except OSError as ex:
                log.debug("%s: %s", path, ex)
                continue
            self.devices[path] = (dev, k)
            log.info("%s: %s (%s)", k, dev.name, path)
            asyncio.get_running_loop().create_task(self._read(path, dev, k))

    async def run(self) -> None:
        while True:
            self.scan()
            for _ in range(40):
                self._grab_pending()
                await asyncio.sleep(0.05)

    async def _read(self, path: str, dev: InputDevice, k: str) -> None:
        sw = self.switch
        dx = dy = 0
        try:
            async for ev in dev.async_read_loop():
                if ev.type == e.EV_REL:
                    if ev.code == e.REL_X:
                        dx += ev.value
                    elif ev.code == e.REL_Y:
                        dy += ev.value
                    elif ev.code == e.REL_WHEEL:
                        sw.wheel(ev.value, False)
                    elif ev.code == e.REL_HWHEEL:
                        sw.wheel(ev.value, True)
                elif ev.type == e.EV_KEY:
                    if ev.value == 2:          # autorepeat: the other computer repeats by itself
                        if k == "mouse" and not sw.away and ev.code not in MOUSE_BUTTONS:
                            self.local_keyboard.key(ev.code, True)
                        continue
                    if ev.code in MOUSE_BUTTONS:
                        sw.button(ev.code, ev.value == 1)
                    else:
                        sw.key(ev.code, ev.value == 1)
                        if k == "mouse" and not sw.away and ev.code != sw.switch_key:
                            # keys of a grabbed combined mouse+keyboard device still have to type here
                            self.local_keyboard.key(ev.code, ev.value == 1)
                elif ev.type == e.EV_SYN and ev.code == e.SYN_REPORT:
                    if dx or dy:
                        sw.motion(dx, dy)
                        dx = dy = 0
                    sw.flush()
        except OSError:
            pass
        log.info("gone: %s (%s)", dev.name, path)
        self.devices.pop(path, None)
        self.grabbed.discard(path)
        try:
            dev.close()
        except OSError:
            pass
