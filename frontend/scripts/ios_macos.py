"""macOS adapter for unsigned checks and protected internal TestFlight delivery."""
import base64
from contextlib import contextmanager, suppress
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
import ios_testflight as tf
import ios_signing as policy
from ios_resources import ci, context, manifest_bytes, require, restore

# Obtain independently from Apple's trusted provisioning signer, never from an input profile.
APPLE_PROFILE_SIGNER_SHA256 = None
PROFILE_DIR = Path.home() / "Library/Developer/Xcode/UserData/Provisioning Profiles"

# The log may name only these stages and the error kinds below.
STAGES = ("PREPARE", "SETUP", "INPUTS", "PROFILE_CMS", "IDENTITY", "PROFILE_POLICY", "PROJECT",
          "ARCHIVE", "ARCHIVE_CHECK", "EXPORT", "IPA_CHECK", "UPLOAD", "CLEANUP")


class ToolError(SystemExit):
    """A macOS command failed. Its arguments and output are not kept."""


class Interrupted(SystemExit):
    """SIGINT or SIGTERM stopped the export."""


class StageError(SystemExit):
    """The text is only a stage and an error kind, for example "ARCHIVE (ToolError)"."""


# SystemExit and KeyboardInterrupt are not subclasses of Exception.
STOPPED = (Exception, SystemExit, KeyboardInterrupt)
ERROR_KINDS = (ToolError, Interrupted, SystemExit, KeyboardInterrupt, UnicodeDecodeError, KeyError, ValueError,
               FileNotFoundError, FileExistsError, PermissionError, OSError)


def stage_text(name, error):
    require(name in STAGES, "Unknown stage")
    # An unlisted class is reported by its nearest listed parent, never by its own name.
    for kind in type(error).__mro__:
        if kind in ERROR_KINDS:
            return f"{name} ({kind.__name__})"
    return f"{name} (OtherError)"


@contextmanager
def stage(name):
    try:
        yield
    except STOPPED as error:
        raise StageError(stage_text(name, error)) from error


def quiet(*args, data=None):
    result = subprocess.run(args, input=data, capture_output=True)
    if result.returncode != 0:
        raise ToolError("macOS verification or export failed")
    return result.stdout


def decode_profile(temp, delivery=None):
    # Require BOTH successful chain/signature verification and the approved Apple signer.
    profile = temp / "profile.mobileprovision"
    roots = temp / "roots.pem"
    roots.write_bytes(quiet("security", "find-certificate", "-a", "-p",
                            "/System/Library/Keychains/SystemRootCertificates.keychain"))
    openssl = "openssl" if delivery is None else str(tf.OPENSSL)
    extra = ()
    signer_pin = APPLE_PROFILE_SIGNER_SHA256
    if delivery is not None:
        roots.write_bytes(tf.apple_anchor(ci.regular(roots)))
        signer_pin = delivery.pin
        extra = ("-no-CApath", "-no-CAstore")
    signer = temp / "cms.pem"
    content = quiet(openssl, "smime", "-verify", "-inform", "DER", "-in", profile,
                    "-purpose", "any", "-CAfile", roots, "-signer", signer, *extra)
    require(ci.regular(signer).count(b"BEGIN CERTIFICATE") == 1
            and ci.digest(quiet(openssl, "x509", "-in", signer, "-outform", "DER")) == signer_pin,
            "Untrusted CMS signer")
    decoded = plistlib.loads(content)
    require(decoded == plistlib.loads(quiet("security", "cms", "-D", "-i", profile)), "CMS decode mismatch")
    return decoded


def selected_identity(keychain):
    # -v returns valid identities (certificate with a usable private key) only.
    names = quiet("security", "find-identity", "-v", "-p", "codesigning", keychain).decode()
    # The keychain is new and holds one import, so a second identity of any type is a mistake.
    (fingerprint, label), = re.findall(r'^\s*\d+\)\s+([A-F0-9]{40})\s+"(.*)', names, re.M)
    require(label.startswith("Apple Distribution: "), "Unexpected identity type")
    cert = quiet("security", "find-certificate", "-c", "Apple Distribution:", "-p", keychain)
    der = quiet("openssl", "x509", "-outform", "DER", data=cert)
    # Match the Keychain Services identifier. Profile and code comparisons use full DER.
    require(hashlib.sha1(der).hexdigest().upper() == fingerprint, "Identity mismatch")
    # utf8 keeps letters such as "Ç" readable. esc_ctrl stops a line break inside a name
    # from looking like another field.
    fields = quiet("openssl", "x509", "-noout", "-subject", "-nameopt", "sep_multiline,utf8,esc_ctrl",
                   "-dates", data=cert).decode()

    def field(name):
        # Exactly one non-empty value, on the same line as its name.
        value, = re.findall(rf"^[ \t]*{name}[ \t]*=[ \t]*(\S.*)$", fields, re.M)
        return value.strip()

    def date(name):
        return datetime.strptime(field(name), "%b %d %H:%M:%S %Y GMT")

    return policy.Identity(der, field("OU"), field("CN"), date("notBefore"), date("notAfter"), True, True)


def read_entitlements(output):
    # No output at all: codesign found no entitlements, as for a framework. Anything else must be an XML plist.
    if output == b"":
        return {}
    claims = plistlib.loads(output, fmt=plistlib.FMT_XML)
    require(isinstance(claims, dict), "Unreadable entitlements")
    return claims


def code_inspector(temp):
    def inspect(path):
        quiet("codesign", "--verify", "--strict", "--deep", path)
        prefix = temp / secrets.token_hex(12)
        quiet("codesign", "-d", f"--extract-certificates={prefix}", path)
        leaf = ci.regular(Path(str(prefix) + "0"))
        # The form shown in Apple TN3125. Without --xml the output is not a plist.
        claims = read_entitlements(quiet("codesign", "--display", "--entitlements", "-", "--xml", path))
        return leaf, claims
    return inspect


def xcode(temp):
    return ["xcodebuild", "-project", ci.PROJECT, "-scheme", "App", "-configuration", "Release",
            "-destination", "generic/platform=iOS", "-derivedDataPath", temp / "DerivedData",
            "-clonedSourcePackagesDirPath", temp / "packages", *gate.PACKAGE_FLAGS]


def prepare(temp):
    gate.preflight()
    temp.mkdir(mode=0o700)
    # A fresh project with exactly the reviewed tracked inputs. No workspace schemes, hooks or caches.
    for source in ci.reviewed_source():
        dest = temp / source
        dest.parent.mkdir(parents=True, exist_ok=True)
        dest.write_bytes(ci.regular(source))
    os.chdir(temp)
    bundle = temp.parent / "handoff/resources.zip"
    require(list(bundle.parent.iterdir()) == [bundle], "Unexpected artifact contents")
    restore(ci.regular(bundle), ci.TARGET, context(os.environ), os.environ["MANIFEST_SHA256"])
    quiet(*xcode(temp), "-resolvePackageDependencies")
    verify_inputs(temp)
    if os.environ.get("TF_MODE") == "internal":
        tf.dispatch(os.environ)
        tf.build_helper(temp)


def verify_inputs(temp):
    ci.check_sources(ci.IOS)
    require(ci.digest(ci.regular(ci.IOS / ci.PBX)) == gate.PBX_SHA256, "Project changed")
    gate.verify_checkout(temp / "packages")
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


def install_identity(temp, password, delivery=None):
    chain = temp / "ios.keychain-db"
    unlock = secrets.token_urlsafe(36)
    (temp / "search-list").write_bytes(quiet("security", "list-keychains", "-d", "user"))
    quiet("security", "create-keychain", "-p", unlock, chain)
    quiet("security", "set-keychain-settings", "-lut", "1800", chain)
    quiet("security", "unlock-keychain", "-p", unlock, chain)
    quiet("security", "list-keychains", "-d", "user", "-s", chain)
    if delivery is None:
        # Existing synthetic rehearsal. The CLI disallows the old standalone export.
        quiet("security", "import", temp / "identity.p12", "-k", chain, "-P", password,
              "-T", "/usr/bin/codesign", "-T", "/usr/bin/security")
    else:
        certificate = tf.import_identity(temp / "qrlog-import", temp / "identity.p12", chain, password)
    (temp / "identity.p12").unlink()
    quiet("security", "set-key-partition-list", "-S", "apple-tool:,apple:,codesign:", "-s", "-k", unlock, chain)
    identity = selected_identity(chain)
    if delivery is not None:
        require(identity.certificate == certificate, "Wrong imported identity")
    return identity


def report_refusal(error, archive, output, options, team, uuid, temp, args):
    """Explains a refused IPA. Nothing but a stop signal can come out of it and replace the first error."""
    if isinstance(error, Interrupted):
        return
    try:
        import ios_ipa_report  # Loaded only here, so a fault in it cannot reach signing, upload or cleanup.
        ios_ipa_report.explain(error, archive, output, options, policy.export_options(team, uuid), temp, args,
                               ToolError, Interrupted)
    except Interrupted:
        raise
    except (Exception, SystemExit):
        with suppress(Exception):
            print("IPA_CHECK report unavailable", flush=True)


def export(temp, delivery=None):
    require(delivery is not None or APPLE_PROFILE_SIGNER_SHA256 is not None, "CMS signer review required")
    with stage("SETUP"):
        p12, password, encoded = (os.environ.pop(name) for name in
                                  ("IOS_DIST_P12_BASE64", "IOS_DIST_P12_PASSWORD", "IOS_TEST_PROFILE_BASE64"))
        team = os.environ["IOS_TEAM_ID"]
        build = gate.request(os.environ)
        require((delivery is not None or APPLE_PROFILE_SIGNER_SHA256) and re.fullmatch("[A-Z0-9]{10}", team)
                and p12 and password and encoded, "Signing is not configured")
        os.chdir(temp)
    with stage("INPUTS"):
        web = verify_inputs(temp)
    with stage("PROFILE_CMS"):
        profile_bytes = base64.b64decode(encoded, validate=True)
        (temp / "profile.mobileprovision").write_bytes(profile_bytes)
        profile = decode_profile(temp, delivery)
    with stage("IDENTITY"):
        (temp / "identity.p12").write_bytes(base64.b64decode(p12, validate=True))
        identity = install_identity(temp, password, delivery)
    with stage("PROFILE_POLICY"):
        policy.validate_profile(profile, True, identity, team, datetime.now(timezone.utc).replace(tzinfo=None))
        uuid = profile["UUID"]
    with stage("PROJECT"):
        PROFILE_DIR.mkdir(parents=True, exist_ok=True)
        (temp / "installed").write_text(uuid)
        os.link(temp / "profile.mobileprovision", PROFILE_DIR / (uuid + ".mobileprovision"))
        project = ci.IOS / ci.PBX
        project.write_text(policy.release_project(project.read_text(), team, uuid, build))
        verify_release(temp, team, uuid, build)
        options = temp / "ExportOptions.plist"
        options.write_bytes(plistlib.dumps(policy.export_options(team, uuid)))
        args = (web, build, team, identity.certificate, profile_bytes, profile["Entitlements"], code_inspector(temp))
    with stage("ARCHIVE"):
        archive = temp / "App.xcarchive"
        quiet(*xcode(temp), "-archivePath", archive, "archive")
    with stage("ARCHIVE_CHECK"):
        gate.verify_checkout(temp / "packages")
        policy.check_archive(archive, *args)
    with stage("EXPORT"):
        output = temp / "export"
        quiet("xcodebuild", "-exportArchive", "-archivePath", archive, "-exportPath", output,
              "-exportOptionsPlist", options)
    with stage("IPA_CHECK"):
        try:
            ipa, = output.glob("*.ipa")
            approved = ci.digest(ci.regular(ipa))
            policy.check_ipa(ipa, temp, archive, *args)
            actual_options = plistlib.loads(ci.regular(options))
            require(actual_options == policy.export_options(team, uuid), "Export settings changed")
        except (Exception, SystemExit) as error:
            report_refusal(error, archive, output, options, team, uuid, temp, args)
            raise  # The report never decides. The refusal always stands.
    print("Verified signed archive and local internal-only export")
    if delivery is not None:
        with stage("UPLOAD"):
            delivery.upload(ipa, approved, actual_options)


def cleanup(temp):
    os.chdir(temp.parent)
    require(not temp.is_symlink(), "Invalid cleanup directory")
    if not temp.exists():
        return
    try:
        remove_credentials(temp)
    finally:
        shutil.rmtree(temp)


def remove_credentials(temp):
    chain = temp / "ios.keychain-db"
    try:
        marker = temp / "installed"
        if marker.exists():
            uuid = ci.regular(marker).decode()
            require(policy.valid_profile_uuid(uuid), "Invalid cleanup marker")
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


def on_stop_signals(handler):
    for number in (signal.SIGINT, signal.SIGTERM):
        signal.signal(number, handler)


def interrupt(*_):
    # A cancelled job can send both signals. The second one must not cut the cleanup short.
    on_stop_signals(signal.SIG_IGN)
    raise Interrupted(1)


def run(arguments, root):
    """Runs one workflow step and reports only stage codes. An export always cleans up after itself."""
    require(arguments in (["prepare"], ["export"], ["cleanup"], ["internal"]), "Expected prepare, internal, export test or cleanup")
    command = arguments[0]
    failures = []
    try:
        if command == "prepare":
            with stage("PREPARE"):
                prepare(root)
        elif command == "export":
            on_stop_signals(interrupt)
            export(root)
        elif command == "internal":
            on_stop_signals(interrupt)
            with stage("SETUP"):
                delivery = tf.Delivery(os.environ)
            export(root, delivery)
    except StageError as error:
        failures.append(str(error))
    except STOPPED as error:
        # Stopped before the first stage, for example by the missing CMS signer review.
        failures.append(stage_text("SETUP", error))
    finally:
        if command != "prepare":
            on_stop_signals(signal.SIG_IGN)
            try:
                cleanup(root)
            except STOPPED as error:
                failures.append(stage_text("CLEANUP", error))
    if failures:
        # Never propagate tool output, arguments, subject fields or tracebacks.
        raise SystemExit("Internal export stopped: " + ", ".join(failures))


if __name__ == "__main__":
    require(sys.platform == "darwin" and os.environ.get("GITHUB_ACTIONS") == "true"
            and os.environ.get("RUNNER_ENVIRONMENT") == "github-hosted", "Hosted macOS runner only")
    os.umask(0o077)
    require(sys.argv[1:] != ["export"], "Standalone signing disabled")
    run(sys.argv[1:], Path(os.environ["RUNNER_TEMP"]).resolve() / "qrlog-internal")
