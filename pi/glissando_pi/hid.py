"""glissando-hid: this Linux machine's own mouse and keyboard also drive a computer beside it - a Chromebook, a
Mac, a Windows PC, a tablet - which it reaches as an ordinary Bluetooth keyboard and mouse. Nothing is
installed on the other computer: it pairs once, like any Bluetooth keyboard, and reconnects by itself after
every start.

    python3 -m glissando_pi.hid [--config /etc/glissando-hid.conf] [-v]

The config file holds key = value lines, all optional:
    side         = right       where the other computer stands, seen from this screen: left right up down
    other_width  = 1920        the other computer's screen size as it shows it (on a Chromebook:
    other_height = 1080        Settings, Device, Displays, "Display size")
    pointer      = absolute    absolute: the pointer comes and goes exactly at the edge; relative: an
                               ordinary mouse, for a computer that does not take an absolute one
    speed        = 1.0         this machine's pointer speed
    other_speed  = 1.0         the pointer speed on the other computer
    accel        = 1.0         pointer acceleration, 0 for none
    switch_key   = scrolllock  a key that jumps between the two (any evdev key name, or none)
    name         = (host name) the name the other computer shows in its Bluetooth settings
    width, height              this machine's desktop size (default: read from the connected displays)
    adapter      = hci0        the Bluetooth adapter (default: the first that can advertise)
"""
from __future__ import annotations

import argparse
import asyncio
import logging
import signal
import socket

from . import screen
from .__main__ import read_config
from .kvm import SIDES, Switch

log = logging.getLogger("glissando")


async def run(cfg: dict[str, str]) -> None:
    from evdev import ecodes as e        # imported here so --help works without the packages

    from .capture import Capture
    from .hidble import HidPeripheral
    from .injector import UinputInjector

    fixed = (int(cfg["width"]), int(cfg["height"])) if cfg.get("width") and cfg.get("height") else None

    def size() -> tuple[int, int]:
        return fixed or screen.detect() or (1920, 1080)

    side = cfg.get("side", "right").lower()
    if side not in SIDES:
        raise SystemExit(f"side must be one of {', '.join(SIDES)}")
    absolute = cfg.get("pointer", "absolute").lower() != "relative"
    key_name = cfg.get("switch_key", "scrolllock").lower()
    switch_key = None if key_name in ("", "none", "off") else e.ecodes.get("KEY_" + key_name.upper())
    if key_name not in ("", "none", "off") and switch_key is None:
        raise SystemExit(f"unknown switch_key '{key_name}'")
    name = cfg.get("name") or socket.gethostname()

    w, h = size()
    injector = UinputInjector(w, h)
    hid: HidPeripheral | None = None
    capture: Capture | None = None
    sw = Switch(injector, lambda rid, r: hid.send(rid, r) if hid else None,
                lambda on: capture.grab_keyboards(on) if capture else None,
                size=(w, h), other=(int(cfg.get("other_width", 1920)), int(cfg.get("other_height", 1080))),
                side=side, absolute=absolute, speed=float(cfg.get("speed", 1.0)),
                other_speed=float(cfg.get("other_speed", 1.0)), gain=float(cfg.get("accel", 1.0)),
                switch_key=switch_key, status=log.info)
    capture = Capture(sw, injector)
    hid = HidPeripheral(name, absolute, sw.set_connected, adapter=cfg.get("adapter") or None)
    await hid.start()
    injector.move_to(round(sw.x), round(sw.y))

    loop = asyncio.get_running_loop()
    stop = asyncio.Event()
    for s in (signal.SIGINT, signal.SIGTERM):
        loop.add_signal_handler(s, stop.set)
    loop.add_signal_handler(signal.SIGUSR1, hid.open_window)     # systemctl reload glissando-hid
    reader = loop.create_task(capture.run())
    log.info("ready: this screen %dx%d, the other computer to the %s", w, h, side)
    n = 0
    while not stop.is_set():
        try:
            await asyncio.wait_for(stop.wait(), 0.5)
        except asyncio.TimeoutError:
            pass
        await hid.tick()
        n += 1
        if n % 10 == 0 and not sw.away:
            injector.resize(*size())
            sw.resize(size())
    if sw.away:
        sw.toggle()
    reader.cancel()
    injector.close()


def main() -> None:
    ap = argparse.ArgumentParser(prog="glissando-hid", description=__doc__.split("\n\n")[0])
    ap.add_argument("--config", default="/etc/glissando-hid.conf")
    ap.add_argument("-v", "--verbose", action="store_true")
    a = ap.parse_args()
    logging.basicConfig(level=logging.DEBUG if a.verbose else logging.INFO,
                        format="%(asctime)s %(levelname)s %(message)s")
    asyncio.run(run(read_config(a.config)))


if __name__ == "__main__":
    main()
