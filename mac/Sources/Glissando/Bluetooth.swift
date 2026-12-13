import CoreBluetooth
import Foundation

/// The satellite service every Glissando screen offers (Phone/PhoneLink.cs, pi/glissando_pi/ble.py).
enum Gatt {
    static let service = CBUUID(string: "6c1d0a20-9a3e-4b8f-8d2e-7f5c1e2a3b40")
    static let rx = CBUUID(string: "6c1d0a21-9a3e-4b8f-8d2e-7f5c1e2a3b40")   // the driver writes
    static let tx = CBUUID(string: "6c1d0a22-9a3e-4b8f-8d2e-7f5c1e2a3b40")   // the screen notifies
}

/// This Mac as a screen: it offers the satellite service, and every machine that connects and subscribes gets
/// a link of its own (a Windows PC's hub, another Mac). Runs on the main queue.
final class Peripheral: NSObject, CBPeripheralManagerDelegate {
    var onLink: (UUID, Bool) -> Void = { _, _ in }
    var onPacket: (UUID, Data) -> Void = { _, _ in }
    var onState: (String) -> Void = { _ in }

    private var manager: CBPeripheralManager!
    private var txChar: CBMutableCharacteristic?
    private var centrals: [UUID: CBCentral] = [:]
    private var queue: [(Data, UUID)] = []
    private var wanted = false
    private var added = false

    override init() {
        super.init()
        manager = CBPeripheralManager(delegate: self, queue: nil)
    }

    func setOffering(_ on: Bool) {
        wanted = on
        apply()
    }

    private func apply() {
        guard manager.state == .poweredOn else { return }
        if wanted {
            if !added {
                let rx = CBMutableCharacteristic(type: Gatt.rx, properties: [.write, .writeWithoutResponse], value: nil,
                                                 permissions: [.writeable])
                let tx = CBMutableCharacteristic(type: Gatt.tx, properties: [.notify], value: nil, permissions: [.readable])
                let svc = CBMutableService(type: Gatt.service, primary: true)
                svc.characteristics = [rx, tx]
                txChar = tx
                manager.add(svc)
                added = true
            } else if !manager.isAdvertising {
                advertise()
            }
        } else {
            manager.stopAdvertising()
            manager.removeAllServices()
            added = false
            for id in centrals.keys { onLink(id, false) }
            centrals.removeAll()
        }
    }

    private func advertise() {
        manager.startAdvertising([CBAdvertisementDataServiceUUIDsKey: [Gatt.service]])
    }

    func send(_ packet: Data, to id: UUID) {
        guard let c = centrals[id], let tx = txChar else { return }
        if !queue.isEmpty || !manager.updateValue(packet, for: tx, onSubscribedCentrals: [c]) {
            queue.append((packet, id))
        }
    }

    // ---- delegate ----

    func peripheralManagerDidUpdateState(_ p: CBPeripheralManager) {
        switch p.state {
        case .poweredOn: onState("on"); added = false; apply()
        case .poweredOff: onState("Bluetooth is off")
        case .unauthorized: onState("Bluetooth not allowed")
        case .unsupported: onState("this Mac cannot be a Bluetooth screen")
        default: onState("Bluetooth starting")
        }
        if p.state != .poweredOn {
            for id in centrals.keys { onLink(id, false) }
            centrals.removeAll()
            queue.removeAll()
        }
    }

    func peripheralManager(_ p: CBPeripheralManager, didAdd service: CBService, error: Error?) {
        if let e = error { Log.warn("peripheral: add service: \(e.localizedDescription)"); added = false; return }
        if wanted { advertise() }
    }

    func peripheralManagerDidStartAdvertising(_ p: CBPeripheralManager, error: Error?) {
        if let e = error { Log.warn("peripheral: advertise: \(e.localizedDescription)") }
        else { Log.info("offering this Mac as a screen over Bluetooth") }
    }

    func peripheralManager(_ p: CBPeripheralManager, central: CBCentral, didSubscribeTo c: CBCharacteristic) {
        guard c.uuid == Gatt.tx else { return }
        let id = central.identifier
        let fresh = centrals[id] == nil
        centrals[id] = central
        Log.info("peripheral: \(id) subscribed (max \(central.maximumUpdateValueLength) bytes)")
        if fresh { onLink(id, true) }
    }

    func peripheralManager(_ p: CBPeripheralManager, central: CBCentral, didUnsubscribeFrom c: CBCharacteristic) {
        guard c.uuid == Gatt.tx, centrals.removeValue(forKey: central.identifier) != nil else { return }
        queue.removeAll { $0.1 == central.identifier }
        Log.info("peripheral: \(central.identifier) let go")
        onLink(central.identifier, false)
    }

    func peripheralManager(_ p: CBPeripheralManager, didReceiveWrite requests: [CBATTRequest]) {
        for r in requests where r.characteristic.uuid == Gatt.rx {
            if let v = r.value, centrals[r.central.identifier] != nil { onPacket(r.central.identifier, v) }
        }
        if let first = requests.first { p.respond(to: first, withResult: .success) }
    }

    func peripheralManagerIsReady(toUpdateSubscribers p: CBPeripheralManager) {
        guard let tx = txChar else { return }
        while let (packet, id) = queue.first {
            guard let c = centrals[id] else { queue.removeFirst(); continue }
            if !p.updateValue(packet, for: tx, onSubscribedCentrals: [c]) { return }
            queue.removeFirst()
        }
    }
}

/// This Mac as the driver: finds machines offering the satellite service (a PC with "Other Glissando PCs may add
/// this PC as a screen" on, another Mac, a Pi, a phone), connects, and hands their packets to the engine.
/// Which to keep is the engine's call, made once a machine has said who it is. Runs on the main queue.
final class Central: NSObject, CBCentralManagerDelegate, CBPeripheralDelegate {
    var onLink: (UUID, Bool) -> Void = { _, _ in }
    var onPacket: (UUID, Data) -> Void = { _, _ in }
    var onState: (String) -> Void = { _ in }
    /// Whether to connect to a machine just seen (false while it is resting after being let go).
    var shouldConnect: (UUID) -> Bool = { _ in true }

    private var manager: CBCentralManager!
    private var peripherals: [UUID: CBPeripheral] = [:]
    private var rxChars: [UUID: CBCharacteristic] = [:]
    private var linked: Set<UUID> = []
    private var queues: [UUID: [Data]] = [:]
    private var wanted = false
    private var timer: Timer?

    override init() {
        super.init()
        manager = CBCentralManager(delegate: self, queue: nil)
    }

    func setScanning(_ on: Bool) {
        wanted = on
        if !on {
            manager.stopScan()
            for p in peripherals.values { manager.cancelPeripheralConnection(p) }
        }
        rescan()
        if on && timer == nil {
            // Seen once per scan: scan afresh now and then to find machines again.
            timer = Timer.scheduledTimer(withTimeInterval: 10, repeats: true) { [weak self] _ in self?.rescan() }
        }
    }

    private func rescan() {
        guard wanted, manager.state == .poweredOn else { return }
        manager.stopScan()
        manager.scanForPeripherals(withServices: [Gatt.service], options: [CBCentralManagerScanOptionAllowDuplicatesKey: false])
    }

    func disconnect(_ id: UUID) {
        if let p = peripherals[id] { manager.cancelPeripheralConnection(p) }
    }

    func send(_ packet: Data, to id: UUID) {
        guard let p = peripherals[id], let rx = rxChars[id] else { return }
        if packet.count > p.maximumWriteValueLength(for: .withoutResponse) {
            p.writeValue(packet, for: rx, type: .withResponse)
            return
        }
        if queues[id]?.isEmpty ?? true, p.canSendWriteWithoutResponse {
            p.writeValue(packet, for: rx, type: .withoutResponse)
        } else {
            queues[id, default: []].append(packet)
        }
    }

    // ---- central ----

    func centralManagerDidUpdateState(_ c: CBCentralManager) {
        switch c.state {
        case .poweredOn: onState("on"); rescan()
        case .poweredOff: onState("Bluetooth is off")
        case .unauthorized: onState("Bluetooth not allowed")
        default: onState("Bluetooth starting")
        }
        if c.state != .poweredOn {
            for id in linked { onLink(id, false) }
            linked.removeAll(); peripherals.removeAll(); rxChars.removeAll(); queues.removeAll()
        }
    }

    func centralManager(_ c: CBCentralManager, didDiscover p: CBPeripheral, advertisementData: [String: Any], rssi: NSNumber) {
        let id = p.identifier
        guard wanted, peripherals[id] == nil, shouldConnect(id) else { return }
        peripherals[id] = p
        p.delegate = self
        c.connect(p, options: nil)
    }

    func centralManager(_ c: CBCentralManager, didConnect p: CBPeripheral) {
        p.discoverServices([Gatt.service])
    }

    func centralManager(_ c: CBCentralManager, didFailToConnect p: CBPeripheral, error: Error?) {
        peripherals[p.identifier] = nil
    }

    func centralManager(_ c: CBCentralManager, didDisconnectPeripheral p: CBPeripheral, error: Error?) {
        let id = p.identifier
        peripherals[id] = nil
        rxChars[id] = nil
        queues[id] = nil
        if linked.remove(id) != nil { onLink(id, false) }
    }

    // ---- peripheral ----

    func peripheral(_ p: CBPeripheral, didDiscoverServices error: Error?) {
        guard let s = p.services?.first(where: { $0.uuid == Gatt.service }) else { manager.cancelPeripheralConnection(p); return }
        p.discoverCharacteristics([Gatt.rx, Gatt.tx], for: s)
    }

    func peripheral(_ p: CBPeripheral, didDiscoverCharacteristicsFor s: CBService, error: Error?) {
        guard let rx = s.characteristics?.first(where: { $0.uuid == Gatt.rx }),
              let tx = s.characteristics?.first(where: { $0.uuid == Gatt.tx }) else { manager.cancelPeripheralConnection(p); return }
        rxChars[p.identifier] = rx
        p.setNotifyValue(true, for: tx)
    }

    func peripheral(_ p: CBPeripheral, didUpdateNotificationStateFor c: CBCharacteristic, error: Error?) {
        guard c.uuid == Gatt.tx else { return }
        if c.isNotifying && error == nil {
            if linked.insert(p.identifier).inserted { onLink(p.identifier, true) }
        } else {
            manager.cancelPeripheralConnection(p)
        }
    }

    func peripheral(_ p: CBPeripheral, didUpdateValueFor c: CBCharacteristic, error: Error?) {
        guard c.uuid == Gatt.tx, let v = c.value, linked.contains(p.identifier) else { return }
        onPacket(p.identifier, v)
    }

    func peripheralIsReady(toSendWriteWithoutResponse p: CBPeripheral) {
        let id = p.identifier
        guard let rx = rxChars[id] else { return }
        while var q = queues[id], !q.isEmpty, p.canSendWriteWithoutResponse {
            p.writeValue(q.removeFirst(), for: rx, type: .withoutResponse)
            queues[id] = q
        }
    }
}
