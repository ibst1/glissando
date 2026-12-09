# Glissando

One keyboard and mouse for two Windows PCs that cannot see each other on any
network. Slide the cursor off the edge of one screen and it appears on the
other, keystrokes follow, and clipboard text comes along. The link is
Bluetooth Low Energy, so it works across corporate networks, domains and
firewalls, and it needs no administrator rights on either machine.

Status: **working prototype** (v0.3). Mouse, keyboard (including held
modifiers like Shift+arrow and Ctrl+C/V) and clipboard work in both
directions between the author's two machines over Bluetooth LE. Link
quality between the specific adapters sets the latency floor.

## How it differs from Mouse without Borders, Synergy, Input Leap

Those all need an IP route between the PCs. Glissando needs the PCs to be
within Bluetooth range of each other, nothing else. The trade-off is latency:
measured round trip over BLE is about 13 ms median, 18 ms at the 95th
percentile, which feels like a wireless mouse. Classic Bluetooth (RFCOMM) was
tried first and rejected: Windows keeps that link in a 50 ms sniff cycle, which
makes the mouse rubbery.

## Setup

1. Turn Bluetooth on on both PCs. Pairing them in Windows is not needed: the
   link is a plain GATT connection, and the two PCs run unpaired. The setup
   dialog has a button that opens the Bluetooth page.
2. Run `Glissando.exe` on both PCs. The first run opens the setup dialog:
   generate a passphrase, type the same one on the other PC, and drag the
   blue screens to where the other PC physically stands. Until the PCs have
   linked once, the other PC is drawn as a single box; after that its real
   monitors appear and you can fine-tune.
3. The tray icon turns green when the two PCs have found each other and
   authenticated. Push the cursor against the shared edge to cross over, and
   against the same edge on the other PC to come back. **Ctrl+Alt+Esc** on
   the PC whose keyboard you are typing on always returns control locally.
   **Win+Alt+K** (or the tray menu) locks the cursor to the PC you are on,
   for games, presentations or anything that lives against the shared edge;
   press it again to unlock. **Ctrl+Alt+J** jumps to the middle of the other
   PC's first screen without dragging to an edge, and back again. All three
   want the *left* Ctrl, so a remapper that turns CapsLock into right Ctrl
   (Sostenuto does) cannot trip them. The tray
   menu shows the measured round trip to the other PC, and *Copy
   diagnostics* puts everything useful for a bug report on the clipboard.

Locking the Windows session releases control on both sides; the tray
status says when the other PC is locked, since it can only be unlocked with
its own keyboard. *Save power when idle* (off by default) slows the
keepalive after five minutes without input so the Bluetooth link can rest;
the first movement after such a pause takes a little longer to arrive.

There is no host and client to choose: both PCs run the same thing, and
whichever PC's own mouse crosses the edge takes control of the other. Untick
"may control the other PC" on a machine that should only ever be controlled.
To take a machine back while it is being controlled, just move its own
mouse or press a key on it.

The mouse and the keyboard need not belong to the same PC. With a mouse
paired to one PC and the keyboard you type on attached to the other, turn on
*This PC's keyboard follows the mouse used last* on the keyboard's PC. Once
the other PC's mouse has visited and gone home, keys typed there go to the
other PC; they type locally while that cursor is over on the keyboard's PC,
and from the moment the keyboard's PC's own mouse moves, until the other
mouse visits again. A key no longer takes the machine back while the other
cursor is here (the PC's own mouse still does). **Win+Alt+K** keeps the
keyboard local until pressed again.

The placement only needs to be set on one PC; the other adopts it (mirrored)
when they connect. Whichever PC's placement was edited most recently wins.

Which PC advertises over Bluetooth is decided automatically: both advertise
if they can, and the one with the lower Bluetooth address connects. If a PC's
adapter cannot advertise, it connects. The settings dialog can pin the role
should that ever misbehave.

Settings live in `%APPDATA%\Glissando\settings.json`; the log in
`%LOCALAPPDATA%\Glissando\glissando.log`. Command-line overrides for a
single run:

```
Glissando.exe --setup                 open the settings dialog first
Glissando.exe --ble connect --console pin the Bluetooth role, show the log
```

## What works and what does not

* Mouse movement, buttons and wheel; keyboard including Win and Alt combinations.
  Keys are sent as scan codes, so both PCs should use the same keyboard layout.
  The wheel is read from Raw Input, so a mouse scrolls the other PC; a **precision
  touchpad's two-finger scroll does not cross**, because Windows delivers it as
  digitizer input that neither the low-level mouse hook nor mouse Raw Input sees.
  Scroll the other PC with a mouse wheel or the keyboard (PageUp/PageDown, arrows).
* The clipboard is copied across each time the cursor crosses over: text, or
  else a picture (a Win+Shift+S screenshot). Over the network path a picture
  of any size goes in a moment; over Bluetooth alone it is sent as PNG up to
  300 kB, as JPEG above that, and not at all if still bigger, since it would
  take longer than anyone waits.
* A **Bluetooth mouse or keyboard on the controlling PC shares this one Bluetooth
  radio with Glissando.** While you move such a mouse it floods the radio with its
  own reports and the link to the other PC stutters, felt as lag in the direction
  you are driving and only while the mouse moves. Drive from a wired mouse, a
  2.4 GHz-dongle mouse, or the trackpad; a Bluetooth mouse is fine on the PC being
  controlled. Glissando cannot schedule around a second device on the same radio.
* Multi-monitor: both PCs' monitors live in one shared coordinate space. The
  other PC's screens can stand beside, above, below, or in an empty corner of
  this PC's desktop; every monitor edge that borders one of its screens, with
  none of your own in between, is a crossing. The settings dialog draws all
  monitors numbered as in Windows Display settings on each PC, snaps the
  other PC flush against your edges, and marks every crossing in green. The
  monitor layouts travel in the handshake, so the placement only has to be
  drawn on one PC. Once a minute each PC re-checks its own monitors and
  re-sends its layout, so a display change that Windows reported late (a
  dock waking up) or a lost handshake packet cannot leave the other PC with
  a stale arrangement for long.
* Which screen is which: **Identify** on the Screens tab shows each screen's
  number in big on the screens themselves, on both PCs, as Identify in
  Windows Display settings does. The left mouse button drags a whole PC (all
  blue screens, or all dark ones); the **right button drags one screen**. One
  of the other PC's screens then moves on its own (say its two screens stand
  on either side of yours);
  *Join its screens* puts them back as its Windows has them. Only the
  crossings change: where its Windows puts two of its screens side by side,
  the cursor moves across that seam there, so that edge cannot also lead
  here. Right-dragging one of **this PC's own** screens rearranges them in Windows,
  as in Display settings (no administrator rights needed); the other PC
  stays beside the screen it stood beside.
* Not possible without administrator rights on the controlled PC: typing into
  UAC prompts, elevated windows, or the lock screen. Unlock it with its own
  keyboard.
* Optional: hide this PC's cursor while it controls the other PC. Windows
  offers no per-app way to hide the cursor over other programs' windows
  without administrator rights, so this swaps the whole system cursor set
  for blank cursors and reloads your cursor scheme when control returns
  (also on exit or crash). Off by default; turn it on in the settings dialog.
* Not yet: files on the clipboard; absolute-position devices (tablets, RDP) as the
  controlling mouse; forwarding a precision touchpad's two-finger scroll (would
  need raw touchpad-HID parsing and two-finger gesture detection on the
  controlling side).

## A phone as one more screen (Android, experimental)

An Android phone (8.0 or later) can sit at an edge of one PC's screens like a small third screen. The phone runs
Glissando's own app (`android/`; every push builds it, and the APK is attached to a pre-release named
`android-0.1.<n>`). On the phone: install the APK, type the same passphrase, grant Bluetooth, and switch the app
on under Accessibility (a sideloaded app first needs *Allow restricted settings* in its App info, behind the
three-dot menu). On the PC: Settings, Screens tab, *Add phone*; drag the phone (purple) to the screen edge it lies at, beside this PC's screens or the other PC's (both PCs then need this version), and Save. It stays added (Glissando looks for it at every start) until you click *Remove phone* there; there is no phone menu in the tray.

Push the cursor over that edge and a pointer appears on the phone. A click is a tap, holding is a long press,
press-drag-release is a swipe (replayed on release), the wheel scrolls, right-click and Esc are Back, middle-click
and the Windows key are Home. Keys type into the phone's focused field as the PC's keyboard layout makes them
(å, ä, ö, AltGr), with Backspace, arrows, Enter and Ctrl+A/C/X/V; on Android 13+ through the accessibility
service's own input connection, before that by editing the field's text. Push the pointer back over the
phone's edge facing the PC, or press Ctrl+Alt+Esc, to come back.

The phone talks to that PC only, over its own BLE service, sealed with the passphrase like the PC-to-PC link.
Either PC's mouse reaches it: driving the other PC, push on over the phone's edge there, and the other PC relays mouse and keys to the phone until its pointer comes back.

### The phone's screen on the PC

Tray menu, *Show the screen of* the phone (or *Visa skärmen på datorn* in the phone app): Android asks on the phone
whether to share the whole screen or one app (Android 14+), and after *Start* the phone's screen appears in a window
on the PC. Click to tap, hold for a long press, drag to swipe; right-click or Esc is Back, middle-click is Home, the
wheel scrolls under the pointer, and typing goes into the phone's focused field. Android asks every time; no app
can skip that. Apps that forbid screenshots (BankID, banks, some video apps) show black.

The picture is the phone's hardware H.264 encoder at the window's size, decoded by Windows' own decoder (Media
Foundation), so it runs at up to 60 frames a second. It does not fit through Bluetooth, so it needs a network
between the two: by default the PC starts a Wi-Fi Direct network of its own (Windows' legacy group owner, no
administrator needed) and the phone joins it beside its usual Wi-Fi; Android asks once. That works where the PC and
the phone share no network, and no office network sees it. A home network (Private) or a cable works too. Work and
public networks are never used. Bluetooth only carries the request and where to connect; the picture and the input
go over TCP (the phone listens, so the PC's firewall is not involved), sealed with the passphrase.

## Mirroring a window

Sometimes you do not want to move over to the other PC, only to see and use one
window that lives there -- a build running, a chat, a document. Click the window
you want, then pick **Mirror the active window** from the tray: it opens on this
PC as an ordinary window. Click, type and scroll in it and the input goes
back to the source window; the source PC brings that window to the front and
replays the input there, so nothing needs a keyboard at that end. The mirror
behaves like the window itself: it shows the picture at 1:1, resizing it
resizes the source window (when you let go of the border), and closing it
stops the mirror.

Several windows can be mirrored at once: click another window and pick the
tray item again. Each gets its own window on the other PC, titled after its
source, and the link's capacity is shared out between them. The tray menu
lists a **Stop mirroring "..."** item for each mirrored window, and **Stop all
mirrors** when there are several. A mirror also stops by itself when its
source window closes.

While it is mirrored, the window is invisible on the PC it lives on, as if it
had moved over (an option, on by default). It keeps its taskbar button and
Alt+Tab entry, and it shows again when the mirror stops or when someone types
into it on that PC (a modifier alone, such as the Ctrl and Alt of Ctrl+Alt+J,
does not count). It never catches a click unseen: except while the mirror is
driving it (and a second and a half after), the hidden window lets clicks
through to whatever lies behind it, so clicking what you see on that PC just
works and leaves the mirror alone. Hovering over the mirror moves the
source PC's cursor over the hidden window so that hover effects show; while
the window is hidden that cursor is hidden too, and it comes back as soon as
that PC's own mouse moves or the other PC's mouse crosses over to it. When the
other PC's mouse crosses over to drive the source PC and the hidden window
held the focus, the window behind it gets the focus instead, so typing does
not vanish into it either. The trick is a layered window at 1/255
opacity: the only way of hiding a window that still lets it take clicks and
keys and become the foreground window, which the input replay needs (moving
it off screen or DWM-cloaking it would break that). If Glissando is ever
killed with a window hidden, the next start makes it visible again.

The picture is sent as small JPEG tiles, only the ones that changed, so a still
window costs almost nothing and typing shows at once. Each frame is capped in
bytes -- tight when this PC is the BLE peripheral, whose direction is the slower
one -- so a big repaint (a scroll, a browser redraw) is spread over a few frames
rather than dumped in one burst that would stall the link and the input with it;
the window then takes about a second to finish redrawing a large change instead
of freezing. Menus, drop-downs and dialogs show too, because while the source
window is in front its picture is taken from the screen rather than from the
window alone. The tiles ride the same AES-GCM channel as all other frames.
Where the two PCs share an IP network (the home Wi-Fi), the pixels do not go
over Bluetooth at all: both sides open a UDP port, exchange addresses in the
BLE handshake, and send to each other at once. Windows Firewall admits UDP that
answers a flow the PC opened itself, so with both sending first each side sees
only replies -- no rule, no administrator -- and the picture runs at 25-30
frames a second (measured 2.5 MB/s). Where the networks do not route to each
other (work), the pixels stay on Bluetooth and the mirror is slower but works.
The window is captured with Windows.Graphics.Capture (the GPU hands over the
window's own surface, ~15 ms for a 4K window, hidden or not); PrintWindow is
the fallback.

Before the machine sleeps Glissando lets go of Bluetooth (advertising, GATT
server, link) and starts over after wake: a live LE server carried through
suspend once left the Intel stack with a dead GATT server that only a restart
of Windows cured. Should that happen anyway, the tray icon turns red and a
balloon says what to do.

### Mirroring from another program (GLISSANDO_CMD)

Other programs on the same PC can start and stop mirrors: send (or post) the
registered window message `GLISSANDO_CMD` to Glissando's hidden window, the one
titled exactly `Glissando` in `Glissando.exe`. DalSegno's `/mirror` rules use
it to put a window on the other PC as soon as it opens.

| wParam | lParam | Result |
| --- | --- | --- |
| 1 | window | mirror it to the other PC: 1 started or already mirrored, 0 not (not linked, window gone, too small, Glissando's own) |
| 2 | window | stop mirroring it: 1 |
| 3 | window or 0 | status: +1 the other PC is linked, +2 the window is mirrored from here, +4 it is a mirror shown here from the other PC, +8 that mirror is being dragged over right now |
| 4 | 0 | the build number (0 or no answer: a Glissando without this interface) |

A mirror shown on the receiving PC is an ordinary window of `Glissando.exe`
titled `<source title> - Glissando mirror`, so a window manager there can
place it like any other; resizing it resizes the source window, which gets
its own size back when the mirror stops. Match it by title, not by window
class: the WinForms class name changes between builds.

### DalSegno

[DalSegno](https://github.com/ibst1/dalsegno), the window manager, works with
Glissando when both run on a PC. DalSegno owns the window menu and the window
rules; Glissando owns the link between the PCs.

- DalSegno's window menu (CapsLock + right-click) has **Show on the other PC**
  for a window here and **Close this mirror** on a mirror from the other PC.
- A mirror carries its DalSegno identity. When a window is mirrored,
  Glissando asks the DalSegno on the source PC which rule or program the window
  falls under (`DALSEGNO_CMD` 12, answered with a global atom) and sends it
  along; on the other PC the mirror's window gets it as the property
  `DalSegno.Identity`, and DalSegno there keeps a position for the mirror
  under it, with no title rule needed.
- DalSegno's rules are shared between the PCs. DalSegno hands Glissando its
  rules with `WM_COPYDATA` (dwData `0x44530001`) when they change, and when
  Glissando asks (`DALSEGNO_CMD` 13, sent each time the PCs link); Glissando
  sends them over unread, and the other PC's Glissando hands them to its
  DalSegno (`WM_COPYDATA`, dwData `0x44530002`), which decides what to take.
  Glissando never reads or writes DalSegno's files.

## Security

Every frame is AES-256-GCM encrypted with a key derived from the passphrase
(PBKDF2, 200 000 rounds). Frame counters start from the clock and must
increase, so replayed frames are dropped, and each side proves it holds the
key with a nonce handshake before any input is accepted.

The Bluetooth link itself is unpaired and unencrypted, so the passphrase is
the only protection: anyone in radio range can record the traffic and try
passphrases against it offline. **Generate** gives 24 random characters
(120 bits), far beyond such a search; case and dashes do not matter when you
type it on the other PC. A passphrase of your own must be at least 20
characters. Passphrases from builds before 0.3.110 (four instrument words
and a number) are weak: they still work, but the tray and the setup dialog
ask you to replace them.

The passphrase is stored in `settings.json` encrypted with Windows DPAPI, so
only your Windows account on that PC can read it. A settings file copied to
another PC or user loses the passphrase, and the setup dialog asks for it.

`--keylog` writes every key to the plain-text log, passwords included. It is
for tracing lost keys only; delete the log afterwards.

## How it works

```
 controlling PC                                     controlled PC
 ──────────────                                     ─────────────
 WH_MOUSE_LL / WH_KEYBOARD_LL ─ swallow while remote
 Raw Input (WM_INPUT) ───────── relative mouse deltas
        │  frames, AES-GCM                                  SendInput ◀─┐
        ▼                                                               │
 BLE GATT: one Write-Without-Response characteristic (central → peripheral)
           one Notify characteristic (peripheral → central)       ──────┘
```

Both PCs run both halves. Mouse moves are coalesced in the send queue so a
stalled link never builds a backlog; a 1 Hz ping keeps Windows from
lengthening the BLE connection interval; the peer is dropped after 4 s of
silence and all keys are released. Injected input is never captured again,
so the two PCs cannot feed each other in a loop.

## Build

Needs the .NET 8 SDK. `build.ps1` publishes a self-contained single-file exe
next to `build.ps1` (the Glissando folder in Unisono's "C-program" pair, on
LU `Program\Glissando`, on RS `C-program\Glissando`) and to `dist\`:

```powershell
.\build.ps1
```

**Run the copy next to `build.ps1`, never the one in `dist\`.** Unisono
carries it to the other PC, and replaces a running exe there for its next
start. (Until 2026-11-11 the build went to `%USERPROFILE%\Program\Glissando`,
which on RS is outside the synced folder, so LU stayed on 0.3.125 while RS ran
0.3.128.) A running exe locks its file, so a Glissando started from the synced
`dist\` copy can keep the sync from replacing it -- that PC silently stays on an
old build (RS sat on 0.3.45 for a day that way). At
every start Glissando re-points its own autostart entry to the exe actually
running, so ticking "Start with Windows" once from the right copy is enough.
Both PCs must run the same build; the handshake says so when they do not.
Every build has its own id, `0.3.<commit count>+<hash>` with `.dirty`
appended when the tree had uncommitted changes, plus the build time. It is
shown in the tray menu, the dialog title, the exe's file properties, and,
via the handshake, next to the other PC's name in the tray status, so a
mismatch is visible at once.

The first start of a freshly built exe takes 10 to 30 seconds while Windows
Defender scans the new 65 MB file; every start after that takes about a
second. Nothing is extracted to disk any more.

The crossing, snapping, protocol and crypto logic has unit tests:

```powershell
dotnet test tests\Glissando.Tests
```

To preview the placement dialog with a monitor layout you do not have, set
`GLISSANDO_FAKE_MONITORS` to `x,y,w,h;x,y,w,h;...` before starting with
`--setup`.

`tools\bttest` is the throwaway latency probe used to choose the transport
(RFCOMM vs BLE, various connection parameters); its logs are kept there.

## Name

A glissando slides from one note to the next without a break. Sibling tools
in the same family: DalSegno, Sostenuto, Attacca, Segue.
