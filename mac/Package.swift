// swift-tools-version:6.0
//
// Undertone is two pieces:
//   - UndertoneCore: plain Swift logic (prompts, transcript, context search, streaming
//     parsers). No Apple-only frameworks, so its tests also run on Linux.
//   - Undertone: the Mac app itself (audio, speech, windows, shortcuts).
//     It is only added when building on a Mac.

import PackageDescription

var products: [Product] = [
    .library(name: "UndertoneCore", targets: ["UndertoneCore"]),
]

var targets: [Target] = [
    .target(
        name: "UndertoneCore",
        path: "Sources/UndertoneCore"
    ),
    .testTarget(
        name: "UndertoneCoreTests",
        dependencies: ["UndertoneCore"],
        path: "Tests/UndertoneCoreTests"
    ),
]

#if os(macOS)
products.append(.executable(name: "Undertone", targets: ["Undertone"]))
targets.append(
    .executableTarget(
        name: "Undertone",
        dependencies: ["UndertoneCore"],
        path: "Sources/Undertone",
        linkerSettings: [
            // Embed Info.plist in the binary so the microphone and speech
            // permission texts work even when run straight from `swift run`.
            .unsafeFlags([
                "-Xlinker", "-sectcreate",
                "-Xlinker", "__TEXT",
                "-Xlinker", "__info_plist",
                "-Xlinker", Context.packageDirectory + "/Resources/Info.plist",
            ]),
        ]
    )
)
#endif

let package = Package(
    name: "Undertone",
    platforms: [.macOS("26.0")],
    products: products,
    targets: targets,
    swiftLanguageModes: [.v5]
)
