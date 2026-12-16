// swift-tools-version:5.9
import PackageDescription

// RecordSkillsCore: pure logic (Foundation + CryptoKit only). RecordSkills: the app executable (AppKit, capture, UI).
let package = Package(
    name: "RecordSkills",
    platforms: [.macOS(.v14)],
    products: [
        .executable(name: "RecordSkills", targets: ["RecordSkills"]),
        .library(name: "RecordSkillsCore", targets: ["RecordSkillsCore"]),
    ],
    targets: [
        .target(
            name: "RecordSkillsCore",
            path: "Sources/RecordSkillsCore",
            linkerSettings: [
                .linkedFramework("CryptoKit"),
            ]
        ),
        .executableTarget(
            name: "RecordSkills",
            dependencies: ["RecordSkillsCore"],
            path: "Sources/RecordSkills",
            linkerSettings: [
                .linkedFramework("ScreenCaptureKit"),
                .linkedFramework("AVFoundation"),
                .linkedFramework("CoreMedia"),
                .linkedFramework("CoreVideo"),
                .linkedFramework("AppKit"),
                .linkedFramework("CoreGraphics"),
                .linkedFramework("VideoToolbox"),
                .linkedFramework("QuartzCore"),
                .linkedFramework("SystemConfiguration"),
            ]
        ),
    ]
)
