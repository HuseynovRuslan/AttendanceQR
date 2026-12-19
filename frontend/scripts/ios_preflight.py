"""Secret-free gates for the reviewed QRLog Test source and SwiftPM resolution."""
import importlib.util
import json
import os
from pathlib import Path
import re
import subprocess
import sys

spec = importlib.util.spec_from_file_location("ios_unsigned", Path(__file__).with_name("ios-unsigned.py"))
ci = importlib.util.module_from_spec(spec)
spec.loader.exec_module(ci)
require = ci.require

REPO = "HuseynovRuslan/AttendanceQR"
REF = "refs/heads/release/ios-capacitor"
LOCK = ci.PROJECT / "project.xcworkspace/xcshareddata/swiftpm/Package.resolved"
PACKAGE = "capacitor-swift-pm"
URL = "https://github.com/ionic-team/capacitor-swift-pm.git"
VERSION = "8.4.2"
# Populate only after independent review of the unsigned run and upstream package.
REVIEWED_LOCK_SHA256 = None
REVIEWED_MANIFEST_SHA256 = None
PBX_SHA256 = "41832dc7a273412db75ad34df41f14140d0fa116c93822c2aab1b128bedcbaae"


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
    lock = json.loads(data, object_pairs_hook=unique)
    require(type(lock["version"]) is int and lock["version"] in (2, 3)
            and set(lock) == ({"version", "pins", "originHash"} if lock["version"] == 3 else {"version", "pins"})
            and re.fullmatch("[0-9a-f]{64}", lock.get("originHash", "0" * 64)), "Unknown SwiftPM lock format")
    revision = lock["pins"][0]["state"]["revision"]
    require(re.fullmatch("[0-9a-f]{40}", revision) and int(revision, 16)
            and lock["pins"] == [{"identity": PACKAGE, "kind": "remoteSourceControl", "location": URL,
                                  "state": {"version": VERSION, "revision": revision}}],
            "Unexpected SwiftPM resolution")
    return revision


def verify_checkout(root, revision, reviewed=False):
    checkout = root / "checkouts" / PACKAGE
    require(not checkout.is_symlink() and checkout.is_dir(), "Missing SwiftPM checkout")

    def git(*args):
        return ci.run("Inspect local SwiftPM checkout", "git", "-C", str(checkout), *args).decode().strip()

    require(git("rev-parse", "HEAD") == revision and VERSION in git("tag", "--points-at", "HEAD").splitlines()
            and not git("status", "--porcelain", "--untracked-files=all", "--ignored"),
            "SwiftPM checkout does not match the locked release")
    manifest = ci.digest(ci.regular(checkout / "Package.swift"))
    if reviewed:
        require(manifest == REVIEWED_MANIFEST_SHA256 and not list(checkout.glob("Package@*.swift")),
                "Unreviewed SwiftPM manifest")
    print(f"Verified {URL} {VERSION} {revision}, Package.swift SHA256 {manifest}")


def capture(temp):
    data = ci.regular(LOCK)
    revision = validate_lock(data)
    verify_checkout(temp / "DerivedData/SourcePackages", revision)
    out = temp / "review-lock"
    out.mkdir()
    (out / "Package.resolved").write_bytes(data)
    print("Package.resolved SHA256", ci.digest(data))


def check_help(help_text):
    for flag in ("-archivePath", "-exportArchive", "-exportOptionsPlist", "-exportPath",
                 "-onlyUsePackageVersionsFromResolvedFile", "-disableAutomaticPackageResolution",
                 "-disablePackageRepositoryCache", "-skipPackageUpdates"):
        require(flag in help_text, "Missing Xcode option " + flag)
    for key, value in {"method": "app-store-connect", "destination": "export", "signingStyle": "manual",
                       "signingCertificate": "", "provisioningProfiles": "", "teamID": "",
                       "manageAppVersionAndBuildNumber": "", "uploadSymbols": "",
                       "testFlightInternalTestingOnly": ""}.items():
        match = re.search(rf"(?ms)^\s*{key}\s*:\s*(.*?)(?=^\s*\w+\s*:|\Z)", help_text)
        require(match and value in match[1], "Unsupported export option " + key)


def reviewed_source():
    ci.check_sources(ci.IOS)
    require(ci.digest(ci.regular(ci.IOS / ci.PBX).replace(b"\r\n", b"\n")) == PBX_SHA256,
            "App build phases or settings need review")
    files = {ci.IOS / name for name in (*ci.SOURCES, ".gitignore")} | {LOCK}
    require(set(ci.tracked_sources()) == files, "Unreviewed native sources or missing tracked lock")
    data = ci.regular(LOCK)
    revision = validate_lock(data)
    require(ci.digest(data) == REVIEWED_LOCK_SHA256 and REVIEWED_MANIFEST_SHA256,
            "SwiftPM resolution and manifest need review")
    return revision


def preflight():
    request(os.environ)
    require(ci.run("Check exact checkout", "git", "rev-parse", "HEAD").decode().strip()
            == os.environ["GITHUB_SHA"], "Checkout mismatch")
    require(ci.run("Check Xcode", "xcodebuild", "-version").splitlines()[0] == b"Xcode 26.6",
            "Unexpected Xcode")
    help_result = subprocess.run(["xcodebuild", "-help"], capture_output=True)
    require(help_result.returncode == 0, "Cannot check export support")
    check_help((help_result.stdout + help_result.stderr).decode())
    reviewed_source()


if __name__ == "__main__":
    require(sys.platform == "darwin" and os.environ.get("GITHUB_ACTIONS") == "true", "macOS runner only")
    if sys.argv[1:] == ["capture"]:
        capture(Path(os.environ["RUNNER_TEMP"]).resolve())
    else:
        preflight()
