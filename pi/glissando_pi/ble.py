"""The Bluetooth LE side through BlueZ's D-Bus API: a GATT server with the satellite service (the same one the
Android app offers, src/Glissando/Phone/PhoneLink.cs) and an advertisement carrying its UUID, so a PC with the
phone screen turned on finds and connects to this machine as central. The PC writes frames to RX and
subscribes to TX; the subscription is the link coming up, as on the phone."""
from __future__ import annotations

import logging
from typing import Callable

from dbus_next import BusType, Message, MessageType, Variant
from dbus_next.aio import MessageBus
from dbus_next.service import PropertyAccess, ServiceInterface, dbus_property, method

log = logging.getLogger("glissando")

SERVICE = "6c1d0a20-9a3e-4b8f-8d2e-7f5c1e2a3b40"
RX = "6c1d0a21-9a3e-4b8f-8d2e-7f5c1e2a3b40"   # the PC writes
TX = "6c1d0a22-9a3e-4b8f-8d2e-7f5c1e2a3b40"   # this machine notifies

BLUEZ = "org.bluez"
APP = "/se/glissando/app"
SVC_PATH = APP + "/service0"
RX_PATH = SVC_PATH + "/char0"
TX_PATH = SVC_PATH + "/char1"
ADV_PATH = "/se/glissando/advert0"


class _Service(ServiceInterface):
    def __init__(self):
        super().__init__("org.bluez.GattService1")

    @dbus_property(access=PropertyAccess.READ)
    def UUID(self) -> "s":
        return SERVICE

    @dbus_property(access=PropertyAccess.READ)
    def Primary(self) -> "b":
        return True


class _Rx(ServiceInterface):
    def __init__(self, on_write: Callable[[bytes, str], None]):
        super().__init__("org.bluez.GattCharacteristic1")
        self._on_write = on_write

    @dbus_property(access=PropertyAccess.READ)
    def UUID(self) -> "s":
        return RX

    @dbus_property(access=PropertyAccess.READ)
    def Service(self) -> "o":
        return SVC_PATH

    @dbus_property(access=PropertyAccess.READ)
    def Flags(self) -> "as":
        return ["write", "write-without-response"]

    @method()
    def WriteValue(self, value: "ay", options: "a{sv}"):
        device = options.get("device")
        self._on_write(bytes(value), device.value if device is not None else "")


class _Tx(ServiceInterface):
    def __init__(self, on_subscribe: Callable[[bool], None]):
        super().__init__("org.bluez.GattCharacteristic1")
        self._on_subscribe = on_subscribe
        self._value = b""
        self.notifying = False

    @dbus_property(access=PropertyAccess.READ)
    def UUID(self) -> "s":
        return TX

    @dbus_property(access=PropertyAccess.READ)
    def Service(self) -> "o":
        return SVC_PATH

    @dbus_property(access=PropertyAccess.READ)
    def Flags(self) -> "as":
        return ["notify"]

    @dbus_property(access=PropertyAccess.READ)
    def Value(self) -> "ay":
        return self._value

    @dbus_property(access=PropertyAccess.READ)
    def Notifying(self) -> "b":
        return self.notifying

    @method()
    def ReadValue(self, options: "a{sv}") -> "ay":
        return self._value

    @method()
    def StartNotify(self):
        if not self.notifying:
            self.notifying = True
            self._on_subscribe(True)

    @method()
    def StopNotify(self):
        if self.notifying:
            self.notifying = False
            self._on_subscribe(False)

    def notify(self, packet: bytes) -> None:
        if not self.notifying:
            return
        self._value = packet
        self.emit_properties_changed({"Value": packet})


class _Advert(ServiceInterface):
    def __init__(self):
        super().__init__("org.bluez.LEAdvertisement1")

    @dbus_property(access=PropertyAccess.READ)
    def Type(self) -> "s":
        return "peripheral"

    @dbus_property(access=PropertyAccess.READ)
    def ServiceUUIDs(self) -> "as":
        return [SERVICE]

    @method()
    def Release(self):
        log.info("BlueZ released the advertisement")


class BlePeripheral:
    def __init__(self, on_packet: Callable[[bytes], None], on_link: Callable[[bool], None],
                 adapter: str | None = None):
        self._on_packet, self._on_link, self._adapter_name = on_packet, on_link, adapter
        self._tx = _Tx(self._subscribed)
        self.bus: MessageBus | None = None
        self.adapter_path = ""
        self.linked = False
        # BlueZ lets several PCs connect at once. The first to write is the one this machine talks to until its
        # link goes; the others' writes are ignored, and their PCs, never logged in, let go by themselves.
        self.owner = ""

    def _subscribed(self, on: bool) -> None:
        if not on:
            self.owner = ""
        if on != self.linked:
            self.linked = on
            self._on_link(on)

    def _written(self, packet: bytes, device: str) -> None:
        if device and not self.owner:
            self.owner = device
        if device and device != self.owner:
            return
        self._on_packet(packet)

    def send(self, packet: bytes) -> None:
        if self.linked:
            self._tx.notify(packet)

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
        if not (await props.call_get("org.bluez.Adapter1", "Powered")).value:
            await props.call_set("org.bluez.Adapter1", "Powered", Variant("b", True))

        bus.export(SVC_PATH, _Service())
        bus.export(RX_PATH, _Rx(self._written))
        bus.export(TX_PATH, self._tx)
        bus.export(ADV_PATH, _Advert())
        # BlueZ reads the tree through ObjectManager.GetManagedObjects on APP; dbus-next answers that itself
        # for exported paths below it.
        await obj.get_interface("org.bluez.GattManager1").call_register_application(APP, {})
        await obj.get_interface("org.bluez.LEAdvertisingManager1").call_register_advertisement(ADV_PATH, {})
        log.info("advertising on %s", self.adapter_path)

        # A dropped connection does not always come with StopNotify: watch the devices too.
        await bus.call(Message(destination="org.freedesktop.DBus", path="/org/freedesktop/DBus",
                               interface="org.freedesktop.DBus", member="AddMatch", signature="s",
                               body=["type='signal',sender='org.bluez',interface='org.freedesktop.DBus.Properties',"
                                     "member='PropertiesChanged',arg0='org.bluez.Device1'"]))
        bus.add_message_handler(self._on_signal)

    def _on_signal(self, msg: Message):
        if msg.message_type != MessageType.SIGNAL or msg.member != "PropertiesChanged":
            return None
        if not msg.body or msg.body[0] != "org.bluez.Device1":
            return None
        connected = msg.body[1].get("Connected")
        if connected is not None and connected.value is False and self.linked and msg.path == self.owner:
            log.info("device %s disconnected", msg.path)
            self._tx.notifying = False
            self._subscribed(False)
        return None
