"""Offline, synthetic only. From frontend: python -B scripts/test_ios_signing.py"""
from dataclasses import replace
from datetime import datetime, timedelta
import io
import json
import os
from pathlib import Path
import plistlib
import shutil
import stat
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch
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
        signing.check_archive(archive, *self.args, self.inspect)
        with ZipFile(self.temp / "test.ipa", "x") as ipa:
            for path in self.app.rglob("*"):
                if path.is_file():
                    ipa.write(path, "Payload/" + path.relative_to(self.temp).as_posix())
        signing.check_ipa(self.temp / "test.ipa", self.temp, *self.args, self.inspect)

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


if __name__ == "__main__":
    unittest.main()
