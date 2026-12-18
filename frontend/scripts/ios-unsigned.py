"""Unsigned, test-only Capacitor build. Run from frontend on a clean macOS runner."""
import hashlib
import json
import os
from pathlib import Path
import plistlib
import re
import subprocess
import sys
import tarfile

IOS = Path("ios")
PROJECT = IOS / "App/App.xcodeproj"
TARGET = IOS / "App/App"
PACKAGE = "App/CapApp-SPM/Package.swift"
PBX = "App/App.xcodeproj/project.pbxproj"
PLIST = "App/App/Info.plist"
CLI = Path("node_modules/@capacitor/cli")
TEMPLATE = CLI / "assets/ios-spm-template.tar.gz"
# SHA-256 of the SPM template distributed in the locked @capacitor/cli 8.4.2 package.
TEMPLATE_SHA = "2145cb3b60f9fc4880d1f60b4ee6d1944c0e58a1bd0d25e4854d1a3a715bb276"
APP_ID = "az.qrlog.app.dev"
APP_NAME = "QRLog Test"
API = "https://api-test.qrlog.az"
PORTRAIT = ["UIInterfaceOrientationPortrait"]
CAP_CONFIG = {
    "appId": APP_ID, "appName": APP_NAME, "webDir": "dist",
    "ios": {"contentInset": "always", "webContentsDebuggingEnabled": False, "includePlugins": []},
    "packageClassList": [],
}
# No recursive copy from ios/. Only these template files are eligible for publication.
SOURCES = (
    PBX, PLIST, PACKAGE, "debug.xcconfig",
    "App/CapApp-SPM/Sources/CapApp-SPM/CapApp-SPM.swift",
    "App/App/AppDelegate.swift",
    "App/App/Base.lproj/LaunchScreen.storyboard",
    "App/App/Base.lproj/Main.storyboard",
    "App/App/Assets.xcassets/Contents.json",
    "App/App/Assets.xcassets/AppIcon.appiconset/Contents.json",
    "App/App/Assets.xcassets/AppIcon.appiconset/AppIcon-512@2x.png",
    "App/App/Assets.xcassets/Splash.imageset/Contents.json",
    "App/App/Assets.xcassets/Splash.imageset/splash-2732x2732.png",
    "App/App/Assets.xcassets/Splash.imageset/splash-2732x2732-1.png",
    "App/App/Assets.xcassets/Splash.imageset/splash-2732x2732-2.png",
)


def require(ok, message):
    if not ok:
        raise SystemExit(message)


def digest(data):
    return hashlib.sha256(data).hexdigest()


def regular(path):
    require(not any(p.is_symlink() for p in (path, *path.parents)), "Unexpected symbolic link")
    require(path.is_file() and path.stat().st_nlink == 1, "Missing or linked input")
    return path.read_bytes()


def run(label, *args, **options):
    # Neither xcodebuild settings nor compiler output belongs in public logs.
    print(label, flush=True)
    result = subprocess.run(args, capture_output=True, **options)
    require(result.returncode == 0, f"{label} failed (exit {result.returncode})")
    return result.stdout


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


def template_sources():
    # Compare bytes against an independent, pinned template, not a pattern search for known secrets.
    require(digest(regular(TEMPLATE)) == TEMPLATE_SHA, "Unreviewed Capacitor template")
    sources = {}
    with tarfile.open(TEMPLATE, "r:gz") as archive:
        for name in SOURCES:
            member = archive.getmember(name)
            require(member.isfile(), "Unexpected template member")
            sources[name] = archive.extractfile(member).read()
    sources[PBX] = sources[PBX].replace(b"com.getcapacitor.App", APP_ID.encode())
    sources[PACKAGE] = sources[PACKAGE].replace(b'from: "8.0.0"', b'exact: "8.4.2"')
    info = plistlib.loads(sources[PLIST])
    info["CFBundleDisplayName"] = APP_NAME
    sources[PLIST] = plistlib.dumps(info, sort_keys=False)
    return sources


def verify_sources(sources):
    for name, expected in sources.items():
        data = regular(IOS / name)
        if name == PLIST:
            # Capacitor changes whitespace around the display name.
            data = plistlib.dumps(plistlib.loads(data), sort_keys=False)
        require(data == expected, "Native source differs from the reviewed template")


def stage_sources(sources, output):
    verify_sources(sources)
    output.mkdir()  # A pre-existing destination must never be uploaded.
    manifest = []
    for name in sorted(SOURCES):
        # Publish only the verified template bytes. Never include generated web assets or Xcode state.
        relative = IOS / name
        file = output / relative
        file.parent.mkdir(parents=True, exist_ok=True)
        file.write_bytes(sources[name])
        manifest.append(f"{digest(regular(file))}  {relative.as_posix()}\n")
    (output / "SHA256SUMS").write_text("".join(manifest), encoding="utf-8")


def check_portrait(info):
    require(info.get("UISupportedInterfaceOrientations") == PORTRAIT
            and info.get("UISupportedInterfaceOrientations~iphone", PORTRAIT) == PORTRAIT,
            "Unexpected iPhone orientation")


def check_product(app, expected):
    info = plistlib.loads(regular(app / "Info.plist"))
    require(info["CFBundleIdentifier"] == APP_ID and info["CFBundleDisplayName"] == APP_NAME,
            "Product identity mismatch")
    require(info["UIDeviceFamily"] == [1] and info["MinimumOSVersion"] == "15.4",
            "Invalid product device family or minimum iOS")
    check_portrait(info)
    require(info["CFBundleExecutable"] == "App" and (app / "App").is_file(), "Missing app executable")
    require(not (app / "_CodeSignature").exists() and not (app / "embedded.mobileprovision").exists(),
            "Unexpected signing output")
    check_copy(app, expected)


def compile_app(temp, expected):
    project = ["xcodebuild", "-project", str(PROJECT)]
    listing = json.loads(run("Discover Xcode scheme", *project, "-list", "-json"))["project"]
    require("App" in listing["schemes"] and "App" in listing["targets"], "Missing App scheme or target")
    args = [*project, "-scheme", "App", "-configuration", "Release", "-destination", "generic/platform=iOS",
            "-derivedDataPath", str(temp / "DerivedData"), "CODE_SIGNING_ALLOWED=NO"]
    # These two overrides apply to this compilation only. Never override an incorrect bundle ID.
    args += ["TARGETED_DEVICE_FAMILY=1", "IPHONEOS_DEPLOYMENT_TARGET=15.4"]
    rows = json.loads(run("Verify build settings", *args, "-showBuildSettings", "-json"))
    settings, = [row["buildSettings"] for row in rows if row.get("target") == "App"]
    for key, value in {"PRODUCT_BUNDLE_IDENTIFIER": APP_ID, "CODE_SIGNING_ALLOWED": "NO",
                       "PLATFORM_NAME": "iphoneos", "TARGETED_DEVICE_FAMILY": "1",
                       "IPHONEOS_DEPLOYMENT_TARGET": "15.4", "WRAPPER_NAME": "App.app"}.items():
        require(settings.get(key) == value, f"Unexpected {key}")
    app = Path(settings["TARGET_BUILD_DIR"]) / "App.app"
    require(app.resolve().is_relative_to((temp / "DerivedData").resolve()) and not app.exists(),
            "Unexpected or stale product path")
    run("xcodebuild App (generic iOS, signing disabled)", *args, "build")
    check_product(app, expected)
    print("Verified unsigned QRLog Test for iPhone, portrait, iOS 15.4")


def main():
    require(sys.platform == "darwin" and os.environ.get("GITHUB_ACTIONS") == "true",
            "Only run on the macOS CI runner")
    temp = Path(os.environ["RUNNER_TEMP"])
    for name in ("cli", "core", "ios"):
        package = Path("node_modules/@capacitor") / name / "package.json"
        require(json.loads(regular(package))["version"] == "8.4.2", "Unexpected Capacitor version")
    sources = template_sources()
    expected = web_hashes(Path("dist"))
    expected.update({"cordova.js": digest(b""), "cordova_plugins.js": digest(b"")})

    require(not IOS.is_symlink(), "Linked platform directory")
    created = not IOS.exists()
    cap = ["node", str(CLI / "bin/capacitor")]
    env = {**os.environ, "QRLOG_IOS_PROFILE": "test"}
    if created:
        run("cap add ios (SPM)", *cap, "add", "ios", "--packagemanager", "SPM", env=env)
    require(PROJECT.is_dir() and (IOS / PACKAGE).is_file()
            and not any(path.is_symlink() for path in IOS.rglob("*")), "Expected a local SPM project")
    run("cap sync ios", *cap, "sync", "ios", env=env)
    require(regular(IOS / PACKAGE) == sources[PACKAGE], "Expected exactly Capacitor SPM 8.4.2")
    check_copy(TARGET, expected)

    if created:
        verify_sources(sources)
        # Apply portrait only to this runner's new template. Keep the original plist for source review.
        info = plistlib.loads(sources[PLIST])
        info["UISupportedInterfaceOrientations"] = PORTRAIT
        info.pop("UISupportedInterfaceOrientations~ipad", None)
        (IOS / PLIST).write_bytes(plistlib.dumps(info, sort_keys=False))
    check_portrait(plistlib.loads(regular(IOS / PLIST)))
    compile_app(temp, expected)
    if created:
        (IOS / PLIST).write_bytes(sources[PLIST])
        stage_sources(sources, temp / "ios-native-source")
        with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
            output.write("created=true\n")


if __name__ == "__main__":
    main()
