// swift-tools-version:5.7
import PackageDescription

let package = Package(
    name: "Glissando",
    platforms: [.macOS(.v10_15)],
    targets: [
        // The protocol, the crypto and the state machines: no AppKit, no Bluetooth, so they test anywhere.
        .target(name: "GlissandoCore", path: "Sources/GlissandoCore"),
        // The menu-bar app: CoreBluetooth, the event tap, injection, the pasteboard and the windows.
        .executableTarget(name: "Glissando", dependencies: ["GlissandoCore"], path: "Sources/Glissando",
                          linkerSettings: [.linkedFramework("Carbon")]),
        .testTarget(name: "GlissandoCoreTests", dependencies: ["GlissandoCore"], path: "Tests/GlissandoCoreTests"),
    ]
)
