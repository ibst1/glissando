# glissando-pi: a Linux machine as one more screen

Makes a Raspberry Pi (any model with Bluetooth LE: 3, 4, 5, 400, 500, Zero W, Zero 2 W) or any other Linux
machine with BlueZ into one more screen of a Glissando PC, the same way the Android app does: slide the PC's
cursor off the edge you placed it at and it carries on across the Pi's screen; clicks, the wheel and the
keyboard follow, and pushing back out through the same edge returns to the PC. The Pi's own touchscreen,
mouse and keyboard keep working alongside.

It is plain Python 3 (no .NET), so it runs on 32- and 64-bit Raspberry Pi OS, Bookworm or Bullseye,
under Wayland, X11 or with no desktop at all: input is made through the kernel (uinput), not the desktop.

## Install

On the Pi, in a copy of this folder:

    sudo ./install.sh

It installs the Python packages, asks for the passphrase (the same one as on the PCs), and starts the
`glissando-pi` service, which comes back by itself after a reboot. Log: `journalctl -u glissando-pi -f`.

On the PC, turn the phone screen on (Add phone on the Screens tab, or the tray's Phone menu in older builds) and drag it to where the Pi stands. The PC
looks for the phone's Bluetooth service, which the Pi offers, so it links to the Pi the same way.
For now a PC drives one such screen at a time: a phone or the Pi.

## Settings

`/etc/glissando-pi.conf`, then `sudo systemctl restart glissando-pi`:

| key | meaning | default |
|---|---|---|
| passphrase | the PCs' passphrase | (required) |
| name | shown on the PC | host name |
| layout | the PC's keyboard layout: se fi no dk de us gb | this machine's (`/etc/default/keyboard`) |
| width, height | the desktop size in pixels | read from the connected displays |
| speed | pointer speed relative to the PC's | 1.0 |
| adapter | Bluetooth adapter | the first that can advertise |

Keys travel as physical keys, so the Pi types what its own keyboard layout puts on them: give the Pi the
same layout as the PC (`sudo raspi-config`, Localisation Options, Keyboard).

**Touchscreens.** The size is read from the display's native mode. A screen the desktop rotates (the Touch
Display 2 is portrait, 720x1280, until it is turned) reports the unrotated size, so set `width` and
`height` to the size the desktop shows. With a touchscreen and an HDMI screen together, the size is the two
side by side; set it by hand if they are arranged otherwise.

## Tests

    python3 -m pytest tests
