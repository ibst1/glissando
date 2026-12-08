"""The size of this machine's desktop, without asking the desktop: the kernel's DRM connectors say which
outputs are connected and their preferred mode. Several outputs are assumed side by side, as Raspberry Pi OS
arranges them by default; set width/height in the config file when they are not."""
from __future__ import annotations

import glob
import os


def _first_mode(connector: str) -> tuple[int, int] | None:
    try:
        with open(os.path.join(connector, "status")) as f:
            if f.read().strip() != "connected":
                return None
        with open(os.path.join(connector, "modes")) as f:
            line = f.readline().strip()
    except OSError:
        return None
    try:
        w, h = line.split("x")[:2]
        return int(w), int("".join(ch for ch in h if ch.isdigit()))
    except ValueError:
        return None


def detect(root: str = "/sys/class/drm") -> tuple[int, int] | None:
    modes = [m for c in sorted(glob.glob(os.path.join(root, "card*-*"))) if (m := _first_mode(c))]
    if not modes:
        return None
    return sum(w for w, _ in modes), max(h for _, h in modes)
