"""This machine as a Bluetooth LE keyboard and mouse (HID over GATT, the profile every Bluetooth LE keyboard uses),
through BlueZ's D-Bus API. The other computer pairs with it once in its own Bluetooth settings, like any
keyboard, and from then on connects to it by itself whenever both are on: a Chromebook, a Mac, Windows, Android
or an iPad needs nothing installed.

Pairing is only accepted while the pairing window is open: until the first computer has paired, and for three
minutes after `systemctl reload glissando-hid`. Outside it the advertisement is not discoverable and the agent
refuses, so a stranger nearby can not pair with it and read the keys typed."""
from __future__ import annotations

import asyncio
import logging
import os
import time
from typing import Callable

from dbus_next import BusType, Message, MessageType, Variant
from dbus_next.aio import MessageBus
from dbus_next.errors import DBusError
from dbus_next.service import PropertyAccess, ServiceInterface, dbus_property, method

from . import hidreport as hr

log = logging.getLogger("glissando")

BLUEZ = "org.bluez"
APP = "/se/glissando/hid"
ADV_PATH = "/se/glissando/hidadvert0"
AGENT_PATH = "/se/glissando/hidagent"
PEER_FILE = "/var/lib/glissando-pi/hid-peer"
PAIRING_SECONDS = 180
APPEARANCE = 0x03C0          # generic HID


def _uuid(short: int) -> str:
    return f"0000{short:04x}-0000-1000-8000-00805f9b34fb"


class _Service(ServiceInterface):
    def __init__(self, uuid: int):
        super().__init__("org.bluez.GattService1")
        self._uuid = _uuid(uuid)

    @dbus_property(access=PropertyAccess.READ)
    def UUID(self) -> "s":
        return self._uuid

    @dbus_property(access=PropertyAccess.READ)
    def Primary(self) -> "b":
        return True


class _Char(ServiceInterface):
    def __init__(self, uuid: int, service: str, flags: list[str], value: bytes = b"",
                 on_notify: Callable[[bool], None] | None = None):
        super().__init__("org.bluez.GattCharacteristic1")
        self._uuid, self._service, self._flags = _uuid(uuid), service, flags
        self.value = value
        self.notifying = False
        self._on_notify = on_notify

    @dbus_property(access=PropertyAccess.READ)
    def UUID(self) -> "s":
        return self._uuid

    @dbus_property(access=PropertyAccess.READ)
    def Service(self) -> "o":
        return self._service

    @dbus_property(access=PropertyAccess.READ)
    def Flags(self) -> "as":
        return self._flags

    @dbus_property(access=PropertyAccess.READ)
    def Value(self) -> "ay":
        return self.value

    @method()
    def ReadValue(self, options: "a{sv}") -> "ay":
        off = options.get("offset")
        return self.value[off.value:] if off is not None else self.value

    @method()
    def WriteValue(self, value: "ay", options: "a{sv}"):
        pass            # keyboard LEDs, HID control point (suspend), protocol mode: nothing to do

    @method()
    def StartNotify(self):
        if not self.notifying:
            self.notifying = True
            if self._on_notify:
                self._on_notify(True)

    @method()
    def StopNotify(self):
        if self.notifying:
            self.notifying = False
            if self._on_notify:
                self._on_notify(False)

    def notify(self, value: bytes) -> None:
        # BlueZ sends it to every connected device that subscribed, also after a reconnect, when a bonded
        # device's subscription is restored without a new StartNotify.
        self.value = value
        self.emit_properties_changed({"Value": value})


class _Desc(ServiceInterface):
    def __init__(self, uuid: int, char: str, value: bytes):
        super().__init__("org.bluez.GattDescriptor1")
        self._uuid, self._char, self._value = _uuid(uuid), char, value

    @dbus_property(access=PropertyAccess.READ)
    def UUID(self) -> "s":
        return self._uuid

    @dbus_property(access=PropertyAccess.READ)
    def Characteristic(self) -> "o":
        return self._char

    @dbus_property(access=PropertyAccess.READ)
    def Flags(self) -> "as":
        return ["read"]

    @method()
    def ReadValue(self, options: "a{sv}") -> "ay":
        return self._value


class _Advert(ServiceInterface):
    def __init__(self, name: str, discoverable: bool):
        super().__init__("org.bluez.LEAdvertisement1")
        self._name, self._discoverable = name, discoverable

    @dbus_property(access=PropertyAccess.READ)
    def Type(self) -> "s":
        return "peripheral"

    @dbus_property(access=PropertyAccess.READ)
    def ServiceUUIDs(self) -> "as":
        return [_uuid(0x1812)]

    @dbus_property(access=PropertyAccess.READ)
    def Appearance(self) -> "q":
        return APPEARANCE

    @dbus_property(access=PropertyAccess.READ)
    def LocalName(self) -> "s":
        return self._name

    @dbus_property(access=PropertyAccess.READ)
    def Discoverable(self) -> "b":
        return self._discoverable

    @method()
    def Release(self):
        pass


class _Agent(ServiceInterface):
    """Answers pairing that another device starts with this machine. Pairing this machine starts itself (its
    own Bluetooth mouse, from the desktop) goes through the desktop's agent, not this one."""

    def __init__(self, allowed: Callable[[str], bool]):
        super().__init__("org.bluez.Agent1")
        self._allowed = allowed

    def _check(self, device: str) -> None:
        if not self._allowed(device):
            log.warning("refused pairing from %s: the pairing window is closed (systemctl reload glissando-hid)", device)
            raise DBusError("org.bluez.Error.Rejected", "pairing window closed")

    @method()
    def Release(self):
        pass

    @method()
    def RequestAuthorization(self, device: "o"):
        self._check(device)

    @method()
    def RequestConfirmation(self, device: "o", passkey: "u"):
        self._check(device)

    @method()
    def AuthorizeService(self, device: "o", uuid: "s"):
        self._check(device)

    @method()
    def RequestPinCode(self, device: "o") -> "s":
        self._check(device)
        return "0000"

    @method()
    def RequestPasskey(self, device: "o") -> "u":
        self._check(device)
        return 0

    @method()
    def DisplayPasskey(self, device: "o", passkey: "u", entered: "q"):
        pass

    @method()
    def DisplayPinCode(self, device: "o", pincode: "s"):
        pass

    @method()
    def Cancel(self):
        pass


class HidPeripheral:
    def __init__(self, name: str, absolute: bool, on_connected: Callable[[bool], None], adapter: str | None = None,
                 peer_file: str = PEER_FILE):
        self.name, self.absolute, self._on_connected = name, absolute, on_connected
        self._adapter_name, self.peer_file = adapter, peer_file
        self.bus: MessageBus | None = None
        self.adapter_path = ""
        self.peer = self._load_peer()
        self.window_until = float("inf") if not self.peer else 0.0
        self._advert: _Advert | None = None
        self._advertising_discoverable: bool | None = None
        self.connected = False
        self._reports: dict[int, _Char] = {}

    # ---- pairing window ----

    def _load_peer(self) -> str:
        try:
            with open(self.peer_file, encoding="ascii") as f:
                return f.read().strip()
        except OSError:
            return ""

    def _save_peer(self, address: str) -> None:
        self.peer = address
        try:
            os.makedirs(os.path.dirname(self.peer_file), exist_ok=True)
            with open(self.peer_file, "w", encoding="ascii") as f:
                f.write(address + "\n")
        except OSError as e:
            log.warning("could not remember the paired computer: %s", e)

    def window_open(self) -> bool:
        return time.monotonic() < self.window_until

    def open_window(self) -> None:
        self.window_until = time.monotonic() + PAIRING_SECONDS
        log.info("pairing open for %d s: add '%s' in the other computer's Bluetooth settings", PAIRING_SECONDS, self.name)

    def _allowed(self, device_path: str) -> bool:
        return self.window_open()

    # ---- sending ----

    def send(self, report_id: int, report: bytes) -> None:
        ch = self._reports.get(report_id)
        if ch is not None and self.connected:
            ch.notify(report)

    def _set_connected(self, up: bool) -> None:
        if up != self.connected:
            self.connected = up
            self._on_connected(up)

    def _notify_changed(self, key: str, on: bool) -> None:
        if on:
            self._set_connected(True)

    def _is_peer(self, path: str) -> bool:
        return bool(self.peer) and path.endswith("dev_" + self.peer.replace(":", "_"))

    # ---- BlueZ ----

    async def start(self) -> None:
        self.bus = bus = await MessageBus(bus_type=BusType.SYSTEM).connect()
        root = await bus.introspect(BLUEZ, "/")
        om = bus.get_proxy_object(BLUEZ, "/", root).get_interface("org.freedesktop.DBus.ObjectManager")
        objects = await om.call_get_managed_objects()
        adapters = [path for path, ifaces in objects.items()
                    if "org.bluez.GattManager1" in ifaces and "org.bluez.LEAdvertisingManager1" in ifaces
                    and (self._adapter_name is None or path.endswith("/" + self._adapter_name))]
        if not adapters:
            raise RuntimeError("no Bluetooth adapter with LE peripheral support (is bluetoothd running?)")
        self.adapter_path = adapters[0]
        intro = await bus.introspect(BLUEZ, self.adapter_path)
        obj = bus.get_proxy_object(BLUEZ, self.adapter_path, intro)
        props = obj.get_interface("org.freedesktop.DBus.Properties")
        for prop, sig, val in (("Powered", "b", True), ("Pairable", "b", True), ("PairableTimeout", "u", 0)):
            try:
                await props.call_set("org.bluez.Adapter1", prop, Variant(sig, val))
            except DBusError as e:
                log.warning("adapter %s: %s", prop, e)
        self._adapter_obj = obj

        for path, ifaces in objects.items():
            dev = ifaces.get("org.bluez.Device1")
            if dev and self._is_peer(path) and dev.get("Connected") and dev["Connected"].value:
                self._set_connected(True)

        self._export_gatt(bus)
        await obj.get_interface("org.bluez.GattManager1").call_register_application(APP, {})

        bus.export(AGENT_PATH, _Agent(self._allowed))
        mintro = await bus.introspect(BLUEZ, "/org/bluez")
        am = bus.get_proxy_object(BLUEZ, "/org/bluez", mintro).get_interface("org.bluez.AgentManager1")
        await am.call_register_agent(AGENT_PATH, "NoInputNoOutput")
        await am.call_request_default_agent(AGENT_PATH)

        await bus.call(Message(destination="org.freedesktop.DBus", path="/org/freedesktop/DBus",
                               interface="org.freedesktop.DBus", member="AddMatch", signature="s",
                               body=["type='signal',sender='org.bluez',interface='org.freedesktop.DBus.Properties',"
                                     "member='PropertiesChanged',arg0='org.bluez.Device1'"]))
        bus.add_message_handler(self._on_signal)
        await self.tick()
        log.info("keyboard and mouse '%s' on %s (%s pointer)%s", self.name, self.adapter_path,
                 "absolute" if self.absolute else "relative",
                 "; pairing open until a computer pairs" if not self.peer else "")

    def _export_gatt(self, bus: MessageBus) -> None:
        dis, bat, hid = APP + "/service0", APP + "/service1", APP + "/service2"
        bus.export(dis, _Service(0x180A))
        # PnP ID: vendor id source 2 (USB), the Linux Foundation's vendor id, a product id, version 1.0
        bus.export(dis + "/char0", _Char(0x2A50, dis, ["read"], bytes([0x02, 0x6B, 0x1D, 0x46, 0x02, 0x00, 0x01])))
        bus.export(dis + "/char1", _Char(0x2A29, dis, ["read"], b"Glissando"))
        bus.export(bat, _Service(0x180F))
        bus.export(bat + "/char0", _Char(0x2A19, bat, ["read", "notify"], bytes([100])))

        bus.export(hid, _Service(0x1812))
        bus.export(hid + "/char0", _Char(0x2A4A, hid, ["read"], bytes([0x11, 0x01, 0x00, 0x02])))   # HID 1.11, normally connectable
        bus.export(hid + "/char1", _Char(0x2A4B, hid, ["encrypt-read"], hr.report_map(self.absolute)))
        bus.export(hid + "/char2", _Char(0x2A4C, hid, ["write-without-response"]))                 # control point
        bus.export(hid + "/char3", _Char(0x2A4E, hid, ["read", "write-without-response"], bytes([0x01])))  # report mode
        for i, (rid, rtype, size) in enumerate(((hr.KEYBOARD_ID, 1, 8), (hr.POINTER_ID, 1, 7))):
            path = f"{hid}/char{4 + i}"
            ch = _Char(0x2A4D, hid, ["encrypt-read", "notify"], bytes(size),
                       on_notify=lambda on, k=path: self._notify_changed(k, on))
            self._reports[rid] = ch
            bus.export(path, ch)
            bus.export(path + "/desc0", _Desc(0x2908, path, bytes([rid, rtype])))
        leds = hid + "/char6"
        bus.export(leds, _Char(0x2A4D, hid, ["encrypt-read", "encrypt-write", "write-without-response"], bytes(1)))
        bus.export(leds + "/desc0", _Desc(0x2908, leds, bytes([hr.LEDS_ID, 2])))

    async def tick(self) -> None:
        """Keep the advertisement discoverable exactly while the pairing window is open."""
        want = self.window_open()
        if want == self._advertising_discoverable:
            return
        mgr = self._adapter_obj.get_interface("org.bluez.LEAdvertisingManager1")
        if self._advert is not None:
            try:
                await mgr.call_unregister_advertisement(ADV_PATH)
            except DBusError:
                pass
            self.bus.unexport(ADV_PATH)
        self._advert = _Advert(self.name, want)
        self.bus.export(ADV_PATH, self._advert)
        await mgr.call_register_advertisement(ADV_PATH, {})
        self._advertising_discoverable = want
        if not want and self.peer:
            log.info("pairing closed; the paired computer still connects")

    async def _paired(self, path: str) -> None:
        """Remember a computer that paired with this machine - not a Bluetooth mouse or keyboard this machine
        paired with itself meanwhile, which offers the HID service of its own."""
        try:
            intro = await self.bus.introspect(BLUEZ, path)
            props = self.bus.get_proxy_object(BLUEZ, path, intro).get_interface("org.freedesktop.DBus.Properties")
            uuids = (await props.call_get("org.bluez.Device1", "UUIDs")).value
        except DBusError:
            uuids = []
        if any(u.lower().startswith("00001812-") or u.lower().startswith("00001124-") for u in uuids):
            return
        address = path.rsplit("dev_", 1)[-1].replace("_", ":")
        log.info("paired with %s", address)
        self._save_peer(address)
        self.window_until = 0.0
        self._set_connected(True)

    def _on_signal(self, msg: Message):
        if msg.message_type != MessageType.SIGNAL or msg.member != "PropertiesChanged":
            return None
        if not msg.body or msg.body[0] != "org.bluez.Device1":
            return None
        changed = msg.body[1]
        paired = changed.get("Paired")
        if paired is not None and paired.value and self.window_open():
            asyncio.get_running_loop().create_task(self._paired(msg.path))
        connected = changed.get("Connected")
        if connected is not None and self._is_peer(msg.path):
            log.info("the paired computer %s", "connected" if connected.value else "disconnected")
            self._set_connected(bool(connected.value))
        return None
