"""Offline checks. Run from frontend with python -B scripts/test_ios_unsigned.py."""
import importlib.util
import json
from pathlib import Path
import plistlib
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

spec = importlib.util.spec_from_file_location("ios_unsigned", Path(__file__).with_name("ios-unsigned.py"))
ci = importlib.util.module_from_spec(spec)
spec.loader.exec_module(ci)


class NativeProject(unittest.TestCase):
    def test_checked_in_project(self):
        ci.check_sources(ci.IOS)

    def test_launch_art_and_color_cannot_drift(self):
        for name, old, new, error in (
            (ci.ICON, b"IHDR", b"FAIL", "RGB icon"),
            (ci.INTRO, b"IHDR", b"FAIL", "winter art"),
            (ci.LAUNCH, b'blue="1"', b'blue="0"', "static sky"),
            (ci.LAUNCH, b"</document>", b'<resources><image name="Splash"/></resources></document>', "static sky"),
        ):
            def changed(path):
                data = path.read_bytes()
                return data.replace(old, new, 1) if path == ci.IOS / name else data

            with self.subTest(name=name), patch.object(ci, "regular", changed), self.assertRaisesRegex(SystemExit, error):
                ci.check_brand(ci.IOS)

    def test_dark_status_bar_on_light_sky(self):
        info = plistlib.loads((ci.IOS / ci.PLIST).read_bytes())
        info["UIStatusBarStyle"] = "UIStatusBarStyleLightContent"
        with self.assertRaisesRegex(SystemExit, "launch settings"):
            ci.check_info(info)

    def test_missing_native_source(self):
        with TemporaryDirectory() as tmp:
            with self.assertRaisesRegex(SystemExit, "Missing native source: ios/App/App.xcodeproj"):
                ci.check_sources(Path(tmp))

    def test_each_project_and_target_configuration(self):
        project = (ci.IOS / ci.PBX).read_text(encoding="utf-8")
        for key, good, bad in (("IPHONEOS_DEPLOYMENT_TARGET", "15.4", "15.0"),
                               ("TARGETED_DEVICE_FAMILY", "1", '"1,2"'),
                               ("PRODUCT_BUNDLE_IDENTIFIER", ci.APP_ID, "invalid.test")):
            value = f"{key} = {good};"
            parts = project.split(value)
            self.assertGreater(len(parts), 1)
            for i in range(1, len(parts)):
                changed = value.join(parts[:i]) + f"{key} = {bad};" + value.join(parts[i:])
                with self.subTest(key=key, index=i), self.assertRaisesRegex(SystemExit, key):
                    ci.check_project(changed)

    def test_missing_resource_membership(self):
        project = (ci.IOS / ci.PBX).read_text(encoding="utf-8")
        with self.assertRaisesRegex(SystemExit, "Missing privacy resource"):
            ci.check_project(project.replace("PrivacyInfo.xcprivacy in Resources", "removed"))

    def test_orientation_and_permission_rejections(self):
        info = plistlib.loads((ci.IOS / ci.PLIST).read_bytes())
        for change in ({"UISupportedInterfaceOrientations": ci.PORTRAIT + ["UIInterfaceOrientationLandscapeLeft"]},
                       {"UISupportedInterfaceOrientations~ipad": ci.PORTRAIT},
                       {"NSMicrophoneUsageDescription": "Mic"},
                       {"NSLocationAlwaysAndWhenInUseUsageDescription": "Always"},
                       {"UIBackgroundModes": ["location"]}):
            with self.subTest(change=change), self.assertRaises(SystemExit):
                ci.check_info({**info, **change})
        for key in ("NSCameraUsageDescription", "NSLocationWhenInUseUsageDescription"):
            for value in (None, "  "):
                changed = info.copy()
                if value is None:
                    del changed[key]
                else:
                    changed[key] = value
                with self.subTest(key=key, value=value), self.assertRaisesRegex(SystemExit, key):
                    ci.check_info(changed)

    def test_empty_privacy_manifest(self):
        with self.assertRaisesRegex(SystemExit, "privacy manifest"):
            ci.check_manifest({"NSPrivacyTracking": False, "NSPrivacyCollectedDataTypes": []})

    def test_no_build_overrides(self):
        with patch.object(ci, "run", return_value=b'[{"target":"App","buildSettings":{}}]') as run:
            for config in ("Debug", "Release"):
                with self.assertRaisesRegex(SystemExit, "PRODUCT_BUNDLE_IDENTIFIER"):
                    ci.build_settings(["xcodebuild"], Path("scratch"), config)
                args = run.call_args.args
                self.assertIn(config, args)
                self.assertEqual([arg for arg in args if "=" in arg and not arg.startswith("generic/")],
                                 ["CODE_SIGNING_ALLOWED=NO"])


class Product(unittest.TestCase):
    def setUp(self):
        tmp = TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        # macOS can expose the temporary directory through /var -> /private/var.
        self.app = Path(tmp.name).resolve() / "App.app"
        self.web = self.app / "public"
        self.web.mkdir(parents=True)
        (self.web / "index.html").write_text(ci.API, encoding="utf-8")
        (self.web / "app.js").write_text(ci.API, encoding="utf-8")
        self.stamp = self.web / "qrlog-profile.json"
        self.stamp.write_text(json.dumps({"profile": "test", "apiOrigin": ci.API}), encoding="utf-8")
        self.expected = ci.web_hashes(self.web)
        self.config = self.app / "capacitor.config.json"
        self.config.write_text(json.dumps(ci.CAP_CONFIG), encoding="utf-8")
        self.info = plistlib.loads((ci.IOS / ci.PLIST).read_bytes())
        self.info.update(CFBundleIdentifier=ci.APP_ID, UIDeviceFamily=[1], MinimumOSVersion="15.4",
                         CFBundleExecutable="App")
        (self.app / "App").touch()
        (self.app / "PrivacyInfo.xcprivacy").write_bytes((ci.IOS / ci.PRIVACY).read_bytes())
        for sdk in ("Capacitor", "Cordova"):
            folder = self.app / "Frameworks" / (sdk + ".framework")
            folder.mkdir(parents=True)
            (folder / "PrivacyInfo.xcprivacy").write_bytes(plistlib.dumps({"NSPrivacyTracking": False}))

    def verify(self, **changes):
        (self.app / "Info.plist").write_bytes(plistlib.dumps({**self.info, **changes}))
        ci.check_product(self.app, self.expected)

    def test_synthetic_product_and_bad_metadata(self):
        self.verify()
        for change in ({"UIDeviceFamily": [1, 2]}, {"MinimumOSVersion": "15.0"},
                       {"CFBundleIdentifier": "invalid.test"}, {"NSCameraUsageDescription": "different"}):
            with self.subTest(change=change), self.assertRaises(SystemExit):
                self.verify(**change)

    def test_wrong_profile(self):
        self.stamp.write_text(json.dumps({"profile": "release", "apiOrigin": ci.API}), encoding="utf-8")
        with self.assertRaisesRegex(SystemExit, "profile stamp"):
            self.verify()

    def test_unexpected_web_content(self):
        (self.web / "extra.js").touch()
        with self.assertRaisesRegex(SystemExit, "Copied web files"):
            self.verify()

    def test_remote_server_or_push(self):
        for change in ({"server": {"url": "https://example.invalid"}}, {"packageClassList": ["Push"]}):
            self.config.write_text(json.dumps({**ci.CAP_CONFIG, **change}), encoding="utf-8")
            with self.assertRaisesRegex(SystemExit, "Capacitor identity"):
                self.verify()

    def test_missing_sdk_manifest(self):
        (self.app / "Frameworks/Cordova.framework/PrivacyInfo.xcprivacy").unlink()
        with self.assertRaisesRegex(SystemExit, "Cordova SDK"):
            self.verify()

    def test_missing_app_manifest(self):
        (self.app / "PrivacyInfo.xcprivacy").unlink()
        with self.assertRaisesRegex(SystemExit, "PrivacyInfo"):
            self.verify()

    def test_signed_product(self):
        (self.app / "_CodeSignature").mkdir()
        with self.assertRaisesRegex(SystemExit, "signing output"):
            self.verify()


if __name__ == "__main__":
    unittest.main()
