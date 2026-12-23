"""Explains why IPA_CHECK refused an export, without showing what the export contains.

It runs only after a refusal and cannot change it: ios_macos always raises the first error again.
Only the fixed words of this file and whole numbers are printed. File names, identifiers, values,
certificates, profiles and tool output are compared or counted here, and never printed.
"""
from collections import Counter
from contextlib import contextmanager
import plistlib
import re
import stat
from zipfile import BadZipFile, ZipFile

import ios_signing as policy
from ios_preflight import digest, regular, require
from ios_resources import checked_entries, ci

# Every message that a rule behind IPA_CHECK can refuse with. A test fails when a rule has no code here.
REFUSALS = {
    r"Missing file: .+": "FILE_MISSING",
    r"Unexpected symbolic link": "FILE_SYMLINK",
    r"Unexpected hard link": "FILE_HARD_LINK",
    r"Unsafe archive entry": "ZIP_UNSAFE_ENTRY",
    r"Unexpected IPA content": "ZIP_UNEXPECTED_CONTENT",
    r"Unexpected SDK signatures in archive": "SDK_SIGNATURES_ARCHIVE",
    r"Empty SDK signature in archive": "SDK_SIGNATURES_EMPTY",
    r"SDK signatures changed during export": "SDK_SIGNATURES_CHANGED",
    r"Unexpected signed product": "APP_FOLDER",
    r"Linked product content": "APP_SYMLINK",
    r"Unexpected nested code": "APP_CODE_OUTSIDE_FRAMEWORKS",
    r"Unexpected nested product": "APP_NESTED_PRODUCT",
    r"Missing app executable": "APP_EXECUTABLE",
    r"Product identity mismatch": "INFO_BUNDLE_ID",
    r"Invalid product device family or minimum iOS": "INFO_DEVICE_OR_MINIMUM_IOS",
    r"Expected QRLog Test": "INFO_DISPLAY_NAME",
    r"Invalid launch settings": "INFO_LAUNCH",
    r"Expected portrait only": "INFO_ORIENTATION",
    r"Missing NS\w+": "INFO_USAGE_MISSING",
    r"Product changed NS\w+": "INFO_USAGE_CHANGED",
    r"Missing encryption answer": "INFO_ENCRYPTION",
    r"Unexpected microphone or background location": "INFO_MICROPHONE_OR_LOCATION",
    r"Signed build or assets mismatch": "INFO_BUILD_OR_ASSETS",
    r"Product privacy manifest mismatch": "PRIVACY_APP_CHANGED",
    r"Missing \w+ SDK privacy manifest in App\.app": "PRIVACY_SDK_MISSING",
    r"Invalid \w+ SDK manifest": "PRIVACY_SDK_INVALID",
    r"Unexpected privacy declaration": "PRIVACY_DECLARATION",
    r"Unexpected Capacitor identity, server or plugin configuration": "WEB_CAPACITOR_CONFIG",
    r"Unexpected Cordova config": "WEB_CORDOVA_CONFIG",
    r"Missing web directory": "WEB_FOLDER_MISSING",
    r"Linked web content": "WEB_SYMLINK",
    r"Non-test web content": "WEB_NOT_TEST",
    r"Test API missing": "WEB_API_MISSING",
    r"Invalid profile stamp": "WEB_STAMP",
    r"Copied web files differ from the verified build": "WEB_FILES_CHANGED",
    r"Missing test assets": "WEB_ASSETS_MISSING",
    r"Unexpected web file": "WEB_UNEXPECTED_FILE",
    r"Unreferenced JavaScript": "WEB_UNREFERENCED_SCRIPT",
    r"Generated app resources changed": "WEB_RESOURCES_CHANGED",
    r"Embedded profile mismatch": "PROFILE_CHANGED",
    r"Missing signature resources": "SIGNATURE_RESOURCES",
    r"Unexpected code signer": "SIGNATURE_SIGNER",
    r"Unreadable entitlements": "ENTITLEMENTS_UNREADABLE",
    r"Unexpected distribution entitlements": "ENTITLEMENTS_PROFILE",
    r"Unexpected signed entitlements": "ENTITLEMENTS_APP",
    r"Unexpected keychain entitlements": "ENTITLEMENTS_KEYCHAIN",
    r"Unexpected nested entitlements": "ENTITLEMENTS_NESTED",
    r"Export settings changed": "OPTIONS_CHANGED",
    r"Invalid export profile UUID": "OPTIONS_PROFILE_UUID",
    r"Expected one IPA": "IPA_COUNT",
}
# Errors that are not a refusal by a rule. The first matching kind is used.
ERRORS = ((BadZipFile, "ZIP_UNREADABLE"), (plistlib.InvalidFileException, "PLIST_UNREADABLE"),
          (KeyError, "FIELD_MISSING"), (OSError, "FILE_UNREADABLE"), (ValueError, "VALUE_INVALID"))
CODES = {"OK", "TOOL_REFUSED", "RULE_UNKNOWN", "OTHER_ERROR", *REFUSALS.values(), *(name for _, name in ERRORS)}

# IPA entries that no rule allows. Any name outside this list is only counted.
OTHER_CONTENT = {"Signatures": "signatures", "BCSymbolMaps": "bcsymbolmaps", "WatchKitSupport": "watchkit",
                 "WatchKitSupport2": "watchkit", "MessagesApplicationSupport": "messages",
                 "MessagesApplicationExtensionSupport": "messages", "OnDemandResources": "on_demand",
                 "META-INF": "meta_inf", "__MACOSX": "macosx", "iTunesMetadata.plist": "itunes_metadata",
                 "iTunesArtwork": "itunes_artwork", "ExportOptions.plist": "export_options",
                 "DistributionSummary.plist": "summary", "AppThinning.plist": "thinning", "Packaging.log": "log"}
CLAIMS = {"application-identifier": "app_id", "com.apple.developer.team-identifier": "team",
          "beta-reports-active": "beta", "get-task-allow": "debug", "keychain-access-groups": "keychain"}
PRODUCTS = {".app": "app", ".appex": "appex", ".xpc": "xpc", ".plugin": "plugin"}
CHECKS = {"file", "zip", "sdk", "app", "options"}
SECTIONS = ("file", "zip", "sdk", "structure", "info", "privacy", "web", "profile", "signature", "entitlements",
            "options")
TOTALS = {"ipa_files", "ipa_links", "ipa_megabytes", "zip_entries", "zip_folders", "zip_megabytes", "app_files",
          "swift_support", "symbols", "sdk_signatures", "archive_signatures", "frameworks", "dylibs", "info_keys",
          "info_internal_only", "privacy_manifests", "web_files", "code_items", "app_claims", "profile_claims",
          "nested_claims"}
PROBLEMS = {
    "ipa_symlink", "zip_bad_name", "zip_duplicate", "zip_symlink", "zip_special", "zip_too_large", "zip_too_many",
    *("content_" + word for word in OTHER_CONTENT.values()), "content_ds_store", "content_apple_double",
    "content_other_app", "content_in_payload", "content_unknown_file", "content_unknown_folder",
    "sdk_signature_missing", "sdk_signature_changed", "archive_signature_missing", "archive_signature_extra",
    "archive_signature_empty",
    "app_missing", "app_code_outside_frameworks", "app_extra_profile", "app_executable",
    *("app_nested_" + word for word in PRODUCTS.values()),
    "info_bundle_id", "info_device_family", "info_minimum_ios", "info_display_name", "info_launch_screen",
    "info_status_bar", "info_orientation", "info_usage", "info_encryption", "info_microphone", "info_location",
    "info_build", "info_version", "info_debug", "assets_missing",
    "privacy_app_changed", "privacy_capacitor_missing", "privacy_cordova_missing", "privacy_unreadable",
    "privacy_empty", "privacy_tracking", "privacy_no_declaration",
    "web_missing", "web_extra", "web_changed", "web_capacitor_config", "web_cordova_config",
    "profile_missing", "profile_changed",
    "signature_resources", "signature_refused_app", "signature_refused_nested", "signature_signer_app",
    "signature_signer_nested",
    *(f"claim_{word}_{state}" for word in CLAIMS.values() for state in ("missing", "wrong", "not_in_profile")),
    "claim_unknown", *("nested_claim_" + word for word in CLAIMS.values()), "nested_claim_unknown",
    "options_changed", "options_missing", "options_extra", "options_links",
    *("unread_" + name for name in SECTIONS),
}


class Report:
    def __init__(self, tool_error, interrupted):
        self.tool_error = tool_error
        self.interrupted = interrupted
        self.checks = {}
        self.totals = Counter()
        self.problems = Counter()

    def code(self, error):
        if isinstance(error, self.tool_error):
            return "TOOL_REFUSED"
        if type(error) is SystemExit:
            return next((code for message, code in REFUSALS.items() if re.fullmatch(message, str(error.code))),
                        "RULE_UNKNOWN")
        return next((code for kind, code in ERRORS if isinstance(error, kind)), "OTHER_ERROR")

    def check(self, name, rule):
        """Runs one real rule again by itself, so an early refusal does not hide the later ones."""
        try:
            rule()
            self.checks[name] = "OK"
        except self.interrupted:
            raise
        except (Exception, SystemExit) as error:
            self.checks[name] = self.code(error)

    @contextmanager
    def section(self, name):
        """One unreadable part must not hide the others."""
        try:
            yield
        except self.interrupted:
            raise
        except (Exception, SystemExit):
            self.problems["unread_" + name] += 1

    def found(self, name, condition):
        self.problems[name] += bool(condition)

    def lines(self, error):
        """The complete output. Anything but a known word or a whole number stops it."""
        code = self.code(error)
        totals = {name: self.totals[name] for name in sorted(self.totals)}
        problems = {name: count for name, count in sorted(self.problems.items()) if count}
        require({code, *self.checks.values()} <= CODES and set(self.checks) <= CHECKS
                and set(totals) <= TOTALS and set(problems) <= PROBLEMS
                and all(type(value) is int for value in (*totals.values(), *problems.values())), "Unknown report word")

        def join(values):
            return " ".join(f"{name}={value}" for name, value in values.items()) or "none"
        return [f"IPA_CHECK refused: {code}", "IPA_CHECK rules: " + join(self.checks),
                "IPA_CHECK totals: " + join(totals), "IPA_CHECK problems: " + join(problems)]


def inspect_sdk_signatures(report, xcarchive):
    folder = xcarchive / "Signatures"
    found = {path.relative_to(xcarchive).as_posix(): path for path in folder.rglob("*")}
    report.totals["archive_signatures"] = len(found)
    report.problems["archive_signature_missing"] += len(set(policy.SDK_SIGNATURES) - set(found))
    report.problems["archive_signature_extra"] += len(set(found) - set(policy.SDK_SIGNATURES))
    report.problems["archive_signature_empty"] += sum(path.is_file() and not path.stat().st_size
                                                      for path in found.values())


def inspect_zip(report, ipa, root, xcarchive):
    """Counts the entries. Unpacks only safe files of App.app, so the app is checked even if the IPA has more."""
    seen = set()
    records = set()
    size = 0
    with ZipFile(ipa) as archive:
        for item in archive.infolist():
            name = item.filename.rstrip("/")
            parts = name.split("/")
            mode = stat.S_IFMT(item.external_attr >> 16)
            size += item.file_size
            bad = (not name or item.orig_filename != item.filename or any(p in ("", ".", "..") for p in parts)
                   or "\\" in name or ":" in name)
            wrong_type = mode not in (0, stat.S_IFDIR if item.is_dir() else stat.S_IFREG)
            duplicate = name.casefold() in seen
            seen.add(name.casefold())
            report.totals["zip_entries"] += 1
            report.totals["zip_folders"] += item.is_dir()
            report.found("zip_bad_name", bad)
            report.found("zip_duplicate", duplicate)
            report.found("zip_symlink", mode == stat.S_IFLNK)
            report.found("zip_special", wrong_type and mode != stat.S_IFLNK)
            if item.is_dir():
                continue
            if item.filename.startswith("SwiftSupport/"):
                report.totals["swift_support"] += 1
            elif item.filename.startswith("Symbols/"):
                report.totals["symbols"] += 1
            elif item.filename in policy.SDK_SIGNATURES:
                original = xcarchive / item.filename
                records.add(item.filename)
                report.totals["sdk_signatures"] += 1
                # The size is compared first, so an oversized entry is never unpacked.
                report.found("sdk_signature_changed", not original.is_file()
                             or original.stat().st_size != item.file_size
                             or original.read_bytes() != archive.read(item))
            elif not item.filename.startswith("Payload/App.app/"):
                report.problems[content_word(parts)] += 1
            else:
                report.totals["app_files"] += 1
                if not (bad or wrong_type or duplicate) and size <= 512 << 20 and len(seen) <= 4096:
                    dest = root / item.filename
                    dest.parent.mkdir(parents=True, exist_ok=True)
                    with dest.open("xb") as output:
                        output.write(archive.read(item))
                    dest.chmod(0o700 if (item.external_attr >> 16) & 0o111 else 0o600)
    report.problems["sdk_signature_missing"] += len(set(policy.SDK_SIGNATURES) - records)
    report.totals["zip_megabytes"] = size >> 20
    report.found("zip_too_large", size > 512 << 20)
    report.found("zip_too_many", len(seen) > 4096)


def content_word(parts):
    if parts[-1] == ".DS_Store":
        return "content_ds_store"
    if parts[-1].startswith("._"):
        return "content_apple_double"
    if parts[0] == "Payload":
        return "content_other_app" if len(parts) > 1 and parts[1].endswith(".app") else "content_in_payload"
    known = OTHER_CONTENT.get(parts[0])
    return "content_" + known if known else "content_unknown_" + ("folder" if len(parts) > 1 else "file")


def inspect_structure(report, app):
    report.found("app_missing", not app.is_dir())
    for path in app.rglob("*"):
        if path.suffix in (".framework", ".dylib"):
            report.totals["frameworks" if path.suffix == ".framework" else "dylibs"] += 1
            report.found("app_code_outside_frameworks", path.parent != app / "Frameworks")
        elif path.suffix in PRODUCTS:
            report.problems["app_nested_" + PRODUCTS[path.suffix]] += 1
        elif path.name == "embedded.mobileprovision":
            report.found("app_extra_profile", path != app / "embedded.mobileprovision")


def inspect_info(report, app, build):
    info = plistlib.loads(regular(app / "Info.plist"))
    original = plistlib.loads(regular(ci.IOS / ci.PLIST))
    report.totals["info_keys"] = len(info)
    report.totals["info_internal_only"] = int(info.get("TFInternalTestingOnly") is True)
    report.found("app_executable", info.get("CFBundleExecutable") != "App" or not (app / "App").is_file())
    for name, key, value in (("bundle_id", "CFBundleIdentifier", ci.APP_ID), ("device_family", "UIDeviceFamily", [1]),
                             ("minimum_ios", "MinimumOSVersion", "15.4"),
                             ("display_name", "CFBundleDisplayName", ci.APP_NAME),
                             ("launch_screen", "UILaunchStoryboardName", "LaunchScreen"),
                             ("status_bar", "UIStatusBarStyle", "UIStatusBarStyleDarkContent"),
                             ("build", "CFBundleVersion", build), ("version", "CFBundleShortVersionString", "1.0")):
        report.found("info_" + name, info.get(key) != value)
    report.found("info_orientation", {k: v for k, v in info.items() if k.startswith("UISupportedInterfaceOrientations")}
                 != {"UISupportedInterfaceOrientations": ci.PORTRAIT})
    for key in ("NSCameraUsageDescription", "NSLocationWhenInUseUsageDescription"):
        report.found("info_usage", not info.get(key) or info.get(key) != original.get(key))
    report.found("info_encryption", info.get("ITSAppUsesNonExemptEncryption") is not False)
    report.found("info_microphone", any(key.startswith("NSMicrophone") for key in info))
    report.found("info_location", any(key.startswith("NSLocationAlways") for key in info)
                 or "location" in info.get("UIBackgroundModes", []))
    report.found("info_debug", info.get("CAPACITOR_DEBUG", "") not in ("", "NO", False))
    report.found("assets_missing", not (app / "Assets.car").is_file() or not (app / "Assets.car").stat().st_size)


def inspect_privacy(report, app):
    owners = []
    for path in app.rglob("PrivacyInfo.xcprivacy"):
        report.totals["privacy_manifests"] += 1
        owners.append(path.parent.name)
        try:
            manifest = plistlib.loads(regular(path))
            report.found("privacy_empty", not manifest)
            report.found("privacy_tracking", manifest.get("NSPrivacyTracking", False) is not False)
            report.found("privacy_no_declaration", not any(key.startswith("NSPrivacy") for key in manifest))
            if path.parent == app:
                report.found("privacy_app_changed", manifest != plistlib.loads(regular(ci.IOS / ci.PRIVACY)))
        except report.interrupted:
            raise
        except (Exception, SystemExit):
            report.problems["privacy_unreadable"] += 1
    report.found("privacy_app_changed", app.name not in owners)
    report.found("privacy_capacitor_missing", not {"Capacitor.framework", "Capacitor.bundle"} & set(owners))
    report.found("privacy_cordova_missing",
                 not {"Cordova.framework", "Cordova.bundle", "CapacitorCordova.bundle"} & set(owners))


def inspect_web(report, app, expected):
    public = app / "public"
    actual = {path.relative_to(public).as_posix(): digest(regular(path))
              for path in public.rglob("*") if path.is_file()}
    report.totals["web_files"] = len(actual)
    report.problems["web_missing"] += len(set(expected) - set(actual))
    report.problems["web_extra"] += len(set(actual) - set(expected))
    report.problems["web_changed"] += sum(actual[name] != expected[name] for name in set(actual) & set(expected))
    for word, name in (("capacitor", "capacitor.config.json"), ("cordova", "config.xml")):
        report.found(f"web_{word}_config", not (app / name).is_file()
                     or regular(app / name) != regular(ci.TARGET / name))


def inspect_code(report, app, team, certificate, allowed, inspect_signature):
    nested = [path for path in app.rglob("*") if path.suffix in (".framework", ".dylib")]
    for path in [app, *sorted(nested)]:
        kind = "app" if path == app else "nested"
        report.totals["code_items"] += 1
        resources = path / "_CodeSignature/CodeResources"
        report.found("signature_resources", path.suffix != ".dylib"
                     and not (resources.is_file() and resources.stat().st_size))
        try:
            signer, claims = inspect_signature(path)
        except report.interrupted:
            raise
        except (Exception, SystemExit):
            report.problems["signature_refused_" + kind] += 1
            continue
        report.found("signature_signer_" + kind, signer != certificate)
        with report.section("entitlements"):
            if path == app:
                inspect_claims(report, claims, allowed, team)
            else:
                report.totals["nested_claims"] += len(claims)
                for key in claims:
                    report.problems["nested_claim_" + CLAIMS.get(key, "unknown")] += 1


def inspect_claims(report, claims, allowed, team):
    report.totals["app_claims"] = len(claims)
    report.totals["profile_claims"] = len(allowed)
    identifier = team + "." + ci.APP_ID
    expected = {"application-identifier": identifier, "com.apple.developer.team-identifier": team,
                "beta-reports-active": True, "get-task-allow": False, "keychain-access-groups": [identifier]}
    for key, word in CLAIMS.items():
        # The rules allow an app without these two.
        optional = key in ("get-task-allow", "keychain-access-groups")
        report.found(f"claim_{word}_missing", key not in claims and not optional)
        report.found(f"claim_{word}_wrong", key in claims and claims[key] != expected[key])
        report.found(f"claim_{word}_not_in_profile", key in claims and key not in allowed)
    report.problems["claim_unknown"] += len(set(claims) - set(CLAIMS))


def inspect_options(report, options, expected):
    report.found("options_links", options.stat().st_nlink != 1)
    actual = plistlib.loads(options.read_bytes())
    report.problems["options_missing"] += len(set(expected) - set(actual))
    report.problems["options_extra"] += len(set(actual) - set(expected))
    report.problems["options_changed"] += sum(actual[key] != expected[key] for key in set(actual) & set(expected))


def explain(error, xcarchive, output, options, expected_options, temp, args, tool_error, interrupted):
    """Prints the report. A fault of the report itself is only mentioned, because the refusal stands either way."""
    try:
        for line in examine(error, xcarchive, output, options, expected_options, temp, args, tool_error,
                            interrupted):
            print(line, flush=True)
    except interrupted:
        raise
    except (Exception, SystemExit):
        print("IPA_CHECK report unavailable", flush=True)


def examine(error, xcarchive, output, options, expected_options, temp, args, tool_error, interrupted):
    report = Report(tool_error, interrupted)
    web, build, team, certificate, profile, allowed, inspect_signature = args
    root = temp / "report"  # Inside the folder that cleanup() always deletes.
    app = root / "Payload/App.app"
    packages = sorted(output.glob("*.ipa"))
    report.totals["ipa_files"] = len(packages)

    def one_package():
        require(len(packages) == 1, "Expected one IPA")
        regular(packages[0])

    def unchanged_options():
        require(plistlib.loads(regular(options)) == expected_options, "Export settings changed")

    def safe_entries():
        with ZipFile(packages[0]) as archive:
            for _ in checked_entries(archive, 512 << 20):
                pass

    report.check("file", one_package)
    report.check("options", unchanged_options)
    report.check("sdk", lambda: policy.sdk_signatures(xcarchive))
    with report.section("sdk"):
        inspect_sdk_signatures(report, xcarchive)
    with report.section("options"):
        inspect_options(report, options, expected_options)
    if len(packages) == 1:
        with report.section("file"):
            report.found("ipa_symlink", packages[0].is_symlink())
            report.totals["ipa_links"] = packages[0].stat().st_nlink
            report.totals["ipa_megabytes"] = packages[0].stat().st_size >> 20
        report.check("zip", safe_entries)
        root.mkdir(mode=0o700)
        with report.section("zip"):
            inspect_zip(report, packages[0], root, xcarchive)
        report.check("app", lambda: policy.signed_product(app, *args))
        for name, inspect, values in (
                ("structure", inspect_structure, ()), ("info", inspect_info, (build,)),
                ("privacy", inspect_privacy, ()), ("web", inspect_web, (web,)),
                ("signature", inspect_code, (team, certificate, allowed, inspect_signature))):
            with report.section(name):
                inspect(report, app, *values)
        with report.section("profile"):
            embedded = app / "embedded.mobileprovision"
            report.found("profile_missing", not embedded.is_file())
            report.found("profile_changed", embedded.is_file() and embedded.read_bytes() != profile)
    return report.lines(error)
