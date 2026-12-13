"""glissando-pi: this Linux machine (a Raspberry Pi or any other) as one more screen of a Glissando PC.

    python3 -m glissando_pi [--config /etc/glissando-pi.conf] [-v]

The config file holds key = value lines; only passphrase is required:
    passphrase = ABCD-EFGH-...   the same passphrase as on the PCs
    name       = Raspberry Pi    shown on the PC (default: the host name)
    layout     = se              the PC's keyboard layout: se, fi, no, dk, de, us, gb (default: this machine's)
    width      = 1920            the desktop size (default: read from the connected displays)
    height     = 1080
    speed      = 1.0             pointer speed relative to the PC's
    adapter    = hci0            the Bluetooth adapter (default: the first that can advertise)
"""
from __future__ import annotations

import argparse
import asyncio
import hashlib
import logging
import signal
import socket
import sys

from . import keymap, screen
from .crypto import LinkCrypto, normalize_passphrase
from .satellite import Satellite

log = logging.getLogger("glissando")


def read_config(path: str) -> dict[str, str]:
    cfg: dict[str, str] = {}
    try:
        with open(path, encoding="utf-8") as f:
            for line in f:
                line = line.strip()
                if not line or line.startswith("#") or "=" not in line:
                    continue
                k, v = line.split("=", 1)
                v = v.split(" #", 1)[0].split("\t#", 1)[0]     # a comment after the value
                cfg[k.strip().lower()] = v.strip().strip('"')
    except FileNotFoundError:
        pass
    return cfg


def device_id() -> bytes:
    """Eight bytes that stay the same for this machine, so a PC knows it again after a restart: from the
    systemd machine id, which every Raspberry Pi OS install has, else from the host name."""
    for path in ("/etc/machine-id", "/var/lib/dbus/machine-id"):
        try:
            with open(path, encoding="ascii") as f:
                return hashlib.sha256(b"glissando-pi " + f.read().strip().encode()).digest()[:8]
        except OSError:
            pass
    return hashlib.sha256(b"glissando-pi " + socket.gethostname().encode()).digest()[:8]


async def run(cfg: dict[str, str]) -> None:
    from .ble import BlePeripheral          # imported here so --help works without the packages
    from .injector import UinputInjector

    passphrase = normalize_passphrase(cfg.get("passphrase", ""))
    if not passphrase:
        sys.exit("No passphrase: put 'passphrase = ...' (the one shown in Glissando on the PC) in the config file.")
    layout = cfg.get("layout") or keymap.guess_layout()
    fixed = (int(cfg["width"]), int(cfg["height"])) if cfg.get("width") and cfg.get("height") else None

    def size() -> tuple[int, int]:
        return fixed or screen.detect() or (1920, 1080)

    log.info("deriving the key...")
    crypto = await asyncio.to_thread(LinkCrypto, passphrase)
    w, h = size()
    injector = UinputInjector(w, h)

    ble: BlePeripheral | None = None
    sat = Satellite(crypto, injector, lambda pkt: ble.send(pkt) if ble else None,
                    screen=size, name=cfg.get("name") or socket.gethostname(), device_id=device_id(), layout=layout,
                    speed=float(cfg.get("speed", "1.0")))
    loop = asyncio.get_running_loop()
    # BlueZ calls in on the event loop already; keep every satellite call there.
    ble = BlePeripheral(on_packet=sat.on_packet, on_link=sat.on_link, adapter=cfg.get("adapter") or None)
    await ble.start()
    log.info("ready: %dx%d, PC keyboard layout %s; waiting for the PC", w, h, layout)

    stop = asyncio.Event()
    for s in (signal.SIGINT, signal.SIGTERM):
        loop.add_signal_handler(s, stop.set)
    n = 0
    while not stop.is_set():
        try:
            await asyncio.wait_for(stop.wait(), 0.5)
        except asyncio.TimeoutError:
            pass
        sat.tick()
        n += 1
        if n % 10 == 0 and not sat.active:
            injector.resize(*size())
    sat.leave()
    injector.close()


def main() -> None:
    ap = argparse.ArgumentParser(prog="glissando-pi", description=__doc__.split("\n\n")[0])
    ap.add_argument("--config", default="/etc/glissando-pi.conf")
    ap.add_argument("-v", "--verbose", action="store_true")
    a = ap.parse_args()
    logging.basicConfig(level=logging.DEBUG if a.verbose else logging.INFO,
                        format="%(asctime)s %(levelname)s %(message)s")
    asyncio.run(run(read_config(a.config)))


if __name__ == "__main__":
    main()
