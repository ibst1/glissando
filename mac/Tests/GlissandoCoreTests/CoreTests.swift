import XCTest
@testable import GlissandoCore

final class CryptoTests: XCTestCase {
    // Vectors from pi/glissando_pi/crypto.py, which is checked against Protocol.cs both ways.
    let pass = "0123-4567-89AB-CDEF-GHJK-MNPQ"

    func testKeyDerivationMatchesPython() {
        XCTAssertEqual(KeyDerivation.key(passphrase: pass).hex,
                       "d0604b4590ec0b396395d377fc2b3b8a073147f0bce88dda76878a9ce983971e")
    }

    func testSessionKeyAndSealMatchPython() {
        let k = KeyDerivation.key(passphrase: pass)
        let s = KeyDerivation.sessionKey(k, centralNonce: Data(0..<16), peripheralNonce: Data(16..<32))
        XCTAssertEqual(s.hex, "6859d544083b04b90af458c1a80cda7a9e6d5148b2810fc6eb02ae4f190dd529")
        let central = Sealer(key: s, isCentral: true)
        let packet = central.seal(Data([4, 1, 0, 255, 255]), counter: 0x0102030405060708)
        XCTAssertEqual(packet.hex, "0102030405060708c841f2ba339728a2a1f4b0a7053d396a36ea15c0a8")
        let peripheral = Sealer(key: s, isCentral: false)
        XCTAssertEqual(peripheral.open(packet), Data([4, 1, 0, 255, 255]))
        XCTAssertNil(peripheral.open(packet), "a replay is refused")
    }

    func testPassphraseNormalize() {
        XCTAssertEqual(Passphrases.normalize(" 0123 4567 89ab cdef ghjk mnpq "), pass)
        XCTAssertEqual(Passphrases.normalize("o123-4567-89AB-CDEF-GHJK-MNPQ"), pass)
        XCTAssertEqual(Passphrases.normalize("  my own words  "), "my own words")
        XCTAssertEqual(Passphrases.normalize(Passphrases.generate()).count, 29)
    }
}

final class FakeInjector: Injector {
    var screens = [Display(id: 1, bounds: Rect(0, 0, 1440, 900))]
    var moves: [(Double, Double)] = []
    var keys: [(UInt16, Bool, Set<Keymap.Mod>)] = []
    var typed: [(String, Bool)] = []
    var buttons: [(UInt8, Bool)] = []
    func displays() -> [Display] { screens }
    func moveTo(_ x: Double, _ y: Double, dx: Double, dy: Double, buttons: Set<UInt8>, mods: Set<Keymap.Mod>) { moves.append((x, y)) }
    func button(_ b: UInt8, down: Bool, x: Double, y: Double, mods: Set<Keymap.Mod>) { buttons.append((b, down)) }
    func wheel(_ delta: Int, horizontal: Bool, mods: Set<Keymap.Mod>) {}
    func key(_ macCode: UInt16, down: Bool, repeat: Bool, mods: Set<Keymap.Mod>) { keys.append((macCode, down, mods)) }
    func type(_ text: String, macCode: UInt16, down: Bool, repeat: Bool) { typed.append((text, down)) }
}

/// A driver and a satellite wired back to back, as two Macs over Bluetooth.
final class Pair {
    var now = 100.0
    let inj = FakeInjector()
    var sat: SatelliteLink!
    var drv: DriverLink!
    var toSat: [Data] = [], toDrv: [Data] = []
    var satClip = "", drvClip = ""
    var written: [String] = []

    init(satPass: String = "pass phrase for both", drvPass: String = "pass phrase for both") {
        sat = SatelliteLink(crypto: LinkCrypto(key: KeyDerivation.key(passphrase: satPass), isCentral: false),
                            injector: inj, name: "Mac A", deviceId: Data([1, 2, 3, 4, 5, 6, 7, 8]),
                            clock: { [unowned self] in self.now }, send: { [unowned self] in self.toDrv.append($0) })
        drv = DriverLink(crypto: LinkCrypto(key: KeyDerivation.key(passphrase: drvPass), isCentral: true), name: "Mac B",
                         clock: { [unowned self] in self.now }, send: { [unowned self] in self.toSat.append($0) })
        sat.readClipboard = { [unowned self] in self.satClip }
        drv.readClipboard = { [unowned self] in self.drvClip }
        sat.writeClipboard = { [unowned self] in self.written.append("sat:" + $0) }
        drv.writeClipboard = { [unowned self] in self.written.append("drv:" + $0) }
    }

    func pump() {
        var n = 0
        while (!toSat.isEmpty || !toDrv.isEmpty) && n < 1000 {
            n += 1
            if !toSat.isEmpty { sat.onPacket(toSat.removeFirst()) }
            if !toDrv.isEmpty { drv.onPacket(toDrv.removeFirst()) }
        }
    }

    func link() {
        drv.onLink(true)
        sat.onLink(true)
        pump()
    }
}

final class LinkTests: XCTestCase {
    func testHandshakeBothWays() {
        let p = Pair()
        p.link()
        XCTAssertTrue(p.sat.authenticated)
        XCTAssertTrue(p.drv.authenticated)
        XCTAssertEqual(p.drv.peerName, "Mac A")
        XCTAssertEqual(p.drv.peerId, "0102030405060708")
        XCTAssertEqual(p.sat.driverName, "Mac B")
        XCTAssertTrue(p.drv.crypto.hasSession)
    }

    func testWrongPassphraseNeverLogsIn() {
        let p = Pair(drvPass: "another pass phrase")
        p.link()
        XCTAssertFalse(p.sat.authenticated)
        XCTAssertFalse(p.drv.authenticated)
    }

    func testEnterMoveReturnWithClipboard() {
        let p = Pair()
        p.link()
        var back: Double?
        var learnt: Dir?
        p.drv.onReturn = { back = $0 }
        p.sat.onEnter = { _, home in learnt = home }
        p.drvClip = "hello from B"
        p.drv.enter(along: 0.5, travel: .right)
        p.pump()
        XCTAssertTrue(p.sat.active)
        XCTAssertEqual(learnt, .left)
        XCTAssertEqual(p.written, ["sat:hello from B"])
        XCTAssertEqual(p.inj.moves.last!.0, 0)
        XCTAssertEqual(p.inj.moves.last!.1, 449.5, accuracy: 1)
        p.drv.motion(100, 0); p.drv.flush(force: true); p.pump()
        XCTAssertEqual(p.inj.moves.last!.0, 100)
        p.satClip = "copied on A ✓ åäö"
        p.now += 1
        p.drv.motion(-200, 0); p.drv.flush(force: true); p.pump()
        XCTAssertFalse(p.sat.active)
        XCTAssertFalse(p.drv.driving)
        XCTAssertEqual(back ?? -1, 0.5, accuracy: 0.01)
        XCTAssertEqual(p.written.last, "drv:copied on A ✓ åäö")
        // Not bounced back: the driver's clipboard now holds what came over.
        p.drvClip = "copied on A ✓ åäö"
        p.drv.enter(along: 0.5, travel: .right)
        p.pump()
        XCTAssertEqual(p.written.count, 2)
    }

    func testLongClipboardInChunks() {
        let p = Pair()
        p.link()
        p.drvClip = String(repeating: "ö", count: 1000)
        p.drv.enter(along: 0, travel: .left)
        p.pump()
        XCTAssertEqual(p.written, ["sat:" + p.drvClip])
    }

    func testKeysTextAndShortcuts() {
        let p = Pair()
        p.link()
        p.drv.enter(along: 0.5, travel: .right)
        p.pump()
        // Command+C on the driving Mac: Ctrl+C on the wire, Command+C here.
        p.drv.key(macCode: 0x37, down: true)
        p.drv.key(macCode: 0x08, down: true)
        p.drv.key(macCode: 0x08, down: false)
        p.drv.key(macCode: 0x37, down: false)
        // Option+2 types @: text, no Alt.
        p.drv.key(macCode: 0x3A, down: true)
        p.drv.key(macCode: 0x13, down: true, text: "@")
        p.drv.key(macCode: 0x13, down: false)
        p.drv.key(macCode: 0x3A, down: false)
        p.pump()
        XCTAssertEqual(p.inj.keys.first!.0, 0x08)
        XCTAssertEqual(p.inj.keys.first!.2, [.command])
        XCTAssertEqual(p.inj.typed.map { $0.0 }, ["@", "@"])
        XCTAssertEqual(p.inj.typed.map { $0.1 }, [true, false])
    }

    func testWindowsAltGrFakeCtrlIsDropped() {
        let p = Pair()
        p.link()
        p.drv.enter(along: 0.5, travel: .right)
        p.pump()
        // What a Windows PC sends for AltGr+2 on a Swedish keyboard: LCtrl, RAlt, then 2 with text "@".
        let s = p.sat!
        s.onPacket(p.drv.crypto.seal(Frame.key(vk: 0xA2, flags: KeyFlags.ctrl)))
        s.onPacket(p.drv.crypto.seal(Frame.key(vk: 0xA5, flags: KeyFlags.ctrl | KeyFlags.alt)))
        s.onPacket(p.drv.crypto.seal(Frame.key(vk: 0x32, flags: KeyFlags.ctrl | KeyFlags.alt, text: "@")))
        XCTAssertEqual(p.inj.typed.first?.0, "@")
        // Ctrl+A with the swap: Command+A.
        s.onPacket(p.drv.crypto.seal(Frame.key(vk: 0x32, flags: KeyFlags.up)))
        s.onPacket(p.drv.crypto.seal(Frame.key(vk: 0xA5, flags: KeyFlags.up)))
        s.onPacket(p.drv.crypto.seal(Frame.key(vk: 0xA2, flags: KeyFlags.up)))
        s.onPacket(p.drv.crypto.seal(Frame.key(vk: 0xA2, flags: KeyFlags.ctrl)))
        s.onPacket(p.drv.crypto.seal(Frame.key(vk: 0x41, flags: KeyFlags.ctrl, text: "\u{1}")))
        XCTAssertEqual(p.inj.keys.last!.0, 0x00)
        XCTAssertEqual(p.inj.keys.last!.2, [.command])
    }

    func testDriverSilenceReleases() {
        let p = Pair()
        p.link()
        p.drv.enter(along: 0.5, travel: .right)
        p.pump()
        p.now += 3
        p.sat.tick()
        XCTAssertFalse(p.sat.active)
    }
}

final class KeymapTests: XCTestCase {
    func testSwedishPunctuationRoundTrips() {
        for vk: UInt16 in [0xDC, 0xBB, 0xDB, 0xDD, 0xBA, 0xBF, 0xC0, 0xDE, 0xBD, 0xBC, 0xBE, 0xE2] {
            let mac = Keymap.macKey(vk: vk, layout: "se", iso: true)
            XCTAssertNotNil(mac, "vk \(vk)")
            XCTAssertEqual(Keymap.vk(macKey: mac!, layout: "se", iso: true, swap: true), vk)
        }
        XCTAssertEqual(Keymap.macKey(vk: 0xDC, layout: "se", iso: true), 0x0A, "§ is top left on an ISO Mac")
        XCTAssertEqual(Keymap.macKey(vk: 0xE2, layout: "se", iso: true), 0x32, "< > beside left Shift")
    }

    func testLettersDigitsArrows() {
        XCTAssertEqual(Keymap.macKey(vk: 0x41, layout: "us", iso: false), 0x00)
        XCTAssertEqual(Keymap.vk(macKey: 0x00, layout: "us", iso: false, swap: false), 0x41)
        XCTAssertEqual(Keymap.vk(macKey: 0x7B, layout: "se", iso: true, swap: true), 0x25)
        XCTAssertEqual(Keymap.vk(macKey: 0x37, layout: "se", iso: true, swap: true), 0xA2)
        XCTAssertEqual(Keymap.vk(macKey: 0x37, layout: "se", iso: true, swap: false), 0x5B)
        XCTAssertEqual(Keymap.layout(inputSourceId: "com.apple.keylayout.Swedish-Pro"), "se")
    }
}

final class PlacementTests: XCTestCase {
    let displays = [Display(id: 1, bounds: Rect(0, 0, 1440, 900)), Display(id: 2, bounds: Rect(1440, 0, 1920, 1080))]

    func testCrossesOnlyAtAnOuterSideWithAMachine() {
        let placed = [Placed(id: "a", name: "PC", edge: .right), Placed(id: "b", name: "Mac", edge: .left)]
        // The side between the two displays is no crossing.
        XCTAssertNil(Placement.crossing(displays: displays, placed: placed, px: 1439, py: 100, dx: 5, dy: 0))
        let c = Placement.crossing(displays: displays, placed: placed, px: 3359, py: 540, dx: 5, dy: 0)
        XCTAssertEqual(c?.id, "a")
        XCTAssertEqual(c?.along ?? -1, 0.5, accuracy: 0.01)
        XCTAssertEqual(Placement.crossing(displays: displays, placed: placed, px: 0, py: 10, dx: -3, dy: 0)?.id, "b")
        XCTAssertNil(Placement.crossing(displays: displays, placed: placed, px: 0, py: 10, dx: 3, dy: 0))
    }

    func testTwoMachinesShareASide() {
        let placed = [Placed(id: "a", name: "A", edge: .up), Placed(id: "b", name: "B", edge: .up)]
        let r = displays[0].bounds
        XCTAssertEqual(Placement.crossing(displays: [displays[0]], placed: placed, px: 100, py: 0, dx: 0, dy: -2)?.id, "a")
        let c = Placement.crossing(displays: [displays[0]], placed: placed, px: 1300, py: 0, dx: 0, dy: -2)
        XCTAssertEqual(c?.id, "b")
        let (x, y) = Placement.returnPoint(from: r, edge: .up, along: c!.along, segment: c!.segment, segments: c!.segments)
        XCTAssertEqual(x, 1300, accuracy: 2)
        XCTAssertEqual(y, 1)
    }
}
