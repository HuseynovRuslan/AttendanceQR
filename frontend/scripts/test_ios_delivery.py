"""Offline model and IPA_CHECK report. No uploader, real credential, Apple client or network transport."""
import ast
import builtins
from contextlib import redirect_stdout
import io
import json
import os
from pathlib import Path
import plistlib
import re
import shutil
import signal
import stat
import struct
import subprocess
import sys
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import Mock, patch
from zipfile import ZipFile, ZipInfo

import ios_ipa_report as report
import ios_macos
import ios_preflight as gate
import ios_sdk_signatures
import ios_signing as policy
import ios_simulator
import ios_testflight
import test_ios_signing as fixtures

ci = fixtures.ci


class Delivery(unittest.TestCase):
    def setUp(self):
        self.product = fixtures.Product()
        self.addCleanup(self.product.doCleanups)
        self.product.setUp()
        self.product.signed()
        self.ipa = self.product.temp / "synthetic.ipa"
        self.env = dict(fixtures.ENV)
        self.options = policy.export_options(fixtures.TEAM, fixtures.UUID)
        self.attempts = set()
        self.transport = Mock(return_value="accepted")
        self.pack()
        self.reviewed = gate.digest(gate.regular(self.ipa))

    def pack(self):
        with ZipFile(self.ipa, "w") as archive:
            for path in self.product.app.rglob("*"):
                if path.is_file():
                    archive.write(path, "Payload/" + path.relative_to(self.product.temp).as_posix())
            for name, data in fixtures.SDK_RECORDS.items():
                archive.writestr(name, data)

    def simulate(self, approved=False):
        gate.require(approved is True, "Separate approval required")
        build = gate.request(self.env)
        gate.require(self.options.get("testFlightInternalTestingOnly") is True
                     and self.options == policy.export_options(fixtures.TEAM, fixtures.UUID),
                     "Internal-only export required")
        payload = gate.regular(self.ipa)
        gate.require(gate.digest(payload) == self.reviewed, "Changed IPA")
        with TemporaryDirectory() as directory:
            root = Path(directory).resolve()
            copy = root / "checked.ipa"
            copy.write_bytes(payload)
            web, _, *identity = self.product.args
            fixtures.write_records(root / "Test.xcarchive")
            policy.check_ipa(copy, root, root / "Test.xcarchive", web, build, *identity, self.product.inspect)
        key = (fixtures.ci.APP_ID, "1.0", build)
        gate.require(key not in self.attempts, "Duplicate or unresolved delivery")
        # Reserve before the mock call. Even a timeout consumes this attempt.
        self.attempts.add(key)
        return self.transport(payload, self.env["GITHUB_SHA"])

    def test_disabled_and_duplicate(self):
        with self.assertRaises(SystemExit):
            self.simulate()
        self.transport.assert_not_called()
        self.assertEqual(self.simulate(True), "accepted")
        with self.assertRaises(SystemExit):
            self.simulate(True)
        self.transport.assert_called_once_with(gate.regular(self.ipa), self.env["GITHUB_SHA"])

    def test_unknown_outcome_never_retries(self):
        self.transport.side_effect = TimeoutError
        with self.assertRaises(TimeoutError):
            self.simulate(True)
        with self.assertRaises(SystemExit):
            self.simulate(True)
        self.transport.assert_called_once()

    def test_unreviewed_inputs(self):
        for key, value in (("LATEST_BUILD", ""), ("LATEST_BUILD", "2"), ("GITHUB_SHA", "b" * 40),
                           ("GITHUB_REF", "refs/heads/main"), ("BUILD_NUMBER", "3")):
            self.env = {**fixtures.ENV, key: value}
            with self.subTest(key=key), self.assertRaises(SystemExit):
                self.simulate(True)
        self.env = dict(fixtures.ENV)
        self.options["testFlightInternalTestingOnly"] = False
        with self.assertRaises(SystemExit):
            self.simulate(True)
        self.options["testFlightInternalTestingOnly"] = True
        with self.ipa.open("ab") as stream:
            stream.write(b"modified")
        with self.assertRaisesRegex(SystemExit, "Changed IPA"):
            self.simulate(True)
        self.transport.assert_not_called()

    def test_reject_wrong_bundle_version_or_unsigned_ipa_even_with_new_digest(self):
        info = self.product.app / "Info.plist"
        for change in ({"CFBundleIdentifier": "az.qrlog.app"}, {"CFBundleShortVersionString": "1.1"}, {}):
            info.write_bytes(plistlib.dumps({**self.product.info, **change}))
            if not change:
                (self.product.app / "_CodeSignature/CodeResources").unlink()
            self.pack()
            self.reviewed = gate.digest(gate.regular(self.ipa))
            with self.assertRaises(SystemExit):
                self.simulate(True)
        self.transport.assert_not_called()


class ReportWords(unittest.TestCase):
    """The report may print only fixed words and numbers, and must know every rule."""

    # What stands in a message for the parts that a rule fills in.
    SAMPLES = {"key": "NSCameraUsageDescription", "sdk": "Capacitor", "path.name": "PRIVATE.plist"}

    def rules(self):
        """The messages of all rules that check_ipa and the rest of IPA_CHECK can reach, read from the source."""
        functions = {}
        for name in ("ios_preflight.py", "ios_resources.py", "ios-unsigned.py", "ios_signing.py", "ios_macos.py"):
            tree = ast.parse(Path(__file__).with_name(name).read_text(encoding="utf-8"))
            functions.update((node.name, node) for node in ast.walk(tree) if isinstance(node, ast.FunctionDef))
        pending = ["regular", "check_ipa", "export_options", "code_inspector", "read_entitlements"]
        seen, messages = set(), {"Export settings changed"}  # The only rule written in export() itself.
        while pending:
            name = pending.pop()
            if name in seen or name not in functions:
                continue
            seen.add(name)
            for node in ast.walk(functions[name]):
                if not isinstance(node, ast.Call):
                    continue
                # Only our own functions: "check(...)" or "ci.check(...)", never a method such as subprocess.run.
                called = ast.unparse(node.func).removeprefix("ci.").removeprefix("policy.")
                pending.append(called)
                if called == "require":
                    text = node.args[1]
                    messages.add(text.value if isinstance(text, ast.Constant) else "".join(
                        part.value if isinstance(part, ast.Constant) else self.SAMPLES[ast.unparse(part.value)]
                        for part in text.values))
        self.assertTrue({"signed_product", "check_common_product", "resources", "web_hashes", "checked_entries",
                         "signed_entitlements", "check_sdk_manifests"} <= seen)
        return messages

    def test_every_rule_has_exactly_one_code(self):
        messages = self.rules()
        self.assertGreater(len(messages), 40)
        for message in messages:
            with self.subTest(message=message):
                self.assertEqual(len([p for p in report.REFUSALS if re.fullmatch(p, message)]), 1)
        for pattern in report.REFUSALS:
            with self.subTest(pattern=pattern):
                self.assertTrue(pattern == "Expected one IPA" or any(re.fullmatch(pattern, m) for m in messages))
        self.assertEqual(len(set(report.REFUSALS.values())), len(report.REFUSALS))

    def test_signing_does_not_load_the_report(self):
        # A new process, because this one has already loaded the module.
        code = "import sys; sys.path.insert(0, sys.argv[1]); import ios_macos; print('ios_ipa_report' in sys.modules)"
        loaded = subprocess.run([sys.executable, "-B", "-c", code, str(Path(__file__).resolve().parent)],
                                capture_output=True, check=True)
        self.assertEqual(loaded.stdout.split(), [b"False"])

    def test_words_are_fixed(self):
        for word in report.CODES:
            self.assertRegex(word, r"\A[A-Z_]+\Z")
        for word in report.TOTALS | report.PROBLEMS:
            self.assertRegex(word, r"\A[a-z_]+\Z")

    def test_errors_are_reduced_to_codes(self):
        subject = report.Report(ios_macos.ToolError, ios_macos.Interrupted)
        for error, code in ((ios_macos.ToolError(fixtures.MARKER), "TOOL_REFUSED"),
                            (SystemExit(fixtures.MARKER), "RULE_UNKNOWN"), (SystemExit(1), "RULE_UNKNOWN"),
                            (KeyError(fixtures.MARKER), "FIELD_MISSING"),
                            (ValueError(fixtures.MARKER), "VALUE_INVALID"),
                            (FileNotFoundError(fixtures.MARKER), "FILE_UNREADABLE"),
                            (RuntimeError(fixtures.MARKER), "OTHER_ERROR")):
            with self.subTest(code=code):
                self.assertEqual(subject.code(error), code)

    def test_unknown_words_and_values_stop_the_report(self):
        for place, name, value in (("totals", fixtures.MARKER, 1), ("problems", fixtures.MARKER, 1),
                                   ("totals", "ipa_files", fixtures.MARKER), ("problems", "info_build", 1.5),
                                   ("checks", "app", fixtures.MARKER), ("checks", fixtures.MARKER, "OK")):
            subject = report.Report(ios_macos.ToolError, ios_macos.Interrupted)
            getattr(subject, place)[name] = value
            with self.subTest(place=place, name=name), self.assertRaisesRegex(SystemExit, "Unknown report word"):
                subject.lines(SystemExit("Unexpected IPA content"))


ACCEPTED = {"file": "OK", "zip": "OK", "sdk": "OK", "app": "OK", "options": "OK"}


class IpaReport(unittest.TestCase):
    """The real export step with fake tools. Only the exported IPA differs from the archive that was accepted.

    run_step() also checks that no planted private text, path, team, profile or certificate reaches the log.
    """

    def setUp(self):
        self.fx = fixtures.MacExport()
        self.addCleanup(self.fx.doCleanups)
        self.fx.setUp()

    def export(self, edit=None, extra=(), entries=(), after=None, records=fixtures.SDK_RECORDS):
        """Makes the fake Xcode export an IPA that was changed after the archive."""
        def action(command):
            output = Path(command[command.index("-exportPath") + 1])
            output.mkdir()
            source = output.parent / "changed/App.app"
            shutil.copytree(self.fx.tools.app, source)
            if edit:
                edit(source)
            with ZipFile(output / "App.ipa", "x") as ipa:
                for path in sorted(source.rglob("*")):
                    if path.is_file():
                        ipa.write(path, "Payload/" + path.relative_to(source.parent).as_posix())
                for name, data in records.items():
                    ipa.writestr(name, data)
                for name in extra:
                    ipa.writestr(name, fixtures.MARKER)
                for entry in entries:
                    ipa.writestr(entry, fixtures.MARKER)
            if after:
                after(output)
            return subprocess.CompletedProcess(command, 0, b"", b"")
        self.fx.tools.on("xcodebuild", "-exportArchive", action=action)

    def exported_code(self, answer):
        """Changes what codesign says about the exported app only. The archive was already accepted."""
        def action(command):
            if any(part in ("unpacked", "report") for part in Path(command[-1]).parts):
                return answer(command, Path(command[-1]).name)
        self.fx.tools.on("codesign", action=action)

    def refused(self, code, kind="SystemExit", **problems):
        self.assertEqual(self.fx.run_step(), f"Internal export stopped: IPA_CHECK ({kind})")
        self.fx.assert_clean()
        lines = self.fx.log.getvalue().splitlines()
        self.assertEqual([line.split(":")[0] for line in lines],
                         ["IPA_CHECK refused", "IPA_CHECK rules", "IPA_CHECK totals", "IPA_CHECK problems"])
        self.assertEqual(lines[0], "IPA_CHECK refused: " + code)
        self.assertEqual(self.values(lines[3]), problems)
        return self.values(lines[1]), self.values(lines[2])

    @staticmethod
    def values(line):
        words = line.partition(": ")[2].split()
        pairs = [word.partition("=")[::2] for word in words if word != "none"]
        return {name: int(value) if value.isdigit() else value for name, value in pairs}

    def restart(self):
        self.doCleanups()
        self.setUp()

    @staticmethod
    def info(**changes):
        def edit(app):
            path = app / "Info.plist"
            path.write_bytes(plistlib.dumps({**plistlib.loads(path.read_bytes()), **changes}))
        return edit

    @staticmethod
    def write(name, data):
        def edit(app):
            (app / name).parent.mkdir(parents=True, exist_ok=True)
            (app / name).write_bytes(data)
        return edit

    @staticmethod
    def remove(name):
        return lambda app: (app / name).unlink()

    def test_accepted_export_is_not_reported(self):
        with patch.object(report, "explain") as explain:
            self.export(self.info(TFInternalTestingOnly=True), extra=("SwiftSupport/iphoneos/a.dylib", "Symbols/a"))
            self.assertEqual(self.fx.run_step(), "")
            explain.assert_not_called()
        self.assertEqual(self.fx.log.getvalue(), "Verified signed archive and local internal-only export\n")

    def test_unexpected_content_does_not_hide_the_app_result(self):
        private = fixtures.MARKER
        for name, word in (("BCSymbolMaps/" + private, "bcsymbolmaps"), ("iTunesMetadata.plist", "itunes_metadata"),
                           (private, "unknown_file"), (private + "/file", "unknown_folder"),
                           ("Payload/" + private, "in_payload"), ("Payload/Other.app/" + private, "other_app"),
                           ("Payload/.DS_Store", "ds_store"), ("__MACOSX/._" + private, "apple_double")):
            with self.subTest(word=word):
                self.restart()
                self.export(extra=(name,))
                rules, totals = self.refused("ZIP_UNEXPECTED_CONTENT", **{"content_" + word: 1})
                self.assertEqual(rules, ACCEPTED)
                self.assertEqual((totals["ipa_files"], totals["ipa_links"], totals["code_items"]), (1, 1, 3))

    def test_ipa_file(self):
        def second_name(output):
            os.link(output / "App.ipa", output / "copy")

        def second_package(output):
            (output / (fixtures.MARKER + ".ipa")).touch()

        def unreadable(output):
            (output / "App.ipa").write_bytes(b"incomplete")
        self.export(after=second_name)
        rules, totals = self.refused("FILE_HARD_LINK")
        self.assertEqual((rules["file"], rules["app"], totals["ipa_links"]), ("FILE_HARD_LINK", "OK", 2))
        self.restart()
        self.export(after=second_package)
        rules, totals = self.refused("VALUE_INVALID", "ValueError")
        self.assertEqual((rules, totals), ({"file": "IPA_COUNT", "options": "OK", "sdk": "OK"},
                                           {"ipa_files": 2, "archive_signatures": 2}))
        self.restart()
        self.export(after=unreadable)
        self.assertIn("Internal export stopped: IPA_CHECK", self.fx.run_step())
        self.assertIn("IPA_CHECK refused: ZIP_UNREADABLE\n", self.fx.log.getvalue())
        self.assertIn("unread_zip=1", self.fx.log.getvalue())
        self.fx.assert_clean()

    def test_zip_entries(self):
        link = ZipInfo("Payload/App.app/" + fixtures.MARKER)
        link.external_attr = stat.S_IFLNK << 16
        # From report/Payload/App.app this name leads next to the temporary folder, which cleanup does not delete.
        outside = "../../../../escaped"
        self.export(entries=(link,))
        rules, _ = self.refused("ZIP_UNSAFE_ENTRY", zip_symlink=1)
        self.assertEqual((rules["zip"], rules["app"]), ("ZIP_UNSAFE_ENTRY", "OK"))
        self.restart()
        self.export(entries=("Payload/App.app/" + outside, "PAYLOAD/app.app/info.plist"))
        self.refused("ZIP_UNSAFE_ENTRY", zip_bad_name=1, zip_duplicate=1, content_unknown_folder=1)
        self.assertFalse((self.fx.root.parent / "escaped").exists())

    def test_app_content(self):
        private = fixtures.MARKER
        for code, edit, problems in (
                ("INFO_BUNDLE_ID", self.info(CFBundleIdentifier=private), {"info_bundle_id": 1}),
                ("INFO_DEVICE_OR_MINIMUM_IOS", self.info(MinimumOSVersion="16.0"), {"info_minimum_ios": 1}),
                ("INFO_DISPLAY_NAME", self.info(CFBundleDisplayName=private), {"info_display_name": 1}),
                ("INFO_LAUNCH", self.info(UIStatusBarStyle=private), {"info_status_bar": 1}),
                ("INFO_ORIENTATION", self.info(**{"UISupportedInterfaceOrientations~ipad": [private]}),
                 {"info_orientation": 1}),
                ("INFO_USAGE_CHANGED", self.info(NSCameraUsageDescription=private), {"info_usage": 1}),
                ("INFO_USAGE_MISSING", self.info(NSCameraUsageDescription=""), {"info_usage": 1}),
                ("INFO_ENCRYPTION", self.info(ITSAppUsesNonExemptEncryption=True), {"info_encryption": 1}),
                ("INFO_MICROPHONE_OR_LOCATION", self.info(NSMicrophoneUsageDescription=private),
                 {"info_microphone": 1}),
                ("INFO_BUILD_OR_ASSETS", self.info(CFBundleVersion=private), {"info_build": 1}),
                ("FILE_MISSING", self.remove("Assets.car"), {"assets_missing": 1}),
                ("APP_EXECUTABLE", self.remove("App"), {"app_executable": 1}),
                ("PRIVACY_APP_CHANGED",
                 self.write("PrivacyInfo.xcprivacy", plistlib.dumps({"NSPrivacyTracking": False})),
                 {"privacy_app_changed": 1}),
                ("PRIVACY_SDK_MISSING", self.remove("Frameworks/Cordova.framework/PrivacyInfo.xcprivacy"),
                 {"privacy_cordova_missing": 1}),
                ("PRIVACY_DECLARATION",
                 self.write("Frameworks/Capacitor.framework/PrivacyInfo.xcprivacy",
                            plistlib.dumps({"NSPrivacyTracking": True})), {"privacy_tracking": 1}),
                ("WEB_FILES_CHANGED", self.write("public/" + private, b""), {"web_extra": 1}),
                ("WEB_FILES_CHANGED", self.write("public/" + ci.INTRO, b"changed"), {"web_changed": 1}),
                ("WEB_CAPACITOR_CONFIG", self.write("capacitor.config.json", b"{}"), {"web_capacitor_config": 1}),
                ("PROFILE_CHANGED", self.write("embedded.mobileprovision", private.encode()), {"profile_changed": 1}),
                ("FILE_MISSING", self.remove("embedded.mobileprovision"), {"profile_missing": 1}),
                ("APP_CODE_OUTSIDE_FRAMEWORKS", self.write(private + ".dylib", b"x"),
                 {"app_code_outside_frameworks": 1}),
                ("APP_NESTED_PRODUCT", self.write(f"PlugIns/{private}.appex/x", b"x"), {"app_nested_appex": 1}),
                ("SIGNATURE_RESOURCES", self.write("_CodeSignature/CodeResources", b""), {"signature_resources": 1})):
            with self.subTest(code=code, problems=problems):
                self.restart()
                self.export(edit)
                rules, _ = self.refused(code, **problems)
                self.assertEqual(rules, {**ACCEPTED, "app": code})

    def test_several_problems_are_all_counted(self):
        def edit(app):
            self.info(CFBundleVersion="9", CAPACITOR_DEBUG="YES")(app)
            self.write("embedded.mobileprovision", b"other")(app)
            self.remove("public/version.json" if (app / "public/version.json").exists() else "public/cordova.js")(app)
        self.export(edit, extra=("iTunesArtwork",))
        rules, _ = self.refused("ZIP_UNEXPECTED_CONTENT", content_itunes_artwork=1, info_build=1, info_debug=1,
                                profile_changed=1, web_missing=1)
        self.assertEqual(rules["app"], "WEB_FILES_CHANGED")

    def test_entitlements(self):
        keychain = "keychain-access-groups"
        for code, claims, problems in (
                ("ENTITLEMENTS_APP", {**fixtures.CLAIMS, fixtures.MARKER: True}, {"claim_unknown": 1}),
                ("ENTITLEMENTS_APP", {**fixtures.CLAIMS, "get-task-allow": True}, {"claim_debug_wrong": 1}),
                ("ENTITLEMENTS_APP", {k: v for k, v in fixtures.CLAIMS.items() if k != "beta-reports-active"},
                 {"claim_beta_missing": 1}),
                ("ENTITLEMENTS_KEYCHAIN", {**fixtures.CLAIMS, keychain: [fixtures.TEAM + ".*"]},
                 {"claim_keychain_wrong": 1})):
            def answer(command, name, claims=claims):
                if "--entitlements" in command and name == "App.app":
                    return subprocess.CompletedProcess(command, 0, plistlib.dumps(claims), b"")
            with self.subTest(problems=problems):
                self.restart()
                self.exported_code(answer)
                _, totals = self.refused(code, **problems)
                self.assertEqual((totals["app_claims"], totals["profile_claims"]), (len(claims), 5))

    def test_framework_entitlements(self):
        def answer(command, name):
            if "--entitlements" in command and name == "Cordova.framework":
                return subprocess.CompletedProcess(command, 0, plistlib.dumps({"get-task-allow": False,
                                                                              fixtures.MARKER: 1}), b"")
        self.exported_code(answer)
        _, totals = self.refused("ENTITLEMENTS_NESTED", nested_claim_debug=1, nested_claim_unknown=1)
        self.assertEqual(totals["nested_claims"], 2)

    def test_signers_and_refused_signature(self):
        def other_signer(command, name):
            for option in command:
                if option.startswith("--extract-certificates=") and name == "Capacitor.framework":
                    Path(option.partition("=")[2] + "0").write_bytes(fixtures.MARKER.encode())
                    return subprocess.CompletedProcess(command, 0, b"", b"")

        def broken(command, name):
            if "--verify" in command and name == "App.app":
                return subprocess.CompletedProcess(command, 1, b"", fixtures.MARKER.encode())
        self.exported_code(other_signer)
        self.refused("SIGNATURE_SIGNER", signature_signer_nested=1)
        self.restart()
        self.exported_code(broken)
        self.refused("TOOL_REFUSED", "ToolError", signature_refused_app=1)

    def test_export_options(self):
        def edit(output):
            path = output.parent / "ExportOptions.plist"
            options = plistlib.loads(path.read_bytes())
            path.write_bytes(plistlib.dumps({**options, "testFlightInternalTestingOnly": False, fixtures.MARKER: 1}))
        self.export(after=edit)
        rules, _ = self.refused("OPTIONS_CHANGED", options_changed=1, options_extra=1)
        self.assertEqual(rules, {**ACCEPTED, "options": "OPTIONS_CHANGED"})

    def test_sdk_signatures_in_the_ipa(self):
        capacitor, cordova = fixtures.SDK_RECORDS
        private = fixtures.MARKER
        for records, code, problems in (
                ({}, "SDK_SIGNATURES_CHANGED", {"sdk_signature_missing": 2}),
                ({capacitor: fixtures.SDK_RECORDS[capacitor]}, "SDK_SIGNATURES_CHANGED", {"sdk_signature_missing": 1}),
                ({**fixtures.SDK_RECORDS, cordova: private}, "SDK_SIGNATURES_CHANGED", {"sdk_signature_changed": 1}),
                ({**fixtures.SDK_RECORDS, "Signatures/" + private: private}, "ZIP_UNEXPECTED_CONTENT",
                 {"content_signatures": 1})):
            with self.subTest(problems=problems):
                self.restart()
                self.export(records=records)
                rules, totals = self.refused(code, **problems)
                self.assertEqual(rules, ACCEPTED)
                self.assertEqual(totals["archive_signatures"], 2)

    def test_a_folder_does_not_replace_a_missing_sdk_signature(self):
        capacitor, cordova = fixtures.SDK_RECORDS
        self.export(records={cordova: fixtures.SDK_RECORDS[cordova], capacitor + "/": b""})
        _, totals = self.refused("SDK_SIGNATURES_CHANGED", sdk_signature_missing=1)
        self.assertEqual(totals["sdk_signatures"], 1)

    def test_an_oversized_sdk_signature_is_never_unpacked(self):
        capacitor, cordova = fixtures.SDK_RECORDS
        folder = TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        root = Path(folder.name).resolve()
        fixtures.write_records(root / "App.xcarchive")
        with ZipFile(root / "App.ipa", "x") as ipa:
            ipa.writestr(capacitor, fixtures.SDK_RECORDS[capacitor])
            ipa.writestr(cordova, b"0" * 100_000)
        subject = report.Report(ios_macos.ToolError, ios_macos.Interrupted)
        unpacked = []
        read = ZipFile.read
        with patch.object(ZipFile, "read", lambda archive, item: unpacked.append(item.filename) or read(archive, item)):
            report.inspect_zip(subject, root / "App.ipa", root / "report", root / "App.xcarchive")
        self.assertEqual(unpacked, [capacitor])
        self.assertEqual((subject.problems["sdk_signature_changed"], subject.problems["sdk_signature_missing"]), (1, 0))

    def test_sdk_signatures_in_the_archive(self):
        capacitor, cordova = fixtures.SDK_RECORDS

        def change(output):
            xcarchive = output.parent / "App.xcarchive"
            (xcarchive / capacitor).write_bytes(b"")
            (xcarchive / cordova).rename(xcarchive / "Signatures" / fixtures.MARKER)
        self.export(after=change)
        rules, _ = self.refused("SDK_SIGNATURES_ARCHIVE", archive_signature_missing=1, archive_signature_extra=1,
                                archive_signature_empty=1, sdk_signature_changed=2)
        self.assertEqual(rules, {**ACCEPTED, "sdk": "SDK_SIGNATURES_ARCHIVE"})

    def test_a_broken_report_never_changes_the_refusal(self):
        for fault in (RuntimeError(fixtures.MARKER), SystemExit(fixtures.MARKER), SystemExit(0),
                      ios_macos.ToolError(fixtures.MARKER)):
            with self.subTest(fault=type(fault).__name__):
                self.restart()
                self.export(extra=("iTunesArtwork",))
                with patch.object(report, "examine", side_effect=fault):
                    self.assertEqual(self.fx.run_step(), "Internal export stopped: IPA_CHECK (SystemExit)")
                self.assertEqual(self.fx.log.getvalue(), "IPA_CHECK report unavailable\n")
                self.fx.assert_clean()

    def test_a_fault_of_explain_keeps_the_first_error(self):
        def second_package(output):
            (output / "second.ipa").touch()

        for kind, change in (("SystemExit", {"extra": ("iTunesArtwork",)}), ("ValueError", {"after": second_package})):
            for fault in (RuntimeError(fixtures.MARKER), SystemExit(fixtures.MARKER), SystemExit(0), SystemExit(),
                          ios_macos.ToolError(fixtures.MARKER), ios_macos.StageError(fixtures.MARKER)):
                with self.subTest(kind=kind, fault=repr(fault)):
                    self.restart()
                    self.export(**change)
                    with patch.object(report, "explain", side_effect=fault):
                        self.assertEqual(self.fx.run_step(), f"Internal export stopped: IPA_CHECK ({kind})")
                    self.assertEqual(self.fx.log.getvalue(), "IPA_CHECK report unavailable\n")
                    self.fx.assert_clean()

    def importing(self, action):
        """Forgets the loaded report module and runs the action when ios_macos imports it."""
        original = builtins.__import__
        self.imports = 0

        def load(name, *args, **kwargs):
            if name == "ios_ipa_report":
                self.imports += 1
                action()
            return original(name, *args, **kwargs)
        modules = patch.dict(sys.modules)
        modules.start()
        self.addCleanup(modules.stop)
        del sys.modules["ios_ipa_report"]
        loader = patch.object(builtins, "__import__", load)
        loader.start()
        self.addCleanup(loader.stop)

    def test_the_report_module_is_used_only_for_a_refusal(self):
        self.importing(lambda: self.fail("The report was loaded for an accepted IPA"))
        self.assertEqual(self.fx.run_step(), "")
        self.assertEqual(self.imports, 0)
        self.restart()
        # The real import, from the temporary folder where the export runs.
        self.importing(lambda: None)
        self.export(extra=("iTunesArtwork",))
        self.refused("ZIP_UNEXPECTED_CONTENT", content_itunes_artwork=1)
        self.assertEqual(self.imports, 1)

    def test_a_report_module_that_cannot_be_loaded(self):
        for fault in (ImportError(fixtures.MARKER), SyntaxError(fixtures.MARKER), RuntimeError(fixtures.MARKER),
                      SystemExit(fixtures.MARKER), SystemExit(0)):
            def refuse(fault=fault):
                raise fault
            with self.subTest(fault=repr(fault)):
                self.restart()
                self.importing(refuse)
                self.export(extra=("iTunesArtwork",))
                self.assertEqual(self.fx.run_step(), "Internal export stopped: IPA_CHECK (SystemExit)")
                self.assertEqual(self.imports, 1)
                self.assertEqual(self.fx.log.getvalue(), "IPA_CHECK report unavailable\n")
                self.fx.assert_clean()

    def test_a_closed_log_keeps_the_first_error(self):
        self.export(extra=("iTunesArtwork",))
        with patch.object(builtins, "print", side_effect=BrokenPipeError(fixtures.MARKER)):
            self.assertEqual(self.fx.run_step(), "Internal export stopped: IPA_CHECK (SystemExit)")
        self.fx.assert_clean()

    def test_signal_while_loading_or_explaining_still_cleans_up(self):
        for number in (signal.SIGINT, signal.SIGTERM):
            def stop(*_, number=number):
                signal.getsignal(number)(number, None)
            for place in ("load", "explain"):
                with self.subTest(number=number, place=place):
                    self.restart()
                    self.export(extra=("iTunesArtwork",))
                    if place == "load":
                        self.importing(stop)
                    with patch.object(report, "explain", side_effect=stop):
                        self.assertEqual(self.fx.run_step(), "Internal export stopped: IPA_CHECK (Interrupted)")
                    self.assertEqual(self.fx.log.getvalue(), "")
                    self.fx.assert_clean()

    def test_signal_during_the_check_skips_the_report(self):
        def stop(command, name):
            signal.getsignal(signal.SIGTERM)(signal.SIGTERM, None)
        self.exported_code(stop)
        with patch.object(report, "explain") as explain:
            self.assertEqual(self.fx.run_step(), "Internal export stopped: IPA_CHECK (Interrupted)")
            explain.assert_not_called()
        self.fx.assert_clean()

    def test_signal_during_the_report_still_cleans_up(self):
        self.export(extra=("iTunesArtwork",))
        with patch.object(report, "inspect_web",
                          side_effect=lambda *_: signal.getsignal(signal.SIGTERM)(signal.SIGTERM, None)):
            self.assertEqual(self.fx.run_step(), "Internal export stopped: IPA_CHECK (Interrupted)")
        self.assertNotIn("IPA_CHECK refused", self.fx.log.getvalue())
        self.fx.assert_clean()


class UnsignedArchive(unittest.TestCase):
    """The secret-free look at the SDK records of a real archive. Xcode is replaced here."""

    def setUp(self):
        folder = TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.temp = Path(folder.name).resolve()
        self.records = fixtures.SDK_RECORDS
        self.commands = []
        runner = {"RUNNER_ENVIRONMENT": "github-hosted"}
        for patcher in (patch.object(ios_macos, "quiet", self.xcodebuild), patch.object(gate, "verify_checkout"),
                        patch.dict(os.environ, runner, clear=True),
                        patch.object(ios_testflight.sys, "platform", "darwin")):
            patcher.start()
            self.addCleanup(patcher.stop)

    def xcodebuild(self, *command):
        self.commands.append([str(word) for word in command])
        if command[-1] == "archive":
            archive = Path(command[command.index("-archivePath") + 1])
            (archive / "Products").mkdir(parents=True)
            fixtures.write_records(archive, self.records)

    def show(self):
        log = io.StringIO()
        try:
            with redirect_stdout(log):
                ios_sdk_signatures.main(self.temp)
        finally:
            self.log = log.getvalue()
            self.assertEqual(list(self.temp.iterdir()), [])

    def test_expected_records(self):
        self.show()
        self.assertIn("Archive holds: Products, Signatures\n", self.log)
        self.assertEqual(self.log.count("SDK signed: True"), 2)
        self.assertTrue(self.log.endswith("Verified the SDK signature records of an unsigned archive\n"))
        self.assertEqual([command[-1] for command in self.commands], ["-resolvePackageDependencies", "archive"])
        for command in self.commands:
            self.assertIn("CODE_SIGNING_ALLOWED=NO", command)
            self.assertIn("-disableAutomaticPackageResolution", command)
            self.assertNotIn("-exportArchive", command)

    def test_other_names_are_shown_and_refused(self):
        self.records = {"Signatures/Other.signature": b"x"}
        with self.assertRaisesRegex(SystemExit, "Unexpected SDK signatures"):
            self.show()
        self.assertIn("SDK signature records: Signatures/Other.signature\n", self.log)
        self.assertNotIn("Verified", self.log)

    def test_no_secret_may_be_present(self):
        for name in ios_testflight.CREDENTIALS:
            with self.subTest(name=name), patch.dict(os.environ, {name: "x"}), self.assertRaises(SystemExit):
                self.show()
        self.assertEqual(self.commands, [])


class Simulator(unittest.TestCase):
    """The pictures of the app's start. The simulator, Xcode and the time are replaced here."""

    SKY, PAGE, DARK = (0x77, 0xBD, 0xFF), (0xFF, 0xFF, 0xFF), (0x08, 0x0C, 0x14)
    WIDTH, HEIGHT = 52, 120

    @classmethod
    def bmp(cls, colour, width=WIDTH, height=HEIGHT, depth=24, last_row_first=True):
        """A BMP whose place (across, down) has the given colour."""
        size = depth // 8
        rows = [b"".join(bytes((*reversed(colour((x + .5) / width, (y + .5) / height)), 255)[:size])
                         for x in range(width)).ljust((width * size + 3) // 4 * 4, b"\0") for y in range(height)]
        signed = height if last_row_first else -height
        header = struct.pack("<2sIHHIIiiHH", b"BM", 0, 0, 0, 54, 40, width, signed, 1, depth)
        return header.ljust(54, b"\0") + b"".join(reversed(rows) if last_row_first else rows)

    @staticmethod
    def art(across, down):
        # Four upright stripes, so that a wrong cut cannot look right.
        return 40 + 150 * (int(across * 4) % 2), int(100 + 100 * down), 230

    def setUp(self):
        self.page = self.bmp(lambda across, down: self.PAGE)
        self.sky = self.bmp(lambda across, down: self.SKY)
        self.winter = self.bmp(self.art)
        self.top = self.bmp(lambda across, down: self.SKY if down < .06 else self.PAGE)
        self.bottom = self.bmp(lambda across, down: self.SKY if down > .96 else self.PAGE)
        self.dark = self.bmp(lambda across, down: self.DARK)
        self.file = ios_simulator.Picture(self.winter)

    def state(self, data):
        return ios_simulator.state(ios_simulator.Picture(data), self.file)

    def test_every_kind_of_bitmap_is_read_the_same_way(self):
        for depth in (24, 32):
            for last_row_first in (True, False):
                with self.subTest(depth=depth, last_row_first=last_row_first):
                    picture = ios_simulator.Picture(self.bmp(self.art, 51, 120, depth, last_row_first))
                    for place in ((.01, .01), (.9, .1), (.1, .9), (.99, .99)):
                        self.assertLess(ios_simulator.distance(picture.at(*place), self.art(*place)), 5)
        with self.assertRaisesRegex(SystemExit, "picture format"):
            ios_simulator.Picture(b"PNG" + bytes(60))

    def test_states(self):
        for data, expected in ((self.page, ios_simulator.PAGE), (self.sky, ios_simulator.EMPTY),
                               (self.winter, ios_simulator.WINTER), (self.top, ios_simulator.STRIPS),
                               (self.bottom, ios_simulator.STRIPS), (self.dark, ios_simulator.OTHER)):
            with self.subTest(expected=expected):
                self.assertEqual(self.state(data), expected)
        # A blue wallpaper is neither the picture nor the empty app, even where half of it has the same colours.
        self.assertEqual(self.state(self.bmp(lambda across, down: self.art(.1, down))), ios_simulator.OTHER)
        # The clock and the camera on the empty sky do not make it something else.
        self.assertEqual(self.state(self.bmp(lambda across, down: self.DARK if down < .05 and .35 < across < .65
                                             else self.SKY)), ios_simulator.EMPTY)

    def test_winter_picture_is_cut_like_on_the_screen(self):
        # The file is wider than the screen: both sides are cut off, and its middle fills the height.
        wide = self.bmp(lambda across, down: self.art(min(1, max(0, (across - .25) * 2)), down), 104, 120)
        self.assertEqual(ios_simulator.state(ios_simulator.Picture(self.winter), ios_simulator.Picture(wide)),
                         ios_simulator.WINTER)

    def test_newest_iphone(self):
        prefix = "com.apple.CoreSimulator.SimRuntime."
        listing = {"devices": {
            prefix + "iOS-26-2": [{"name": "iPhone 16e", "udid": "old"}],
            prefix + "iOS-26-10": [{"name": "iPhone 17 Pro", "udid": "pro"}, {"name": "iPhone 17", "udid": "plain"},
                                   {"name": "iPad Air", "udid": "pad"}],
            prefix + "watchOS-27-0": [{"name": "iPhone watch", "udid": "watch"}]}}
        self.assertEqual(ios_simulator.newest_iphone(json.dumps(listing)), ("iPhone 17", "plain"))
        with self.assertRaisesRegex(SystemExit, "No iPhone simulator"):
            ios_simulator.newest_iphone('{"devices": {}}')

    def run_check(self, *starts, launch_takes=12, shot_takes=2, exit_code=0):
        """Each start is what the screen shows, picture by picture. The last one stays. Returns the log."""
        clock = [0.0]
        self.launches, self.shots, self.commands = [], 0, []
        remaining = [list(screens) for screens in starts]

        class Launcher:
            returncode = None

            def __init__(launcher, command, **options):
                self.assertEqual(options, {"stdout": subprocess.DEVNULL, "stderr": subprocess.DEVNULL})
                self.launches.append(clock[0])
                launcher.end = clock[0] + launch_takes

            def poll(launcher):
                launcher.returncode = exit_code if clock[0] >= launcher.end else None
                return launcher.returncode

            def kill(launcher):
                launcher.end = clock[0]

            def wait(launcher):
                launcher.returncode = -9

        def tool(*command, timeout=120):
            self.commands.append(command[2] if command[0] == "xcrun" else command[0])
            if "screenshot" in command:
                self.shots += 1
                clock[0] += shot_takes
                screens = remaining[len(self.launches) - 1]
                command[-1].write_bytes(screens.pop(0) if len(screens) > 1 else screens[0])
            if command[0] == "sips":
                command[-1].write_bytes(b"png")
            return b"message of the app"

        log = io.StringIO()
        folder = TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.folder = Path(folder.name)
        with patch.object(ios_simulator, "tool", tool), patch.object(ios_simulator.subprocess, "Popen", Launcher), \
                patch.object(ios_simulator.time, "monotonic", lambda: clock[0]), \
                patch.object(ios_simulator.time, "sleep"), redirect_stdout(log):
            try:
                ios_simulator.photograph("phone", self.folder, self.file, 1200)
            finally:
                self.log = log.getvalue()
        return self.log

    def test_a_slow_first_start_is_waited_for(self):
        # Run 51325177234: the launch command took 12 seconds, and one picture of the empty app was judged.
        log = self.run_check([self.dark] * 5 + [self.sky] * 40 + [self.page],
                             [self.dark, self.sky, self.winter, self.winter, self.page])
        self.assertIn("Caught the winter picture 2 times, 2.0 s from first to last", log)
        self.assertTrue(log.endswith("Verified the page in an iPhone simulator, without sky strips\n"))
        self.assertNotIn("::warning::", log)
        self.assertEqual(len(self.launches), 2)
        self.assertEqual(sorted(path.name for path in self.folder.iterdir()),
                         ["first-000.png", "first-005.png", "first-045.png", "start1-000.png", "start1-001.png",
                          "start1-002.png", "start1-003.png", "start1-004.png"])

    def test_the_time_runs_from_the_end_of_the_launch_command(self):
        self.run_check([self.sky] * 110 + [self.page], [self.winter, self.page], launch_takes=200)
        self.assertIn("Verified the page", self.log)

    def test_the_old_page_is_not_taken_for_the_new_start(self):
        self.run_check([self.page], [self.page] * 5 + [self.sky, self.winter, self.page])
        self.assertIn("Caught the winter picture 1 times", self.log)

    def test_a_page_that_never_comes(self):
        with self.assertRaisesRegex(SystemExit, "The page did not appear"):
            self.run_check([self.sky])
        self.assertGreater(self.shots, 80)
        with self.assertRaisesRegex(SystemExit, "The page did not appear"):
            self.run_check([self.page], [self.dark])

    def test_sky_strips_that_stay(self):
        for strips in (self.top, self.bottom):
            with self.subTest(top=strips is self.top), self.assertRaisesRegex(SystemExit, "Sky strips"):
                self.run_check([self.sky, strips])
            with self.subTest(top=strips is self.top, start=2), self.assertRaisesRegex(SystemExit, "Sky strips"):
                self.run_check([self.page], [self.winter, strips])

    def test_a_winter_picture_that_was_not_caught_is_a_warning(self):
        log = self.run_check([self.page], *[[self.sky, self.page]] * 4)
        self.assertEqual(len(self.launches), 5)
        self.assertIn("::warning::The winter picture was not caught.", log)
        self.assertIn("Verified the page", log)
        self.run_check([self.page], *[[self.sky, self.page]] * 4, shot_takes=200)
        self.assertLess(len(self.launches), 5)  # The time for further starts was over.

    def test_a_launch_that_fails(self):
        with self.assertRaisesRegex(OSError, "simctl launch failed"):
            self.run_check([self.dark], exit_code=4)
        with self.assertRaises(subprocess.TimeoutExpired):
            self.run_check([self.dark], launch_takes=10_000)

    def run_main(self, **faults):
        log = io.StringIO()
        folder = TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        fakes = {"build": Path("App.app"), "newest_iphone": ("iPhone 17", "phone"), "photograph": None}

        def tool(*command, timeout=120):
            if command[0] == "sips":
                command[-1].write_bytes(self.winter)
            return b"message of the app"
        with patch.object(ios_testflight, "secret_free_runner"), patch.object(ios_simulator, "tool", tool), \
                patch.object(ios_simulator.subprocess, "run") as shutdown, \
                patch.multiple(ios_simulator, **{name: Mock(return_value=value, side_effect=faults.get(name))
                                                 for name, value in fakes.items()}), \
                patch.dict(os.environ, {"RUNNER_TEMP": folder.name}), redirect_stdout(log):
            try:
                ios_simulator.main(Path(folder.name) / "pictures")
            finally:
                self.log, self.shutdowns = log.getvalue(), shutdown.call_count

    def test_a_simulator_that_does_not_start_is_only_a_warning(self):
        for fault in (OSError("xcrun simctl boot failed (exit 1)"), subprocess.TimeoutExpired("private", 1)):
            for name in ("build", "photograph"):
                with self.subTest(fault=repr(fault), name=name):
                    self.run_main(**{name: fault})
                    self.assertIn("::warning::The simulator check did not finish: ", self.log)
                    self.assertNotIn("private", self.log)
                    self.assertEqual(self.shutdowns, name == "photograph")

    def test_a_refusal_fails_the_step_and_shows_the_messages(self):
        with self.assertRaisesRegex(SystemExit, "did not appear"):
            self.run_main(photograph=SystemExit("The page did not appear"))
        self.assertIn("message of the app", self.log)
        self.assertEqual(self.shutdowns, 1)

    def test_no_secret_may_be_present(self):
        with patch.object(ios_simulator, "build") as build, self.assertRaises(SystemExit):
            with patch.dict(os.environ, {"ASC_KEY_ID": "x", "RUNNER_ENVIRONMENT": "github-hosted"}), \
                    patch.object(ios_testflight.sys, "platform", "darwin"):
                ios_simulator.main(Path("unused"))
        build.assert_not_called()


if __name__ == "__main__":
    unittest.main()
