import AppKit
import GlissandoCore

/// The one window: the passphrase, where the other computers stand (drag them), and a few switches.
final class SettingsWindow: NSObject, NSWindowDelegate {
    private let engine: Engine
    private let window: NSWindow
    private let pass = NSTextField()
    private let screensView: ScreensView
    private let status = NSTextField(wrappingLabelWithString: "")
    private var boxes: [(NSButton, WritableKeyPath<Settings, Bool>)] = []

    init(engine: Engine) {
        self.engine = engine
        window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 660, height: 640),
                          styleMask: [.titled, .closable, .miniaturizable], backing: .buffered, defer: false)
        screensView = ScreensView(engine: engine)
        super.init()
        window.title = "Glissando"
        window.isReleasedWhenClosed = false
        window.delegate = self
        build()
        window.center()
    }

    func show() {
        refresh()
        window.makeKeyAndOrderFront(nil)
    }

    private func label(_ s: String, bold: Bool = false) -> NSTextField {
        let l = NSTextField(wrappingLabelWithString: s)
        if bold { l.font = .boldSystemFont(ofSize: NSFont.systemFontSize) }
        return l
    }

    private func build() {
        let v = window.contentView!
        var y = 600.0
        func place(_ view: NSView, x: Double = 20, w: Double = 620, h: Double = 22) {
            view.frame = NSRect(x: x, y: y, width: w, height: h)
            v.addSubview(view)
        }

        place(label("Passphrase", bold: true))
        y -= 28
        pass.placeholderString = "The same passphrase as on your other Glissando computers"
        pass.stringValue = engine.settings.passphrase
        place(pass, w: 400, h: 24)
        let use = NSButton(title: "Use", target: self, action: #selector(usePassphrase))
        place(use, x: 425, w: 80, h: 26)
        let gen = NSButton(title: "New…", target: self, action: #selector(newPassphrase))
        place(gen, x: 510, w: 90, h: 26)
        y -= 26
        place(label("Copy it from a computer that already uses Glissando, or make a new one here and type it there."), h: 18)

        y -= 36
        place(label("Screens", bold: true))
        y -= 318
        place(screensView, h: 310)
        screensView.wantsLayer = true
        y -= 50
        place(label("Drag a computer to the side of your screens where it stands, or onto the shelf to stop using it. "
                    + "Computers turn up on the shelf when they are near and use the same passphrase. A Windows PC needs "
                    + "\"Other Glissando PCs may add this PC as a screen\" ticked to be controlled from here, and this Mac "
                    + "added on its Screens tab to control this Mac."), h: 48)

        y -= 30
        let opts: [(String, WritableKeyPath<Settings, Bool>)] = [
            ("Share the clipboard (text)", \.syncClipboard),
            ("Ctrl on a PC works as ⌘ here, and ⌘ here as Ctrl there", \.swapCommand),
            ("Other computers may control this Mac", \.mayBeControlled),
            ("This Mac may control other computers", \.mayControlOthers),
            ("Start Glissando when I log in", \.startAtLogin),
        ]
        for (i, (t, k)) in opts.enumerated() {
            let b = NSButton(checkboxWithTitle: t, target: self, action: #selector(toggled(_:)))
            b.tag = i
            place(b, w: 620, h: 20)
            boxes.append((b, k))
            y -= 22
        }
        y -= 40
        place(status, h: 56)
    }

    func refresh() {
        for (b, k) in boxes { b.state = engine.settings[keyPath: k] ? .on : .off }
        status.stringValue = engine.statusLines.joined(separator: "\n")
        screensView.needsDisplay = true
    }

    @objc private func usePassphrase() {
        let p = Passphrases.normalize(pass.stringValue)
        guard Passphrases.isStrong(p) else {
            let a = NSAlert()
            a.messageText = "That passphrase is too short"
            a.informativeText = "Use one made by Glissando (New…), or at least \(Passphrases.minCustomLength) characters."
            a.beginSheetModal(for: window)
            return
        }
        pass.stringValue = p
        engine.update { $0.passphrase = p }
        Log.info("passphrase set")
    }

    @objc private func newPassphrase() {
        let a = NSAlert()
        a.messageText = "Make a new passphrase?"
        a.informativeText = "All your other Glissando computers then need the new one too."
        a.addButton(withTitle: "Make one")
        a.addButton(withTitle: "Cancel")
        a.beginSheetModal(for: window) { [weak self] r in
            guard r == .alertFirstButtonReturn, let self = self else { return }
            self.pass.stringValue = Passphrases.generate()
            self.usePassphrase()
        }
    }

    @objc private func toggled(_ b: NSButton) {
        let k = boxes[b.tag].1
        let on = b.state == .on
        engine.update { $0[keyPath: k] = on }
        if k == \Settings.startAtLogin { LoginItem.set(on) }
    }
}

/// This Mac's displays, as macOS arranges them, with the other computers beside them; drag to place.
final class ScreensView: NSView {
    private let engine: Engine
    private var drag: (id: String, name: String, at: NSPoint, offset: NSSize)?
    private let boxSize = NSSize(width: 92, height: 46)
    private let shelfHeight = 64.0

    init(engine: Engine) {
        self.engine = engine
        super.init(frame: .zero)
    }

    required init?(coder: NSCoder) { fatalError() }

    override var isFlipped: Bool { true }   // y down, as display coordinates

    // ---- geometry ----

    private struct Laid { var display: Display; var rect: NSRect }

    private func arrangement() -> [Laid] {
        let ds = MacInjector.activeDisplays()
        let all = Rect.union(ds.map { $0.bounds })
        let area = NSRect(x: boxSize.width + 16, y: boxSize.height + 16, width: bounds.width - 2 * (boxSize.width + 16),
                          height: bounds.height - shelfHeight - 2 * (boxSize.height + 16))
        let scale = min(area.width / CGFloat(all.w), area.height / CGFloat(all.h))
        let ox = area.midX - CGFloat(all.w) * scale / 2, oy = area.midY - CGFloat(all.h) * scale / 2
        return ds.map { d in
            Laid(display: d, rect: NSRect(x: ox + CGFloat(d.bounds.x - all.x) * scale, y: oy + CGFloat(d.bounds.y - all.y) * scale,
                                          width: CGFloat(d.bounds.w) * scale, height: CGFloat(d.bounds.h) * scale))
        }
    }

    /// The outer sides of the displays: (display, side, its line in view coordinates).
    private func sides(_ laid: [Laid]) -> [(Laid, Dir)] {
        var out: [(Laid, Dir)] = []
        for l in laid {
            for d in Dir.allCases {
                let b = l.display.bounds
                let probe: (Double, Double)
                switch d {
                case .left: probe = (b.x - 1, b.y + b.h / 2)
                case .right: probe = (b.maxX + 1, b.y + b.h / 2)
                case .up: probe = (b.x + b.w / 2, b.y - 1)
                case .down: probe = (b.x + b.w / 2, b.maxY + 1)
                }
                if !laid.contains(where: { $0.display.bounds.contains(probe.0, probe.1) }) { out.append((l, d)) }
            }
        }
        return out
    }

    /// Where each placed computer's box goes.
    private func placedBoxes(_ laid: [Laid]) -> [(Placed, NSRect)] {
        let outer = sides(laid)
        // Each machine beside its display (or, for "whichever display", the one furthest out that way).
        var groups: [String: (Laid, Dir, [Placed])] = [:]
        var order: [String] = []
        for p in engine.settings.placed {
            let l = outer.first(where: { $0.0.display.id == p.display && $0.1 == p.edge })?.0 ?? sideOwner(laid, p.edge)
            guard let at = l else { continue }
            let k = "\(at.display.id)-\(p.edge.rawValue)"
            if groups[k] == nil { groups[k] = (at, p.edge, []); order.append(k) }
            groups[k]!.2.append(p)
        }
        var out: [(Placed, NSRect)] = []
        for k in order {
            let (l, side, here) = groups[k]!
            for (i, p) in here.enumerated() {
                let n = CGFloat(here.count), r = l.rect
                let w = boxSize.width, h = boxSize.height
                let rect: NSRect
                switch side {
                case .left, .right:
                    let cy = r.minY + r.height * (CGFloat(i) + 0.5) / n
                    rect = NSRect(x: side == .left ? r.minX - w - 8 : r.maxX + 8, y: cy - h / 2, width: w, height: h)
                case .up, .down:
                    let cx = r.minX + r.width * (CGFloat(i) + 0.5) / n
                    rect = NSRect(x: cx - w / 2, y: side == .up ? r.minY - h - 8 : r.maxY + 8, width: w, height: h)
                }
                out.append((p, rect))
            }
        }
        return out
    }

    /// For a machine placed at "whichever display has that side": the display drawn with it (the one furthest out).
    private func sideOwner(_ laid: [Laid], _ side: Dir) -> Laid? {
        let candidates = sides(laid).filter { $0.1 == side }.map { $0.0 }
        switch side {
        case .left: return candidates.min { $0.rect.minX < $1.rect.minX }
        case .right: return candidates.max { $0.rect.maxX < $1.rect.maxX }
        case .up: return candidates.min { $0.rect.minY < $1.rect.minY }
        case .down: return candidates.max { $0.rect.maxY < $1.rect.maxY }
        }
    }

    private var shelf: NSRect { NSRect(x: 0, y: bounds.height - shelfHeight, width: bounds.width, height: shelfHeight) }

    private func shelfBoxes() -> [(String, String, NSRect)] {
        let placedIds = Set(engine.settings.placed.map { $0.id })
        let items = engine.nearby.filter { !placedIds.contains($0.key) }.sorted { $0.value.name < $1.value.name }
        return items.enumerated().map { i, e in
            (e.key, e.value.name, NSRect(x: 10 + CGFloat(i) * (boxSize.width + 10), y: shelf.minY + 10, width: boxSize.width, height: boxSize.height))
        }
    }

    // ---- drawing ----

    override func draw(_ dirty: NSRect) {
        NSColor.windowBackgroundColor.setFill()
        bounds.fill()
        let laid = arrangement()
        for (i, l) in laid.enumerated() {
            NSColor.systemBlue.withAlphaComponent(0.25).setFill()
            NSColor.systemBlue.setStroke()
            let p = NSBezierPath(rect: l.rect.insetBy(dx: 1, dy: 1))
            p.fill(); p.stroke()
            text(laid.count > 1 ? "This Mac \(i + 1)" : "This Mac", in: l.rect, color: .labelColor)
        }
        for (p, r) in placedBoxes(laid) where drag?.id != p.id {
            box(p.name, r, linked: engine.isLinked(p.id))
        }
        NSColor.quaternaryLabelColor.setFill()
        shelf.fill()
        let onShelf = shelfBoxes()
        if onShelf.isEmpty && drag == nil {
            text("Nearby computers with the same passphrase appear here", in: shelf, color: .secondaryLabelColor)
        }
        for (id, name, r) in onShelf where drag?.id != id { box(name, r, linked: false) }
        if let d = drag {
            box(d.name, NSRect(origin: NSPoint(x: d.at.x - d.offset.width, y: d.at.y - d.offset.height), size: boxSize), linked: false)
        }
    }

    private func box(_ name: String, _ r: NSRect, linked: Bool) {
        (linked ? NSColor.systemGreen.withAlphaComponent(0.35) : NSColor.systemGray.withAlphaComponent(0.3)).setFill()
        let p = NSBezierPath(roundedRect: r, xRadius: 5, yRadius: 5)
        p.fill()
        (linked ? NSColor.systemGreen : NSColor.systemGray).setStroke()
        p.stroke()
        text(name, in: r.insetBy(dx: 4, dy: 2), color: .labelColor)
    }

    private func text(_ s: String, in r: NSRect, color: NSColor) {
        let style = NSMutableParagraphStyle()
        style.alignment = .center
        style.lineBreakMode = .byTruncatingTail
        let attrs: [NSAttributedString.Key: Any] = [.font: NSFont.systemFont(ofSize: 11), .foregroundColor: color, .paragraphStyle: style]
        let h = (s as NSString).boundingRect(with: NSSize(width: r.width, height: r.height), options: [.usesLineFragmentOrigin], attributes: attrs).height
        (s as NSString).draw(with: NSRect(x: r.minX, y: r.midY - h / 2, width: r.width, height: h),
                             options: [.usesLineFragmentOrigin, .truncatesLastVisibleLine], attributes: attrs)
    }

    // ---- dragging ----

    private func hit(_ pt: NSPoint) -> (String, String, NSRect)? {
        for (p, r) in placedBoxes(arrangement()) where r.contains(pt) { return (p.id, p.name, r) }
        for b in shelfBoxes() where b.2.contains(pt) { return b }
        return nil
    }

    override func mouseDown(with e: NSEvent) {
        let pt = convert(e.locationInWindow, from: nil)
        guard let (id, name, r) = hit(pt) else { return }
        drag = (id, name, pt, NSSize(width: pt.x - r.minX, height: pt.y - r.minY))
    }

    override func mouseDragged(with e: NSEvent) {
        guard drag != nil else { return }
        drag!.at = convert(e.locationInWindow, from: nil)
        needsDisplay = true
    }

    override func mouseUp(with e: NSEvent) {
        guard let d = drag else { return }
        drag = nil
        let pt = convert(e.locationInWindow, from: nil)
        if shelf.contains(pt) {
            engine.update { $0.placed.removeAll { $0.id == d.id } }
        } else if let (display, side) = nearestSide(pt) {
            engine.update { s in
                let name = s.placed.first(where: { $0.id == d.id })?.name ?? d.name
                s.placed.removeAll { $0.id == d.id }
                s.placed.append(Placed(id: d.id, name: name, edge: side, display: display))
            }
            Log.info("placed \(d.name) on the \(side) side")
        }
        needsDisplay = true
    }

    private func nearestSide(_ pt: NSPoint) -> (UInt32, Dir)? {
        let laid = arrangement()
        var best: (UInt32, Dir, CGFloat)?
        for (l, side) in sides(laid) {
            let r = l.rect
            let dist: CGFloat
            switch side {
            case .left: dist = hypot(max(0, pt.x - r.minX) + max(0, r.minX - pt.x), max(0, r.minY - pt.y, pt.y - r.maxY))
            case .right: dist = hypot(abs(pt.x - r.maxX), max(0, r.minY - pt.y, pt.y - r.maxY))
            case .up: dist = hypot(abs(pt.y - r.minY), max(0, r.minX - pt.x, pt.x - r.maxX))
            case .down: dist = hypot(abs(pt.y - r.maxY), max(0, r.minX - pt.x, pt.x - r.maxX))
            }
            if best == nil || dist < best!.2 { best = (laid.count == 1 ? 0 : l.display.id, side, dist) }
        }
        return best.map { ($0.0, $0.1) }
    }

    override func rightMouseDown(with e: NSEvent) {
        let pt = convert(e.locationInWindow, from: nil)
        guard let (p, _) = placedBoxes(arrangement()).first(where: { $0.1.contains(pt) }) else { return }
        let m = NSMenu()
        let i = NSMenuItem(title: "Stop using \(p.name) from here", action: #selector(remove(_:)), keyEquivalent: "")
        i.representedObject = p.id
        i.target = self
        m.addItem(i)
        NSMenu.popUpContextMenu(m, with: e, for: self)
    }

    @objc private func remove(_ i: NSMenuItem) {
        guard let id = i.representedObject as? String else { return }
        engine.update { $0.placed.removeAll { $0.id == id } }
    }
}
