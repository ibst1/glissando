"""This machine driving a Glissando PC (PcLink/PcTarget, the PC side of the satellite protocol), checked against
the satellite side of the same protocol (Satellite, as SatelliteServer.cs on the PC speaks it), and a PC's
pointer carried on through this machine to a Bluetooth computer (RoutedSatellite)."""
import os
import struct
import sys

sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))

from glissando_pi import hidreport as hr, protocol as p  # noqa: E402
from glissando_pi.crypto import LinkCrypto  # noqa: E402
from glissando_pi.kvm import LEFT, RIGHT, HidTarget, Switch  # noqa: E402
from glissando_pi.pclink import PcLink, PcTarget  # noqa: E402
from glissando_pi.routed import RoutedSatellite  # noqa: E402
from glissando_pi.satellite import Satellite  # noqa: E402

KEY = bytes(range(32))
BTN_LEFT, KEY_A, KEY_LEFTBRACE, KEY_LEFTSHIFT = 0x110, 30, 26, 42


class Inj:
    def __init__(self):
        self.events = []

    def move_to(self, x, y): self.events.append(("move", x, y))
    def button(self, code, down): self.events.append(("button", code, down))
    def wheel(self, n, horizontal): self.events.append(("wheel", n, horizontal))
    def key(self, code, down): self.events.append(("key", code, down))


class Pair:
    """This machine's PcLink wired to a satellite standing in for the PC's SatelliteServer."""

    def __init__(self):
        self.t = 0.0
        self.pc_inj = Inj()
        self.to_pc, self.to_me = [], []
        self.link = PcLink(LinkCrypto(key=KEY, is_central=True), self.to_pc.append, "pi", clock=lambda: self.t)
        self.pc = Satellite(LinkCrypto(key=KEY), self.pc_inj, self.to_me.append, lambda: (1920, 1080), "PC",
                            device_id=b"PCPCPCPC", clock=lambda: self.t, status=lambda s: None)
        self.link.on_link(True)
        self.pc.on_link(True)          # the satellite says hello as soon as it is subscribed
        self.pump()

    def pump(self):
        for _ in range(10):
            a, self.to_pc[:] = list(self.to_pc), []
            b, self.to_me[:] = list(self.to_me), []
            for pkt in a:
                self.pc.on_packet(pkt)
            for pkt in b:
                self.link.on_packet(pkt)
            if not a and not b:
                return


def test_logs_in_with_the_link_key():
    pr = Pair()
    assert pr.link.authenticated and pr.pc.authenticated
    assert pr.link.crypto.session is not None and pr.pc.crypto.session is not None
    assert pr.link.peer_name == "PC"


def test_wrong_passphrase_never_logs_in():
    t = 0.0
    to_pc, to_me = [], []
    link = PcLink(LinkCrypto(key=bytes(32), is_central=True), to_pc.append, "pi", clock=lambda: t)
    pc = Satellite(LinkCrypto(key=KEY), Inj(), to_me.append, lambda: (100, 100), "PC", clock=lambda: t,
                   status=lambda s: None)
    link.on_link(True)
    pc.on_link(True)
    for pkt in to_me:
        link.on_packet(pkt)
    for pkt in to_pc:
        pc.on_packet(pkt)
    assert not link.authenticated and not pc.authenticated


def test_drives_the_pc_and_comes_back():
    pr = Pair()
    target = PcTarget(pr.link, layout="se")
    backs = []
    target.on_back = backs.append
    target.enter(0.5, LEFT, centre=False)          # the PC stands to the left: travel left
    pr.pump()
    assert pr.pc.active and pr.pc.home == p.RIGHT  # it came in at its right edge
    target.motion(-100, 0, accelerated=False)
    target.flush(force=True)
    target.button(BTN_LEFT, True)
    target.button(BTN_LEFT, False)
    target.key(KEY_LEFTBRACE, True)                # the key right of P: å on a Swedish PC (VK_OEM_6)
    target.key(KEY_LEFTBRACE, False)
    pr.pump()
    kinds = [e[0] for e in pr.pc_inj.events]
    assert "button" in kinds and ("key", KEY_LEFTBRACE, True) in pr.pc_inj.events
    # Back out through the PC's right edge: it says so, and this machine gets the pointer back.
    pr.pc.move(5000, 0)
    pr.pump()
    assert backs and 0.0 <= backs[0] <= 1.0


def test_wheel_goes_as_notches_of_120():
    pr = Pair()
    target = PcTarget(pr.link)
    target.enter(0.5, LEFT, centre=False)
    target.wheel(2, False)
    pr.pump()
    assert ("wheel", 2, False) in pr.pc_inj.events


def test_silence_drops_the_link():
    pr = Pair()
    dropped = []
    pr.link.on_drop = lambda: dropped.append(True)
    pr.t += 9
    pr.link.tick(driving=False)
    assert dropped


def test_switch_drives_a_pc_and_keys_release_on_return():
    pr = Pair()
    local = Inj()
    sw = Switch(local, lambda on: None, size=(1000, 500), gain=0.0, status=lambda s: None)
    pc = PcTarget(pr.link)
    sw.place(LEFT, pc)
    sw.motion(-600, 0)
    pr.pump()
    assert sw.away == LEFT and pr.pc.active
    sw.key(KEY_LEFTSHIFT, True)
    sw.key(KEY_A, True)
    pr.pump()
    assert ("key", KEY_A, True) in pr.pc_inj.events
    pr.pc.move(5000, 0)            # the PC hands the pointer back at its edge
    pr.pump()
    assert sw.away is None
    assert ("key", KEY_A, False) in pr.pc_inj.events or not pr.pc.keys


class ChainRig:
    """A PC drives this machine; a Chromebook (HID) stands to the right of it."""

    def __init__(self):
        self.t = 0.0
        self.local = Inj()
        self.sent = []
        self.sw = Switch(self.local, lambda on: None, size=(1000, 500), gain=0.0, status=lambda s: None)
        self.bt = HidTarget(lambda rid, r: self.sent.append((rid, r)), other=(2000, 1000), gain=0.0)
        self.sw.place(RIGHT, self.bt)
        self.homes = []
        self.out = []
        self.pc_link = LinkCrypto(key=KEY, is_central=True)
        self.sat = RoutedSatellite(self.sw, self.local, crypto=LinkCrypto(key=KEY), send=self.out.append,
                                   screen=lambda: (1000, 500), name="pi", clock=lambda: self.t,
                                   on_home=self.homes.append, status=lambda s: None)
        self.sat.authenticated = True     # the handshake is covered above; frames under the passphrase's key

    def frame(self, t, payload=b""):
        self.sat.on_packet(self.pc_link.base.seal(p.Frame(t, payload).encode()))

    def returns(self):
        out = []
        for pkt in self.out:
            plain = self.pc_link.open(pkt)
            if plain and plain[0] == p.PHONE_RETURN:
                out.append(plain)
        return out


def test_pc_pointer_carries_on_to_the_chromebook_and_back():
    r = ChainRig()
    r.frame(p.PHONE_ENTER, p.u16(0.5 * 65535) + bytes([p.RIGHT]))     # the PC is to the left; travelling right
    assert r.homes == [LEFT] and r.sat.active
    r.frame(p.MOUSE_MOVE, struct.pack("<hh", 1200, 0))                # through the right edge
    assert r.sw.away == RIGHT
    ptr = [x for rid, x in r.sent if rid == hr.POINTER_ID]
    assert ptr and struct.unpack("<BHHbb", ptr[-1])[1] == 0
    r.frame(p.PHONE_KEY, struct.pack("<H", 0x41) + b"\x00")           # A from the PC
    assert (hr.KEYBOARD_ID, bytes([0, 0, 0x04, 0, 0, 0, 0, 0])) in r.sent
    r.frame(p.PHONE_KEY, struct.pack("<H", 0x41) + b"\x01")
    r.frame(p.MOUSE_MOVE, struct.pack("<hh", -300, 0))                # back to this machine
    assert r.sw.away is None and r.sw.x == 998
    r.frame(p.MOUSE_MOVE, struct.pack("<hh", -2000, 0))               # and on to the PC
    assert r.returns() and r.sw.source == "local"


def test_pc_pointer_never_goes_to_a_pc():
    r = ChainRig()
    other = PcTarget(PcLink(LinkCrypto(key=KEY, is_central=True), lambda b: None, "pi"))
    other.link.authenticated = True
    r.sw.place(RIGHT, other)
    r.frame(p.PHONE_ENTER, p.u16(0.5 * 65535) + bytes([p.RIGHT]))
    r.frame(p.MOUSE_MOVE, struct.pack("<hh", 1200, 0))
    assert r.sw.away is None


def test_pc_going_quiet_brings_the_chromebook_pointer_back():
    r = ChainRig()
    r.frame(p.PHONE_ENTER, p.u16(0.5 * 65535) + bytes([p.RIGHT]))
    r.frame(p.MOUSE_MOVE, struct.pack("<hh", 1200, 0))
    assert r.sw.away == RIGHT
    r.t += 3
    r.sat.tick()
    assert r.sw.away is None and r.sw.source == "local"


def test_layout_from_the_screens_tab_and_state_back():
    r = ChainRig()
    got = []
    r.sat.on_layout = lambda *a: got.append(a)
    r.frame(p.PHONE_LAYOUT, bytes([p.LEFT, p.RIGHT, 0b11]))
    assert got == [(LEFT, RIGHT, True, True)]
    r.frame(p.PHONE_LAYOUT, bytes([255, 255, 0]))
    assert got[-1] == (None, None, False, False)
    r.sat.send_layout_state(True, False, True)
    plain = r.pc_link.open(r.out[-1])
    assert plain == bytes([p.PHONE_LAYOUT_STATE, 0b101])
