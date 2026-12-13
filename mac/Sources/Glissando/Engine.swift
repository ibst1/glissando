import AppKit
import GlissandoCore

/// Ties it together: the links in both roles, the event tap, the placement, the clipboard. Everything runs on
/// the main queue (Bluetooth delegates, the event tap's run loop source and the timers all do).
final class Engine {
    private(set) var settings: Settings
    let injector = MacInjector()
    let capture = Capture()
    let peripheral = Peripheral()
    let central = Central()
    let name = Host.current().localizedName ?? "Mac"

    /// Machines this Mac drives (it connected to them), by Bluetooth identifier.
    private(set) var drivers: [UUID: DriverLink] = [:]
    /// Machines driving this Mac (they connected to it).
    private(set) var screens: [UUID: SatelliteLink] = [:]
    /// Machines seen nearby that are not placed: id -> (name, when, Bluetooth identifier).
    private(set) var nearby: [String: (name: String, seen: Date, ble: UUID?)] = [:]
    private var resting: [UUID: Date] = [:]
    private var key: Data?

    // Remote: the machine driven now, and where the pointer left.
    private(set) var current: (ble: UUID, crossing: Crossing)?
    private var push = (amount: 0.0, since: 0.0, id: "")
    var locked = false { didSet { onChange() } }
    var onChange: () -> Void = {}
    var bluetoothState = "starting"

    init() {
        settings = Settings.load()
        refreshKeyboard()
    }

    func start() {
        Permissions.prompt()
        capture.handler = { [weak self] in self?.input($0) ?? false }
        tryCapture()
        peripheral.onLink = { [weak self] id, up in self?.screenLink(id, up) }
        peripheral.onPacket = { [weak self] id, data in self?.screens[id]?.onPacket(data) }
        peripheral.onState = { [weak self] s in self?.bluetoothState = s; self?.onChange() }
        central.onLink = { [weak self] id, up in self?.driverLink(id, up) }
        central.onPacket = { [weak self] id, data in self?.drivers[id]?.onPacket(data) }
        central.shouldConnect = { [weak self] id in
            guard let until = self?.resting[id] else { return true }
            return until < Date()
        }
        Timer.scheduledTimer(withTimeInterval: 0.5, repeats: true) { [weak self] _ in self?.tick() }
        NotificationCenter.default.addObserver(forName: NSTextInputContext.keyboardSelectionDidChangeNotification,
                                               object: nil, queue: .main) { [weak self] _ in self?.refreshKeyboard() }
        NotificationCenter.default.addObserver(forName: NSApplication.didChangeScreenParametersNotification,
                                               object: nil, queue: .main) { [weak self] _ in self?.onChange() }
        applyPassphrase()
    }

    private func tryCapture() {
        if capture.start() { onChange(); return }
        DispatchQueue.main.asyncAfter(deadline: .now() + 3) { [weak self] in self?.tryCapture() }
    }

    var keyboard = (layout: "us", iso: false)

    private func refreshKeyboard() {
        keyboard = Capture.keyboard()
        for d in drivers.values { d.layout = keyboard.layout; d.iso = keyboard.iso }
        for s in screens.values { s.layout = keyboard.layout; s.iso = keyboard.iso }
    }

    // ---- settings ----

    func update(_ change: (inout Settings) -> Void) {
        let oldPass = settings.passphrase, oldBeControlled = settings.mayBeControlled, oldControl = settings.mayControlOthers
        change(&settings)
        settings.save()
        for d in drivers.values { configure(d) }
        for s in screens.values { configure(s) }
        if settings.passphrase != oldPass || settings.mayBeControlled != oldBeControlled || settings.mayControlOthers != oldControl {
            applyPassphrase()
        }
        // A newly placed machine: connect to it now rather than after its rest.
        for p in settings.placed { if let b = nearby[p.id]?.ble { resting[b] = nil } }
        onChange()
    }

    private func applyPassphrase() {
        peripheral.setOffering(false)
        central.setScanning(false)
        for id in Array(drivers.keys) { central.disconnect(id) }
        guard !settings.passphrase.isEmpty else { key = nil; onChange(); return }
        let pass = settings.passphrase
        DispatchQueue.global().async {
            let k = KeyDerivation.key(passphrase: pass)
            DispatchQueue.main.async { [weak self] in
                guard let self = self, self.settings.passphrase == pass else { return }
                self.key = k
                self.peripheral.setOffering(self.settings.mayBeControlled)
                self.central.setScanning(self.settings.mayControlOthers)
                self.onChange()
            }
        }
    }

    private func readClipboard() -> String? { NSPasteboard.general.string(forType: .string) }

    private func writeClipboard(_ s: String) {
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(s, forType: .string)
        Log.info("clipboard received (\(s.count) chars)")
    }

    private func configure(_ d: DriverLink) {
        d.layout = keyboard.layout; d.iso = keyboard.iso
        d.swapCommand = settings.swapCommand
        d.syncClipboard = settings.syncClipboard
    }

    private func configure(_ s: SatelliteLink) {
        s.layout = keyboard.layout; s.iso = keyboard.iso
        s.swapCommand = settings.swapCommand
        s.syncClipboard = settings.syncClipboard
    }

    // ---- this Mac as a screen ----

    private func screenLink(_ id: UUID, _ up: Bool) {
        if up {
            guard let k = key else { return }
            let s = SatelliteLink(crypto: LinkCrypto(key: k, isCentral: false), injector: injector, name: name,
                                  deviceId: settings.deviceIdBytes) { [weak self] p in self?.peripheral.send(p, to: id) }
            configure(s)
            s.readClipboard = { [weak self] in self?.readClipboard() }
            s.writeClipboard = { [weak self] in self?.writeClipboard($0) }
            s.onEnter = { [weak self, weak s] driver, home in self?.driven(by: s, driver, home) }
            s.onState = { [weak self] in self?.onChange() }
            screens[id] = s
            s.onLink(true)
        } else if let s = screens.removeValue(forKey: id) {
            s.onLink(false)
            onChange()
        }
    }

    private func driven(by s: SatelliteLink?, _ driver: String, _ home: Dir) {
        guard let s = s else { return }
        Log.info("driven by \(driver), who is on the \(home) of this Mac")
        for o in screens.values where o !== s { o.yield() }
        if current != nil { returnHome(at: nil) }
        learn(driver, home)
        onChange()
    }

    /// The machine that just drove this Mac came in from `home`: that is where it stands. Its own placement
    /// of this Mac is what the user set, so this Mac follows it.
    private func learn(_ driverName: String, _ home: Dir) {
        guard !driverName.isEmpty else { return }
        if let i = settings.placed.firstIndex(where: { $0.name == driverName }) {
            if settings.placed[i].edge != home {
                Log.info("\(driverName) moved to the \(home) side, as its own settings say")
                update { $0.placed[i].edge = home; $0.placed[i].display = 0 }
            }
        } else if let (id, n) = nearby.first(where: { $0.value.name == driverName }).map({ ($0.key, $0.value) }) {
            Log.info("placed \(driverName) on the \(home) side, as its own settings say")
            update { $0.placed.append(Placed(id: id, name: n.name, edge: home)) }
        } else if settings.learnt[driverName] != home {
            update { $0.learnt[driverName] = home }
        }
    }

    // ---- this Mac driving others ----

    private func driverLink(_ id: UUID, _ up: Bool) {
        if up {
            guard let k = key else { central.disconnect(id); return }
            let d = DriverLink(crypto: LinkCrypto(key: k, isCentral: true), name: name) { [weak self] p in self?.central.send(p, to: id) }
            configure(d)
            d.readClipboard = { [weak self] in self?.readClipboard() }
            d.writeClipboard = { [weak self] in self?.writeClipboard($0) }
            d.onState = { [weak self, weak d] in if let d = d { self?.driverState(id, d) } }
            d.onReturn = { [weak self] along in self?.cameBack(id, along) }
            d.onDrop = { [weak self] in self?.central.disconnect(id) }
            drivers[id] = d
            d.onLink(true)
        } else if let d = drivers.removeValue(forKey: id) {
            d.onLink(false)
            if current?.ble == id { returnHome(at: nil) }
            onChange()
        }
    }

    /// A machine said who it is: keep it if it is placed (or this Mac learnt its side), else let it go so the
    /// machine it belongs to can have it, and leave it alone for a minute.
    private func driverState(_ id: UUID, _ d: DriverLink) {
        guard d.authenticated else { onChange(); return }
        let pid = d.peerId
        if let i = settings.placed.firstIndex(where: { $0.id == pid }) {
            if settings.placed[i].name != d.peerName { update { $0.placed[i].name = d.peerName } }
            nearby[pid] = (d.peerName, Date(), id)
            Log.info("linked to \(d.peerName): this Mac can drive it")
        } else if let side = settings.learnt[d.peerName] {
            Log.info("linked to \(d.peerName), placed on the \(side) side as it drove this Mac from there")
            nearby[pid] = (d.peerName, Date(), id)
            update {
                $0.placed.append(Placed(id: pid, name: d.peerName, edge: side))
                $0.learnt[d.peerName] = nil
            }
        } else {
            nearby[pid] = (d.peerName, Date(), id)
            resting[id] = Date().addingTimeInterval(60)
            Log.info("\(d.peerName) is nearby but not placed: let go")
            central.disconnect(id)
        }
        onChange()
    }

    func driver(for placedId: String) -> (UUID, DriverLink)? {
        drivers.first(where: { $0.value.authenticated && $0.value.peerId == placedId }).map { ($0.key, $0.value) }
    }

    private func cameBack(_ id: UUID, _ along: Double) {
        guard let c = current, c.ble == id else { return }
        let (x, y) = Placement.returnPoint(from: c.crossing.from, edge: c.crossing.edge, along: along,
                                           segment: c.crossing.segment, segments: c.crossing.segments)
        returnHome(at: CGPoint(x: x, y: y), tell: false)
    }

    private func returnHome(at p: CGPoint?, tell: Bool = true) {
        guard let c = current else { return }
        if tell { drivers[c.ble]?.leave() }
        current = nil
        let point = p ?? {
            let (x, y) = Placement.returnPoint(from: c.crossing.from, edge: c.crossing.edge, along: c.crossing.along,
                                               segment: c.crossing.segment, segments: c.crossing.segments)
            return CGPoint(x: x, y: y)
        }()
        capture.goLocal(at: point)
        Log.info("back on this Mac")
        onChange()
    }

    // ---- input ----

    /// From the event tap. True swallows the event.
    private func input(_ i: Capture.Input) -> Bool {
        if let c = current {
            guard let d = drivers[c.ble] else { returnHome(at: nil); return true }
            switch i {
            case .move(_, _, let dx, let dy, _): d.motion(dx, dy)
            case .button(let b, let down): d.button(b, down: down)
            case .wheel(let dy, let dx):
                if dy != 0 { d.wheel(dy, horizontal: false) }
                if dx != 0 { d.wheel(dx, horizontal: true) }
            case .key(let code, let down, let text, let dead):
                if dead { deadKeys.insert(code); return true }
                if !down && deadKeys.remove(code) != nil { return true }
                d.key(macCode: code, down: down, text: text)
                if code == 0x39 { d.key(macCode: code, down: false) }   // Caps Lock: one press per toggle
            case .escape: returnHome(at: nil)
            }
            return true
        }
        guard case .move(let x, let y, let dx, let dy, let dragging) = i else { return false }
        // Moved by hand while another machine drives this Mac: carry on from where the pointer is now.
        for s in screens.values where s.active { s.syncPosition(x, y) }
        guard !dragging, !locked, settings.mayControlOthers, !screens.values.contains(where: { $0.active }) else { return false }
        let ds = MacInjector.activeDisplays()
        let placed = settings.placed.filter { driver(for: $0.id) != nil }
        guard let c = Placement.crossing(displays: ds, placed: placed, px: x, py: y, dx: dx, dy: dy) else {
            push = (0, 0, "")
            return false
        }
        // Push against the edge (30 points within 0.4 s, as on Windows) so the pointer does not slip over.
        let now = ProcessInfo.processInfo.systemUptime
        if push.id != c.id || now - push.since > 0.4 { push = (0, now, c.id) }
        push.amount += abs(c.edge.horizontal ? dx : dy)
        guard push.amount >= settings.pushPoints, let (ble, d) = driver(for: c.id) else { return false }
        push = (0, 0, "")
        current = (ble, c)
        capture.goRemote()
        d.enter(along: c.along, travel: c.edge)
        Log.info("over to \(d.peerName)")
        onChange()
        return true
    }

    private var deadKeys: Set<UInt16> = []

    private func tick() {
        for d in drivers.values { d.tick() }
        for s in screens.values { s.tick() }
        resting = resting.filter { $0.value > Date() }
    }

    // ---- for the menu and the window ----

    var statusLines: [String] {
        var l: [String] = []
        if settings.passphrase.isEmpty { return ["No passphrase yet: open Settings"] }
        if !capture.running { l.append("Waiting for permission (Accessibility, Input Monitoring)") }
        if bluetoothState != "on" { l.append(bluetoothState.prefix(1).uppercased() + bluetoothState.dropFirst()) }
        if let c = current, let d = drivers[c.ble] { l.append("Controlling \(d.peerName) (⌃⌥⎋ comes back)") }
        for s in screens.values where s.active { l.append("Controlled by \(s.driverName)") }
        let out = drivers.values.filter { $0.authenticated }.map { $0.peerName }
        let inn = screens.values.filter { $0.authenticated }.map { $0.driverName }
        if !out.isEmpty { l.append("Can control: " + out.sorted().joined(separator: ", ")) }
        if !inn.isEmpty { l.append("Can be controlled by: " + inn.sorted().joined(separator: ", ")) }
        if out.isEmpty && inn.isEmpty { l.append("Not linked to any computer yet") }
        return l
    }

    var anyLinked: Bool { drivers.values.contains { $0.authenticated } || screens.values.contains { $0.authenticated } }

    func isLinked(_ placedId: String) -> Bool { driver(for: placedId) != nil }
}
