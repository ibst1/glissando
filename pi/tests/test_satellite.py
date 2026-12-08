import os
import struct
import sys

sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))

from glissando_pi import keymap, protocol as p  # noqa: E402
from glissando_pi.crypto import Crypto, LinkCrypto, normalize_passphrase, session_key  # noqa: E402
from glissando_pi.satellite import Satellite  # noqa: E402

KEY = bytes(range(32))


class FakeInjector:
    def __init__(self):
        self.events = []

    def move_to(self, x, y): self.events.append(("move", x, y))
    def button(self, code, down): self.events.append(("button", code, down))
    def wheel(self, n, horizontal): self.events.append(("wheel", n, horizontal))
    def key(self, code, down): self.events.append(("key", code, down))


class Rig:
    """A satellite and a stand-in for the PC (the BLE central) holding the same key."""

    def __init__(self, size=(1000, 500)):
        self.pc = LinkCrypto(key=KEY, is_central=True)
        self.sent = []
        self.inj = FakeInjector()
        self.t = 100.0
        self.sat = Satellite(LinkCrypto(key=KEY), self.inj, self.sent.append, lambda: size, "pi", device_id=b"ID345678",
                             clock=lambda: self.t, status=lambda s: None)

    def to_sat(self, type_, payload=b""):
        self.sat.on_packet(self.pc.seal(p.Frame(type_, payload).encode()))

    def to_sat_base(self, type_, payload=b""):
        self.sat.on_packet(self.pc.base.seal(p.Frame(type_, payload).encode()))

    def from_sat(self):
        out = [p.Frame.decode(self.pc.open(x)) for x in self.sent]
        self.sent.clear()
        return out

    def login(self, version=2):
        self.sat.on_link(True)
        hello = self.from_sat()[0]
        assert hello.type == p.PHONE_HELLO and hello.payload[0] == 2
        assert struct.unpack_from("<HH", hello.payload, 17) == (1000, 500)
        assert hello.payload[21:29] == b"ID345678" and hello.payload[29:] == b"pi"
        self.to_sat(p.HELLO_ACK, hello.payload[1:17])
        assert not self.sat.authenticated          # not before the PC's own hello
        pc_nonce = os.urandom(16)
        self.to_sat(p.PHONE_HELLO, bytes([version]) + pc_nonce + b"PC")
        if version >= 2:
            self.pc.start_session(pc_nonce, hello.payload[1:17])
        ack = self.from_sat()[0]
        assert ack.type == p.HELLO_ACK and ack.payload == pc_nonce
        assert self.sat.authenticated
        assert (self.sat.crypto.session is not None) == (version >= 2)


def test_crypto_roundtrip_and_replay():
    a, b = Crypto(key=KEY, is_central=True), Crypto(key=KEY)
    pkt = a.seal(b"hello")
    assert b.open(pkt) == b"hello"
    assert b.open(pkt) is None              # replay
    assert Crypto(key=KEY, is_central=True).open(pkt) is None   # wrong direction
    assert Crypto(key=KEY, channel=0).open(a.seal(b"x")) is None  # wrong channel


def test_normalize():
    assert normalize_passphrase(" abcd efgh jkmn pqrs tvwx yz01 ") == "ABCD-EFGH-JKMN-PQRS-TVWX-YZ01"
    assert normalize_passphrase("oil0-0000-0000-0000-0000-0000") == "0110-0000-0000-0000-0000-0000"
    assert normalize_passphrase("  my own words  ") == "my own words"


def test_no_control_before_login():
    r = Rig()
    r.sat.on_link(True)
    r.to_sat(p.PHONE_ENTER, p.u16(0) + bytes([p.RIGHT]))
    assert not r.sat.active and r.inj.events == []


def test_enter_move_and_return():
    r = Rig()
    r.login()
    r.to_sat(p.PHONE_ENTER, p.u16(65535) + bytes([p.RIGHT]))   # PC cursor going right: enters at the left edge
    assert r.sat.active and r.inj.events[-1] == ("move", 0, 499)
    r.to_sat(p.MOUSE_MOVE, struct.pack("<hh", 100, -100))
    assert r.inj.events[-1] == ("move", 100, 399)
    r.to_sat(p.MOUSE_MOVE, struct.pack("<hh", -150, 0))           # past the left edge: back to the PC
    ret = r.from_sat()[-1]
    assert ret.type == p.PHONE_RETURN and ret.payload[2] == p.LEFT
    assert abs(ret.u16(0) - 399 / 499 * 65535) < 2
    assert not r.sat.active


def test_no_return_while_button_held_and_release_on_leave():
    r = Rig()
    r.login()
    r.to_sat(p.PHONE_ENTER, p.u16(0) + bytes([p.LEFT]))          # enters at the right edge, home is right
    r.to_sat(p.MOUSE_BUTTON, bytes([1, 1]))
    r.to_sat(p.MOUSE_MOVE, struct.pack("<hh", 50, 0))
    assert r.sat.active and r.from_sat() == []
    r.to_sat(p.PHONE_KEY, struct.pack("<H", 0x41) + bytes([0]))
    r.to_sat(p.LEAVE)
    ev = r.inj.events
    assert ("button", 0x110, False) in ev and ("key", keymap.KEY["A"], False) in ev


def test_control_timeout_releases():
    r = Rig()
    r.login()
    r.to_sat(p.PHONE_ENTER, p.u16(0) + bytes([p.LEFT]))
    r.to_sat(p.PHONE_KEY, struct.pack("<H", 0x10) + bytes([8]))
    r.t += 3
    r.sat.tick()
    assert not r.sat.active and r.inj.events[-1] == ("key", keymap.KEY["LEFTSHIFT"], False)


def test_keys_altgr_and_swedish():
    r = Rig()
    r.login()
    r.to_sat(p.PHONE_ENTER, p.u16(0) + bytes([p.LEFT]))
    r.inj.events.clear()
    for vk, up in [(0xA2, 0), (0xA5, 0), (0x32, 0), (0x32, 1), (0xA2, 1), (0xA5, 1)]:   # AltGr+2 = @
        r.to_sat(p.PHONE_KEY, struct.pack("<H", vk) + bytes([up]))
    K = keymap.KEY
    assert r.inj.events == [("key", K["LEFTCTRL"], True), ("key", K["LEFTCTRL"], False),
                            ("key", K["RIGHTALT"], True), ("key", K["D2"], True), ("key", K["D2"], False),
                            ("key", K["RIGHTALT"], False)]
    assert keymap.linux_key(0xDD, "se") == K["LEFTBRACE"]     # å
    assert keymap.linux_key(0xC0, "se") == K["SEMICOLON"]     # ö
    assert keymap.linux_key(0xDE, "se") == K["APOSTROPHE"]    # ä
    assert keymap.linux_key(0xC0, "us") == K["GRAVE"]


def test_repeat_is_not_doubled_and_wheel_accumulates():
    r = Rig()
    r.login()
    r.to_sat(p.PHONE_ENTER, p.u16(0) + bytes([p.LEFT]))
    r.inj.events.clear()
    for _ in range(3):
        r.to_sat(p.PHONE_KEY, struct.pack("<H", 0x41) + bytes([0]))
    assert r.inj.events == [("key", keymap.KEY["A"], True)]
    r.inj.events.clear()
    r.to_sat(p.MOUSE_WHEEL, struct.pack("<h", 60) + b"\0")
    assert r.inj.events == []
    r.to_sat(p.MOUSE_WHEEL, struct.pack("<h", 60) + b"\0")
    r.to_sat(p.MOUSE_WHEEL, struct.pack("<h", -240) + b"\1")
    assert r.inj.events == [("wheel", 1, False), ("wheel", -2, True)]


def test_ping_and_hello_retry():
    r = Rig()
    r.sat.on_link(True)
    r.from_sat()
    r.to_sat(p.PING, b"12345678")
    assert r.from_sat()[-1] == p.Frame(p.PONG, b"12345678")
    r.t += 2.5
    r.sat.tick()
    assert r.from_sat()[-1].type == p.PHONE_HELLO


def test_screen_detect(tmp_path):
    from glissando_pi import screen
    for name, status, mode in [("card1-HDMI-A-1", "connected", "1920x1080"),
                               ("card1-HDMI-A-2", "connected", "1280x1024i"),
                               ("card1-Composite-1", "disconnected", "")]:
        d = tmp_path / name
        d.mkdir()
        (d / "status").write_text(status + "\n")
        (d / "modes").write_text(mode + "\n")
    assert screen.detect(str(tmp_path)) == (3200, 1080)
    assert screen.detect(str(tmp_path / "none")) is None


def test_link_key_vector_matches_windows():
    k = session_key(bytes(range(32)), b"\xaa" * 16, b"\xbb" * 16)
    assert k.hex().upper() == "F9D93748B6DF3BB5772A430F0B87275905D78CE8E536A9CF0C50A8659F4F71A5"


def test_after_login_input_only_under_the_link_key():
    r = Rig()
    r.login()
    r.to_sat_base(p.PHONE_ENTER, p.u16(0) + bytes([p.LEFT]))
    assert not r.sat.active                      # the passphrase's key no longer carries input
    r.to_sat(p.PHONE_ENTER, p.u16(0) + bytes([p.LEFT]))
    assert r.sat.active
    r.to_sat(p.MOUSE_MOVE, struct.pack("<hh", 50, 0))   # back out to the right
    ret = r.from_sat()[-1]
    assert ret.type == p.PHONE_RETURN


def test_a_version_1_pc_still_works():
    r = Rig()
    r.login(version=1)
    r.to_sat(p.PHONE_ENTER, p.u16(0) + bytes([p.LEFT]))
    assert r.sat.active
