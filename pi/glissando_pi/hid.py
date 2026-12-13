"""glissando-hid: this Linux machine shares its mouse and keyboard with the computers beside it.

- A computer it reaches as an ordinary Bluetooth keyboard and mouse (a Chromebook, a Mac, a tablet): nothing is
  installed there; it pairs once, like any Bluetooth keyboard, and reconnects by itself after every start.
- A Glissando PC, both ways (with a passphrase): the PC drives this machine as one more screen, as glissando-pi
  does, and its pointer carries on through this machine to the Bluetooth computer and back; and this machine's
  own mouse drives the PC, if the PC allows it (Settings, More PCs, "Other Glissando PCs may add this PC as a
  screen").

    python3 -m glissando_pi.hid [--config /etc/glissando-hid.conf] [-v]

Nothing needs setting by hand when a Glissando PC takes part: its Screens tab places this machine and the
Bluetooth computer beyond it (right-click this machine's box there), opens pairing and picks the pointer kind,
and tells this machine (PhoneLayout). The config file can still hold key = value lines, all optional:
    passphrase   = ...         the Glissando PCs' passphrase; without it, no PC takes part
    side         = right       where the Bluetooth computer stands, seen from this screen: left right up down
                               (default: opposite the PC, else right)
    pc_side      = left        where the PC stands (default: learnt from where the PC's Screens tab places this
                               machine, the first time the PC's pointer comes over)
    other_width  = 1920        the Bluetooth computer's screen size as it shows it (on a Chromebook:
    other_height = 1080        Settings, Device, Displays, "Display size")
    pointer      = absolute    absolute: the pointer comes and goes exactly at the edge; relative: an
                               ordinary mouse, for a computer that does not take an absolute one
    speed        = 1.0         this machine's pointer speed
    other_speed  = 1.0         the pointer speed on the Bluetooth computer
    accel        = 1.0         pointer acceleration, 0 for none
    switch_key   = scrolllock  a key that jumps between this machine and the next one (evdev key name, or none)
    name         = (host name) the name the other computers show
    layout       = se          the PC's keyboard layout: se fi no dk de us gb (default: this machine's)
    width, height              this machine's desktop size (default: read from the connected displays)
    adapter      = hci0        the Bluetooth adapter (default: the first that can advertise)
"""
from __future__ import annotations

import argparse
import asyncio
import logging
import os
import signal
import socket

from . import keymap, screen
from .__main__ import device_id, read_config
from .kvm import OPPOSITE, SIDES, HidTarget, Switch

log = logging.getLogger("glissando")

STATE_DIR = "/var/lib/glissando-pi"


def _load(name: str) -> str:
    try:
        with open(os.path.join(STATE_DIR, name), encoding="ascii") as f:
            return f.read().strip()
    except OSError:
        return ""


def _save(name: str, value: str) -> None:
    try:
        os.makedirs(STATE_DIR, exist_ok=True)
        with open(os.path.join(STATE_DIR, name), "w", encoding="ascii") as f:
            f.write(value + "\n")
    except OSError as e:
        log.warning("could not save %s: %s", name, e)


def _side(value: str, what: str) -> str:
    v = value.lower()
    if v and v not in SIDES:
        raise SystemExit(f"{what} must be one of {', '.join(SIDES)}")
    return v


async def run(cfg: dict[str, str]) -> None:
    from evdev import ecodes as e        # imported here so --help works without the packages

    from .capture import Capture
    from .crypto import LinkCrypto, derive_key, normalize_passphrase
    from .hidble import HidPeripheral
    from .injector import UinputInjector

    fixed = (int(cfg["width"]), int(cfg["height"])) if cfg.get("width") and cfg.get("height") else None

    def size() -> tuple[int, int]:
        return fixed or screen.detect() or (1920, 1080)

    hid_side_fixed = _side(cfg.get("side", ""), "side")
    # Once a PC's Screens tab has placed the Bluetooth computer (PhoneLayout), that wins: "none" or a side.
    placed = _load("beyond")
    if placed and placed != "none" and placed not in SIDES:
        placed = ""
    pc_side = _side(cfg.get("pc_side", ""), "pc_side") or _side(_load("pc-side"), "pc-side")
    plain = _load("plain-pointer")
    absolute = (plain != "yes") if plain else cfg.get("pointer", "absolute").lower() != "relative"
    key_name = cfg.get("switch_key", "scrolllock").lower()
    switch_key = None if key_name in ("", "none", "off") else e.ecodes.get("KEY_" + key_name.upper())
    if key_name not in ("", "none", "off") and switch_key is None:
        raise SystemExit(f"unknown switch_key '{key_name}'")
    name = cfg.get("name") or socket.gethostname()
    layout = cfg.get("layout") or keymap.guess_layout()
    gain = float(cfg.get("accel", 1.0))

    w, h = size()
    injector = UinputInjector(w, h)
    hid: HidPeripheral | None = None
    capture: Capture | None = None
    sw = Switch(injector, lambda on: capture.grab_keyboards(on) if capture else None, size=(w, h),
                speed=float(cfg.get("speed", 1.0)), gain=gain, switch_key=switch_key, status=log.info)
    bt = HidTarget(lambda rid, r: hid.send(rid, r) if hid else None,
                   other=(int(cfg.get("other_width", 1920)), int(cfg.get("other_height", 1080))),
                   absolute=absolute, speed=float(cfg.get("other_speed", 1.0)), gain=gain,
                   is_connected=lambda: bool(hid and hid.connected))
    pc = None

    def lay_out() -> None:
        hid_side = (None if placed == "none" else placed) if placed else \
            hid_side_fixed or (OPPOSITE[pc_side] if pc_side else "right")
        if pc is not None:
            sw.place(pc_side if pc_side and pc_side != hid_side else None, pc)
        sw.place(hid_side, bt)
        log.info("layout: Bluetooth computer %s%s", f"to the {hid_side}" if hid_side else "none",
                 f", PC to the {pc_side}" if pc is not None and pc_side else "")

    def on_hid_connected(up: bool) -> None:
        if not up:
            sw.target_lost(bt)
        log.info("the Bluetooth computer %s", "connected" if up else "is not connected")

    capture = Capture(sw, injector)
    hid = HidPeripheral(name, absolute, on_hid_connected, adapter=cfg.get("adapter") or None)

    sat = central = link = None
    stop, restart = asyncio.Event(), asyncio.Event()
    state_sent: list = [None]
    passphrase = normalize_passphrase(cfg.get("passphrase", ""))
    if passphrase:
        from .ble import BlePeripheral
        from .pccentral import PcCentral
        from .pclink import PcLink, PcTarget
        from .routed import RoutedSatellite

        log.info("deriving the key...")
        key = await asyncio.to_thread(derive_key, passphrase)

        def learnt(side: str) -> None:
            nonlocal pc_side
            if cfg.get("pc_side") or side == pc_side:
                return
            pc_side = side
            _save("pc-side", side)
            lay_out()

        def layout_from_pc(pc: str | None, beyond: str | None, plain_pointer: bool, pair_now: bool) -> None:
            """The PC's Screens tab says where things stand (PhoneLayout)."""
            nonlocal pc_side, placed
            want = beyond or "none"
            if (pc and pc != pc_side and not cfg.get("pc_side")) or want != placed:
                if pc and not cfg.get("pc_side"):
                    pc_side = pc
                    _save("pc-side", pc)
                placed = want
                _save("beyond", want)
                lay_out()
            if plain_pointer == absolute:
                # The other computer keeps the report map from pairing: a new pointer kind needs a restart (and
                # pairing again, which the Screens tab says).
                _save("plain-pointer", "yes" if plain_pointer else "no")
                log.info("pointer kind changed on the PC's Screens tab: restarting")
                restart.set()
                stop.set()
            if pair_now:
                hid.open_window()
            state_sent[0] = None          # answer with the state now

        ble: BlePeripheral | None = None
        sat = RoutedSatellite(sw, injector, crypto=LinkCrypto(key=key), send=lambda pkt: ble.send(pkt) if ble else None,
                              screen=size, name=name, device_id=device_id(), layout=layout, on_home=learnt,
                              on_layout=lambda *a: layout_from_pc(*a), status=log.info)
        ble = BlePeripheral(on_packet=sat.on_packet, on_link=sat.on_link, adapter=cfg.get("adapter") or None)

        central: PcCentral | None = None
        link = PcLink(LinkCrypto(key=key, is_central=True), lambda pkt: central.send(pkt) if central else None, name)
        pc = PcTarget(link, layout)
        link.on_state = lambda: None if link.authenticated else sw.target_lost(pc)
        link.on_drop = lambda: central.drop() if central else None
        central = PcCentral(on_packet=link.on_packet, on_link=link.on_link, adapter=cfg.get("adapter") or None)

    lay_out()
    await hid.start()
    if sat is not None:
        await ble.start()
        await central.start()
    injector.move_to(round(sw.x), round(sw.y))

    loop = asyncio.get_running_loop()
    for s in (signal.SIGINT, signal.SIGTERM):
        loop.add_signal_handler(s, stop.set)
    loop.add_signal_handler(signal.SIGUSR1, hid.open_window)     # systemctl reload glissando-hid
    reader = loop.create_task(capture.run())

    async def flusher() -> None:
        # Motion toward a PC goes at most every few milliseconds; send what is left when the mouse stops.
        while True:
            await asyncio.sleep(0.02)
            if pc is not None and sw.away and sw.targets.get(sw.away) is pc:
                pc.flush(force=True)
    loop.create_task(flusher())

    log.info("ready: this screen %dx%d", w, h)
    n = 0
    while not stop.is_set():
        try:
            await asyncio.wait_for(stop.wait(), 0.5)
        except asyncio.TimeoutError:
            pass
        await hid.tick()
        if sat is not None:
            sat.tick()
            state = (hid.connected, hid.window_open(), bool(hid.peer), sat.authenticated)
            if state != state_sent[0]:
                state_sent[0] = state
                sat.send_layout_state(*state[:3])
            link.tick(driving=bool(sw.away and sw.targets.get(sw.away) is pc))
        n += 1
        if n % 10 == 0 and not sw.away and sw.source != "pc":
            injector.resize(*size())
            sw.resize(size())
    if sw.away:
        sw.toggle()
    reader.cancel()
    injector.close()
    if restart.is_set():
        raise SystemExit(3)       # systemd starts it again (Restart=always)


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
