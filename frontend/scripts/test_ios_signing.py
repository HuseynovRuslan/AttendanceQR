"""Offline, synthetic only. From frontend: python -B scripts/test_ios_signing.py"""
import base64
from contextlib import redirect_stderr, redirect_stdout
from dataclasses import replace
from datetime import datetime, timedelta
import hashlib
import io
import json
import os
from pathlib import Path
import plistlib
import shutil
import signal
import stat
import subprocess
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch
from xml.parsers.expat import ExpatError
from zipfile import ZipFile, ZipInfo

import ios_macos
import ios_preflight as gate
import ios_resources as transfer
import ios_signing as signing
import test_ios_unsigned as unsigned

ci = transfer.ci
TEAM = "SYNTH12345"
OTHER = "OTHER12345"
UUID = "11111111-2222-3333-4444-555555555555"
LOWER_UUID = "abcdef01-12ab-4abc-8bcd-123456789abc"
CLAIMS = {"application-identifier": TEAM + "." + ci.APP_ID, "com.apple.developer.team-identifier": TEAM,
          "get-task-allow": False, "beta-reports-active": True}
ENV = {"GITHUB_REPOSITORY": gate.REPO, "GITHUB_REF": gate.REF, "GITHUB_EVENT_NAME": "workflow_dispatch",
       "GITHUB_SHA": "a" * 40, "REQUESTED_SHA": "a" * 40, "LATEST_BUILD": "1", "BUILD_NUMBER": "2",
       "GITHUB_RUN_ID": "11", "GITHUB_RUN_ATTEMPT": "1"}
CERT = b"synthetic certificate"
PROFILE = b"synthetic envelope"
SDK_RECORDS = {name: plistlib.dumps({"signed": True, "synthetic": name}) for name in
               ("Signatures/Capacitor.xcframework-ios.signature", "Signatures/Cordova.xcframework-ios.signature")}


def write_records(xcarchive, records=None):
    """The SDK signature records that Xcode puts into an archive."""
    for name, data in (SDK_RECORDS if records is None else records).items():
        (xcarchive / name).parent.mkdir(parents=True, exist_ok=True)
        (xcarchive / name).write_bytes(data)


class Gates(unittest.TestCase):
    def test_dispatch(self):
        self.assertEqual(gate.request(ENV), "2")
        for key, value in (("GITHUB_REPOSITORY", "example/fork"), ("GITHUB_REF", "refs/heads/main"),
                           ("GITHUB_EVENT_NAME", "push"), ("REQUESTED_SHA", "b" * 40), ("REQUESTED_SHA", "a" * 8),
                           ("LATEST_BUILD", "2"), ("LATEST_BUILD", "3"), ("BUILD_NUMBER", "02"),
                           ("BUILD_NUMBER", "2\n"), ("LATEST_BUILD", "-1")):
            with self.subTest(key=key), self.assertRaises(SystemExit):
                gate.request({**ENV, key: value})

    def test_lock_is_exact(self):
        data = ci.regular(gate.LOCK)
        self.assertEqual(gate.validate_lock(data), "9b9fb0af76b2b653f6e9b999f658adc132b9ab4c")
        pin = json.loads(data)["pins"][0]
        for bad in (data + b" ", data.replace(b"\n", b"\r\n"), data[:-5], b'{"version":3,"version":3}',
                    data.replace(gate.ORIGIN_HASH.encode(), b"f" * 64),
                    data.replace(gate.REVISION.encode(), b"a" * 40), data.replace(b"8.4.2", b"8.4.3"),
                    data.replace(gate.URL.encode(), b"https://example.invalid"),
                    json.dumps({**json.loads(data), "pins": [pin, pin]}).encode(),
                    json.dumps({**json.loads(data), "extra": True}).encode()):
            with self.assertRaises(SystemExit):
                gate.validate_lock(bad)

    def test_invalid_lock_never_reaches_xcode(self):
        with TemporaryDirectory() as tmp, patch.object(ci, "run") as compiler:
            lock = Path(tmp).resolve() / "Package.resolved"
            lock.write_bytes(b"{}")
            with patch.object(gate, "LOCK", lock), self.assertRaises(SystemExit):
                ci.compile_app(Path(tmp), {}, {})
            compiler.assert_not_called()

    def test_project_and_export_are_scoped(self):
        source = (ci.IOS / ci.PBX).read_text()
        self.assertEqual(ci.digest(source.encode()), gate.PBX_SHA256)
        project = signing.release_project(source, TEAM, UUID, "2")
        self.assertEqual(project.count("CODE_SIGN_STYLE = Automatic;"), 1)
        self.assertEqual(project.count("CURRENT_PROJECT_VERSION = 1;"), 1)
        self.assertEqual(project.count("CURRENT_PROJECT_VERSION = 2;"), 1)
        self.assertEqual(project.count("PROVISIONING_PROFILE_SPECIFIER"), 1)
        self.assertEqual(source.split("504EC3181FED79650016851F /* Release */ =")[0],
                         project.split("504EC3181FED79650016851F /* Release */ =")[0])
        options = signing.export_options(TEAM, UUID)
        self.assertTrue(options["testFlightInternalTestingOnly"])
        self.assertFalse(options["manageAppVersionAndBuildNumber"])
        self.assertEqual(options["destination"], "export")
        self.assertEqual(options["provisioningProfiles"], {ci.APP_ID: UUID})
        args = ios_macos.xcode(Path("temporary"))
        self.assertIn("-onlyUsePackageVersionsFromResolvedFile", args)
        self.assertFalse(any("PROVISIONING" in str(arg) or "allowProvisioning" in str(arg) for arg in args))

    def test_help_requires_internal_only(self):
        text = " ".join(map(str, ios_macos.xcode(Path("scratch"))))
        text += " -resolvePackageDependencies -archivePath -exportArchive -exportOptionsPlist -exportPath\n"
        text += "\n".join(f"{key} : {value}" for key, value in signing.export_options(TEAM, UUID).items())
        gate.check_help(text)
        for option in ("testFlightInternalTestingOnly", "app-store-connect", "-skipPackageUpdates"):
            with self.assertRaises(SystemExit):
                gate.check_help(text.replace(option, "missing"))

    def test_checkout_must_stay_reviewed(self):
        with TemporaryDirectory() as directory:
            root = Path(directory).resolve()
            checkout = root / "checkouts" / gate.PACKAGE
            checkout.mkdir(parents=True)
            manifest = checkout / "Package.swift"
            manifest.write_bytes(b"// synthetic")
            good = [gate.REVISION.encode(), b"8.4.2", b""]
            with patch.object(gate, "REVIEWED_MANIFEST_SHA256", ci.digest(manifest.read_bytes())), \
                    patch.object(gate, "run") as git, patch("builtins.print"):
                git.side_effect = good
                gate.verify_checkout(root)
                for index, invalid in enumerate([b"a" * 40, b"8.4.3", b" M Package.swift"]):
                    git.side_effect = good[:index] + [invalid]
                    with self.assertRaises(SystemExit):
                        gate.verify_checkout(root)
                alternate = checkout / "Package@swift-6.swift"
                alternate.touch()
                with self.assertRaises(SystemExit):
                    gate.verify_checkout(root)
                alternate.unlink()
                manifest.write_bytes(b"changed")
                with self.assertRaises(SystemExit):
                    gate.verify_checkout(root)

    def test_missing_cms_trust_cannot_start_signing(self):
        self.assertIsNone(ios_macos.APPLE_PROFILE_SIGNER_SHA256)
        with patch.object(ios_macos, "quiet") as command, patch.object(ios_macos, "install_identity") as install:
            with self.assertRaisesRegex(SystemExit, "CMS signer"):
                ios_macos.export(Path("unused"))
            command.assert_not_called()
            install.assert_not_called()

    def test_cleanup_after_security_tool_failure(self):
        previous = Path.cwd()
        with TemporaryDirectory() as directory:
            root = Path(directory).resolve() / "temporary"
            root.mkdir()
            (root / "ios.keychain-db").touch()
            (root / "synthetic.ipa").touch()
            try:
                with patch.object(ios_macos, "quiet", side_effect=SystemExit("synthetic failure")):
                    with self.assertRaisesRegex(SystemExit, "synthetic failure"):
                        ios_macos.cleanup(root)
                self.assertFalse(root.exists())
            finally:
                os.chdir(previous)

    def test_cleanup_lowercase_uuid_removes_only_the_installed_link(self):
        with TemporaryDirectory() as directory:
            parent = Path(directory).resolve()
            root = parent / "temporary"
            root.mkdir()
            marker = root / "installed"
            marker.write_text(LOWER_UUID)
            source = root / "profile.mobileprovision"
            source.write_bytes(PROFILE)
            installed = parent / (LOWER_UUID + ".mobileprovision")
            os.link(source, installed)
            with patch.object(ios_macos, "PROFILE_DIR", parent):
                ios_macos.remove_credentials(root)
                self.assertFalse(installed.exists())
                installed.write_bytes(b"unrelated")
                ios_macos.remove_credentials(root)
                self.assertEqual(installed.read_bytes(), b"unrelated")
                marker.write_text("-" * 36)
                with self.assertRaises(SystemExit):
                    ios_macos.remove_credentials(root)

    def test_cleanup_is_idempotent_and_scoped(self):
        previous = Path.cwd()
        with TemporaryDirectory() as directory:
            parent = Path(directory).resolve()
            root = parent / "temporary"
            root.mkdir()
            (root / "installed").write_text(UUID)
            (root / "profile.mobileprovision").write_bytes(PROFILE)
            (root / "ios.keychain-db").touch()
            unrelated = parent / (UUID + ".mobileprovision")
            unrelated.write_bytes(b"unrelated synthetic file")
            try:
                with patch.object(ios_macos, "PROFILE_DIR", parent), patch.object(ios_macos, "quiet") as command:
                    ios_macos.cleanup(root)
                    ios_macos.cleanup(root)
                    command.assert_called_once_with("security", "delete-keychain", root / "ios.keychain-db")
                self.assertFalse(root.exists())
                self.assertEqual(unrelated.read_bytes(), b"unrelated synthetic file")
            finally:
                os.chdir(previous)


class Distribution(unittest.TestCase):
    def setUp(self):
        self.now = datetime(2026, 1, 2)
        start, end = self.now - timedelta(days=1), self.now + timedelta(days=1)
        self.identity = signing.Identity(CERT, TEAM, f"Apple Distribution: Synthetic ({TEAM})", start, end, True, True)
        self.profile = {"UUID": UUID, "TeamIdentifier": [TEAM], "ApplicationIdentifierPrefix": [TEAM],
                        "Platform": ["iOS"], "CreationDate": start, "ExpirationDate": end,
                        "DeveloperCertificates": [CERT], "Entitlements": CLAIMS}

    def verify(self, **changes):
        signing.validate_profile({**self.profile, **changes}, True, self.identity, TEAM, self.now)

    def test_observed_store_profile_shape(self):
        allowed = {**CLAIMS, "keychain-access-groups": [TEAM + ".*", "com.apple.token"]}
        changes = dict(Platform=["iOS", "xrOS", "visionOS"], UUID=LOWER_UUID, Entitlements=allowed)
        self.verify(**changes)
        with self.assertRaises(SystemExit):
            signing.validate_profile({**self.profile, **changes}, False, self.identity, TEAM, self.now)

    def test_platforms_are_exact(self):
        for valid in (["iOS"], ["iOS", "xrOS", "visionOS"], ["visionOS", "iOS", "xrOS"]):
            self.verify(Platform=valid)
        for bad in (None, [], "iOS", ["xrOS", "visionOS"], ["iOS", "macOS"], ["iOS", "xrOS"],
                    ["iOS", "iOS"], ["iOS", "xrOS", "visionOS", "iOS"],
                    ["iOS", "xrOS", "visionOS", "watchOS"], ["iOS", [], "visionOS"]):
            with self.subTest(platform=bad), self.assertRaises(SystemExit):
                self.verify(Platform=bad)

    def test_uuid_shape_and_case_preserved(self):
        source = (ci.IOS / ci.PBX).read_text()
        for value in (LOWER_UUID, LOWER_UUID.upper(), LOWER_UUID.capitalize()):
            self.verify(UUID=value)
            project = signing.release_project(source, TEAM, value, "2")
            self.assertIn(f'PROVISIONING_PROFILE_SPECIFIER = "{value}";', project)
            self.assertEqual(signing.export_options(TEAM, value)["provisioningProfiles"], {ci.APP_ID: value})
        for bad in (None, "", "-" * 36, "A" * 36, "0" * 8 + "-0000-0000-0000-" + "0" * 12,
                    LOWER_UUID + "\n", "{" + LOWER_UUID + "}", LOWER_UUID.replace("-", ""),
                    "z" + LOWER_UUID[1:], "../" + LOWER_UUID[3:]):
            with self.subTest(uuid=bad):
                with self.assertRaises(SystemExit):
                    self.verify(UUID=bad)
                with self.assertRaises(SystemExit):
                    signing.release_project(source, TEAM, bad, "2")
                with self.assertRaises(SystemExit):
                    signing.export_options(TEAM, bad)

    def test_token_is_only_a_profile_permission(self):
        key, wildcard, token = "keychain-access-groups", TEAM + ".*", "com.apple.token"
        exact = CLAIMS["application-identifier"]
        for groups in ([wildcard, token], [token, wildcard]):
            allowed = {**CLAIMS, key: groups}
            self.verify(Entitlements=allowed)
            signing.signed_entitlements(CLAIMS, allowed, TEAM)
            signing.signed_entitlements({**CLAIMS, key: [exact]}, allowed, TEAM)
            for bad in ([wildcard], [token], [exact, token], [OTHER + "." + ci.APP_ID], groups):
                with self.subTest(claim=bad), self.assertRaises(SystemExit):
                    signing.signed_entitlements({**CLAIMS, key: bad}, allowed, TEAM)
        for bad in ([], token, [token], [token, token], [wildcard, wildcard], [OTHER + ".*", token],
                    [wildcard, token, token], [wildcard, "unknown"], [wildcard, {}], ["*", token]):
            with self.subTest(profile=bad), self.assertRaises(SystemExit):
                self.verify(Entitlements={**CLAIMS, key: bad})

    def test_valid_and_untrusted_cms(self):
        self.verify()
        with self.assertRaises(SystemExit):
            signing.validate_profile(self.profile, False, self.identity, TEAM, self.now)
        with self.assertRaises(SystemExit):
            signing.validate_profile(self.profile, True, self.identity, OTHER, self.now)

    def test_untrusted_wrong_expired_or_unpaired_identity(self):
        for change in (dict(team=OTHER), dict(name="Apple Development: Fake"), dict(trusted=False),
                       dict(private_key_matches=False), dict(expires=self.now), dict(certificate=b"other"),
                       dict(valid_from=self.now + timedelta(hours=1))):
            with self.subTest(field=list(change)), self.assertRaises(SystemExit):
                signing.validate_profile(self.profile, True, replace(self.identity, **change), TEAM, self.now)

    def test_reject_non_store_and_expired_profile(self):
        for change in (dict(ProvisionedDevices=["fake"]), dict(ProvisionsAllDevices=True),
                       dict(TeamIdentifier=[OTHER]), dict(ApplicationIdentifierPrefix=[OTHER]),
                       dict(ExpirationDate=self.now), dict(DeveloperCertificates=[b"other"]),
                       dict(Platform=["macOS"]), dict(CreationDate=self.now + timedelta(hours=1))):
            with self.subTest(field=list(change)), self.assertRaises(SystemExit):
                self.verify(**change)

    def test_profile_allowlist_is_not_an_app_claim(self):
        key = "keychain-access-groups"
        wildcard = {**CLAIMS, key: [TEAM + ".*"]}
        exact = {**CLAIMS, key: [TEAM + "." + ci.APP_ID]}
        self.verify(Entitlements=wildcard)
        signing.signed_entitlements(exact, wildcard, TEAM)
        signing.signed_entitlements(CLAIMS, wildcard, TEAM)
        signing.signed_entitlements(exact, exact, TEAM)
        for claims, allowed in ((wildcard, wildcard), (exact, CLAIMS),
                                ({**exact, key: [TEAM + ".other"]}, wildcard),
                                ({**exact, key: [OTHER + "." + ci.APP_ID]}, wildcard),
                                ({**CLAIMS, "aps-environment": "production"}, wildcard),
                                ({**CLAIMS, "get-task-allow": True}, wildcard)):
            with self.assertRaises(SystemExit):
                signing.signed_entitlements(claims, allowed, TEAM)

    def test_each_signed_claim_is_checked(self):
        signing.signed_entitlements(CLAIMS, CLAIMS, TEAM)
        for name, value in (("application-identifier", TEAM + ".az.qrlog.app"),
                            ("application-identifier", OTHER + "." + ci.APP_ID),
                            ("com.apple.developer.team-identifier", OTHER),
                            ("beta-reports-active", False), ("get-task-allow", True)):
            with self.subTest(name=name, value=value), self.assertRaisesRegex(SystemExit, "signed entitlements"):
                signing.signed_entitlements({**CLAIMS, name: value}, CLAIMS, TEAM)
        for name in ("application-identifier", "com.apple.developer.team-identifier", "beta-reports-active"):
            claims = {key: value for key, value in CLAIMS.items() if key != name}
            with self.subTest(missing=name), self.assertRaisesRegex(SystemExit, "signed entitlements"):
                signing.signed_entitlements(claims, CLAIMS, TEAM)

    def test_entitlements(self):
        for change in ({"get-task-allow": True}, {"aps-environment": "development"},
                       {"beta-reports-active": False}, {"com.apple.developer.team-identifier": OTHER},
                       {"application-identifier": TEAM + ".*"}, {"application-identifier": TEAM + ".az.qrlog.app"},
                       {"keychain-access-groups": ["*"]}, {"extra": True}):
            with self.subTest(field=list(change)), self.assertRaises(SystemExit):
                self.verify(Entitlements={**CLAIMS, **change})


class Product(unittest.TestCase):
    def setUp(self):
        unsigned.Product.setUp(self)
        self.temp = self.app.parent
        self.info.update(CFBundleShortVersionString="1.0", CFBundleVersion="2", CAPACITOR_DEBUG="")
        (self.app / "Info.plist").write_bytes(plistlib.dumps(self.info))
        (self.app / "Assets.car").write_bytes(b"assets")
        (self.app / "config.xml").write_text(
            '<widget xmlns="http://www.w3.org/ns/widgets" version="1.0.0"><access origin="*"/></widget>')
        (self.web / "index.html").write_text(ci.API + ' qrlog-winter <script src="assets/index-abcdefgh.js"></script>')
        (self.web / "app.js").unlink()
        (self.web / "assets").mkdir()
        (self.web / "assets/index-abcdefgh.js").write_text(ci.API)
        shutil.copyfile(ci.IOS / ci.INTRO, self.web / ci.INTRO)
        for name in transfer.EMPTY:
            (self.web / name).touch()
        self.expected = ci.web_hashes(self.web)
        self.target = self.temp / "target"
        shutil.copytree(self.app, self.target)
        target_patch = patch.object(ci, "TARGET", self.target)
        target_patch.start()
        self.addCleanup(target_patch.stop)
        self.args = (self.expected, "2", TEAM, CERT, PROFILE, CLAIMS)
        self.scope = transfer.context(ENV)

    def signed(self):
        (self.app / "embedded.mobileprovision").write_bytes(PROFILE)
        for path in [self.app, *self.app.glob("Frameworks/*.framework")]:
            (path / "_CodeSignature").mkdir()
            (path / "_CodeSignature/CodeResources").write_bytes(b"synthetic signature")

    @staticmethod
    def inspect(path):
        return CERT, CLAIMS if path.name == "App.app" else {}

    def test_modes_reject_each_other(self):
        ci.check_product(self.app, self.expected)
        with self.assertRaisesRegex(SystemExit, "embedded.mobileprovision"):
            signing.signed_product(self.app, *self.args, self.inspect)
        self.signed()
        with self.assertRaisesRegex(SystemExit, "signing output"):
            ci.check_product(self.app, self.expected)
        signing.signed_product(self.app, *self.args, self.inspect)

    def test_archive_and_export(self):
        self.signed()
        archive = self.temp / "Test.xcarchive"
        shutil.copytree(self.app, archive / "Products/Applications/App.app")
        write_records(archive)
        signing.check_archive(archive, *self.args, self.inspect)
        self.check_ipa(archive, SDK_RECORDS)

    def check_ipa(self, archive, records):
        ipa_path = self.temp / "test.ipa"
        ipa_path.unlink(missing_ok=True)
        shutil.rmtree(self.temp / "unpacked", ignore_errors=True)
        with ZipFile(ipa_path, "x") as ipa:
            for path in self.app.rglob("*"):
                if path.is_file():
                    ipa.write(path, "Payload/" + path.relative_to(self.temp).as_posix())
            for name, data in records.items():
                ipa.writestr(name, data)
        signing.check_ipa(ipa_path, self.temp, archive, *self.args, self.inspect)

    def test_ipa_may_repeat_only_the_exact_sdk_records(self):
        self.signed()
        archive = self.temp / "Test.xcarchive"
        write_records(archive)
        capacitor, cordova = SDK_RECORDS
        self.check_ipa(archive, SDK_RECORDS)
        self.check_ipa(archive, {"Signatures/": b"", **SDK_RECORDS})
        same_length = b"X" + SDK_RECORDS[cordova][1:]
        for records in ({}, {capacitor: SDK_RECORDS[capacitor]}, {**SDK_RECORDS, cordova: b"changed"},
                        {**SDK_RECORDS, cordova: same_length},
                        {**SDK_RECORDS, cordova: b""}, {**SDK_RECORDS, cordova: SDK_RECORDS[capacitor]}):
            with self.subTest(records=sorted(records)), self.assertRaisesRegex(SystemExit, "changed during export"):
                self.check_ipa(archive, records)
        for extra in ("Signatures/Other.xcframework-ios.signature", "Signatures/run.sh", "Signatures/.DS_Store",
                      "Signatures/nested/Capacitor.xcframework-ios.signature", capacitor.lower(),
                      "signatures/Extra", capacitor + ".bak", "Payload/" + capacitor,
                      "Capacitor.xcframework-ios.signature"):
            with self.subTest(extra=extra), self.assertRaisesRegex(SystemExit, "IPA content|archive entry"):
                self.check_ipa(archive, {**SDK_RECORDS, extra: SDK_RECORDS[capacitor]})

    def test_archive_holds_exactly_the_reviewed_sdk_records(self):
        capacitor, cordova = SDK_RECORDS
        self.assertEqual(set(signing.SDK_SIGNATURES), set(SDK_RECORDS))
        archive = self.temp / "Test.xcarchive"
        write_records(archive)
        self.assertEqual(signing.sdk_signatures(archive), SDK_RECORDS)
        for records, message in (({}, "Unexpected SDK"), ({capacitor: b"x"}, "Unexpected SDK"),
                                 ({**SDK_RECORDS, "Signatures/Other.signature": b"x"}, "Unexpected SDK"),
                                 ({**SDK_RECORDS, "Signatures/nested/file": b"x"}, "Unexpected SDK"),
                                 ({**SDK_RECORDS, cordova: b""}, "Empty SDK")):
            shutil.rmtree(archive, ignore_errors=True)
            archive.mkdir()
            write_records(archive, records)
            with self.subTest(records=sorted(records)), self.assertRaisesRegex(SystemExit, message):
                signing.sdk_signatures(archive)

    @unittest.skipIf(os.name == "nt", "Symbolic links need extra rights on Windows")
    def test_archive_record_must_not_be_a_link(self):
        capacitor, cordova = SDK_RECORDS
        archive = self.temp / "Test.xcarchive"
        write_records(archive)
        (archive / cordova).unlink()
        (archive / cordova).symlink_to(archive / capacitor)
        with self.assertRaisesRegex(SystemExit, "symbolic link"):
            signing.sdk_signatures(archive)

    def test_nested_signature_and_signer(self):
        self.signed()
        for target in ("App.app", "Cordova.framework", "Capacitor.framework"):
            def wrong(path):
                return (b"other", {}) if path.name == target else self.inspect(path)
            with self.assertRaisesRegex(SystemExit, "signer"):
                signing.signed_product(self.app, *self.args, wrong)
        with self.assertRaisesRegex(SystemExit, "entitlements"):
            signing.signed_product(self.app, *self.args, lambda path: (CERT, {**CLAIMS, "get-task-allow": True}))
        (self.app / "Frameworks/Cordova.framework/_CodeSignature/CodeResources").unlink()
        with self.assertRaisesRegex(SystemExit, "CodeResources"):
            signing.signed_product(self.app, *self.args, self.inspect)

    def test_framework_must_not_have_entitlements(self):
        self.signed()
        signing.signed_product(self.app, *self.args, self.inspect)
        for target in ("Cordova.framework", "Capacitor.framework"):
            def inspect(path):
                # The app itself stays valid, so only the framework can be refused.
                return (CERT, {"get-task-allow": False}) if path.name == target else self.inspect(path)
            with self.subTest(target=target), self.assertRaisesRegex(SystemExit, "nested entitlements"):
                signing.signed_product(self.app, *self.args, inspect)

    def test_modified_product(self):
        self.signed()
        for name, data in (("public/index.html", b"https://api.qrlog.az"), ("public/" + ci.INTRO, b"changed"),
                           ("embedded.mobileprovision", b"other"), ("_CodeSignature/CodeResources", b""),
                           ("Frameworks/Cordova.framework/PrivacyInfo.xcprivacy", plistlib.dumps({})),
                           ("Info.plist", plistlib.dumps({**self.info, "CFBundleVersion": "1"}))):
            path = self.app / name
            original = path.read_bytes()
            path.write_bytes(data)
            with self.subTest(name=name), self.assertRaises(SystemExit):
                signing.signed_product(self.app, *self.args, self.inspect)
            path.write_bytes(original)

    def test_rehearsal_does_not_impersonate_dispatch(self):
        env = {**ENV, "GITHUB_EVENT_NAME": "push"}
        with self.assertRaises(SystemExit):
            transfer.context(env)
        with self.assertRaises(SystemExit):
            transfer.rehearsal_context(ENV)
        scope = transfer.rehearsal_context(env)
        before = set(self.temp.iterdir())
        with patch("builtins.print"):
            transfer.rehearse(self.app, self.web, self.temp, scope)
        self.assertEqual(set(self.temp.iterdir()), before)

    def test_resource_transfer(self):
        path = self.temp / "resources.zip"
        checksum = transfer.pack(self.app, self.web, path, self.scope)
        dest = self.temp / "new"
        dest.mkdir()
        data = path.read_bytes()
        for key in ("sha", "run", "attempt", "build"):
            with self.assertRaises(SystemExit):
                transfer.restore(data, dest, {**self.scope, key: "different"}, checksum)
        with self.assertRaises(SystemExit):
            transfer.restore(data, dest, self.scope, "0" * 64)
        with ZipFile(path, "a") as archive:
            archive.writestr("public/extra.js", b"")
        with self.assertRaises(SystemExit):
            transfer.restore(path.read_bytes(), dest, self.scope, checksum)
        self.assertEqual(transfer.restore(data, dest, self.scope, checksum), self.expected)

    def test_unsafe_archive(self):
        for path in ("../a", "/absolute", "folder\\file", "public/../../other", "linked"):
            with ZipFile(io.BytesIO(), "w") as archive:
                entry = ZipInfo(path)
                if path == "linked":
                    entry.external_attr = stat.S_IFLNK << 16
                archive.writestr(entry, "other")
                with self.assertRaises(SystemExit):
                    list(transfer.checked_entries(archive, 2048))

    def test_reject_foreign_script(self):
        (self.web / "assets/foreign-12345678.js").touch()
        with self.assertRaisesRegex(SystemExit, "Unreferenced"):
            transfer.pack(self.app, self.web, self.temp / "extra.zip", self.scope)
        (self.web / "run.sh").touch()
        with self.assertRaises(SystemExit):
            transfer.pack(self.app, self.web, self.temp / "foreign.zip", self.scope)


AZ_TEAM = "ZZ00000000"
AZ_NAME = f"Apple Distribution: ÇÖÜ Əİ ({AZ_TEAM})"
ASCII_NAME = f"Apple Distribution: Synthetic ({AZ_TEAM})"


class SelectedIdentity(unittest.TestCase):
    """Certificate name and identity checks. Every tool answer is synthetic."""

    PEM = b"synthetic pem"

    def setUp(self):
        self.calls = []
        self.rows = [(hashlib.sha1(CERT).hexdigest().upper(), AZ_NAME)]
        # Bytes measured with OpenSSL 1.1.1s and a throwaway certificate, without and with utf8.
        self.subject = b"CN=Apple Distribution: \xc7\xd6\xdc \\U018F\\U0130 (ZZ00000000)\nOU=ZZ00000000\n"
        self.subject_utf8 = (b"CN=Apple Distribution: \xc3\x87\xc3\x96\xc3\x9c \xc6\x8f\xc4\xb0 (ZZ00000000)\n"
                             b"OU=ZZ00000000\n")
        self.subject_escaped = self.subject_utf8
        self.line_end = b"\n"

    def tool(self, args, input=None, capture_output=False):
        self.assertTrue(capture_output)
        command = [str(arg) for arg in args]
        self.calls.append((command, input))
        if command[:2] == ["security", "find-identity"]:
            lines = [f'  {number}) {sha1} "{name}"' for number, (sha1, name) in enumerate(self.rows, 1)]
            output = "\n".join([*lines, f"     {len(self.rows)} valid identities found", ""]).encode()
        elif command[:2] == ["security", "find-certificate"]:
            output = self.PEM
        elif "-outform" in command:
            output = CERT
        else:
            options = command[command.index("-nameopt") + 1].split(",")
            output = self.subject
            if "utf8" in options:
                output = self.subject_escaped if "esc_ctrl" in options else self.subject_utf8
            output = b"subject=\n" + output + (b"notBefore=Dec  1 08:00:00 2026 GMT\n"
                                               b"notAfter=Dec  1 08:00:00 2027 GMT\n")
            output = output.replace(b"\n", self.line_end)
        return subprocess.CompletedProcess(command, 0, output, b"")

    def select(self):
        with patch.object(ios_macos.subprocess, "run", self.tool):
            return ios_macos.selected_identity(Path("synthetic.keychain-db"))

    def set_subject(self, subject):
        self.subject = self.subject_utf8 = self.subject_escaped = subject

    def check_policy(self, identity, team):
        profile = {"UUID": UUID, "TeamIdentifier": [team], "ApplicationIdentifierPrefix": [team],
                   "Platform": ["iOS"], "CreationDate": identity.valid_from, "ExpirationDate": identity.expires,
                   "DeveloperCertificates": [CERT],
                   "Entitlements": {**CLAIMS, "application-identifier": team + "." + ci.APP_ID,
                                    "com.apple.developer.team-identifier": team}}
        signing.validate_profile(profile, True, identity, team, datetime(2026, 12, 21))

    def test_azerbaijani_and_ascii_names(self):
        ascii_subject = f"CN={ASCII_NAME}\nOU={AZ_TEAM}\n".encode()
        for name, subject in ((AZ_NAME, None), (ASCII_NAME, ascii_subject)):
            for line_end in (b"\n", b"\r\n"):
                with self.subTest(name=name, line_end=line_end):
                    if subject:
                        self.set_subject(subject)
                    self.rows = [(self.rows[0][0], name)]
                    self.line_end = line_end
                    identity = self.select()
                    self.assertEqual((identity.name, identity.team, identity.certificate), (name, AZ_TEAM, CERT))
                    self.assertEqual((identity.valid_from, identity.expires),
                                     (datetime(2026, 12, 1, 8), datetime(2027, 12, 1, 8)))
                    self.check_policy(identity, AZ_TEAM)
                    self.assertEqual(self.calls[-1], (["openssl", "x509", "-noout", "-subject", "-nameopt",
                                                       "sep_multiline,utf8,esc_ctrl", "-dates"], self.PEM))

    def test_line_break_in_a_name_cannot_forge_the_team(self):
        # The certificate has no OU at all. Only its CN contains a line that looks like one.
        name = f"CN=Apple Distribution: A ({AZ_TEAM})".encode()
        self.subject = self.subject_utf8 = name + b"\n    OU=ZZ00000000\n"
        self.subject_escaped = name + b"\\0A    OU=ZZ00000000\n"
        with self.assertRaises(ValueError):
            self.select()

    def test_missing_duplicate_or_unreadable_subject(self):
        cn, ou = f"CN={ASCII_NAME}\n".encode(), f"OU={AZ_TEAM}\n".encode()
        self.set_subject(cn + ou)
        self.select()
        for label, subject in (("no CN", ou), ("empty CN", b"CN=\n" + ou), ("two CN", cn + cn + ou),
                               ("no OU", cn), ("empty OU", cn + b"OU=\n"), ("two OU", cn + ou + b"OU=OTHER00000\n")):
            with self.subTest(subject=label), self.assertRaises(ValueError):
                self.set_subject(subject)
                self.select()
        self.set_subject(cn.replace(b"Synthetic", b"Synth\xff") + ou)
        with self.assertRaises(UnicodeDecodeError):
            self.select()

    def test_wrong_team_or_certificate(self):
        for subject in (f"CN={ASCII_NAME}\nOU=OTHER00000\n",
                        f"CN=Apple Distribution: Synthetic (OTHER00000)\nOU={AZ_TEAM}\n"):
            self.set_subject(subject.encode())
            with self.subTest(subject=subject), self.assertRaisesRegex(SystemExit, "Distribution identity"):
                self.check_policy(self.select(), AZ_TEAM)
        self.rows = [("A" * 40, ASCII_NAME)]
        with self.assertRaisesRegex(SystemExit, "Identity mismatch"):
            self.select()

    def test_exactly_one_identity(self):
        self.set_subject(f"CN={ASCII_NAME}\nOU={AZ_TEAM}\n".encode())
        first = (self.rows[0][0], ASCII_NAME)
        self.rows = [first]
        self.select()
        for rows in ([], [first, first], [first, ("B" * 40, f"Apple Distribution: Other ({AZ_TEAM})")],
                     [first, ("B" * 40, f"Apple Development: Other ({AZ_TEAM})")]):
            self.rows = rows
            with self.subTest(count=len(rows)), self.assertRaises(ValueError):
                self.select()
        self.rows = [(first[0], f"Apple Development: Other ({AZ_TEAM})")]
        with self.assertRaises((SystemExit, ValueError)):
            self.select()


class FakeTools:
    """Replaces subprocess.run. It answers like the macOS tools, but only with synthetic data."""

    SIGNER = b"synthetic Apple signer"
    PREVIOUS_KEYCHAINS = ["/Users/synthetic/login.keychain-db", "/Users/synthetic/My Keys.keychain-db"]

    def __init__(self, app, profile, settings):
        self.app = app
        self.profile = plistlib.dumps(profile)
        self.other_decoder = self.profile
        self.settings = settings
        self.signers = 1
        self.app_claims = plistlib.dumps(CLAIMS)
        self.framework_claims = b""
        self.calls = []
        self.actions = []

    def on(self, *start, action):
        """Runs the action when a command begins with these words."""
        self.actions.append((list(start), action))

    def fail(self, *start):
        def refuse(command):
            return subprocess.CompletedProcess(command, 1, MARKER.encode(), MARKER.encode())
        self.on(*start, action=refuse)

    def used(self, *start):
        return [command for command in self.calls if command[:len(start)] == list(start)]

    def __call__(self, args, input=None, capture_output=False):
        # Tool output that is not captured would go straight to the public log.
        if not capture_output:
            raise AssertionError("Tool output was not captured")
        command = [str(arg) for arg in args]
        # xcodebuild has many shared options, so its calls are named by what they do.
        if command[0] == "xcodebuild":
            for name in ("-showBuildSettings", "-exportArchive", "archive"):
                if name in command:
                    command = ["xcodebuild", name, *command[1:]]
                    break
        self.calls.append(command)
        for start, action in self.actions:
            if command[:len(start)] == start:
                result = action(command)
                if result is not None:
                    return result
        answer = getattr(self, command[0])(command)
        # Tools may also write warnings while succeeding.
        return subprocess.CompletedProcess(command, 0, answer, MARKER.encode())

    def security(self, command):
        name = command[1]
        if name == "create-keychain":
            Path(command[-1]).write_bytes(b"synthetic keychain")
        elif name == "delete-keychain":
            Path(command[-1]).unlink()
        elif name == "list-keychains" and "-s" not in command:
            return "".join(f'    "{path}"\n' for path in self.PREVIOUS_KEYCHAINS).encode()
        elif name == "find-identity":
            return f'  1) {hashlib.sha1(CERT).hexdigest().upper()} "Apple Distribution: {MARKER} ({TEAM})"\n'.encode()
        elif name == "find-certificate":
            return b"synthetic pem"
        elif name == "cms":
            return self.other_decoder
        return b""

    def openssl(self, command):
        if command[1] == "smime":
            signer = Path(command[command.index("-signer") + 1])
            signer.write_bytes(b"-----BEGIN CERTIFICATE-----\n" * self.signers)
            return self.profile
        if "-in" in command:
            return self.SIGNER
        if "-outform" in command:
            return CERT
        day = "%b %d %H:%M:%S %Y GMT"
        now = datetime.now()
        return (f"subject=\n    CN=Apple Distribution: {MARKER} ({TEAM})\n    OU={TEAM}\n"
                f"notBefore={(now - timedelta(days=2)).strftime(day)}\n"
                f"notAfter={(now + timedelta(days=2)).strftime(day)}\n").encode()

    def codesign(self, command):
        path = Path(command[-1])
        for option in command:
            if option.startswith("--extract-certificates="):
                Path(option.partition("=")[2] + "0").write_bytes(CERT)
        if "--entitlements" in command:
            return self.app_claims if path.name == "App.app" else self.framework_claims
        return b""

    def xcodebuild(self, command):
        if command[1] == "-showBuildSettings":
            return json.dumps([{"target": "App", "buildSettings": self.settings}]).encode()
        if command[1] == "archive":
            archive = Path(command[command.index("-archivePath") + 1])
            shutil.copytree(self.app, archive / "Products/Applications/App.app")
            write_records(archive)
        if command[1] == "-exportArchive":
            output = Path(command[command.index("-exportPath") + 1])
            output.mkdir()
            with ZipFile(output / "App.ipa", "x") as ipa:
                for path in self.app.rglob("*"):
                    if path.is_file():
                        ipa.write(path, "Payload/" + path.relative_to(self.app.parent).as_posix())
                for name, data in SDK_RECORDS.items():
                    ipa.writestr(name, data)
        return b""


# Planted wherever private text could come from. It must never reach the log.
MARKER = "PRIVATE-MARKER"


class MacExport(unittest.TestCase):
    """The complete export step with mocked tools. This is not evidence about real macOS tools."""

    def setUp(self):
        product = Product()
        self.addCleanup(product.doCleanups)
        product.setUp()
        product.signed()
        base = product.temp
        self.root = base / MARKER / "qrlog-internal"
        self.root.mkdir(parents=True)
        # The only native files that the export step itself reads.
        for name in (ci.PBX, ci.PLIST, ci.PRIVACY):
            copy = self.root / ci.IOS / name
            copy.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(ci.IOS / name, copy)
        self.profiles = base / "profiles"
        self.profiles.mkdir()
        self.installed = self.profiles / (LOWER_UUID + ".mobileprovision")
        self.unrelated = self.profiles / (UUID + ".mobileprovision")
        self.unrelated.write_bytes(b"unrelated")

        now = datetime.now()
        profile = {"UUID": LOWER_UUID, "TeamIdentifier": [TEAM], "ApplicationIdentifierPrefix": [TEAM],
                   "Platform": ["iOS", "xrOS", "visionOS"], "DeveloperCertificates": [CERT],
                   "CreationDate": now - timedelta(days=2), "ExpirationDate": now + timedelta(days=2),
                   "Entitlements": {**CLAIMS, "keychain-access-groups": [TEAM + ".*", "com.apple.token"]}}
        settings = {"CONFIGURATION": "Release", "PRODUCT_BUNDLE_IDENTIFIER": ci.APP_ID, "MARKETING_VERSION": "1.0",
                    "CURRENT_PROJECT_VERSION": "2", "CODE_SIGN_STYLE": "Manual", "DEVELOPMENT_TEAM": TEAM,
                    "PROVISIONING_PROFILE_SPECIFIER": LOWER_UUID, "CODE_SIGN_IDENTITY": "Apple Distribution",
                    "PLATFORM_NAME": "iphoneos", "TARGETED_DEVICE_FAMILY": "1", "IPHONEOS_DEPLOYMENT_TARGET": "15.4"}
        self.tools = FakeTools(product.app, profile, settings)
        self.secrets = {"IOS_TEAM_ID": TEAM, "IOS_DIST_P12_PASSWORD": MARKER,
                        "IOS_DIST_P12_BASE64": base64.b64encode(MARKER.encode()).decode(),
                        "IOS_TEST_PROFILE_BASE64": base64.b64encode(PROFILE).decode()}
        # Checked by other tests. A fake checkout would only repeat them here.
        self.inputs = patch.object(ios_macos, "verify_inputs", return_value=product.expected)
        for patcher in (patch.object(ios_macos.subprocess, "run", self.tools), self.inputs,
                        patch.object(ios_macos, "PROFILE_DIR", self.profiles),
                        patch.object(ios_macos, "APPLE_PROFILE_SIGNER_SHA256", ci.digest(FakeTools.SIGNER)),
                        patch.object(gate, "verify_checkout"),
                        patch.dict(os.environ, {**ENV, **self.secrets})):
            patcher.start()
            self.addCleanup(patcher.stop)
        for number in (signal.SIGINT, signal.SIGTERM):
            self.addCleanup(signal.signal, number, signal.getsignal(number))
        self.addCleanup(os.chdir, Path.cwd())

    def run_step(self, name="export"):
        """Returns everything the step would write to the log."""
        self.log = io.StringIO()
        message = ""
        with redirect_stdout(self.log), redirect_stderr(self.log):
            try:
                ios_macos.run([name], self.root)
            except SystemExit as error:
                message = str(error)
        log = self.log.getvalue() + message
        for private in (MARKER, str(self.root), CERT.decode(), LOWER_UUID, TEAM, self.secrets["IOS_DIST_P12_BASE64"]):
            self.assertNotIn(private, log)
        return message

    def assert_clean(self):
        self.assertFalse(self.root.exists())
        self.assertFalse(self.installed.exists())
        self.assertEqual(self.unrelated.read_bytes(), b"unrelated")
        self.assertEqual(self.tools.used("security", "list-keychains")[-1],
                         ["security", "list-keychains", "-d", "user", "-s", *FakeTools.PREVIOUS_KEYCHAINS])
        self.assertEqual(len(self.tools.used("security", "delete-keychain")), 1)

    def test_success(self):
        self.assertEqual(self.run_step(), "")
        self.assertEqual(self.log.getvalue(), "Verified signed archive and local internal-only export\n")
        self.assert_clean()
        for name in ("IOS_DIST_P12_BASE64", "IOS_DIST_P12_PASSWORD", "IOS_TEST_PROFILE_BASE64"):
            self.assertNotIn(name, os.environ)
        steps = [command[1] for command in self.tools.calls if command[0] in ("security", "xcodebuild")]
        self.assertEqual(steps, ["find-certificate", "cms", "list-keychains", "create-keychain",
                                 "set-keychain-settings", "unlock-keychain", "list-keychains", "import",
                                 "set-key-partition-list", "find-identity", "find-certificate",
                                 "-showBuildSettings", "archive", "-exportArchive", "list-keychains",
                                 "delete-keychain"])

    def test_each_failure_names_its_stage(self):
        for stage, command in (("PROFILE_CMS", ("openssl", "smime")), ("IDENTITY", ("security", "import")),
                               ("PROJECT", ("xcodebuild", "-showBuildSettings")), ("ARCHIVE", ("xcodebuild", "archive")),
                               ("ARCHIVE_CHECK", ("codesign", "--verify")), ("EXPORT", ("xcodebuild", "-exportArchive"))):
            with self.subTest(stage=stage):
                self.restart()
                self.tools.fail(*command)
                self.assertEqual(self.run_step(), f"Internal export stopped: {stage} (ToolError)")
                self.assertFalse(self.root.exists())
                self.assertFalse(self.installed.exists())

    def restart(self):
        """A new fixture for the next subtest."""
        self.doCleanups()
        self.setUp()

    def test_refused_values_name_their_stage(self):
        def empty_team():
            os.environ["IOS_TEAM_ID"] = ""

        def missing_password():
            del os.environ["IOS_DIST_P12_PASSWORD"]

        def no_approved_signer():
            ios_macos.APPLE_PROFILE_SIGNER_SHA256 = None

        def changed_inputs():
            ios_macos.verify_inputs.side_effect = SystemExit(MARKER)

        def line_break_in_profile():
            os.environ["IOS_TEST_PROFILE_BASE64"] += "\n"

        def expired_profile():
            profile = plistlib.loads(self.tools.profile)
            profile["ExpirationDate"] = profile["CreationDate"]
            self.tools.profile = self.tools.other_decoder = plistlib.dumps(profile)

        def wrong_setting():
            self.tools.settings["DEVELOPMENT_TEAM"] = MARKER

        def foreign_profile():
            self.installed.write_bytes(b"foreign")

        def two_packages(command):
            output = Path(command[command.index("-exportPath") + 1])
            output.mkdir()
            for name in ("one.ipa", MARKER + ".ipa"):
                (output / name).touch()
            return subprocess.CompletedProcess(command, 0, b"", b"")

        for expected, change in (
                ("SETUP (SystemExit)", empty_team), ("SETUP (KeyError)", missing_password),
                ("SETUP (SystemExit)", no_approved_signer), ("INPUTS (SystemExit)", changed_inputs),
                ("PROFILE_CMS (ValueError)", line_break_in_profile), ("PROFILE_POLICY (SystemExit)", expired_profile),
                ("PROJECT (SystemExit)", wrong_setting), ("PROJECT (FileExistsError)", foreign_profile),
                ("IPA_CHECK (ValueError)",
                 lambda: self.tools.on("xcodebuild", "-exportArchive", action=two_packages))):
            with self.subTest(change=getattr(change, "__name__", "")):
                self.restart()
                change()
                self.assertEqual(self.run_step(), "Internal export stopped: " + expected)
                self.assertFalse(self.root.exists())
                if change is foreign_profile:
                    self.assertEqual(self.installed.read_bytes(), b"foreign")

    def test_cleanup_failure_does_not_hide_the_first_one(self):
        self.tools.fail("xcodebuild", "archive")
        self.tools.fail("security", "delete-keychain")
        self.assertEqual(self.run_step(), "Internal export stopped: ARCHIVE (ToolError), CLEANUP (ToolError)")
        self.assertFalse(self.root.exists())

    def test_cleanup_failure_alone_fails_the_step(self):
        self.tools.fail("security", "delete-keychain")
        self.assertEqual(self.run_step(), "Internal export stopped: CLEANUP (ToolError)")
        self.assertFalse(self.root.exists())

    def test_unknown_error_class_name_stays_private(self):
        def explode(command):
            raise type(MARKER, (Exception,), {})(MARKER)
        self.tools.on("xcodebuild", "archive", action=explode)
        self.assertEqual(self.run_step(), "Internal export stopped: ARCHIVE (OtherError)")
        self.assert_clean()

    def test_signal_at_any_point_still_cleans_up(self):
        for number in (signal.SIGINT, signal.SIGTERM):
            for stage, command in (("IDENTITY", ("security", "import")), ("ARCHIVE", ("xcodebuild", "archive")),
                                   ("EXPORT", ("xcodebuild", "-exportArchive"))):
                with self.subTest(number=number, stage=stage):
                    self.restart()
                    # Call the registered handler. No real signal is sent to the test process.
                    self.tools.on(*command, action=lambda _: signal.getsignal(number)(number, None))
                    self.assertEqual(self.run_step(), f"Internal export stopped: {stage} (Interrupted)")
                    self.assert_clean()

    def test_second_signal_cannot_stop_the_cleanup(self):
        during_cleanup = []

        def remember(_):
            during_cleanup.append([signal.getsignal(number) for number in (signal.SIGINT, signal.SIGTERM)])
        self.tools.on("xcodebuild", "archive", action=lambda _: signal.getsignal(signal.SIGINT)(signal.SIGINT, None))
        self.tools.on("security", "delete-keychain", action=remember)
        self.run_step()
        self.assertEqual(during_cleanup, [[signal.SIG_IGN, signal.SIG_IGN]])
        self.assert_clean()

    def test_keyboard_interrupt_has_no_traceback(self):
        def stop(command):
            raise KeyboardInterrupt(MARKER)
        self.tools.on("security", "import", action=stop)
        self.assertEqual(self.run_step(), "Internal export stopped: IDENTITY (KeyboardInterrupt)")
        self.assert_clean()

    def test_partial_import(self):
        def half_import(command):
            # The key file is still on disk when the import fails.
            self.assertEqual((self.root / "identity.p12").read_bytes(), MARKER.encode())
            return subprocess.CompletedProcess(command, 1, b"", MARKER.encode())
        self.tools.on("security", "import", action=half_import)
        self.assertEqual(self.run_step(), "Internal export stopped: IDENTITY (ToolError)")
        self.assert_clean()
        self.assertEqual(self.tools.used("xcodebuild"), [])

    def test_keychain_that_was_never_created(self):
        self.tools.fail("security", "create-keychain")
        self.assertEqual(self.run_step(), "Internal export stopped: IDENTITY (ToolError)")
        self.assertFalse(self.root.exists())
        self.assertEqual(self.tools.used("security", "delete-keychain"), [])
        self.assertEqual(self.tools.calls[-1][-2:], FakeTools.PREVIOUS_KEYCHAINS)

    def test_partial_export(self):
        def half_export(command):
            output = Path(command[command.index("-exportPath") + 1])
            output.mkdir()
            (output / "App.ipa").write_bytes(b"incomplete")
            # The profile is installed at this point, next to an unrelated one.
            self.assertTrue(self.installed.samefile(self.root / "profile.mobileprovision"))
            return subprocess.CompletedProcess(command, 1, b"", b"")
        self.tools.on("xcodebuild", "-exportArchive", action=half_export)
        self.assertEqual(self.run_step(), "Internal export stopped: EXPORT (ToolError)")
        self.assert_clean()

    def test_repeated_cleanup_does_nothing(self):
        self.tools.fail("xcodebuild", "archive")
        self.run_step()
        count = len(self.tools.calls)
        self.assertEqual(self.run_step("cleanup"), "")
        self.assertEqual(self.run_step("cleanup"), "")
        self.assertEqual(len(self.tools.calls), count)
        self.assert_clean()

    def test_failed_restore_still_deletes_the_keychain(self):
        def refuse_restore(command):
            if command[-1] == FakeTools.PREVIOUS_KEYCHAINS[-1]:
                return subprocess.CompletedProcess(command, 1, b"", b"")
        self.tools.on("security", "list-keychains", action=refuse_restore)
        self.assertEqual(self.run_step(), "Internal export stopped: CLEANUP (ToolError)")
        self.assertEqual(len(self.tools.used("security", "delete-keychain")), 1)
        self.assertFalse(self.root.exists())

    def test_prepare_failure_and_unknown_step(self):
        with patch.object(ios_macos, "prepare", side_effect=SystemExit(MARKER)):
            self.assertEqual(self.run_step("prepare"), "Internal export stopped: PREPARE (SystemExit)")
        for arguments in ([], ["upload"], ["export", "again"]):
            with self.subTest(arguments=arguments), self.assertRaisesRegex(SystemExit, "Expected prepare"):
                ios_macos.run(arguments, self.root)
        self.assertEqual(self.tools.calls, [])

    def decode(self):
        (self.root / "profile.mobileprovision").write_bytes(PROFILE)
        return ios_macos.decode_profile(self.root)

    def test_profile_envelope_command(self):
        self.assertEqual(self.decode(), plistlib.loads(self.tools.profile))
        verify, = self.tools.used("openssl", "smime")
        self.assertEqual(verify, ["openssl", "smime", "-verify", "-inform", "DER",
                                  "-in", str(self.root / "profile.mobileprovision"), "-purpose", "any",
                                  "-CAfile", str(self.root / "roots.pem"), "-signer", str(self.root / "cms.pem")])

    def test_profile_envelope_signer_and_second_decoder(self):
        for signers in (0, 2):
            self.tools.signers = signers
            with self.subTest(signers=signers), self.assertRaisesRegex(SystemExit, "Untrusted CMS signer"):
                self.decode()
        self.tools.signers = 1
        for pin in (None, ci.digest(CERT)):
            with self.subTest(pin=pin), patch.object(ios_macos, "APPLE_PROFILE_SIGNER_SHA256", pin), \
                    self.assertRaisesRegex(SystemExit, "Untrusted CMS signer"):
                self.decode()
        self.tools.other_decoder = plistlib.dumps({"UUID": UUID})
        with self.assertRaisesRegex(SystemExit, "CMS decode mismatch"):
            self.decode()

    def inspect(self, name):
        return ios_macos.code_inspector(self.root)(self.tools.app.parent / name)

    def test_codesign_commands(self):
        # The entitlement form is the one in Apple TN3125.
        path = str(self.tools.app)
        self.assertEqual(self.inspect("App.app"), (CERT, CLAIMS))
        verify, certificates, entitlements = self.tools.used("codesign")
        self.assertEqual(verify, ["codesign", "--verify", "--strict", "--deep", path])
        self.assertEqual(certificates[:2] + certificates[3:], ["codesign", "-d", path])
        self.assertEqual(entitlements, ["codesign", "--display", "--entitlements", "-", "--xml", path])
        for command in (("codesign", "--verify"), ("codesign", "-d"), ("codesign", "--display")):
            with self.subTest(command=command):
                self.tools.actions.clear()
                self.tools.fail(*command)
                with self.assertRaises(ios_macos.ToolError):
                    self.inspect("App.app")

    def test_empty_and_unreadable_entitlements_are_different(self):
        self.assertEqual(self.inspect("Frameworks/Cordova.framework"), (CERT, {}))
        for output in (b"\n", b"[Dict]\n\t[Key] get-task-allow\n", self.tools.app_claims[:-20],
                       plistlib.dumps(CLAIMS, fmt=plistlib.FMT_BINARY)):
            self.tools.framework_claims = output
            with self.subTest(output=output[:12]), self.assertRaises(ExpatError):
                self.inspect("Frameworks/Cordova.framework")
        # Valid XML, but an empty list or text is not an empty set of entitlements.
        for value in ([], ""):
            self.tools.framework_claims = plistlib.dumps(value)
            with self.subTest(value=value), self.assertRaisesRegex(SystemExit, "Unreadable entitlements"):
                self.inspect("Frameworks/Cordova.framework")

    def test_missing_app_entitlements_stop_the_export(self):
        self.tools.app_claims = b""
        self.assertEqual(self.run_step(), "Internal export stopped: ARCHIVE_CHECK (SystemExit)")
        self.assert_clean()

    def test_every_release_setting_is_checked(self):
        ios_macos.verify_release(self.root, TEAM, LOWER_UUID, "2")
        for name, value in list(self.tools.settings.items()):
            self.tools.settings[name] = "changed"
            with self.subTest(name=name), self.assertRaisesRegex(SystemExit, "Release settings"):
                ios_macos.verify_release(self.root, TEAM, LOWER_UUID, "2")
            self.tools.settings[name] = value


if __name__ == "__main__":
    unittest.main()
