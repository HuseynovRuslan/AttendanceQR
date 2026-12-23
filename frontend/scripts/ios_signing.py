"""Platform-independent checks. Only the macOS adapter may supply trust evidence in CI."""
from dataclasses import dataclass
from datetime import datetime
import plistlib
import re
from zipfile import ZipFile

from ios_preflight import require
from ios_resources import checked_entries, ci, resources

# Xcode names a record after the XCFramework and its platform. Both SDKs are pinned by the reviewed SwiftPM lock.
SDK_SIGNATURES = ("Signatures/Capacitor.xcframework-ios.signature", "Signatures/Cordova.xcframework-ios.signature")


@dataclass(frozen=True)
class Identity:
    certificate: bytes
    team: str
    name: str
    valid_from: datetime
    expires: datetime
    trusted: bool
    private_key_matches: bool


def valid_profile_uuid(value):
    # Keep the spelling supplied by the profile for Xcode and the installed filename.
    return (isinstance(value, str)
            and re.fullmatch(r"[0-9A-Fa-f]{8}(?:-[0-9A-Fa-f]{4}){3}-[0-9A-Fa-f]{12}", value) is not None
            and value != "00000000-0000-0000-0000-000000000000")


def _exact_entries(values, *expected):
    # The expected entries are distinct. Do not silently deduplicate the input.
    return isinstance(values, list) and len(values) == len(expected) and all(x in values for x in expected)


def profile_entitlements(values, team):
    identifier = team + "." + ci.APP_ID
    groups = values.get("keychain-access-groups")
    require(values.get("application-identifier") == identifier
            and values.get("com.apple.developer.team-identifier") == team
            and values.get("get-task-allow") is False and values.get("beta-reports-active") is True
            and ("keychain-access-groups" not in values
                 or groups in ([identifier], [team + ".*"])
                 or _exact_entries(groups, team + ".*", "com.apple.token"))
            and set(values) <= {"application-identifier", "com.apple.developer.team-identifier",
                                "get-task-allow", "beta-reports-active", "keychain-access-groups"},
            "Unexpected distribution entitlements")


def signed_entitlements(claims, allowed, team):
    # TN3125: a profile is an allowlist. Wildcards are never claims.
    profile_entitlements(allowed, team)
    require(set(claims) <= set(allowed)
            and claims.get("application-identifier") == allowed["application-identifier"]
            and claims.get("com.apple.developer.team-identifier") == team
            and claims.get("beta-reports-active") is True and claims.get("get-task-allow", False) is False,
            "Unexpected signed entitlements")
    if "keychain-access-groups" in claims:
        require(claims["keychain-access-groups"] == [team + "." + ci.APP_ID],
                "Unexpected keychain entitlements")


def validate_profile(profile, cms_verified, identity, team, now):
    require(re.fullmatch("[A-Z0-9]{10}", team) and identity.team == team
            and identity.name.startswith("Apple Distribution: ") and identity.name.endswith(f" ({team})")
            and identity.trusted is True and identity.private_key_matches is True
            and identity.valid_from <= now < identity.expires and identity.certificate,
            "Invalid Apple Distribution identity")
    platforms = profile.get("Platform")
    require(cms_verified is True and profile["CreationDate"] <= now < profile["ExpirationDate"]
            and profile["TeamIdentifier"] == [team] and profile["ApplicationIdentifierPrefix"] == [team]
            and (platforms == ["iOS"] or _exact_entries(platforms, "iOS", "xrOS", "visionOS"))
            and "ProvisionedDevices" not in profile
            and "ProvisionsAllDevices" not in profile and profile["DeveloperCertificates"] == [identity.certificate]
            and valid_profile_uuid(profile.get("UUID")),
            "Invalid App Store Connect profile")
    profile_entitlements(profile["Entitlements"], team)


def release_project(project, team, uuid, build):
    # Only ID 504EC318 is the App target's Release configuration in the reviewed project.
    require(re.fullmatch("[A-Z0-9]{10}", team) and valid_profile_uuid(uuid)
            and re.fullmatch("[1-9][0-9]{0,8}", build), "Invalid build inputs")
    prefix, marker, rest = project.partition("504EC3181FED79650016851F /* Release */ = {")
    block, end, suffix = rest.partition("name = Release;")
    require(marker and end and block.count("CODE_SIGN_STYLE = Automatic;") == 1
            and block.count("CURRENT_PROJECT_VERSION = 1;") == 1
            and "MARKETING_VERSION = 1.0;" in block and "INFOPLIST_FILE = App/Info.plist;" in block,
            "App Release configuration changed")
    settings = ("CODE_SIGN_STYLE = Manual;", 'CODE_SIGN_IDENTITY = "Apple Distribution";',
                f'DEVELOPMENT_TEAM = "{team}";', f'PROVISIONING_PROFILE_SPECIFIER = "{uuid}";')
    block = block.replace("CODE_SIGN_STYLE = Automatic;", "\n\t\t\t\t".join(settings))
    return prefix + marker + block.replace("CURRENT_PROJECT_VERSION = 1;", f"CURRENT_PROJECT_VERSION = {build};") + end + suffix


def export_options(team, uuid):
    require(valid_profile_uuid(uuid), "Invalid export profile UUID")
    return {"method": "app-store-connect", "destination": "export", "teamID": team,
            "signingStyle": "manual", "signingCertificate": "Apple Distribution",
            "provisioningProfiles": {ci.APP_ID: uuid}, "manageAppVersionAndBuildNumber": False,
            "testFlightInternalTestingOnly": True, "uploadSymbols": False}


def signed_product(app, web, build, team, certificate, profile_bytes, allowed, inspect_signature):
    require(app.name == "App.app" and not app.is_symlink(), "Unexpected signed product")
    info = ci.check_common_product(app, web)
    require(info["CFBundleVersion"] == build and info["CFBundleShortVersionString"] == "1.0"
            and info.get("CAPACITOR_DEBUG", "") in ("", "NO", False)
            and ci.regular(app / "Assets.car"), "Signed build or assets mismatch")
    require(resources(app, web) == resources(ci.TARGET, web), "Generated app resources changed")
    for path in app.rglob("PrivacyInfo.xcprivacy"):
        manifest = plistlib.loads(ci.regular(path))
        require(manifest and manifest.get("NSPrivacyTracking", False) is False
                and any(key.startswith("NSPrivacy") for key in manifest), "Unexpected privacy declaration")
    require(profile_bytes and ci.regular(app / "embedded.mobileprovision") == profile_bytes,
            "Embedded profile mismatch")
    nested = set()
    for path in app.rglob("*"):
        require(not path.is_symlink(), "Linked product content")
        if path.suffix in (".framework", ".dylib"):
            require(path.parent == app / "Frameworks", "Unexpected nested code")
            nested.add(path)
        elif path.suffix in (".app", ".appex", ".xpc", ".plugin") or path.name == "embedded.mobileprovision":
            require(path == app / "embedded.mobileprovision", "Unexpected nested product")
    for path in [app, *sorted(nested)]:
        if path.suffix != ".dylib":
            require(ci.regular(path / "_CodeSignature/CodeResources"), "Missing signature resources")
        signer, claims = inspect_signature(path)
        require(certificate and certificate == signer, "Unexpected code signer")
        if path == app:
            signed_entitlements(claims, allowed, team)
        else:
            require(not claims, "Unexpected nested entitlements")


def check_archive(archive, *args):
    apps = archive / "Products/Applications"
    require(list(apps.iterdir()) == [apps / "App.app"], "Unexpected archive products")
    signed_product(apps / "App.app", *args)


def sdk_signatures(xcarchive):
    """The records in which Xcode notes who signed each binary SDK. Exactly the two reviewed SDKs are expected."""
    folder = xcarchive / "Signatures"
    require(sorted(path.relative_to(xcarchive).as_posix() for path in folder.rglob("*")) == sorted(SDK_SIGNATURES),
            "Unexpected SDK signatures in archive")
    records = {name: ci.regular(xcarchive / name) for name in SDK_SIGNATURES}
    require(all(records.values()), "Empty SDK signature in archive")
    return records


def check_ipa(ipa, temp, xcarchive, *args):
    # The export repeats the records next to Payload. Only exact copies are allowed, and all of them are expected.
    records = sdk_signatures(xcarchive)
    copied = {}
    root = temp / "unpacked"
    root.mkdir()
    with ZipFile(ipa) as archive:
        for entry in checked_entries(archive, 512 << 20):
            if entry.is_dir():
                continue
            if entry.filename.startswith(("SwiftSupport/", "Symbols/")):
                continue
            if entry.filename in records:
                copied[entry.filename] = archive.read(entry)
                continue
            require(entry.filename.startswith("Payload/App.app/"), "Unexpected IPA content")
            dest = root / entry.filename
            dest.parent.mkdir(parents=True, exist_ok=True)
            with dest.open("xb") as output:
                output.write(archive.read(entry))
            dest.chmod(0o700 if (entry.external_attr >> 16) & 0o111 else 0o600)
    require(copied == records, "SDK signatures changed during export")
    signed_product(root / "Payload/App.app", *args)
