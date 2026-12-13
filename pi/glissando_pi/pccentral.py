"""The Bluetooth side of driving a Glissando PC: this machine as the central of the PC's satellite service, through
BlueZ's D-Bus API. When the PC is already connected (it drives this machine as a screen), the same connection
carries this link too, so nothing new is set up; otherwise the PC's advertisement is looked for and connected.
Frames go to the PC's RX characteristic; its TX notifications come back."""
from __future__ import annotations

import asyncio
import logging
from typing import Callable

from dbus_next import BusType, Message, MessageType, Variant
from dbus_next.aio import MessageBus
from dbus_next.errors import DBusError

from .ble import RX, SERVICE, TX

log = logging.getLogger("glissando")

BLUEZ = "org.bluez"
GATT_SERVICE = "org.bluez.GattService1"
GATT_CHAR = "org.bluez.GattCharacteristic1"
DEVICE = "org.bluez.Device1"
PROPS = "org.freedesktop.DBus.Properties"


class PcCentral:
    def __init__(self, on_packet: Callable[[bytes], None], on_link: Callable[[bool], None],
                 adapter: str | None = None):
        self._on_packet, self._on_link, self._adapter_name = on_packet, on_link, adapter
        self.bus: MessageBus | None = None
        self.adapter_path = ""
        self.device = ""
        self.rx_path = self.tx_path = ""
        self.linked = False
        self._rx_iface = None
        self._send_lock = asyncio.Lock()

    async def start(self) -> None:
        self.bus = bus = await MessageBus(bus_type=BusType.SYSTEM).connect()
        objects = await self._objects()
        adapters = [path for path, ifaces in objects.items() if "org.bluez.Adapter1" in ifaces
                    and (self._adapter_name is None or path.endswith("/" + self._adapter_name))]
        if not adapters:
            raise RuntimeError("no Bluetooth adapter")
        self.adapter_path = adapters[0]
        await bus.call(Message(destination="org.freedesktop.DBus", path="/org/freedesktop/DBus",
                               interface="org.freedesktop.DBus", member="AddMatch", signature="s",
                               body=["type='signal',sender='org.bluez',interface='org.freedesktop.DBus.Properties',"
                                     "member='PropertiesChanged'"]))
        bus.add_message_handler(self._on_signal)
        asyncio.get_running_loop().create_task(self._keep_linked())

    async def _objects(self) -> dict:
        reply = await self.bus.call(Message(destination=BLUEZ, path="/", interface="org.freedesktop.DBus.ObjectManager",
                                            member="GetManagedObjects"))
        return reply.body[0] if reply.message_type == MessageType.METHOD_RETURN else {}

    def _find(self, objects: dict) -> tuple[str, str, str] | None:
        """A connected PC offering the satellite service: (device, rx, tx)."""
        for spath, ifaces in objects.items():
            svc = ifaces.get(GATT_SERVICE)
            if not svc or svc["UUID"].value.lower() != SERVICE or "/dev_" not in spath:
                continue
            dev = svc["Device"].value
            d = objects.get(dev, {}).get(DEVICE)
            if not d or not d["Connected"].value:
                continue
            rx = tx = ""
            for cpath, cif in objects.items():
                ch = cif.get(GATT_CHAR)
                if ch and cpath.startswith(spath + "/"):
                    u = ch["UUID"].value.lower()
                    rx = cpath if u == RX else rx
                    tx = cpath if u == TX else tx
            if rx and tx:
                return dev, rx, tx
        return None

    async def _keep_linked(self) -> None:
        scanning = False
        while True:
            if not self.linked:
                try:
                    objects = await self._objects()
                    found = self._find(objects)
                    if found:
                        if scanning:
                            await self._scan(False)
                            scanning = False
                        await self._link(*found)
                    else:
                        # An advertising PC with the service, not connected yet: connect to it.
                        dev = next((p for p, i in objects.items() if DEVICE in i and i[DEVICE]["Connected"].value is False
                                    and SERVICE in [u.lower() for u in i[DEVICE].get("UUIDs", Variant("as", [])).value]
                                    and p.startswith(self.adapter_path + "/")), None)
                        if dev:
                            await self._connect(dev)
                        elif not scanning:
                            scanning = await self._scan(True)
                except DBusError as e:
                    log.debug("looking for the PC: %s", e)
            await asyncio.sleep(3)

    async def _scan(self, on: bool) -> bool:
        intro = await self.bus.introspect(BLUEZ, self.adapter_path)
        ad = self.bus.get_proxy_object(BLUEZ, self.adapter_path, intro).get_interface("org.bluez.Adapter1")
        try:
            if on:
                await ad.call_set_discovery_filter({"UUIDs": Variant("as", [SERVICE]), "Transport": Variant("s", "le")})
                await ad.call_start_discovery()
            else:
                await ad.call_stop_discovery()
        except DBusError as e:
            log.debug("discovery: %s", e)
            return False
        return on

    async def _connect(self, dev: str) -> None:
        log.info("connecting to the PC at %s", dev)
        intro = await self.bus.introspect(BLUEZ, dev)
        d = self.bus.get_proxy_object(BLUEZ, dev, intro).get_interface(DEVICE)
        try:
            await asyncio.wait_for(d.call_connect(), 20)
        except (DBusError, asyncio.TimeoutError) as e:
            log.info("could not connect to the PC: %s", e)

    async def _link(self, dev: str, rx: str, tx: str) -> None:
        self.device, self.rx_path, self.tx_path = dev, rx, tx
        intro = await self.bus.introspect(BLUEZ, rx)
        self._rx_iface = self.bus.get_proxy_object(BLUEZ, rx, intro).get_interface(GATT_CHAR)
        intro = await self.bus.introspect(BLUEZ, tx)
        txi = self.bus.get_proxy_object(BLUEZ, tx, intro).get_interface(GATT_CHAR)
        await txi.call_start_notify()
        self.linked = True
        log.info("subscribed to the PC's satellite service (%s)", dev)
        self._on_link(True)

    def _drop(self) -> None:
        if self.linked:
            self.linked = False
            self._rx_iface = None
            self._on_link(False)

    def drop(self) -> None:
        """Start over (the PC went silent): unsubscribe, and the loop links again."""
        tx = self.tx_path
        self._drop()
        if tx and self.bus:
            async def stop():
                try:
                    intro = await self.bus.introspect(BLUEZ, tx)
                    await self.bus.get_proxy_object(BLUEZ, tx, intro).get_interface(GATT_CHAR).call_stop_notify()
                except DBusError:
                    pass
            asyncio.get_running_loop().create_task(stop())

    def send(self, packet: bytes) -> None:
        if not self.linked or self._rx_iface is None:
            return
        rx = self._rx_iface

        async def write():
            async with self._send_lock:
                try:
                    await rx.call_write_value(packet, {"type": Variant("s", "command")})
                except DBusError as e:
                    log.debug("write to the PC: %s", e)
        asyncio.get_running_loop().create_task(write())

    def _on_signal(self, msg: Message):
        if msg.message_type != MessageType.SIGNAL or msg.member != "PropertiesChanged" or not msg.body:
            return None
        iface, changed = msg.body[0], msg.body[1]
        if iface == GATT_CHAR and msg.path == self.tx_path and self.linked:
            v = changed.get("Value")
            if v is not None:
                self._on_packet(bytes(v.value))
        elif iface == DEVICE and msg.path == self.device:
            c = changed.get("Connected")
            if c is not None and not c.value:
                log.info("the PC disconnected")
                self._drop()
        return None
