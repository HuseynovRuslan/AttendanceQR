"""Secret-free gates for the reviewed QRLog Test source and SwiftPM resolution."""
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys

PROJECT = Path("ios/App/App.xcodeproj")

REPO = "HuseynovRuslan/AttendanceQR"
REF = "refs/heads/release/ios-capacitor"
LOCK = PROJECT / "project.xcworkspace/xcshareddata/swiftpm/Package.resolved"
PACKAGE = "capacitor-swift-pm"
URL = "https://github.com/ionic-team/capacitor-swift-pm.git"
VERSION = "8.4.2"
REVISION = "9b9fb0af76b2b653f6e9b999f658adc132b9ab4c"
ORIGIN_HASH = "c176d1569c1a3baaf8036a53a4d41649b5321dca1bae6bed4360a73b511e9e1f"
REVIEWED_LOCK_SHA256 = "8458672ad940c037428ff5f9fc829614d8ee0460a776893056cb25c1d6e66f95"
REVIEWED_MANIFEST_SHA256 = "bfa5c86ea425693282c3ab2e5c472f2bea3093dc4e2efae3936cff33948a21a3"
PACKAGE_FLAGS = ("-disableAutomaticPackageResolution", "-onlyUsePackageVersionsFromResolvedFile",
                 "-skipPackageUpdates", "-disablePackageRepositoryCache")
PBX_SHA256 = "41832dc7a273412db75ad34df41f14140d0fa116c93822c2aab1b128bedcbaae"


def require(ok, message):
    if not ok:
        raise SystemExit(message)


def digest(data):
    return hashlib.sha256(data).hexdigest()


def regular(path):
    require(path.is_file(), f"Missing file: {path.name}")
    require(not any(p.is_symlink() or getattr(p, 'is_junction', lambda: False)() for p in (path, *path.parents)), "Unexpected symbolic link")
    require(path.stat().st_nlink == 1, "Unexpected hard link")
    return path.read_bytes()


def run(label, *args, **options):
    # Neither xcodebuild settings nor compiler output belongs in public logs.
    print(label, flush=True)
    result = subprocess.run(args, capture_output=True, **options)
    require(result.returncode == 0, f"{label} failed (exit {result.returncode})")
    return result.stdout


def request(env):
    sha = env["GITHUB_SHA"]
    require(env["GITHUB_EVENT_NAME"] == "workflow_dispatch" and env["GITHUB_REPOSITORY"] == REPO
            and env["GITHUB_REF"] == REF and re.fullmatch("[0-9a-f]{40}", sha)
            and env["REQUESTED_SHA"] == sha, "Unexpected workflow, repository, branch or SHA")
    build, last = env["BUILD_NUMBER"], env["LATEST_BUILD"]
    require(re.fullmatch("[1-9][0-9]{0,8}", build) and re.fullmatch("0|[1-9][0-9]{0,8}", last)
            and int(build) > int(last), "Build must exceed the confirmed App Store Connect number")
    return build


def unique(pairs):
    obj = dict(pairs)
    require(len(obj) == len(pairs), "Duplicate JSON key")
    return obj


def validate_lock(data):
    try:
        lock = json.loads(data, object_pairs_hook=unique)
    except (ValueError, UnicodeError):
        raise SystemExit("Malformed SwiftPM lock") from None
    pin = {"identity": PACKAGE, "kind": "remoteSourceControl", "location": URL,
           "state": {"version": VERSION, "revision": REVISION}}
    require(lock == {"version": 3, "originHash": ORIGIN_HASH, "pins": [pin]}, "Unexpected SwiftPM resolution")
    require(digest(data) == REVIEWED_LOCK_SHA256, "Lock bytes differ from reviewed artifact")
    return REVISION


def verify_checkout(root):
    validate_lock(regular(LOCK))
    checkout = root / "checkouts" / PACKAGE
    manifest = regular(checkout / "Package.swift")
    require(digest(manifest) == REVIEWED_MANIFEST_SHA256 and not list(checkout.glob("Package@*.swift")),
            "Unreviewed SwiftPM manifest")

    def git(*args):
        return run("Inspect local SwiftPM checkout", "git", "-C", str(checkout), *args).decode().strip()

    require(git("rev-parse", "HEAD") == REVISION and VERSION in git("tag", "--points-at", "HEAD").splitlines()
            and not git("status", "--porcelain", "--untracked-files=all", "--ignored"),
            "SwiftPM checkout does not match the locked release")
    print(f"Verified {URL} {VERSION} {REVISION}, Package.swift SHA256 {digest(manifest)}")
    print("Package.resolved SHA256", REVIEWED_LOCK_SHA256)


def capabilities(help_text):
    checks = {flag: flag in help_text for flag in (
        *PACKAGE_FLAGS, "-resolvePackageDependencies", "-clonedSourcePackagesDirPath",
        "-archivePath", "-exportArchive", "-exportOptionsPlist", "-exportPath")}
    for key, value in {"method": "app-store-connect", "destination": "export", "signingStyle": "manual",
                       "signingCertificate": "", "provisioningProfiles": "", "teamID": "",
                       "manageAppVersionAndBuildNumber": "", "uploadSymbols": "",
                       "testFlightInternalTestingOnly": ""}.items():
        match = re.search(rf"(?ms)^[ \t]*{key}\s*:\s*(.*?)(?=^[ \t]*\w+[ \t]*:|\Z)", help_text)
        checks[key + ("=" + value if value else "")] = bool(match and value in match[1])
    return checks


def check_help(help_text):
    for option, supported in capabilities(help_text).items():
        require(supported, "Missing Xcode capability " + option)


def xcode_help():
    result = subprocess.run(["xcodebuild", "-help"], capture_output=True)
    require(result.returncode == 0, "Cannot check export support")
    return (result.stdout + result.stderr).decode()


def diagnose():
    # A missing distribution option must not obscure the result of the unsigned build.
    for name, ok in capabilities(xcode_help()).items():
        print(("Supported " if ok else "::warning::Distribution blocked, missing ") + name)
    for option in ("--help", "--version"):
        result = subprocess.run(["xcrun", "altool", option], capture_output=True)
        output = (result.stdout + result.stderr).decode(errors="replace")
        if result.returncode or not output.strip() or (option == "--help" and "--upload" not in output):
            print("::warning::Upload tool check inconclusive for altool " + option)
        else:
            print("Available xcrun altool " + option)


def preflight():
    request(os.environ)
    require(run("Check exact checkout", "git", "rev-parse", "HEAD").decode().strip()
            == os.environ["GITHUB_SHA"], "Checkout mismatch")
    require(run("Check Xcode", "xcodebuild", "-version").splitlines()[0] == b"Xcode 26.6",
            "Unexpected Xcode")
    check_help(xcode_help())
    validate_lock(regular(LOCK))


if __name__ == "__main__":
    require(sys.platform == "darwin" and os.environ.get("GITHUB_ACTIONS") == "true", "macOS runner only")
    if sys.argv[1:] == ["diagnose"]:
        diagnose()
    else:
        preflight()
