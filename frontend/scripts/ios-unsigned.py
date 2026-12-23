"""Unsigned, test-only Capacitor build. Run from frontend on a clean macOS runner."""
import json
import os
from pathlib import Path
import plistlib
import re
from tempfile import TemporaryDirectory
import sys
from xml.etree import ElementTree

import ios_preflight as gate
from ios_preflight import PROJECT, digest, regular, require, run

IOS = Path("ios")
TARGET = IOS / "App/App"
PACKAGE = "App/CapApp-SPM/Package.swift"
PBX = "App/App.xcodeproj/project.pbxproj"
PLIST = "App/App/Info.plist"
CLI = Path("node_modules/@capacitor/cli")
PRIVACY = "App/App/PrivacyInfo.xcprivacy"
PACKAGE_SHA = "d71ed7c2f7ed8ca0543f70e788ee3fefe06bec571663ec098f0e08c19c73e9cb"
APP_ID = "az.qrlog.app.dev"
APP_NAME = "QRLog Test"
API = "https://api-test.qrlog.az"
PORTRAIT = ["UIInterfaceOrientationPortrait"]
ICON = "App/App/Assets.xcassets/AppIcon.appiconset/AppIcon-512@2x.png"
LAUNCH = "App/App/Base.lproj/LaunchScreen.storyboard"
INTRO = "QRLog-Winter-Intro.png"
ICON_SHA = "2d978d758ee9381a914223158152dc3731889c50e3198c9d5ba091becd8bfab5"
INTRO_SHA = "ea0c592275a3f74367595cf7b0aadba4df83289a883ab50b3c81159bcb9e89dc"
CAP_CONFIG = {
    "appId": APP_ID, "appName": APP_NAME, "webDir": "dist",
    "ios": {"contentInset": "never", "backgroundColor": "#77BDFF",
            "webContentsDebuggingEnabled": False, "includePlugins": []},
    "plugins": {"SystemBars": {"style": "LIGHT"}},
    "packageClassList": [],
}
SOURCES = (
    PBX, PLIST, PRIVACY, PACKAGE, "debug.xcconfig",
    "App/CapApp-SPM/Sources/CapApp-SPM/CapApp-SPM.swift",
    "App/App/AppDelegate.swift",
    LAUNCH,
    "App/App/Base.lproj/Main.storyboard",
    "App/App/Assets.xcassets/Contents.json",
    "App/App/Assets.xcassets/AppIcon.appiconset/Contents.json",
    ICON, INTRO, "winter-start.js",
)


def web_hashes(root):
    require(root.is_dir() and not root.is_symlink(), "Missing web directory")
    hashes = {}
    api_in_js = False
    for path in root.rglob("*"):
        require(not path.is_symlink(), "Linked web content")
        if path.is_dir():
            continue
        name = path.relative_to(root).as_posix()
        data = regular(path)
        require(b"api.qrlog.az" not in data and b"localhost:5103" not in data
                and not re.search(rb"az\.qrlog\.app(?!\.dev\b)", data), "Non-test web content")
        if path.suffix == ".js" and API.encode() in data:
            api_in_js = True
        hashes[name] = digest(data)
    require(api_in_js and API.encode() in regular(root / "index.html"), "Test API missing")
    require(json.loads(regular(root / "qrlog-profile.json")) == {"profile": "test", "apiOrigin": API},
            "Invalid profile stamp")
    return hashes


def check_copy(target, expected):
    require(json.loads(regular(target / "capacitor.config.json")) == CAP_CONFIG,
            "Unexpected Capacitor identity, server or plugin configuration")
    # The plugin-free CLI adds precisely two empty Cordova compatibility files.
    require(web_hashes(target / "public") == expected, "Copied web files differ from the verified build")


def check_info(info):
    require(info.get("CFBundleDisplayName") == APP_NAME, "Expected QRLog Test")
    require(info.get("UILaunchStoryboardName") == "LaunchScreen"
            and info.get("UIStatusBarStyle") == "UIStatusBarStyleDarkContent", "Invalid launch settings")
    orientations = {key: value for key, value in info.items() if key.startswith("UISupportedInterfaceOrientations")}
    require(orientations == {"UISupportedInterfaceOrientations": PORTRAIT}, "Expected portrait only")
    for key in ("NSCameraUsageDescription", "NSLocationWhenInUseUsageDescription"):
        value = info.get(key)
        require(isinstance(value, str) and value.strip(), f"Missing {key}")
    # The app encrypts nothing itself, it only uses the HTTPS of iOS. Without this answer every build waits for it.
    require(info.get("ITSAppUsesNonExemptEncryption") is False, "Missing encryption answer")
    require(not any(key.startswith(("NSMicrophone", "NSLocationAlways")) for key in info)
            and "location" not in info.get("UIBackgroundModes", []), "Unexpected microphone or background location")


def check_project(project):
    # Check the four source configurations even when only Release is compiled.
    configs = re.findall(r"isa = XCBuildConfiguration;.*?buildSettings = \{(.*?)\};\s*name = (\w+);",
                         project, re.S)
    found = []
    for settings, name in configs:
        target = "INFOPLIST_FILE" in settings
        found.append((target, name))
        required = {"IPHONEOS_DEPLOYMENT_TARGET": "15.4", "TARGETED_DEVICE_FAMILY": "1"}
        if target:
            required.update(INFOPLIST_FILE="App/Info.plist", PRODUCT_BUNDLE_IDENTIFIER=APP_ID)
        for key, value in required.items():
            matches = re.findall(rf"^\s*{key}\s*=\s*([^;]+);", settings, re.M)
            require(matches == [value], f"Invalid {name} {key}")
    require(sorted(found) == [(False, "Debug"), (False, "Release"), (True, "Debug"), (True, "Release")],
            "Expected project and App Debug/Release settings")
    resources = re.search(r"isa = PBXResourcesBuildPhase;.*?files = \((.*?)\);", project, re.S)
    require(resources and "PrivacyInfo.xcprivacy in Resources" in resources[1], "Missing privacy resource")


def check_manifest(manifest):
    entries = manifest.get("NSPrivacyCollectedDataTypes", [])
    types = {item["NSPrivacyCollectedDataType"] for item in entries}
    require(manifest.get("NSPrivacyTracking") is False and len(types) == len(entries)
            and all("NSPrivacyCollectedDataType" + name in types for name in
                    ("PreciseLocation", "PhotosorVideos", "UserID", "DeviceID", "SensitiveInfo")),
            "Invalid app privacy manifest")
    for item in entries:
        require(type(item.get("NSPrivacyCollectedDataTypeLinked")) is bool
                and item.get("NSPrivacyCollectedDataTypeTracking") is False
                and item.get("NSPrivacyCollectedDataTypePurposes"), "Incomplete privacy declaration")


def check_brand(root):
    icon = regular(root / ICON)
    catalog = json.loads(regular((root / ICON).with_name("Contents.json")))
    require(catalog["images"] == [{"filename": Path(ICON).name, "size": "1024x1024",
                                   "idiom": "universal", "platform": "ios"}], "Incorrect app icon reference")
    # Pin the original 1024px RGB PNG from the approved V3 archive, without re-encoding.
    require(icon[16:26] == bytes.fromhex("00000400 00000400 08 02") and digest(icon) == ICON_SHA,
            "Invalid or unreviewed 1024px RGB icon")
    require(digest(regular(root / INTRO)) == INTRO_SHA, "Unexpected winter art")
    launch = ElementTree.fromstring(regular(root / LAUNCH))
    sky = launch.find(".//viewController/view/color[@key='backgroundColor']")
    require(launch.get("launchScreen") == "YES" and sky is not None and sky.get("customColorSpace") == "sRGB"
            and [round(float(sky.get(key)) * 255) for key in ("red", "green", "blue", "alpha")] == [119, 189, 255, 255]
            and launch.find(".//imageView") is None and launch.find(".//image") is None, "Expected a static sky launch")
    require(not ((root / ICON).parents[1] / "Splash.imageset/Contents.json").exists(), "Unexpected stock splash")


def check_sources(root):
    for name in SOURCES:
        require((root / name).is_file(), f"Missing native source: ios/{name}")
    check_project(regular(root / PBX).decode())
    check_brand(root)
    info = plistlib.loads(regular(root / PLIST))
    check_info(info)
    require(info.get("CFBundleIdentifier") == "$(PRODUCT_BUNDLE_IDENTIFIER)", "Expected build setting for bundle ID")
    check_manifest(plistlib.loads(regular(root / PRIVACY)))
    # Keep the exact, plugin-free CLI-generated package from the reviewed first build.
    require(digest(regular(root / PACKAGE).replace(b"\r\n", b"\n")) == PACKAGE_SHA,
            "Expected exactly Capacitor SPM 8.4.2")


def tracked_sources():
    names = run("List tracked iOS files", "git", "ls-files", "-z", "--", "ios").decode().split("\0")
    paths = {Path(name) for name in names if name}
    for name in SOURCES:
        require(IOS / name in paths, f"Untracked native source: ios/{name}")
    return {path: digest(regular(path)) for path in paths}


def reviewed_source():
    check_sources(IOS)
    require(digest(regular(IOS / PBX).replace(b"\r\n", b"\n")) == gate.PBX_SHA256,
            "App build phases or settings need review")
    gate.validate_lock(regular(gate.LOCK))
    tracked = tracked_sources()
    require(set(tracked) == {IOS / name for name in (*SOURCES, ".gitignore")} | {gate.LOCK},
            "Unreviewed native sources or missing tracked lock")
    return tracked


def check_sdk_manifests(app):
    # The app manifest cannot stand in for either of these SwiftPM dependencies.
    for sdk in ("Capacitor", "Cordova"):
        names = {sdk + ".framework", sdk + ".bundle"}
        if sdk == "Cordova":
            names.add("CapacitorCordova.bundle")
        manifests = [path for path in app.rglob("PrivacyInfo.xcprivacy") if path.parent.name in names]
        require(manifests, f"Missing {sdk} SDK privacy manifest in App.app")
        for path in manifests:
            require(isinstance(plistlib.loads(regular(path)), dict), f"Invalid {sdk} SDK manifest")


def check_common_product(app, expected):
    info = plistlib.loads(regular(app / "Info.plist"))
    require(info["CFBundleIdentifier"] == APP_ID,
            "Product identity mismatch")
    require(info["UIDeviceFamily"] == [1] and info["MinimumOSVersion"] == "15.4",
            "Invalid product device family or minimum iOS")
    check_info(info)
    original = plistlib.loads(regular(IOS / PLIST))
    for key in ("NSCameraUsageDescription", "NSLocationWhenInUseUsageDescription"):
        require(info[key] == original[key], f"Product changed {key}")
    require(plistlib.loads(regular(app / "PrivacyInfo.xcprivacy")) == plistlib.loads(regular(IOS / PRIVACY)),
            "Product privacy manifest mismatch")
    check_sdk_manifests(app)
    require(info["CFBundleExecutable"] == "App" and (app / "App").is_file(), "Missing app executable")
    check_copy(app, expected)
    return info


def check_product(app, expected):
    check_common_product(app, expected)
    for path in (app / "_CodeSignature", app / "embedded.mobileprovision"):
        require(not path.exists() and not path.is_symlink(), "Unexpected signing output")


def build_settings(project, temp, configuration):
    args = [*project, "-scheme", "App", "-configuration", configuration, "-destination", "generic/platform=iOS",
            "-derivedDataPath", str(temp / "DerivedData"), "CODE_SIGNING_ALLOWED=NO"]
    rows = json.loads(run(f"Verify {configuration} settings", *args, "-showBuildSettings", "-json"))
    settings, = [row["buildSettings"] for row in rows if row.get("target") == "App"]
    for key, value in {"PRODUCT_BUNDLE_IDENTIFIER": APP_ID, "CODE_SIGNING_ALLOWED": "NO",
                       "PLATFORM_NAME": "iphoneos", "TARGETED_DEVICE_FAMILY": "1",
                       "IPHONEOS_DEPLOYMENT_TARGET": "15.4", "WRAPPER_NAME": "App.app"}.items():
        require(settings.get(key) == value, f"Unexpected {configuration} {key}")
    return args, settings


def compile_app(temp, expected, before):
    require(reviewed_source() == before, "Native inputs changed during sync")
    packages = temp / "packages"
    project = ["xcodebuild", "-project", str(PROJECT), "-clonedSourcePackagesDirPath", str(packages),
               *gate.PACKAGE_FLAGS]
    run("Resolve only the reviewed SwiftPM lock", *project, "-resolvePackageDependencies",
        "-scheme", "App", "-derivedDataPath", str(temp / "DerivedData"), "CODE_SIGNING_ALLOWED=NO")
    gate.verify_checkout(packages)
    # Both queries require the App scheme and exactly one App target.
    build_settings(project, temp, "Debug")
    args, settings = build_settings(project, temp, "Release")
    app = Path(settings["TARGET_BUILD_DIR"]) / "App.app"
    require(app.resolve().is_relative_to((temp / "DerivedData").resolve()) and not app.exists(),
            "Unexpected or stale product path")
    require(reviewed_source() == before, "Native inputs changed before compilation")
    gate.verify_checkout(packages)
    run("xcodebuild App (generic iOS, signing disabled)", *args, "build")
    gate.verify_checkout(packages)
    require(reviewed_source() == before, "Build changed native sources")
    check_product(app, expected)
    print("Verified unsigned QRLog Test for iPhone, portrait, iOS 15.4")


def main():
    require(sys.platform == "darwin" and os.environ.get("GITHUB_ACTIONS") == "true",
            "Only run on the macOS CI runner")
    temp = Path(os.environ["RUNNER_TEMP"]).resolve()
    for name in ("cli", "core", "ios"):
        package = Path("node_modules/@capacitor") / name / "package.json"
        require(json.loads(regular(package))["version"] == "8.4.2", "Unexpected Capacitor version")
    before = reviewed_source()
    expected = web_hashes(Path("dist"))
    require(expected.get(INTRO) == INTRO_SHA and b"qrlog-winter" in regular(Path("dist/index.html")),
            "Test build missing the verified winter intro")
    expected.update({"cordova.js": digest(b""), "cordova_plugins.js": digest(b"")})
    run("cap sync ios", "node", str(CLI / "bin/capacitor"), "sync", "ios",
        env={**os.environ, "QRLOG_IOS_PROFILE": "test"})
    check_copy(TARGET, expected)
    with TemporaryDirectory(dir=temp) as scratch:
        compile_app(Path(scratch), expected, before)


if __name__ == "__main__":
    main()
