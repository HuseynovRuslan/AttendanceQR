"""Offline, synthetic only. From frontend: python3 -B scripts/test_ios_appstore.py. No Apple/network access."""
import base64
from contextlib import redirect_stderr, redirect_stdout
from datetime import datetime, timedelta
import io
import json
import os
from pathlib import Path
import plistlib
import re
import shutil
import signal
import subprocess
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

import ios_appstore as store
from ios_appstore import ci, gate, macos, policy, preview, tf, transfer
import test_ios_signing as fx
import test_ios_testflight as tfx

NUMBER = "1234567890"  # an invented Apple ID
CLAIMS = {**fx.CLAIMS, "application-identifier": fx.TEAM + ".az.qrlog.app"}
ENV = {**tfx.SYNTH, "GITHUB_WORKFLOW_REF": store.FLOW, "IOS_ASC_APP_ID": NUMBER, "GITHUB_ACTIONS": "true",
       "RUNNER_ENVIRONMENT": "github-hosted"}


def shared_names():
    return {key: getattr(*key) for key in store.STORE}


class Rules(unittest.TestCase):
    def tearDown(self):
        # The checks of QRLog Test run in the same process. They must never keep a name of the other app.
        self.assertEqual(shared_names(), store.TEST)

    def test_names_come_back(self):
        self.assertEqual((ci.APP_ID, tf.APP_ID, tf.BUNDLE), ("az.qrlog.app.dev", "6848161381", "az.qrlog.app.dev"))
        with self.assertRaises(ZeroDivisionError), store.names(store.STORE):
            self.assertEqual((ci.APP_ID, ci.APP_NAME, tf.FLOW), ("az.qrlog.app", "QRLog", store.FLOW))
            with store.names(store.TEST):
                self.assertEqual(shared_names(), store.TEST)
            self.assertEqual(shared_names(), store.STORE)
            1 / 0

    def test_no_signing_before_the_apple_id_is_known(self):
        with store.names({(tf, "FLOW"): store.FLOW}):
            self.assertEqual(store.check_request({**ENV, "TF_MODE": "verify"}), "2")
            for number in (None, "", "6848161381", "0123456789", "12345", NUMBER + "\n"):
                with self.subTest(number=number), patch.object(store, "APP_ID", number), \
                        self.assertRaisesRegex(SystemExit, "Apple ID of QRLog"):
                    store.check_request(ENV)
            self.assertEqual(store.check_request(ENV), "2")  # with the number that is in the script
            with patch.object(store, "APP_ID", NUMBER):
                self.assertEqual(store.check_request(ENV), "2")
                for change in ({"GITHUB_WORKFLOW_REF": store.TEST[tf, "FLOW"]}, {"GITHUB_REF": "refs/heads/main"},
                               {"GITHUB_RUN_ATTEMPT": "2"}, {"TF_MODE": "upload"}, {"LATEST_BUILD": "2"}):
                    with self.subTest(change=change), self.assertRaises(SystemExit):
                        store.check_request({**ENV, **change})

    def test_only_the_apps_own_page_can_receive_it(self):
        with store.names({**store.STORE, (tf, "APP_ID"): NUMBER}):
            tf.Delivery(dict(ENV))
            for change in ({"IOS_ASC_APP_ID": "6848161381"}, {"IOS_ASC_APP_ID": ""}, {"TF_MODE": "verify"},
                           {"GITHUB_WORKFLOW_REF": store.TEST[tf, "FLOW"]}):
                with self.subTest(change=change), self.assertRaises(SystemExit):
                    tf.Delivery({**ENV, **change})

    def test_export_differs_in_two_values(self):
        before = policy.export_options(fx.TEAM, fx.UUID)
        with store.names(store.STORE):
            options = policy.export_options(fx.TEAM, fx.UUID)
        self.assertEqual({key: value for key, value in options.items() if before[key] != value},
                         {"testFlightInternalTestingOnly": False, "provisioningProfiles": {"az.qrlog.app": fx.UUID}})
        self.assertEqual(options.keys(), before.keys())

    def test_probe_is_the_same_check_for_the_other_workflow(self):
        env = {key: value for key, value in ENV.items() if key not in tf.CREDENTIALS}
        for mode, workflow, number, ran in (("verify", store.FLOW, None, True), ("internal", store.FLOW, NUMBER, True),
                                            ("internal", store.FLOW, None, False),
                                            ("verify", store.TEST[tf, "FLOW"], None, False)):
            with self.subTest(mode=mode, workflow=workflow, number=number), TemporaryDirectory() as temp, \
                    patch.dict(os.environ, {**env, "TF_MODE": mode, "GITHUB_WORKFLOW_REF": workflow,
                                            "RUNNER_TEMP": temp}, clear=True), \
                    patch.object(store.sys, "platform", "darwin"), patch.object(store, "APP_ID", number), \
                    patch.object(os, "umask"), patch.object(tf, "synthetic_check") as check:
                if ran:
                    store.main(["probe"])
                else:
                    with self.assertRaises(SystemExit):
                        store.main(["probe"])
                self.assertEqual(check.called, ran)

    def test_only_a_hosted_mac_and_known_steps(self):
        for platform, env, step in (("linux", {}, "cleanup"), ("darwin", {"GITHUB_ACTIONS": ""}, "cleanup"),
                                    ("darwin", {"RUNNER_ENVIRONMENT": "self-hosted"}, "cleanup"),
                                    ("darwin", {}, "export"), ("darwin", {}, "upload")):
            with self.subTest(platform=platform, env=env, step=step), patch.dict(os.environ, {**ENV, **env}), \
                    patch.object(store.sys, "platform", platform), patch.object(macos, "run") as run, \
                    self.assertRaises(SystemExit):
                store.main([step])
            run.assert_not_called()


class Checkout(unittest.TestCase):
    """The signed build from the web files to the upload, with fake tools. This is not evidence about a real Mac.

    A copy of the real, reviewed iOS files stands for the checkout of the runner. Only the web files are invented.
    """

    def setUp(self):
        folder = TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        base = Path(folder.name).resolve()
        self.source, self.temp = base / "AttendanceQR/frontend", base / "runner"
        self.temp.mkdir()
        self.root = self.temp / "qrlog-store"
        for path in ci.tracked_sources():
            (self.source / path).parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(path, self.source / path)
        (base / "AttendanceQR/brand").mkdir()
        shutil.copyfile(preview.STORE_ICON, base / "AttendanceQR/brand" / preview.STORE_ICON.name)
        for command in (("init", "-q"), ("add", "frontend/ios")):
            subprocess.run(("git", "-C", base / "AttendanceQR", *command), check=True, capture_output=True)

        web = self.source / "dist"
        (web / "assets").mkdir(parents=True)
        (web / "index.html").write_text(preview.API + '<script src="assets/index-abcdefgh.js"></script>')
        (web / "assets/index-abcdefgh.js").write_text(preview.API)
        (web / "qrlog-profile.json").write_text(json.dumps(preview.STAMP))
        self.target = self.source / ci.TARGET
        shutil.copytree(web, self.target / "public")
        for name in transfer.EMPTY:
            (self.target / "public" / name).touch()
        (self.target / "capacitor.config.json").write_text(json.dumps(preview.CAP))
        (self.target / "config.xml").write_text(
            '<widget xmlns="http://www.w3.org/ns/widgets" version="1.0.0"><access origin="*"/></widget>')

        now = datetime.now()
        self.profile = {"UUID": fx.LOWER_UUID, "TeamIdentifier": [fx.TEAM], "ApplicationIdentifierPrefix": [fx.TEAM],
                        "Platform": ["iOS", "xrOS", "visionOS"], "DeveloperCertificates": [fx.CERT],
                        "CreationDate": now - timedelta(days=2), "ExpirationDate": now + timedelta(days=2),
                        "Entitlements": {**CLAIMS, "keychain-access-groups": [fx.TEAM + ".*", "com.apple.token"]}}
        self.app = base / "product/App.app"
        self.tools = fx.FakeTools(self.app, self.profile, None)
        self.tools.app_claims = plistlib.dumps(CLAIMS)
        self.tools.on("xcodebuild", "-showBuildSettings", action=self.settings)
        self.tools.on("xcodebuild", "archive", action=self.compile)
        self.edit = lambda app: None
        self.sent, self.answer = [], tfx.DELIVERED.encode()
        self.profiles = base / "profiles"
        self.profiles.mkdir()
        self.secrets = {"IOS_TEAM_ID": fx.TEAM, "IOS_DIST_P12_PASSWORD": fx.MARKER,
                        "IOS_DIST_P12_BASE64": base64.b64encode(fx.MARKER.encode()).decode(),
                        "IOS_TEST_PROFILE_BASE64": base64.b64encode(fx.PROFILE).decode()}
        env = {key: value for key, value in ENV.items() if key not in tf.CREDENTIALS}
        for patcher in (patch.object(store, "SOURCE", self.source), patch.object(store, "APP_ID", NUMBER),
                        patch.dict(store.STORE, {(tf, "APP_ID"): NUMBER}),
                        patch.object(store.sys, "platform", "darwin"), patch.object(os, "umask"),
                        patch.object(gate, "preflight"), patch.object(gate, "verify_checkout"),
                        patch.object(macos, "PROFILE_DIR", self.profiles), patch.object(tf, "OPENSSL", Path("openssl")),
                        patch.object(tf, "build_helper"), patch.object(tf, "apple_anchor", return_value=b"root"),
                        patch.object(tf, "import_identity", return_value=fx.CERT),
                        patch.object(tf, "capabilities", return_value=tf.altool_flags(tfx.HELP_26_6)),
                        patch.object(ci, "run", self.git), patch.object(subprocess, "run", self.call),
                        patch.dict(os.environ, {**env, "RUNNER_TEMP": str(self.temp),
                                                "GITHUB_OUTPUT": str(base / "output")}, clear=True)):
            patcher.start()
            self.addCleanup(patcher.stop)
        for number in (signal.SIGINT, signal.SIGTERM):
            self.addCleanup(signal.signal, number, signal.getsignal(number))
        self.addCleanup(os.chdir, Path.cwd())
        os.chdir(self.source)

    real_run = staticmethod(subprocess.run)

    def git(self, label, *command):
        self.assertEqual(command[0], "git")
        return self.real_run(command, check=True, capture_output=True).stdout

    def call(self, args, **options):
        if args[:2] != ["/usr/bin/xcrun", "altool"]:
            return self.tools(args, **options)
        key = Path(options["env"]["API_PRIVATE_KEYS_DIR"]) / "AuthKey_ABCD123456.p8"
        self.assertEqual(key.read_bytes(), tfx.MOCK_PRIVATE)
        self.assertEqual(key.stat().st_mode & 0o777, 0o600)
        self.assertEqual((options["stdout"], options["stderr"]), (subprocess.PIPE, subprocess.STDOUT))
        self.assertFalse(set(options["env"]) & {*tf.CREDENTIALS, "IOS_TEAM_ID"})
        self.sent.append(args)
        return subprocess.CompletedProcess(args, 0, self.answer)

    def settings(self, command):
        """What Xcode would report: read from the project it was given."""
        project = (Path.cwd() / ci.IOS / ci.PBX).read_text()
        block = project.partition("504EC3181FED79650016851F /* Release */ = {")[2].partition("name = Release;")[0]
        found = {key: value.strip('"') for key, value in re.findall(r"(\w+) = ([^;{(]+);", block)}
        found.update(CONFIGURATION="Release", PLATFORM_NAME="iphoneos")
        return subprocess.CompletedProcess(command, 0, json.dumps([{"target": "App", "buildSettings": found}]).encode())

    def compile(self, command):
        """The app that the given project makes. After it FakeTools puts it into the archive."""
        root, built = Path.cwd(), json.loads(self.settings(command).stdout)[0]["buildSettings"]
        shutil.copytree(root / ci.TARGET / "public", self.app / "public")
        for name in ("config.xml", "capacitor.config.json", "PrivacyInfo.xcprivacy"):
            shutil.copyfile(root / ci.TARGET / name, self.app / name)
        info = plistlib.loads((root / ci.IOS / ci.PLIST).read_bytes())
        info.update(CFBundleIdentifier=built["PRODUCT_BUNDLE_IDENTIFIER"], CFBundleExecutable="App",
                    CFBundleShortVersionString=built["MARKETING_VERSION"], UIDeviceFamily=[1],
                    CFBundleVersion=built["CURRENT_PROJECT_VERSION"], MinimumOSVersion="15.4", CAPACITOR_DEBUG="")
        (self.app / "Info.plist").write_bytes(plistlib.dumps(info))
        for name in ("App", "Assets.car"):
            (self.app / name).write_bytes(b"synthetic")
        (self.app / "embedded.mobileprovision").write_bytes(fx.PROFILE)
        for sdk in ("Capacitor", "Cordova"):
            (self.app / f"Frameworks/{sdk}.framework").mkdir(parents=True)
            (self.app / f"Frameworks/{sdk}.framework/PrivacyInfo.xcprivacy").write_bytes(
                plistlib.dumps({"NSPrivacyTracking": False, "NSPrivacyAccessedAPITypes": []}))
        for path in (self.app, *self.app.glob("Frameworks/*.framework")):
            (path / "_CodeSignature").mkdir()
            (path / "_CodeSignature/CodeResources").write_bytes(b"synthetic signature")
        self.edit(self.app)

    def step(self, name, **env):
        """Runs one step of the workflow. Returns its message and keeps everything it would log."""
        os.chdir(self.source)
        output, message = io.StringIO(), ""
        with redirect_stdout(output), redirect_stderr(output), patch.dict(os.environ, env):
            try:
                store.main([name])
            except SystemExit as error:
                message = str(error)
        self.log = output.getvalue()
        for private in (fx.MARKER, fx.LOWER_UUID, fx.TEAM, tfx.SYNTH["ASC_KEY_ID"], tfx.SYNTH["ASC_KEY_P8_BASE64"]):
            self.assertNotIn(private, self.log + message)
        self.assertEqual(shared_names(), store.TEST)
        return message

    def hand_over(self):
        """verify in the first job, the artifact, and a fresh checkout in the second one."""
        with patch.object(preview, "main") as compiled:
            self.assertEqual(self.step("verify", TF_MODE="verify"), "")
        compiled.assert_called_once_with()
        os.environ["MANIFEST_SHA256"] = (self.temp.parent / "output").read_text().strip().removeprefix("manifest=")
        (self.temp / "handoff").mkdir()
        (self.temp / "resources.zip").rename(self.temp / "handoff/resources.zip")
        shutil.rmtree(self.target / "public")
        for name in transfer.CONFIG:
            (self.target / name).unlink()

    def signed(self):
        return self.step("internal", **self.secrets, **{key: ENV[key] for key in tf.KEYS})

    def assert_clean(self):
        self.assertFalse(self.root.exists())
        self.assertEqual(list(self.profiles.iterdir()), [])

    def test_from_the_web_files_to_the_upload(self):
        self.hand_over()
        self.assertEqual(self.step("prepare"), "")
        gate.preflight.assert_called_once_with()
        gate.verify_checkout.assert_called_once_with(self.root / "packages")
        project = self.root / ci.IOS
        # The signing project is the App Store one. The checkout keeps QRLog Test.
        self.assertIn(b"PRODUCT_BUNDLE_IDENTIFIER = az.qrlog.app;", (project / ci.PBX).read_bytes())
        self.assertEqual(plistlib.loads((project / ci.PLIST).read_bytes())["CFBundleDisplayName"], "QRLog")
        self.assertEqual((project / ci.ICON).read_bytes(), (self.source / preview.STORE_ICON).resolve().read_bytes())
        self.assertFalse((project / ci.INTRO).exists())
        self.assertEqual((self.root / gate.LOCK).read_bytes(), (self.source / gate.LOCK).read_bytes())
        self.assertEqual(gate.digest((self.source / ci.IOS / ci.PBX).read_bytes()), gate.PBX_SHA256)

        def exported(command):
            self.options = plistlib.loads(Path(command[command.index("-exportOptionsPlist") + 1]).read_bytes())
        self.tools.on("xcodebuild", "-exportArchive", action=exported)
        self.assertEqual(self.signed(), "")
        self.assertIs(self.options["testFlightInternalTestingOnly"], False)
        self.assertEqual(self.options["provisioningProfiles"], {"az.qrlog.app": fx.LOWER_UUID})
        sent, = self.sent
        self.assertEqual(sent[2:3] + sent[4:], [
            "--upload-package", "--platform", "ios", "--apple-id", NUMBER, "--bundle-id", "az.qrlog.app",
            "--bundle-version", "2", "--bundle-short-version-string", "1.0",
            "--api-key", ENV["ASC_KEY_ID"], "--api-issuer", ENV["ASC_ISSUER_ID"]])
        self.assertIn("UPLOAD result: CONFIRMED", self.log)
        self.assertIn("not limited to internal testing", self.log)
        self.assertNotIn("QRLog Test", self.log)
        self.assert_clean()
        self.assertEqual(self.step("cleanup"), "")

    def test_an_unconfirmed_upload_is_not_repeated(self):
        self.hand_over()
        self.step("prepare")
        self.answer = b"synthetic"
        self.assertIn("UPLOAD", self.signed())
        self.assertIn("UPLOAD result: NOT_CONFIRMED", self.log)
        self.assertEqual(len(self.sent), 1)
        self.assert_clean()

    def test_products_that_are_never_sent(self):
        def info(**values):
            def edit(app):
                data = plistlib.loads((app / "Info.plist").read_bytes())
                (app / "Info.plist").write_bytes(plistlib.dumps({**data, **values}))
            return edit

        def write(name, data=b"x"):
            return lambda app: (app / name).write_bytes(data)
        self.hand_over()
        for number, edit in enumerate((
                info(TFInternalTestingOnly=True), info(CFBundleIdentifier="az.qrlog.app.dev"),
                info(CFBundleDisplayName="QRLog Test"), info(CFBundleVersion="3"),
                info(NSMicrophoneUsageDescription="x"), write("public/extra.txt"),
                write("public/" + ci.INTRO), write("capacitor.config.json", json.dumps(ci.CAP_CONFIG).encode()),
                write("embedded.mobileprovision"))):
            with self.subTest(number=number):
                shutil.rmtree(self.app, ignore_errors=True)
                for path in (self.target / "public", *(self.target / name for name in transfer.CONFIG)):
                    shutil.rmtree(path) if path.is_dir() else path.unlink(missing_ok=True)
                self.assertEqual(self.step("prepare"), "")
                self.edit = edit
                self.assertIn("ARCHIVE_CHECK", self.signed())
                self.assertFalse(self.tools.used("xcodebuild", "-exportArchive"))
                self.assertEqual(self.sent, [])
                self.assert_clean()

    def test_a_profile_of_another_app(self):
        self.hand_over()
        self.step("prepare")
        for name in ("profile", "other_decoder"):
            setattr(self.tools, name, plistlib.dumps({**self.profile, "Entitlements": fx.CLAIMS}))
        self.assertIn("PROFILE_POLICY", self.signed())
        self.assertFalse(self.tools.used("xcodebuild", "archive"))
        self.assert_clean()

    def test_the_project_must_still_be_the_reviewed_one(self):
        def append(path):
            return lambda: path.write_bytes(path.read_bytes() + b" ")
        project = self.root / ci.IOS
        self.hand_over()
        for number, change in enumerate((
                append(project / ci.PBX), append(project / ci.PLIST), append(project / ci.ICON),
                append(project / "App/App/AppDelegate.swift"), append(self.root / gate.LOCK),
                append(self.root / ci.TARGET / "public/index.html"),
                lambda: (self.root / ci.TARGET / "public/new.txt").touch(),
                append(self.source / ci.IOS / "App/App/AppDelegate.swift"),
                append(self.target / "public/index.html"),
                # The same change on both sides: only the checksum of the first job can show it.
                lambda: [append(path / "public/index.html")() for path in (self.root / ci.TARGET, self.target)])):
            with self.subTest(number=number):
                for path in (self.target / "public", *(self.target / name for name in transfer.CONFIG)):
                    shutil.rmtree(path) if path.is_dir() else path.unlink(missing_ok=True)
                self.assertEqual(self.step("prepare"), "")
                change()
                self.assertIn("INPUTS", self.signed())
                self.assertFalse(self.tools.used("security", "create-keychain"))
                self.assert_clean()

    def test_web_files_of_another_run_or_app(self):
        self.hand_over()
        for env in ({"MANIFEST_SHA256": "0" * 64}, {"GITHUB_RUN_ID": "12"}, {"BUILD_NUMBER": "3"}):
            with self.subTest(env=env):
                self.assertIn("PREPARE", self.step("prepare", **env))
                self.assertFalse(self.root.exists())
                self.assertFalse((self.target / "public").exists())
        with patch.object(store, "APP_ID", None):
            self.assertIn("PREPARE", self.step("prepare"))
            tf.build_helper.assert_not_called()
        self.step("cleanup")
        (self.temp / "handoff/second.zip").touch()
        self.assertIn("PREPARE", self.step("prepare"))

    def test_unexpected_web_files(self):
        public = self.target / "public"
        config = (self.target / "config.xml").read_text()

        def check():
            with store.names(store.STORE):
                return transfer.resources(self.target, ci.web_hashes(public))
        self.assertEqual(len(check()), 7)
        for name, data in ((ci.INTRO, b"x"), ("notes.txt", b"x"), ("assets/photo.png", b"x"),
                           ("assets/other-abcdefgh.js", b"x"), ("cordova.js", b"x"),
                           ("assets/index-abcdefgh.js", b"https://api-test.qrlog.az " + preview.API.encode())):
            with self.subTest(name=name, data=data):
                path = public / name
                before = path.read_bytes() if path.exists() else None
                path.write_bytes(data)
                with self.assertRaises(SystemExit):
                    check()
                path.unlink() if before is None else path.write_bytes(before)
        for text in (config.replace('origin="*"', 'origin="https://example.invalid"'), config.replace("access", "allow")):
            (self.target / "config.xml").write_text(text)
            with self.subTest(text=text), self.assertRaisesRegex(SystemExit, "Cordova"):
                check()
        (self.target / "config.xml").write_text(config)
        (self.target / "capacitor.config.json").write_text(json.dumps({**preview.CAP, "server": {"url": "x"}}))
        with self.assertRaisesRegex(SystemExit, "Capacitor"):
            check()

    def test_verify_compiles_only_for_its_own_dispatch(self):
        def compiled():
            self.assertIs(preview.validate_job, store.check_request)
            self.assertEqual((tf.FLOW, ci.APP_ID), (store.FLOW, "az.qrlog.app.dev"))
        with patch.object(preview, "main", side_effect=compiled) as compiler:
            self.assertEqual(self.step("verify", TF_MODE="verify"), "")
            compiler.assert_called_once_with()
        self.assertIsNot(preview.validate_job, store.check_request)
        with patch.object(preview, "main") as compiler:
            self.assertIn("secret-free", self.step("verify", IOS_DIST_P12_PASSWORD="synthetic"))
            compiler.assert_not_called()

    def test_rehearsal_on_a_push(self):
        env = {"GITHUB_EVENT_NAME": "push", "GITHUB_WORKFLOW_REF": tf.UNSIGNED_FLOW}
        self.assertEqual(self.step("rehearse", **env), "")
        self.assertIn("Nothing was signed or sent", self.log)
        self.assertEqual([command[1] for command in self.tools.calls if command[0] == "xcodebuild"].count(
            "-showBuildSettings"), 1)
        self.assertFalse([command for command in self.tools.calls if command[0] != "xcodebuild"
                          or command[1] in ("archive", "-exportArchive")])
        self.assertEqual(list(self.temp.iterdir()), [])
        self.assertIn("rehearsal context", self.step("rehearse"))
        self.assertIn("secret-free", self.step("rehearse", **env, ASC_KEY_ID="synthetic"))


class Upload(unittest.TestCase):
    """What the last guard refuses by itself. The complete way to altool is in Checkout."""

    def setUp(self):
        folder = TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.ipa = Path(folder.name).resolve() / "export/App.ipa"
        self.ipa.parent.mkdir()
        self.ipa.write_bytes(b"synthetic IPA")
        self.sha = tf.digest(self.ipa.read_bytes())
        names = store.names({**store.STORE, (tf, "APP_ID"): NUMBER})
        names.__enter__()
        self.addCleanup(names.__exit__, None, None, None)
        self.options = policy.export_options(fx.TEAM, fx.LOWER_UUID)
        for patcher in (patch.dict(os.environ, ENV, clear=True), patch.object(store, "APP_ID", NUMBER),
                        patch.object(tf, "capabilities", return_value=tf.altool_flags(tfx.HELP_26_6))):
            patcher.start()
            self.addCleanup(patcher.stop)
        self.delivery = tf.Delivery(os.environ)

    def send(self, options, answer=tfx.DELIVERED.encode()):
        """Returns how often altool was started."""
        with patch.object(subprocess, "run", return_value=subprocess.CompletedProcess([], 0, answer)) as altool, \
                redirect_stdout(io.StringIO()):
            try:
                self.delivery.upload(self.ipa, self.sha, options)
            except SystemExit:
                self.refused = True
            else:
                self.refused = False
        self.assertEqual(list(self.ipa.parent.parent.iterdir()), [self.ipa.parent])  # The key file is gone.
        return altool.call_count

    def test_only_an_export_for_the_app_store(self):
        for change in ({"testFlightInternalTestingOnly": True}, {"testFlightInternalTestingOnly": None},
                       {"provisioningProfiles": {"az.qrlog.app.dev": fx.LOWER_UUID}}, {"method": "release-testing"},
                       {"destination": "upload"}):
            with self.subTest(change=change):
                self.assertEqual((self.send({**self.options, **change}), self.refused), (0, True))
        self.assertEqual((self.send(self.options), self.refused), (1, False))

    def test_one_attempt(self):
        self.assertEqual((self.send(self.options, b"synthetic"), self.refused), (1, True))
        self.assertEqual((self.send(self.options), self.refused), (0, True))

    def test_changed_file_or_a_key_left_behind(self):
        with patch.dict(os.environ, {"IOS_DIST_P12_PASSWORD": "synthetic"}):
            self.assertEqual((self.send(self.options), self.refused), (0, True))
        self.ipa.write_bytes(b"other")
        self.assertEqual((self.send(self.options), self.refused), (0, True))


class Workflow(unittest.TestCase):
    def setUp(self):
        flows = Path(__file__).resolve().parents[2] / ".github/workflows"
        self.text, self.test = ((flows / name).read_text(encoding="utf-8")
                                for name in ("ios-appstore.yml", "ios-testflight.yml"))
        self.verify, self.upload = self.text.split("\n  upload:\n")

    def test_keys_only_in_the_approved_job(self):
        self.assertNotRegex(self.verify, r"secrets\.|vars\.|environment:")
        self.assertIn("environment: ios-test\n", self.upload)
        self.assertIn("inputs.mode == 'upload' &&", self.upload)
        given = dict(re.findall(r"(\w+): \$\{\{ (?:secrets|vars)\.(\w+) \}\}", self.upload))
        # Two values differ from QRLog Test. Everything else has its own name.
        self.assertEqual({name: value for name, value in given.items() if name != value},
                         {"IOS_ASC_APP_ID": "IOS_STORE_ASC_APP_ID", "IOS_TEST_PROFILE_BASE64": "IOS_STORE_PROFILE_BASE64"})
        self.assertEqual(set(given), {*tf.CREDENTIALS, "IOS_ASC_APP_ID", "IOS_CMS_SIGNER_SHA256", "IOS_TEAM_ID"})

    def test_guards_are_those_of_the_testflight_workflow(self):
        self.assertRegex(self.text, r"(?m)^on:\n  workflow_dispatch:\n")
        self.assertNotRegex(self.text, r"(?m)^  (?:push|pull_request|schedule|workflow_run|workflow_call)")
        self.assertIn(f"github.workflow_ref == '{store.FLOW}'", self.text)
        self.assertEqual(re.findall(r"permissions:\n(?:  .*\n)+", self.text), ["permissions:\n  contents: read\n"])
        for pattern in (r"uses: (\S+)", r"runs-on: (\S+)", r"DEVELOPER_DIR: (\S+)", r"node-version: (\S+)",
                        r"(?m)^ +(\[\[ .+)$", r"(?m)^ +(github\.(?!workflow_ref).+)$"):
            with self.subTest(pattern=pattern):
                self.assertEqual(re.findall(pattern, self.text), re.findall(pattern, self.test))
        self.assertIn("if: always()\n        run: python3 -B scripts/ios_appstore.py cleanup", self.upload)

    def test_words_of_the_two_modes(self):
        self.assertIn("options: [verify, upload]", self.text)
        self.assertIn("default: verify", self.text)
        self.assertIn("TF_MODE: ${{ inputs.mode == 'upload' && 'internal' || 'verify' }}", self.text)


if __name__ == "__main__":
    unittest.main()
