# glissando-pi: a Linux machine as one more screen, or driving another computer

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

On the PC, open Settings, Screens tab, and press *Add phone, Pi or PC*: a purple box appears beside this PC's
screens. The next phone or Pi of yours that the PC finds and that is no other PC's becomes that box; drag it to
the edge where the Pi stands. Add one box for each phone and Pi; several can share an edge. Right-click a box to
remove it.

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

## Sharing the mouse and keyboard with a Chromebook and a Windows PC

`glissando-hid` lets this machine's own mouse and keyboard drive the computers beside it, and lets a Windows
PC's mouse carry on through it. For example a Windows PC, the Pi and a Chromebook side by side:

- **The Chromebook** (or a Mac, a tablet) is reached as an ordinary Bluetooth keyboard and mouse. Nothing is
  installed on it, so it works on an ARM Chromebook too, and it starts with it: ChromeOS reconnects a paired
  keyboard and mouse by itself after every start and wake.
- **The Windows PC** drives the Pi as one more screen, as above, and its pointer carries on through the Pi to the
  Chromebook and back. And the Pi's own mouse drives the PC, once *Other Glissando PCs may add this PC as a
  screen* is ticked on the PC (Settings, More PCs). Nothing else changes on the PC.

Without a passphrase only the Pi and the Bluetooth computer take part.

    sudo ./install.sh hid

It asks for the passphrase (or takes it from `/etc/glissando-pi.conf`) and replaces the plain screen service,
which it includes. Then:

1. On the Chromebook, open the Bluetooth settings and pair with the Pi (it shows under its host name) like any
   keyboard.
2. On the PC, place the Pi on the Screens tab as before (*Add phone, Pi or PC*), and tick *Other Glissando PCs may
   add this PC as a screen*.
3. In `/etc/glissando-hid.conf`, set `other_width` and `other_height` to the Chromebook's screen size as it shows
   it (Settings, Device, Displays, *Display size*), then `sudo systemctl restart glissando-hid`.

**Where things stand.** The Pi learns which side the PC is on from where the PC's Screens tab places the Pi, the
first time the PC's pointer comes over, so moving the Pi's box there moves it here too. The Chromebook goes on
the opposite side of the Pi, unless `side` says otherwise; `pc_side` fixes the PC's side by hand.

Slide the pointer through an edge and it carries on on the computer there at the matching point; the keyboard
follows. Back through the same edge returns. Scroll Lock jumps between the Pi and the next computer
(`switch_key`), also when something went wrong. The edge is not crossed while a mouse button is held. Keys
travel as physical keys: give all the computers the same keyboard layout.

The service takes over the Pi's mice and moves its pointer itself, so it always knows where the pointer is
(`speed` and `accel` set how it feels). Touchscreens are left alone.

Only one computer can pair as the Bluetooth computer, and only while pairing is open: until the first one has
paired, and for three minutes after `sudo systemctl reload glissando-hid`. Outside that window the Pi is not
discoverable and refuses pairing, so nobody nearby can pair with it and read what is typed.

**Pointer kind.** By default the Chromebook gets an absolute pointer (like a virtual machine's tablet), which
makes it come and go exactly at the edge. If the pointer does not move there, set `pointer = relative`, remove
the Pi in the Chromebook's Bluetooth settings and pair again. With a relative pointer, turn off mouse
acceleration on the Chromebook, so the Pi's estimate of where its pointer is stays right.

## Tests

    python3 -m pytest tests
