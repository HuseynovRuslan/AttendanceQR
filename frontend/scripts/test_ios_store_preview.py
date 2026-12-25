"""Offline production checks. Run from frontend. No app launch or network."""
from contextlib import redirect_stdout
import io
import json
import os
from pathlib import Path
import plistlib
import shutil
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

import ios_store_preview as preview
from ios_store_preview import ci, gate


class StorePreview(unittest.TestCase):
    def setUp(self):
        tmp = TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.temp = Path(tmp.name).resolve()
        self.web = self.temp / 'public'
        (self.web / 'assets').mkdir(parents=True)
        (self.web / 'index.html').write_text('<link rel="preconnect" href="https://api.qrlog.az">'
                                            '<script src="assets/main-12345678.js"></script>')
        (self.web / 'assets/main-12345678.js').write_text('fetch("https://api.qrlog.az")')
        (self.web / 'qrlog-profile.json').write_text(json.dumps(preview.STAMP))
        (self.temp / 'capacitor.config.json').write_text(json.dumps(preview.CAP))
        self.hashes = preview.web(self.web)

    def test_profile_matches_repository(self):
        config = json.loads(Path('scripts/ios-profiles.json').read_text())['release']
        self.assertEqual(config, {'apiOrigin': preview.API, 'bundleId': preview.BUNDLE})

    def test_real_project_only_release_target(self):
        raw = (ci.IOS / ci.PBX).read_bytes().replace(b'\r\n', b'\n')
        release = preview.release_project(raw)
        self.assertEqual(release.count(b'= az.qrlog.app.dev;'), 1)
        self.assertEqual(release.count(b'= az.qrlog.app;'), 1)
        self.assertEqual(release.replace(b'= az.qrlog.app;', b'= az.qrlog.app.dev;'), raw)
        self.assertIn(b'= az.qrlog.app.dev;', release.partition(b'504EC3181FED79650016851F /* Release */ = {')[0])
        with self.assertRaises(SystemExit):
            preview.release_project(raw + b' ')

    def test_plist_changes_display_name_only(self):
        raw = (ci.IOS / ci.PLIST).read_bytes()
        expected = plistlib.loads(raw)
        expected['CFBundleDisplayName'] = 'QRLog'
        self.assertEqual(plistlib.loads(preview.release_plist(raw)), expected)

    def test_wrong_build_fails(self):
        correct = dict(CFBundleIdentifier='az.qrlog.app', CFBundleDisplayName='QRLog',
                       CFBundleShortVersionString='1.0', CFBundleVersion='1',
                       UIDeviceFamily=[1], MinimumOSVersion='15.4')
        preview.check_release_identity(correct)
        for key, bad in [('CFBundleIdentifier', 'az.qrlog.app.dev'), ('CFBundleDisplayName', 'QRLog Test'),
                         ('TFInternalTestingOnly', True), ('UIDeviceFamily', [1, 2]), ('CFBundleVersion', '2')]:
            with self.subTest(key=key), self.assertRaises(SystemExit):
                preview.check_release_identity({**correct, key: bad})

    def test_source_and_copied_content(self):
        preview.check_resources(self.temp, self.hashes)
        (self.web / 'assets/main-12345678.js').write_text('changed https://api.qrlog.az')
        with self.assertRaises(SystemExit):
            preview.check_resources(self.temp, self.hashes)

    def test_wrong_web_stamp(self):
        for data in ('{"profile":"test","apiOrigin":"https://api.qrlog.az"}',
                     '{"profile":"release","profile":"release","apiOrigin":"https://api.qrlog.az"}'):
            (self.web / 'qrlog-profile.json').write_text(data)
            with self.assertRaises(SystemExit):
                preview.web(self.web)

    def test_wrong_assets(self):
        path = self.web / 'extra.txt'
        for data in ['az.qrlog.app.dev', 'api-test.qrlog.az', 'localhost:5103', 'qrlog-winter']:
            path.write_text(data)
            with self.subTest(data=data), self.assertRaises(SystemExit):
                preview.web(self.web)
        path.unlink()
        (self.web / 'assets/orphan-12345678.js').write_text('unreferenced()')
        with self.assertRaises(SystemExit):
            preview.web(self.web)

    def test_missing_api(self):
        (self.web / 'assets/main-12345678.js').write_text('void 0')
        with self.assertRaises(SystemExit):
            preview.web(self.web)

    def test_reject_remote_server_and_test_identity(self):
        for override in ({'server': {'url': 'https://app.qrlog.az'}}, {'appId': 'az.qrlog.app.dev'},
                         {'appName': 'QRLog Test'}, {'ios': {'webContentsDebuggingEnabled': True}}):
            (self.temp / 'capacitor.config.json').write_text(json.dumps({**preview.CAP, **override}))
            with self.assertRaises(SystemExit):
                preview.check_resources(self.temp, self.hashes)

    def test_job_is_unsigned_only(self):
        job = dict(GITHUB_ACTIONS='true', GITHUB_EVENT_NAME='push', GITHUB_REPOSITORY=gate.REPO,
                   GITHUB_REF=gate.REF, GITHUB_WORKFLOW_REF=preview.tf.UNSIGNED_FLOW,
                   RUNNER_ENVIRONMENT='github-hosted')
        preview.validate_job(job)
        for override in ({'GITHUB_REF': 'refs/heads/main'}, {'TF_MODE': 'internal'}, {'IOS_DIST_P12_BASE64': 'fake'},
                         {'ASC_KEY_ID': 'fake'}, {'GITHUB_EVENT_NAME': 'workflow_dispatch'},
                         {'GITHUB_WORKFLOW_REF': preview.tf.FLOW}):
            with self.assertRaises(SystemExit):
                preview.validate_job({**job, **override})

    def test_stage_verified_inputs(self):
        (self.temp / 'config.xml').write_bytes(b'<widget/>')
        reviewed = {p: gate.digest(gate.regular(p)) for p in
                    [ci.IOS / ci.PBX, ci.IOS / ci.PLIST, gate.LOCK]}
        with patch.object(ci, 'TARGET', Path('standin')):
            original = preview.regular

            def read(path):
                if path.is_relative_to(ci.TARGET):
                    return original(self.temp / path.relative_to(ci.TARGET))
                return original(path)
            with patch.object(preview, 'regular', read):
                dest = self.temp / 'runner'
                preview.stage(dest, reviewed, self.hashes)
                self.assertEqual((dest / ci.IOS / ci.PBX).read_bytes(),
                                 preview.release_project(original(ci.IOS / ci.PBX)))
                self.assertEqual((dest / ci.TARGET / 'public/index.html').read_bytes(),
                                 (self.web / 'index.html').read_bytes())
                with self.assertRaises(SystemExit):
                    preview.stage(self.temp / 'second', {**reviewed, gate.LOCK: 'changed'}, self.hashes)

    def test_launch_screen_has_the_colour_of_the_page(self):
        raw = (ci.IOS / ci.LAUNCH).read_bytes()
        colour = ci.ElementTree.fromstring(preview.release_launch(raw)).find(
            ".//viewController/view/color[@key='backgroundColor']")
        shown = '#' + ''.join(f'{round(float(colour.get(key)) * 255):02X}' for key in ('red', 'green', 'blue'))
        self.assertEqual(shown, preview.CAP['ios']['backgroundColor'])
        with self.assertRaises(SystemExit):
            preview.release_launch(preview.release_launch(raw))

    def test_store_icon_is_reviewed(self):
        icon = preview.release_icon()
        self.assertEqual(icon[:8], b'\x89PNG\r\n\x1a\n')
        self.assertNotEqual(gate.digest(icon), ci.ICON_SHA)  # not the winter icon of QRLog Test
        for bad in (icon + b' ', icon.replace(b'\x08\x02', b'\x08\x06', 1), (ci.IOS / ci.ICON).read_bytes()):
            with patch.object(preview, 'regular', return_value=bad), \
                    self.assertRaisesRegex(SystemExit, 'App Store icon'):
                preview.release_icon()

    def test_lock_follows_the_folder(self):
        # The reviewed hash is the one of the checkout folder on the GitHub runner, and of nothing else.
        checkout = Path('/Users/runner/work/AttendanceQR/AttendanceQR/frontend')
        raw = gate.regular(gate.LOCK)
        self.assertEqual(preview.staged_lock(raw, checkout), raw)
        moved, before = json.loads(preview.staged_lock(raw, self.temp)), json.loads(raw)
        self.assertNotEqual(moved.pop('originHash'), before.pop('originHash'))
        self.assertEqual(moved, before)
        with self.assertRaises(SystemExit):
            preview.staged_lock(raw + b' ', self.temp)


class Compilation(unittest.TestCase):
    """The complete preview with a fake Xcode. This is not evidence about the real one."""

    def setUp(self):
        folder = TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.temp = Path(folder.name).resolve()
        self.target = self.temp / 'synced'
        web = self.target / 'public'
        (web / 'assets').mkdir(parents=True)
        (web / 'index.html').write_text(preview.API + '<script src="assets/main-12345678.js"></script>')
        (web / 'assets/main-12345678.js').write_text(preview.API)
        (web / 'qrlog-profile.json').write_text(json.dumps(preview.STAMP))
        self.dist = self.temp / 'dist'
        shutil.copytree(web, self.dist)
        for name in preview.EMPTY:
            (web / name).touch()
        (self.target / 'capacitor.config.json').write_text(json.dumps(preview.CAP))
        (self.target / 'config.xml').write_text('<widget/>')
        self.commands, self.built = [], None
        self.info, self.app_edit, self.lock_edit = {}, None, None
        self.reviewed = {path: gate.digest(gate.regular(path)) for path in
                         [ci.IOS / name for name in ci.SOURCES] + [ci.IOS / '.gitignore', gate.LOCK]}
        real_target = ci.TARGET
        real_read = gate.regular

        def read(path):
            path = Path(path)
            if path.is_relative_to('node_modules/@capacitor'):
                return b'{"version": "8.4.2"}'  # CI runs these tests before it installs the packages.
            if not path.is_absolute() and path.is_relative_to(real_target / 'public') \
                    or path in (real_target / 'capacitor.config.json', real_target / 'config.xml'):
                path = self.target / path.relative_to(real_target)
            return real_read(path)
        real_web = preview.web
        for patcher in (patch.object(preview, 'regular', read), patch.object(preview, 'run', self.xcode),
                        patch.object(preview, 'web', lambda path: real_web(
                            {Path('dist'): self.dist, real_target / 'public': self.target / 'public'}.get(path, path))),
                        patch.object(gate, 'verify_checkout'), patch.object(preview.tf, 'secret_free_runner'),
                        patch.object(preview, 'validate_job'),
                        patch.object(ci, 'reviewed_source', return_value=self.reviewed),
                        patch.dict(os.environ, {'RUNNER_TEMP': str(self.temp)})):
            patcher.start()
            self.addCleanup(patcher.stop)

    def xcode(self, label, *command, **options):
        self.commands.append((label, command, options))
        if '-showBuildSettings' in command:
            self.built = Path(command[command.index('-derivedDataPath') + 1]) / 'Build/Release-iphoneos'
            settings = {'PRODUCT_BUNDLE_IDENTIFIER': preview.BUNDLE, 'CONFIGURATION': 'Release',
                        'CODE_SIGNING_ALLOWED': 'NO', 'PLATFORM_NAME': 'iphoneos', 'WRAPPER_NAME': 'App.app',
                        'TARGET_BUILD_DIR': str(self.built)}
            return json.dumps([{'target': 'App', 'buildSettings': settings}]).encode()
        if command[-1] == 'build':
            root = Path(command[command.index('-project') + 1]).parents[2]
            source = root / ci.TARGET
            self.staged = {'root': root, 'lock': (root / gate.LOCK).read_bytes(),
                           'launch': (root / ci.IOS / ci.LAUNCH).read_bytes(),
                           'icon': (root / ci.IOS / ci.ICON).read_bytes()}
            app = self.built / 'App.app'
            shutil.copytree(source / 'public', app / 'public')
            for name in ('config.xml', 'capacitor.config.json', 'PrivacyInfo.xcprivacy'):
                shutil.copyfile(source / name, app / name)
            (app / 'Base.lproj/LaunchScreen.storyboardc').mkdir(parents=True)
            for name in ('App', 'Assets.car'):
                (app / name).write_bytes(b'synthetic')
            for sdk in ('Capacitor', 'Cordova'):
                (app / f'Frameworks/{sdk}.framework').mkdir(parents=True)
                (app / f'Frameworks/{sdk}.framework/PrivacyInfo.xcprivacy').write_bytes(plistlib.dumps({}))
            info = plistlib.loads((source / 'Info.plist').read_bytes())
            bundle = b'PRODUCT_BUNDLE_IDENTIFIER = az.qrlog.app;' in (root / ci.IOS / ci.PBX).read_bytes()
            info.update(CFBundleIdentifier=preview.BUNDLE if bundle else ci.APP_ID, CFBundleExecutable='App',
                        CFBundleShortVersionString='1.0', CFBundleVersion='1', UIDeviceFamily=[1],
                        MinimumOSVersion='15.4')
            (app / 'Info.plist').write_bytes(plistlib.dumps({**info, **self.info}))
            if self.app_edit:
                self.app_edit(app)
            if self.lock_edit:
                (root / gate.LOCK).write_bytes(b'{}')
        return b''

    def check(self):
        log = io.StringIO()
        with redirect_stdout(log):
            preview.main()
        return log.getvalue()

    def test_release_app(self):
        log = self.check()
        self.assertIn('Unsigned QRLog preview verified for az.qrlog.app', log)
        sync, *xcode = self.commands
        self.assertEqual((sync[1][2:], sync[2]['env']['QRLOG_IOS_PROFILE']), (('sync', 'ios'), 'release'))
        self.assertEqual(len(xcode), 3)
        for _, command, _ in xcode:
            self.assertIn('CODE_SIGNING_ALLOWED=NO', command)
            self.assertFalse({'archive', '-exportArchive', '-allowProvisioningUpdates'} & set(command))
        # What Xcode was given: the launch screen and the icon of the release and the lock for this very folder.
        self.assertEqual(self.staged['icon'], preview.STORE_ICON.read_bytes())
        self.assertEqual(self.staged['launch'], preview.release_launch((ci.IOS / ci.LAUNCH).read_bytes()))
        self.assertEqual(self.staged['lock'], preview.staged_lock(gate.LOCK.read_bytes(), self.staged['root']))
        self.assertFalse(list(self.temp.glob('appstore-preview-*')))

    def test_wrong_products(self):
        def write(name, data=b'x'):
            def edit(app):
                (app / name).parent.mkdir(parents=True, exist_ok=True)
                (app / name).write_bytes(data)
            return edit
        # The message is checked too: any other refusal would hide that a rule is missing.
        for message, info, edit in (
                ('built release identity', {'CFBundleIdentifier': ci.APP_ID}, None),
                ('built release identity', {'CFBundleDisplayName': ci.APP_NAME}, None),
                ('built release identity', {'TFInternalTestingOnly': True}, None),
                ('portrait only', {'UISupportedInterfaceOrientations~ipad': ci.PORTRAIT}, None),
                ('microphone or background', {'NSMicrophoneUsageDescription': 'x'}, None),
                ('microphone or background', {'UIBackgroundModes': ['location']}, None),
                ('permission or presentation', {'ITSAppUsesNonExemptEncryption': True}, None),
                ('Signing output', {}, write('_CodeSignature/CodeResources')),
                ('Signing output', {}, write('embedded.mobileprovision')),
                ('test or private data', {}, write('public/extra.txt', b'https://api-test.qrlog.az')),
                ('test or private data', {}, write('public/' + ci.INTRO)),
                ('Release resources changed', {}, write('public/extra.txt')),
                ('Cordova settings', {}, write('config.xml')),
                ('Missing file: Assets.car', {}, lambda app: (app / 'Assets.car').unlink()),
                ('launch screen', {}, lambda app: (app / 'Base.lproj/LaunchScreen.storyboardc').rmdir()),
                ('Cordova SDK', {}, lambda app: shutil.rmtree(app / 'Frameworks/Cordova.framework')),
                ('privacy manifest', {}, write('PrivacyInfo.xcprivacy', plistlib.dumps({})))):
            self.info, self.app_edit = info, edit
            with self.subTest(message=message, info=info), self.assertRaisesRegex(SystemExit, message):
                self.check()

    def test_a_changed_lock_is_refused(self):
        self.lock_edit = True
        with self.assertRaisesRegex(SystemExit, 'package lock'):
            self.check()


if __name__ == '__main__':
    unittest.main()
