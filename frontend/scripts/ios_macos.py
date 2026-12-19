"""Dormant macOS adapter. Never enable until the reviewed pins and phase B approval exist."""
import base64
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path
import plistlib
import re
import secrets
import shlex
import shutil
import signal
import subprocess
import sys

import ios_preflight as gate
import ios_signing as policy
from ios_resources import ci, context, manifest_bytes, require, restore

# Obtain independently from Apple's trusted provisioning signer, never from an input profile.
APPLE_PROFILE_SIGNER_SHA256 = None
PROFILE_DIR = Path.home() / "Library/Developer/Xcode/UserData/Provisioning Profiles"


def quiet(*args, data=None):
    result = subprocess.run(args, input=data, capture_output=True)
    require(result.returncode == 0, "macOS verification or export failed")
    return result.stdout


def decode_profile(temp):
    # Require BOTH successful chain/signature verification and the approved Apple signer.
    profile = temp / "profile.mobileprovision"
    roots = temp / "roots.pem"
    roots.write_bytes(quiet("security", "find-certificate", "-a", "-p",
                            "/System/Library/Keychains/SystemRootCertificates.keychain"))
    signer = temp / "cms.pem"
    content = quiet("openssl", "smime", "-verify", "-inform", "DER", "-in", profile,
                    "-purpose", "any", "-CAfile", roots, "-signer", signer)
    require(ci.regular(signer).count(b"BEGIN CERTIFICATE") == 1
            and ci.digest(quiet("openssl", "x509", "-in", signer, "-outform", "DER")) == APPLE_PROFILE_SIGNER_SHA256,
            "Untrusted CMS signer")
    decoded = plistlib.loads(content)
    require(decoded == plistlib.loads(quiet("security", "cms", "-D", "-i", profile)), "CMS decode mismatch")
    return decoded


def selected_identity(keychain):
    # -v returns valid identities (certificate with a usable private key) only.
    names = quiet("security", "find-identity", "-v", "-p", "codesigning", keychain).decode()
    fingerprint, = re.findall(r'^\s*\d+\)\s+([A-F0-9]{40})\s+"Apple Distribution: ', names, re.M)
    cert = quiet("security", "find-certificate", "-c", "Apple Distribution:", "-p", keychain)
    der = quiet("openssl", "x509", "-outform", "DER", data=cert)
    # Match the Keychain Services identifier. Profile and code comparisons use full DER.
    require(hashlib.sha1(der).hexdigest().upper() == fingerprint, "Identity mismatch")
    fields = quiet("openssl", "x509", "-noout", "-subject", "-nameopt", "sep_multiline",
                   "-dates", data=cert).decode()

    def field(name):
        value, = re.findall(rf"^\s*{name}\s*=\s*(.+)$", fields, re.M)
        return value.strip()

    def date(name):
        return datetime.strptime(field(name), "%b %d %H:%M:%S %Y GMT")

    return policy.Identity(der, field("OU"), field("CN"), date("notBefore"), date("notAfter"), True, True)


def code_inspector(temp):
    def inspect(path):
        quiet("codesign", "--verify", "--strict", "--deep", path)
        prefix = temp / secrets.token_hex(12)
        quiet("codesign", "-d", f"--extract-certificates={prefix}", path)
        leaf = ci.regular(Path(str(prefix) + "0"))
        claims = quiet("codesign", "-d", "--entitlements", ":-", path)
        return leaf, plistlib.loads(claims) if claims else {}
    return inspect


def xcode(temp):
    return ["xcodebuild", "-project", ci.PROJECT, "-scheme", "App", "-configuration", "Release",
            "-destination", "generic/platform=iOS", "-derivedDataPath", temp / "DerivedData",
            "-clonedSourcePackagesDirPath", temp / "packages", "-disablePackageRepositoryCache",
            "-disableAutomaticPackageResolution", "-onlyUsePackageVersionsFromResolvedFile", "-skipPackageUpdates"]


def prepare(temp):
    gate.preflight()
    temp.mkdir(mode=0o700)
    # A fresh project with exactly the reviewed tracked inputs. No workspace schemes, hooks or caches.
    for source in ci.tracked_sources():
        dest = temp / source
        dest.parent.mkdir(parents=True, exist_ok=True)
        dest.write_bytes(ci.regular(source))
    os.chdir(temp)
    bundle = temp.parent / "handoff/resources.zip"
    require(list(bundle.parent.iterdir()) == [bundle], "Unexpected artifact contents")
    restore(ci.regular(bundle), ci.TARGET, context(os.environ), os.environ["MANIFEST_SHA256"])
    quiet(*xcode(temp), "-resolvePackageDependencies")
    verify_inputs(temp)


def verify_inputs(temp):
    ci.check_sources(ci.IOS)
    require(ci.digest(ci.regular(ci.IOS / ci.PBX)) == gate.PBX_SHA256, "Project changed")
    lock = ci.regular(gate.LOCK)
    require(ci.digest(lock) == gate.REVIEWED_LOCK_SHA256, "Resolved dependency changed")
    gate.verify_checkout(temp / "packages", gate.validate_lock(lock), reviewed=True)
    # Recreate the exact manifest after resolution and before importing any key.
    web = ci.web_hashes(ci.TARGET / "public")
    files = policy.resources(ci.TARGET, web)
    require(ci.digest(manifest_bytes(context(os.environ), files))
            == os.environ["MANIFEST_SHA256"], "Inputs changed")
    return web


def verify_release(temp, team, uuid, build):
    rows = json.loads(quiet(*xcode(temp), "-showBuildSettings", "-json"))
    settings, = [row["buildSettings"] for row in rows if row["target"] == "App"]
    expected = {"CONFIGURATION": "Release", "PRODUCT_BUNDLE_IDENTIFIER": ci.APP_ID,
                "MARKETING_VERSION": "1.0", "CURRENT_PROJECT_VERSION": build,
                "CODE_SIGN_STYLE": "Manual", "DEVELOPMENT_TEAM": team,
                "PROVISIONING_PROFILE_SPECIFIER": uuid, "CODE_SIGN_IDENTITY": "Apple Distribution",
                "PLATFORM_NAME": "iphoneos", "TARGETED_DEVICE_FAMILY": "1",
                "IPHONEOS_DEPLOYMENT_TARGET": "15.4"}
    require(expected.items() <= settings.items(), "Unexpected effective App Release settings")


def install_identity(temp, password):
    chain = temp / "ios.keychain-db"
    unlock = secrets.token_urlsafe(36)
    (temp / "search-list").write_bytes(quiet("security", "list-keychains", "-d", "user"))
    quiet("security", "create-keychain", "-p", unlock, chain)
    quiet("security", "set-keychain-settings", "-lut", "1800", chain)
    quiet("security", "unlock-keychain", "-p", unlock, chain)
    quiet("security", "list-keychains", "-d", "user", "-s", chain)
    quiet("security", "import", temp / "identity.p12", "-k", chain, "-P", password,
          "-T", "/usr/bin/codesign", "-T", "/usr/bin/security")
    (temp / "identity.p12").unlink()
    quiet("security", "set-key-partition-list", "-S", "apple-tool:,apple:,codesign:", "-s", "-k", unlock, chain)
    return selected_identity(chain)


def export(temp):
    p12, password, encoded = (os.environ.pop(name) for name in
                              ("IOS_DIST_P12_BASE64", "IOS_DIST_P12_PASSWORD", "IOS_TEST_PROFILE_BASE64"))
    team = os.environ["IOS_TEAM_ID"]
    build = gate.request(os.environ)
    require(APPLE_PROFILE_SIGNER_SHA256 and re.fullmatch("[A-Z0-9]{10}", team)
            and p12 and password and encoded, "Signing is not configured")
    os.chdir(temp)
    web = verify_inputs(temp)
    profile_bytes = base64.b64decode(encoded, validate=True)
    (temp / "profile.mobileprovision").write_bytes(profile_bytes)
    profile = decode_profile(temp)
    (temp / "identity.p12").write_bytes(base64.b64decode(p12, validate=True))
    identity = install_identity(temp, password)
    policy.validate_profile(profile, True, identity, team, datetime.now(timezone.utc).replace(tzinfo=None))
    uuid = profile["UUID"]
    PROFILE_DIR.mkdir(parents=True, exist_ok=True)
    (temp / "installed").write_text(uuid)
    os.link(temp / "profile.mobileprovision", PROFILE_DIR / (uuid + ".mobileprovision"))
    project = ci.IOS / ci.PBX
    project.write_text(policy.release_project(project.read_text(), team, uuid, build))
    verify_release(temp, team, uuid, build)
    options = temp / "ExportOptions.plist"
    options.write_bytes(plistlib.dumps(policy.export_options(team, uuid)))
    args = (web, build, team, identity.certificate, profile_bytes, code_inspector(temp))
    archive = temp / "App.xcarchive"
    quiet(*xcode(temp), "-archivePath", archive, "archive")
    require(ci.digest(ci.regular(gate.LOCK)) == gate.REVIEWED_LOCK_SHA256, "Archive changed lock")
    policy.check_archive(archive, *args)
    output = temp / "export"
    quiet("xcodebuild", "-exportArchive", "-archivePath", archive, "-exportPath", output,
          "-exportOptionsPlist", options)
    ipa, = output.glob("*.ipa")
    policy.check_ipa(ipa, temp, *args)
    print("Verified signed archive and local internal-only export")


def cleanup(temp):
    os.chdir(temp.parent)
    require(not temp.is_symlink(), "Invalid cleanup directory")
    if not temp.exists():
        return
    chain = temp / "ios.keychain-db"
    try:
        marker = temp / "installed"
        if marker.exists():
            uuid = ci.regular(marker).decode()
            require(re.fullmatch("[A-F0-9-]{36}", uuid), "Invalid cleanup marker")
            installed = PROFILE_DIR / (uuid + ".mobileprovision")
            if installed.exists() and installed.samefile(temp / "profile.mobileprovision"):
                installed.unlink()
    finally:
        try:
            if (temp / "search-list").exists():
                previous = shlex.split(ci.regular(temp / "search-list").decode())
                quiet("security", "list-keychains", "-d", "user", "-s", *previous)
        finally:
            if chain.exists():
                quiet("security", "delete-keychain", chain)
    shutil.rmtree(temp)


def interrupt(*_):
    raise SystemExit(1)


if __name__ == "__main__":
    require(sys.platform == "darwin" and os.environ.get("GITHUB_ACTIONS") == "true"
            and os.environ.get("RUNNER_ENVIRONMENT") == "github-hosted", "Hosted macOS runner only")
    os.umask(0o077)
    root = Path(os.environ["RUNNER_TEMP"]).resolve() / "qrlog-internal"
    try:
        if sys.argv[1:] == ["prepare"]:
            prepare(root)
        elif sys.argv[1:] == ["cleanup"]:
            cleanup(root)
        elif sys.argv[1:] == ["export"]:
            signal.signal(signal.SIGTERM, interrupt)
            try:
                export(root)
            finally:
                cleanup(root)
        else:
            raise SystemExit(1)
    except (Exception, SystemExit) as error:
        # Never propagate tool output, arguments, subject fields or tracebacks.
        raise SystemExit("Internal export stopped (" + type(error).__name__ + ")") from None
