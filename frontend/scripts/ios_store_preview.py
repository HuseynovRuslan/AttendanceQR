"""Compile a QRLog release on a fresh, unsigned CI worker. No upload, install or app launch."""
import json
import os
from pathlib import Path
import plistlib
from tempfile import TemporaryDirectory

import ios_preflight as gate
from ios_preflight import digest, regular, require, run
from ios_resources import ci, check_chunks, EMPTY, CONFIG
import ios_testflight as tf

BUNDLE = 'az.qrlog.app'
NAME = 'QRLog'
API = 'https://api.qrlog.az'
STAMP = {'profile': 'release', 'apiOrigin': API}
CAP = {'appId': BUNDLE, 'appName': NAME, 'webDir': 'dist', 'packageClassList': [],
       'ios': {'contentInset': 'never', 'backgroundColor': '#F8FAFC',
               'webContentsDebuggingEnabled': False, 'includePlugins': []},
       'plugins': {'SystemBars': {'style': 'LIGHT'}}}
# The launch screen has the colour of the first page (backgroundColor above), not the winter sky of QRLog Test.
SKY = b'red="0.4666666666666667" green="0.7411764705882353" blue="1" alpha="1"'
PAPER = b'red="0.9725490196078431" green="0.9803921568627451" blue="0.9882352941176471" alpha="1"'

# The ordinary QRLog logo, 1024 px, RGB, square: Apple rounds the corners. The checkout keeps QRLog Test's winter icon.
STORE_ICON = Path('../brand/qrlog-app-store-icon.png')
STORE_ICON_SHA = '2481923dbdd539a8ce16d5ccc62cd87552cbcb4171cc270d582b7e6b92757a66'


def validate_job(env):
    expected = {'GITHUB_ACTIONS': 'true', 'GITHUB_EVENT_NAME': 'push',
                'GITHUB_REPOSITORY': gate.REPO, 'GITHUB_REF': gate.REF,
                'GITHUB_WORKFLOW_REF': tf.UNSIGNED_FLOW, 'RUNNER_ENVIRONMENT': 'github-hosted'}
    require(expected.items() <= env.items() and 'TF_MODE' not in env
            and not any(k.startswith(('ASC_', 'IOS_', 'TF_', 'VITE_', 'QRLOG_IOS_')) for k in env),
            'Requires the unsigned job without signing or profile inputs')


def release_project(data):
    data = data.replace(b'\r\n', b'\n')
    require(digest(data) == gate.PBX_SHA256, 'Unreviewed Xcode project')
    first, label, tail = data.partition(b'504EC3181FED79650016851F /* Release */ = {')
    block, end, last = tail.partition(b'name = Release;')
    key = b'PRODUCT_BUNDLE_IDENTIFIER = az.qrlog.app.dev;'
    require(label and end and block.count(key) == 1 and b'INFOPLIST_FILE = App/Info.plist;' in block,
            'Unexpected App Release target')
    return first + label + block.replace(key, b'PRODUCT_BUNDLE_IDENTIFIER = az.qrlog.app;') + end + last


def release_plist(data):
    info = plistlib.loads(data)
    ci.check_info(info)
    require(info.get('CFBundleIdentifier') == '$(PRODUCT_BUNDLE_IDENTIFIER)', 'Unexpected identifier source')
    info['CFBundleDisplayName'] = NAME
    return plistlib.dumps(info)


def release_launch(data):
    require(data.count(SKY) == 1, 'Unexpected launch screen colour')
    return data.replace(SKY, PAPER)


def release_icon():
    data = regular(STORE_ICON)
    require(data[16:26] == bytes.fromhex('00000400 00000400 08 02') and digest(data) == STORE_ICON_SHA,
            'Invalid or unreviewed App Store icon')
    return data


def staged_lock(data, folder):
    """The reviewed lock for a project in another folder. The pinned SDK version and revision stay as they are.

    SwiftPM keeps a hash in the lock that is made of nothing but the full path of the local package. At any other path
    Xcode may take the lock for an outdated one, so the hash of the new path is written.
    """
    gate.validate_lock(data)
    return data.replace(gate.ORIGIN_HASH.encode(), digest(str(folder / ci.IOS / 'App/CapApp-SPM').encode()).encode())


def web(folder):
    require(folder.is_dir() and not folder.is_symlink(), 'Missing release web files')
    hashes, js_api = {}, False
    for path in folder.rglob('*'):
        require(not path.is_symlink(), 'Linked release resource')
        if path.is_dir():
            continue
        data = regular(path)
        name = path.relative_to(folder).as_posix()
        require(path.name != ci.INTRO and not any(term in data for term in (
            b'api-test.qrlog.az', b'az.qrlog.app.dev', b'localhost:5103', b'qrlog-winter',
            b'QRLog-Winter-Intro.png', b'-----BEGIN PRIVATE KEY-----')), 'Unexpected test or private data')
        hashes[name] = digest(data)
        if path.suffix == '.js' and API.encode() in data:
            js_api = True
    require(js_api and API.encode() in regular(folder / 'index.html'), 'Missing release API')
    require(json.loads(regular(folder / 'qrlog-profile.json'), object_pairs_hook=gate.unique) == STAMP,
            'Release stamp mismatch')
    check_chunks(folder, hashes)
    return hashes


def check_resources(target, expected):
    require(json.loads(regular(target / 'capacitor.config.json'), object_pairs_hook=gate.unique) == CAP,
            'Unexpected release Capacitor settings')
    require(web(target / 'public') == expected, 'Release resources changed')


def check_release_identity(info):
    require(info.get('CFBundleIdentifier') == BUNDLE and info.get('CFBundleDisplayName') == NAME
            and info.get('CFBundleShortVersionString') == '1.0' and info.get('CFBundleVersion') == '1'
            and info.get('UIDeviceFamily') == [1] and info.get('MinimumOSVersion') == '15.4'
            and not info.get('TFInternalTestingOnly', False), 'Unexpected built release identity')


def stage(temp, reviewed, files):
    # The source checkout remains a test project. Copy verified inputs into the runner's temporary folder.
    for path, expected in reviewed.items():
        data = regular(path)
        require(digest(data) == expected, 'Changed native file')
        if path == ci.IOS / ci.PBX:
            data = release_project(data)
        elif path == ci.IOS / ci.PLIST:
            data = release_plist(data)
        elif path == ci.IOS / ci.LAUNCH:
            data = release_launch(data)
        elif path == ci.IOS / ci.ICON:
            data = release_icon()
        elif path == gate.LOCK:
            data = staged_lock(data, temp)
        elif path in (ci.IOS / ci.INTRO, ci.IOS / 'winter-start.js', ci.IOS / '.gitignore'):
            continue
        dst = temp / path
        dst.parent.mkdir(parents=True, exist_ok=True)
        dst.write_bytes(data)
    for name in [*CONFIG, *('public/' + key for key in files)]:
        dst = temp / ci.TARGET / name
        dst.parent.mkdir(parents=True, exist_ok=True)
        dst.write_bytes(regular(ci.TARGET / name))
    check_resources(temp / ci.TARGET, files)


def compile_preview(temp, files):
    packages = temp / 'packages'
    lock = regular(temp / gate.LOCK)
    base = ['xcodebuild', '-project', str(temp / gate.PROJECT), '-scheme', 'App',
            '-configuration', 'Release', '-destination', 'generic/platform=iOS',
            '-derivedDataPath', str(temp / 'DerivedData'), '-clonedSourcePackagesDirPath',
            str(packages), *gate.PACKAGE_FLAGS, 'CODE_SIGNING_ALLOWED=NO']
    run('Resolve locked SDKs', *base, '-resolvePackageDependencies')
    gate.verify_checkout(packages)
    rows = json.loads(run('Check the release target', *base, '-showBuildSettings', '-json'))
    settings, = [row['buildSettings'] for row in rows if row.get('target') == 'App']
    need = {'PRODUCT_BUNDLE_IDENTIFIER': BUNDLE, 'CONFIGURATION': 'Release',
            'CODE_SIGNING_ALLOWED': 'NO', 'PLATFORM_NAME': 'iphoneos', 'WRAPPER_NAME': 'App.app'}
    require(need.items() <= settings.items(), 'Incorrect effective build settings')
    app = Path(settings['TARGET_BUILD_DIR']) / 'App.app'
    require(app.resolve().is_relative_to(temp / 'DerivedData') and not app.exists(), 'Unexpected app path')
    run('Compile unsigned production configuration', *base, 'build')
    gate.verify_checkout(packages)
    require(regular(temp / gate.LOCK) == lock, 'Xcode changed the package lock')
    info = plistlib.loads(regular(app / 'Info.plist'))
    check_release_identity(info)
    source = plistlib.loads(regular(temp / ci.IOS / ci.PLIST))
    for key in ('NSCameraUsageDescription', 'NSLocationWhenInUseUsageDescription',
                'ITSAppUsesNonExemptEncryption', 'UILaunchStoryboardName', 'UIStatusBarStyle'):
        require(info[key] == source[key], 'Unexpected permission or presentation setting')
    ci.check_info({**info, 'CFBundleDisplayName': ci.APP_NAME})  # Every other rule of the test app holds here too.
    require(info.get('CFBundleExecutable') == 'App' and regular(app / 'App') and regular(app / 'Assets.car')
            and (app / 'Base.lproj/LaunchScreen.storyboardc').is_dir(), 'Missing app binary, icon or launch screen')
    require(plistlib.loads(regular(app / 'PrivacyInfo.xcprivacy')) ==
            plistlib.loads(regular(ci.IOS / ci.PRIVACY)), 'Changed privacy manifest')
    ci.check_sdk_manifests(app)
    check_resources(app, files)
    require(regular(app / 'config.xml') == regular(ci.TARGET / 'config.xml'), 'Changed Cordova settings')
    for entry in (app / 'embedded.mobileprovision', app / '_CodeSignature'):
        require(not entry.exists() and not entry.is_symlink(), 'Signing output in unsigned app')


def main():
    tf.secret_free_runner()
    validate_job(os.environ)
    before = ci.reviewed_source()
    for name in ('cli', 'core', 'ios'):
        manifest = Path('node_modules/@capacitor') / name / 'package.json'
        require(json.loads(regular(manifest))['version'] == '8.4.2', 'Unexpected Capacitor version')
    files = web(Path('dist'))
    require(not files.keys() & EMPTY.keys(), 'Stale Cordova files')
    files.update(EMPTY)
    run('Sync the release web profile', 'node', str(ci.CLI / 'bin/capacitor'), 'sync', 'ios',
        env={**os.environ, 'QRLOG_IOS_PROFILE': 'release'})
    require(ci.reviewed_source() == before, 'Sync changed tracked inputs')
    check_resources(ci.TARGET, files)
    with TemporaryDirectory(dir=os.environ['RUNNER_TEMP'], prefix='appstore-preview-') as folder:
        temp = Path(folder).resolve()
        stage(temp, before, files)
        compile_preview(temp, files)
    require(ci.reviewed_source() == before, 'Tracked test sources changed')
    print('Unsigned QRLog preview verified for az.qrlog.app and api.qrlog.az. No launch or upload.')


if __name__ == '__main__':
    main()
