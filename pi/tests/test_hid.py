import os
import struct
import sys

sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))

from glissando_pi import hidreport as hr  # noqa: E402
from glissando_pi.kvm import LEFT, RIGHT, UP, HidTarget, Switch  # noqa: E402

BTN_LEFT = 0x110
KEY_A, KEY_LEFTSHIFT, KEY_SCROLLLOCK = 30, 42, 70


class Local:
    def __init__(self):
        self.events = []

    def move_to(self, x, y): self.events.append(("move", x, y))
    def button(self, code, down): self.events.append(("button", code, down))
    def wheel(self, n, horizontal): self.events.append(("wheel", n, horizontal))
    def key(self, code, down): self.events.append(("key", code, down))


class Rig:
    def __init__(self, side=RIGHT, absolute=True):
        self.local = Local()
        self.sent = []
        self.grabs = []
        self.up = True
        self.sw = Switch(self.local, self.grabs.append, size=(1000, 500), gain=0.0, status=lambda s: None)
        self.bt = HidTarget(lambda rid, r: self.sent.append((rid, r)), other=(2000, 1000), absolute=absolute,
                            gain=0.0, is_connected=lambda: self.up)
        self.sw.place(side, self.bt)

    def set_connected(self, up):
        self.up = up
        if not up:
            self.sw.target_lost(self.bt)

    def pointer(self):
        rs = [r for rid, r in self.sent if rid == hr.POINTER_ID]
        return struct.unpack("<BHHbb", rs[-1]) if rs else None


def test_report_map_ends_collections():
    for absolute in (True, False):
        m = hr.report_map(absolute)
        assert m.count(0xC0) >= 3 and m[-2:] == bytes([0xC0, 0xC0])


def test_keyboard_report():
    kb = hr.Keyboard()
    assert kb.key(KEY_LEFTSHIFT, True)
    assert kb.key(KEY_A, True)
    assert kb.report() == bytes([0x02, 0, 0x04, 0, 0, 0, 0, 0])
    assert kb.key(KEY_A, False)
    assert kb.report() == bytes([0x02, 0, 0, 0, 0, 0, 0, 0])


def test_usages():
    assert hr.usage(44) == 0x1D          # Z
    assert hr.usage(11) == 0x27          # 0
    assert hr.usage(103) == 0x52         # Up
    assert hr.usage(86) == 0x64          # the <> key of Nordic keyboards
    assert hr.usage(88) == 0x45          # F12


def test_moves_locally_until_the_edge():
    r = Rig()
    r.sw.motion(100, 0)
    assert r.local.events[-1] == ("move", 600, 250)
    assert not r.sw.away and not r.sent


def test_crosses_at_the_matching_point_and_back():
    r = Rig()
    r.sw.motion(0, 125)                  # y = 375 of 500: three quarters down
    r.sw.motion(600, 0)
    assert r.sw.away and r.grabs == [True]
    b, x, y, *_ = r.pointer()
    assert x == 0 and abs(y / hr.ABS_MAX - 0.75) < 0.01
    r.sw.motion(300, 0)
    r.sw.flush()
    assert r.pointer()[1] > 0
    r.sw.motion(-400, 0)                 # back through the same edge
    assert not r.sw.away and r.grabs == [True, False]
    assert r.local.events[-1][1] == 998 and abs(r.local.events[-1][2] - 375) <= 1


def test_no_crossing_while_dragging_or_unconnected():
    r = Rig()
    r.sw.button(BTN_LEFT, True)
    r.sw.motion(800, 0)
    assert not r.sw.away
    r.sw.button(BTN_LEFT, False)
    r.set_connected(False)
    r.sw.motion(800, 0)
    assert not r.sw.away


def test_keys_go_over_and_are_released_on_return():
    r = Rig()
    r.sw.motion(600, 0)
    r.sw.key(KEY_A, True)
    assert (hr.KEYBOARD_ID, bytes([0, 0, 0x04, 0, 0, 0, 0, 0])) in r.sent
    r.sw.motion(-10, 0)
    assert r.sent[-2] == (hr.KEYBOARD_ID, bytes(8)) or (hr.KEYBOARD_ID, bytes(8)) in r.sent


def test_switch_key_toggles():
    r = Rig()
    r.sw.key(KEY_SCROLLLOCK, True)
    r.sw.key(KEY_SCROLLLOCK, False)
    assert r.sw.away
    r.sw.key(KEY_SCROLLLOCK, True)
    assert not r.sw.away


def test_disconnect_brings_it_back():
    r = Rig()
    r.sw.motion(600, 0)
    r.set_connected(False)
    assert not r.sw.away and r.grabs[-1] is False


def test_left_and_up_sides():
    r = Rig(side=LEFT)
    r.sw.motion(-600, 0)
    assert r.sw.away and r.pointer()[1] == hr.ABS_MAX
    r = Rig(side=UP)
    r.sw.motion(0, -300)
    assert r.sw.away and r.pointer()[2] == hr.ABS_MAX


def test_relative_pushes_to_the_edge_first():
    r = Rig(absolute=False)
    r.sw.motion(600, 0)
    b, dx, dy, *_ = struct.unpack("<Bhhbb", r.sent[0][1])
    assert dx == -30000 and dy == 0
    r.sw.motion(50, 20)
    r.sw.flush()
    b, dx, dy, *_ = struct.unpack("<Bhhbb", r.sent[-1][1])
    assert (dx, dy) == (50, 20)


def test_wheel_goes_over():
    r = Rig()
    r.sw.motion(600, 0)
    r.sw.wheel(-1, False)
    assert r.pointer()[3] == -1
