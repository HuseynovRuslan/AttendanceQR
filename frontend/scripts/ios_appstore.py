"""QRLog for the App Store: sign it, check it and send it to App Store Connect once. Sending publishes nothing.

Every step and every check is the one of QRLog Test (ios_macos, ios_signing, ios_testflight), which stay as they are.
Only what differs between the two apps stands here: the names, the web files, the Xcode project, which
ios_store_preview makes from the reviewed test project, and an export that is not limited to internal testing.

  verify     compile without signing and pack the web files. No secrets.
  prepare    put the signing project together from the reviewed checkout and those web files. No secrets.
  internal   sign, check and send once (the word of ios_macos for this step).
  cleanup    remove the keys and the products.
  rehearse   what can be tried on a push: the pack and the signing project. No secrets.
"""
from contextlib import contextmanager
import json
import os
from pathlib import Path
import re
import subprocess
import sys
from tempfile import TemporaryDirectory

import ios_macos as macos
import ios_preflight as gate
import ios_resources as transfer
import ios_signing as policy
import ios_store_preview as preview
import ios_testflight as tf
from ios_preflight import digest, regular, require
from ios_resources import ci

BUNDLE = preview.BUNDLE
FLOW = gate.REPO + "/.github/workflows/ios-appstore.yml@" + gate.REF
# The number App Store Connect gives the page of QRLog (App Information, "Apple ID"). The page does not exist yet, and
# until its number stands here nothing can be signed or sent. Never the number of QRLog Test.
APP_ID = None
SOURCE = Path(__file__).resolve().parents[1]


def check_request(env):
    """Refuses in the first minute what would otherwise stop only after the approval."""
    build = tf.dispatch(env)
    require(env["TF_MODE"] == "verify" or APP_ID is not None and re.fullmatch("[1-9][0-9]{8,11}", APP_ID)
            and APP_ID != TEST[tf, "APP_ID"], "Write the Apple ID of QRLog's page into ios_appstore.py first")
    return build


def resources(target, expected):
    """The rules of ios_resources.resources without the winter picture, which the App Store app must not have."""
    ci.check_copy(target, expected)
    require(transfer.EMPTY.items() <= expected.items() and ci.INTRO not in expected, "Missing test assets")
    for name in expected:
        require(re.fullmatch(r"[\w-]+(?:/[\w-]+)*(?:\.[\w-]+)+", name, re.ASCII)
                and (name in {*transfer.EMPTY, "index.html", "qrlog-profile.json", "version.json",
                              "manifest.webmanifest", "apple-touch-icon.png", "icon-192.png", "icon-512.png"}
                     or re.fullmatch(r"assets/[\w.-]+-[\w-]{8}\.(?:js|css|webp)", name)
                     or re.fullmatch(r"(?:brand|pwa/(?:qrlog|bax)|fonts)/[\w-]+\.(?:png|svg|jpg|woff2)", name)
                     or name == "brand/README.md"), "Unexpected web file")
    widget = ci.ElementTree.fromstring(regular(target / "config.xml"))
    ns = "{http://www.w3.org/ns/widgets}"
    require(widget.tag == ns + "widget" and widget.attrib == {"version": "1.0.0"}
            and len(widget) == 1 and widget[0].tag == ns + "access"
            and widget[0].attrib == {"origin": "*"} and not len(widget[0]), "Unexpected Cordova config")
    return {**{"public/" + name: value for name, value in expected.items()},
            **{key: digest(regular(target / key)) for key in transfer.CONFIG}}


def check_common_product(app, expected):
    info = TEST[ci, "check_common_product"](app, expected)
    # A build with this mark can be tested, but never submitted for the App Store.
    require(not info.get("TFInternalTestingOnly"), "App Store build limited to internal testing")
    return info


def export_options(team, uuid):
    return {**TEST[policy, "export_options"](team, uuid), "testFlightInternalTestingOnly": False}


def stage(folder, web):
    """The App Store project in another folder. Everything comes from the reviewed files of the checkout."""
    with names(TEST):
        preview.stage(folder, ci.reviewed_source(), web)
    # The signed builds of QRLog Test use the lock exactly as it was reviewed, and verify_checkout expects it so.
    (folder / gate.LOCK).write_bytes(regular(gate.LOCK))


def listing(folder):
    return {path.relative_to(folder) for path in folder.rglob("*")}


def prepare(temp):
    gate.preflight()
    bundle = temp.parent / "handoff/resources.zip"
    require(list(bundle.parent.iterdir()) == [bundle], "Unexpected artifact contents")
    web = transfer.restore(regular(bundle), ci.TARGET, transfer.context(os.environ), os.environ["MANIFEST_SHA256"])
    temp.mkdir(mode=0o700)
    stage(temp, web)
    os.chdir(temp)
    macos.quiet(*macos.xcode(temp), "-resolvePackageDependencies")
    verify_inputs(temp)
    if os.environ.get("TF_MODE") == "internal":
        check_request(os.environ)
        tf.build_helper(temp)


def verify_inputs(temp):
    """Makes the project a second time from the checkout. The one that will be signed must be the same, byte for byte."""
    os.chdir(SOURCE)
    try:
        web = ci.web_hashes(ci.TARGET / "public")
        manifest = transfer.manifest_bytes(transfer.context(os.environ), resources(ci.TARGET, web))
        require(digest(manifest) == os.environ["MANIFEST_SHA256"], "Inputs changed")
        with TemporaryDirectory(dir=temp.parent, prefix="qrlog-compare-") as folder:
            fresh = Path(folder).resolve()
            stage(fresh, web)
            for path in fresh.rglob("*"):
                if path.is_file():
                    require(regular(temp / path.relative_to(fresh)) == regular(path), "Project changed")
            require(listing(temp / ci.TARGET) == listing(fresh / ci.TARGET), "Project changed")
    finally:
        os.chdir(temp)
    gate.verify_checkout(temp / "packages")
    return web


class Delivery(tf.Delivery):
    """The same keys, checks and answer as for QRLog Test. Only the app, and the export it accepts, are others."""

    def upload(self, ipa, sha, options):
        require(not self.used and options.get("method") == "app-store-connect"
                and options.get("destination") == "export" and options.get("testFlightInternalTestingOnly") is False
                and set(options["provisioningProfiles"]) == {BUNDLE}, "App Store export required")
        require(not any(os.environ.get(key) for key in tf.CREDENTIALS), "Leaked environment")
        platform, key_flag, issuer_flag = tf.capabilities()
        with TemporaryDirectory(dir=ipa.parent.parent, prefix="asc-") as directory:
            keydir = Path(directory) / "private_keys"
            keydir.mkdir(mode=0o700)
            private = keydir / ("AuthKey_" + self.key + ".p8")
            with os.fdopen(os.open(private, os.O_EXCL | os.O_CREAT | os.O_WRONLY, 0o600), "wb") as f:
                f.write(self.p8)
            env = {k: v for k, v in os.environ.items() if k in (
                "HOME", "TMPDIR", "DEVELOPER_DIR", "LANG", "LC_ALL", "USER", "LOGNAME", "CFFIXED_USER_HOME")}
            env.update(PATH="/usr/bin:/bin:/usr/sbin:/sbin", API_PRIVATE_KEYS_DIR=str(keydir))
            require(digest(regular(ipa)) == sha, "IPA changed after verification")
            self.used = True
            args = ["/usr/bin/xcrun", "altool", "--upload-package", str(ipa), platform, "ios",
                    "--apple-id", APP_ID, "--bundle-id", BUNDLE,
                    "--bundle-version", self.build, "--bundle-short-version-string", tf.VERSION,
                    key_flag, self.key, issuer_flag, self.issuer]
            print("This export is for the App Store, not limited to internal testing.\nSubmitting verified QRLog "
                  + tf.VERSION + " (" + self.build + ") once. Check App Store Connect before any retry.", flush=True)
            try:
                result = subprocess.run(args, env=env, cwd=directory, stdout=subprocess.PIPE,
                                        stderr=subprocess.STDOUT, timeout=900,
                                        stdin=subprocess.DEVNULL, start_new_session=True)
            except subprocess.TimeoutExpired:
                print("UPLOAD result: NOT_CONFIRMED\nUPLOAD reasons: BUILD_MAY_BE_DELIVERED TIMED_OUT", flush=True)
                raise
            codes = sorted(set(re.findall(rb"\bITMS-[0-9]{4,6}\b", result.stdout)))
            if codes:
                print("Apple codes " + ", ".join(x.decode("ascii") for x in codes[:10]))
            certain, report = tf.judge(result.returncode, result.stdout)
            print("\n".join(report), flush=True)
            require(certain, "Inspect App Store Connect before retry")
        print("altool confirmed the upload. Nothing is published: that is a separate step in App Store Connect.",
              flush=True)


# What the shared checks must expect for the App Store app, and what they expect otherwise.
STORE = {(ci, "APP_ID"): BUNDLE, (ci, "APP_NAME"): preview.NAME, (ci, "CAP_CONFIG"): preview.CAP,
         (ci, "web_hashes"): preview.web, (ci, "check_common_product"): check_common_product,
         (transfer, "resources"): resources, (policy, "resources"): resources,
         (policy, "export_options"): export_options,
         (macos, "prepare"): prepare, (macos, "verify_inputs"): verify_inputs,
         (tf, "FLOW"): FLOW, (tf, "APP_ID"): APP_ID, (tf, "Delivery"): Delivery}
TEST = {key: getattr(*key) for key in STORE}


@contextmanager
def names(table):
    """The shared scripts use these names for the time of the block. Afterwards they have the earlier ones again."""
    before = {key: getattr(*key) for key in table}
    try:
        for (module, name), value in table.items():
            setattr(module, name, value)
        yield
    finally:
        for (module, name), value in before.items():
            setattr(module, name, value)


def verify(temp):
    tf.secret_free_runner()
    with names({(preview, "validate_job"): check_request, (tf, "FLOW"): FLOW}):
        preview.main()
    with names(STORE):
        checksum = transfer.pack(ci.TARGET, Path("dist"), temp / "resources.zip", transfer.context(os.environ))
    with open(os.environ["GITHUB_OUTPUT"], "a") as stream:
        print("manifest=" + checksum, file=stream)


def rehearse(temp):
    """After ios_store_preview on a push: the pack, and the settings of the signing project with an invented team."""
    tf.secret_free_runner()
    scope = transfer.rehearsal_context(os.environ)
    team, uuid, build = "SYNTH12345", "11111111-2222-3333-4444-555555555555", "2"
    with names(STORE):
        transfer.rehearse(ci.TARGET, Path("dist"), temp, scope)
        with TemporaryDirectory(dir=temp, prefix="appstore-rehearsal-") as folder:
            root = Path(folder).resolve()
            stage(root, ci.web_hashes(ci.TARGET / "public"))
            project = root / ci.IOS / ci.PBX
            project.write_text(policy.release_project(project.read_text(), team, uuid, build))
            os.chdir(root)
            try:
                macos.quiet(*macos.xcode(root), "-resolvePackageDependencies")
                gate.verify_checkout(root / "packages")
                macos.verify_release(root, team, uuid, build)
            finally:
                os.chdir(SOURCE)
    print("App Store signing project rehearsed. Nothing was signed or sent.")


def main(arguments):
    require(sys.platform == "darwin" and os.environ.get("GITHUB_ACTIONS") == "true"
            and os.environ.get("RUNNER_ENVIRONMENT") == "github-hosted", "Hosted macOS runner only")
    require(arguments in (["probe"], ["verify"], ["prepare"], ["internal"], ["cleanup"], ["rehearse"]),
            "Expected probe, verify, prepare, internal, cleanup or rehearse")
    temp = Path(os.environ["RUNNER_TEMP"]).resolve()
    if arguments == ["verify"]:
        verify(temp)
    elif arguments == ["rehearse"]:
        rehearse(temp)
    else:
        os.umask(0o077)
        with names(STORE):
            if arguments == ["probe"]:
                check_request(os.environ)
                tf.probe()
            else:
                macos.run(arguments, temp / "qrlog-store")


if __name__ == "__main__":
    main(sys.argv[1:])
