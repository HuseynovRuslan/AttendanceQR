"""Run from frontend with python3 -B scripts/test_ios_testflight.py. No Apple/network access."""
import base64
import contextlib
import io
import os
from pathlib import Path
import re
import stat
import subprocess
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

import ios_testflight as tf
import ios_macos as mac
import ios_signing as policy
import test_ios_signing as fx

HELP = "--upload-package -t --apple-id --bundle-id --bundle-version --bundle-short-version-string --apiKey --apiIssuer"
MOCK_PRIVATE = b"-----BEGIN PRIVATE KEY-----\nQUJD\n-----END PRIVATE KEY-----\n"
SYNTH = {**fx.ENV, "TF_MODE": "internal", "GITHUB_WORKFLOW_REF": tf.FLOW, "GITHUB_WORKFLOW_SHA": fx.ENV["GITHUB_SHA"],
         "IOS_ASC_APP_ID": tf.APP_ID, "IOS_CMS_SIGNER_SHA256": tf.digest(fx.FakeTools.SIGNER),
         "ASC_KEY_ID": "ABCD123456", "ASC_ISSUER_ID": fx.LOWER_UUID,
         "ASC_KEY_P8_BASE64": base64.b64encode(MOCK_PRIVATE).decode()}


class GateTests(unittest.TestCase):
    def test_context(self):
        self.assertEqual(tf.dispatch(SYNTH), "2")
        self.assertEqual(tf.dispatch(dict(SYNTH, TF_MODE="verify")), "2")
        for field, wrong in (("GITHUB_WORKFLOW_SHA", "b"*40), ("GITHUB_WORKFLOW_REF", "main"),
                             ("GITHUB_RUN_ATTEMPT", "2"), ("GITHUB_REF", "refs/heads/main"),
                             ("TF_MODE", "public"), ("LATEST_BUILD", "2"), ("REQUESTED_SHA", "a"*8)):
            with self.subTest(field=field), self.assertRaises(SystemExit):
                tf.dispatch({**SYNTH, field: wrong})

    def test_inactive_untrusted_or_wrong_destination(self):
        for name, value in (("TF_MODE", "verify"), ("IOS_CMS_SIGNER_SHA256", "0"*64),
                            ("IOS_CMS_SIGNER_SHA256", tf.APPLE_ROOT), ("IOS_CMS_SIGNER_SHA256", ""),
                            ("ASC_KEY_ID", "../outside"), ("ASC_ISSUER_ID", "bad"),
                            ("ASC_KEY_P8_BASE64", "QUJD"), ("IOS_ASC_APP_ID", "999")):
            with self.subTest(name=name), self.assertRaises(SystemExit):
                tf.Delivery({**SYNTH, name: value})

    def test_roots(self):
        certificate = b"-----BEGIN CERTIFICATE-----\nQUJD\n-----END CERTIFICATE-----\n"
        with self.assertRaises(SystemExit):
            tf.apple_anchor(certificate)
        with patch.object(tf, "APPLE_ROOT", tf.digest(b"ABC")):
            self.assertEqual(tf.apple_anchor(certificate), certificate)
            with self.assertRaises(SystemExit):
                tf.apple_anchor(certificate*2)

    def test_help(self):
        self.assertEqual(tf.altool_flags(HELP), ("-t", "--apiKey", "--apiIssuer"))
        self.assertEqual(tf.altool_flags(HELP.replace("-t ", "--type ").replace("--apiKey", "--api-key")
                                        .replace("--apiIssuer", "--api-issuer")), ("--type", "--api-key", "--api-issuer"))
        for token in HELP.split():
            with self.subTest(token=token), self.assertRaises(SystemExit):
                tf.altool_flags(HELP.replace(token+" ", " ", 1) if token != "--apiIssuer" else HELP[:-2])

    def test_xcode_26_6_syntax(self):
        usage = "--upload-package example.ipa --api-key KEY --api-issuer ISSUER"
        self.assertEqual(tf.altool_flags(usage + "\n--platform -t --apple-id --apiKey --apiIssuer"),
                         (None, "--api-key", "--api-issuer"))
        with self.assertRaises(SystemExit):
            tf.altool_flags(usage.replace(" --api-key", "\n --api-key"))

    def test_import_password_only_stdin(self):
        with patch.object(tf, "checked", return_value=b"DER") as run:
            self.assertEqual(tf.import_identity("app", "p12", "kc", fx.MARKER), b"DER")
            run.assert_called_once_with("app", "p12", "kc", data=fx.MARKER.encode())
            with self.assertRaises(SystemExit):
                tf.import_identity("app", "p12", "kc", "\x00")


class Toolchain(unittest.TestCase):
    """The OpenSSL package on Intel and Apple silicon runners. No real OpenSSL is used."""

    def setUp(self):
        td = TemporaryDirectory()
        self.addCleanup(td.cleanup)
        self.brew = Path(td.name).resolve()
        self.keg = self.package(self.brew / "Cellar/openssl@4/4.0.2")
        self.answer = "OpenSSL 4.0.2 25 Aug 2026 (Library: OpenSSL 4.0.2 25 Aug 2026)\n"
        for name, value in (("BREW", self.brew), ("OPENSSL", self.keg / "bin/openssl"),
                            ("checked", lambda *command, **_: self.answer.encode())):
            cm = patch.object(tf, name, value)
            cm.start()
            self.addCleanup(cm.stop)

    def package(self, keg):
        for name, text in (("bin/openssl", ""), ("lib/libcrypto.dylib", ""), ("include/openssl/pkcs12.h", ""),
                           ("include/openssl/opensslv.h", '# define OPENSSL_VERSION_STR "4.0.2"\n')):
            (keg / name).parent.mkdir(parents=True, exist_ok=True)
            (keg / name).write_text(text)
        return keg

    def refused(self):
        with self.assertRaises(SystemExit):
            tf.openssl_prefix()

    def test_homebrew_location(self):
        self.assertEqual(tf.homebrew("x86_64"), Path("/usr/local"))
        self.assertEqual(tf.homebrew("arm64"), Path("/opt/homebrew"))

    def test_one_matching_package(self):
        self.assertEqual(tf.openssl_prefix(), self.keg)

    def test_outside_the_cellar(self):
        # /usr/local/ssl, for example, is inside the Intel prefix but is not a Homebrew package.
        with patch.object(tf, "OPENSSL", self.package(self.brew / "ssl") / "bin/openssl"):
            self.refused()

    def test_missing_development_files(self):
        for name in ("lib/libcrypto.dylib", "include/openssl/pkcs12.h"):
            with self.subTest(name=name):
                (self.keg / name).unlink()
                self.refused()
                self.package(self.keg)

    def test_mixed_versions(self):
        good = self.answer
        for answer in (good.replace("4.0.2", "4.1.1"), good.replace("Library: OpenSSL 4.0.2", "Library: OpenSSL 4.0.3"),
                       good.replace("OpenSSL 4.0.2", "OpenSSL 4.0.3", 1), "OpenSSL 4.0.2 25 Aug 2026\n",
                       "LibreSSL 3.3.6\n", ""):
            with self.subTest(answer=answer):
                self.answer = answer
                self.refused()


class Rehearsal(unittest.TestCase):
    """The unsigned push build may run the synthetic check. It must never pass for a TestFlight dispatch."""
    PUSH = {"RUNNER_ENVIRONMENT": "github-hosted", "GITHUB_EVENT_NAME": "push", "GITHUB_REPOSITORY": tf.gate.REPO,
            "GITHUB_REF": tf.gate.REF, "GITHUB_WORKFLOW_REF": tf.UNSIGNED_FLOW, "GITHUB_RUN_ATTEMPT": "1",
            "GITHUB_SHA": SYNTH["GITHUB_SHA"], "GITHUB_WORKFLOW_SHA": SYNTH["GITHUB_SHA"]}
    DISPATCH = {**{k: v for k, v in SYNTH.items() if k not in tf.CREDENTIALS}, "RUNNER_ENVIRONMENT": "github-hosted"}

    def run_check(self, command, env, system="darwin"):
        """Returns whether the synthetic check was reached."""
        with patch.dict(os.environ, env, clear=True), patch.object(tf.sys, "platform", system), \
                patch.object(tf, "synthetic_check") as check:
            try:
                command()
            except SystemExit:
                check.assert_not_called()
                return False
            check.assert_called_once_with()
            return True

    def test_each_command_has_its_own_event(self):
        self.assertTrue(self.run_check(tf.rehearse, self.PUSH))
        self.assertTrue(self.run_check(tf.probe, self.DISPATCH))
        self.assertFalse(self.run_check(tf.rehearse, self.DISPATCH))
        self.assertFalse(self.run_check(tf.probe, self.PUSH))

    def test_wrong_context(self):
        for name, value in (("GITHUB_EVENT_NAME", "pull_request"), ("GITHUB_EVENT_NAME", "workflow_dispatch"),
                            ("GITHUB_REPOSITORY", "someone/fork"), ("GITHUB_REF", "refs/heads/main"),
                            ("GITHUB_WORKFLOW_REF", tf.FLOW), ("RUNNER_ENVIRONMENT", "self-hosted"),
                            ("TF_MODE", "internal"), ("TF_MODE", "")):
            with self.subTest(name=name, value=value):
                self.assertFalse(self.run_check(tf.rehearse, {**self.PUSH, name: value}))
        self.assertFalse(self.run_check(tf.rehearse, self.PUSH, system="linux"))

    def test_any_credential_stops_both(self):
        for name in tf.CREDENTIALS:
            with self.subTest(name=name):
                self.assertFalse(self.run_check(tf.rehearse, {**self.PUSH, name: fx.MARKER}))
                self.assertFalse(self.run_check(tf.probe, {**self.DISPATCH, name: fx.MARKER}))

    def test_push_context_cannot_deliver(self):
        with self.assertRaises(SystemExit):
            tf.Delivery({**SYNTH, **self.PUSH})

    def test_unsigned_build_uses_the_testflight_runner(self):
        # Otherwise a green unsigned build says nothing about the machine that signs.
        flows = Path(__file__).resolve().parents[2] / ".github/workflows"
        labels = [label for name in ("ios-unsigned.yml", "ios-testflight.yml")
                  for label in re.findall(r"(?m)^\s+runs-on:\s*(\S+)", (flows / name).read_text(encoding="utf-8"))]
        self.assertEqual(labels, ["macos-26-intel"] * 3)


class Submission(unittest.TestCase):
    def setUp(self):
        td = TemporaryDirectory()
        self.addCleanup(td.cleanup)
        self.ipa = Path(td.name).resolve() / "export" / "App.ipa"
        self.ipa.parent.mkdir()
        self.ipa.write_bytes(b"synthetic IPA")
        self.sha = tf.digest(self.ipa.read_bytes())
        self.options = policy.export_options(fx.TEAM, fx.LOWER_UUID)
        self.log = io.StringIO()
        self.result = subprocess.CompletedProcess([], 0, b"synthetic upload", fx.MARKER.encode())
        for cm in (contextlib.redirect_stdout(self.log), patch.dict(os.environ, SYNTH, clear=True),
                   patch.object(tf, "capabilities", return_value=tf.altool_flags(HELP))):
            cm.__enter__()
            self.addCleanup(cm.__exit__, None, None, None)
        self.delivery = tf.Delivery(os.environ)
        self.assertFalse(any(k in os.environ for k in tf.CREDENTIALS))
        self.calls = []
        self.private = None

    def fake(self, args, *, env, **kwargs):
        self.calls.append(args)
        self.assertTrue(kwargs["capture_output"])
        self.assertEqual(args[:4], ["/usr/bin/xcrun", "altool", "--upload-package", str(self.ipa)])
        self.assertEqual(args[args.index("--bundle-version")+1], "2")
        self.assertEqual(args[args.index("--bundle-id")+1], "az.qrlog.app.dev")
        self.assertEqual(args[args.index("--apple-id")+1], "6848161381")
        self.assertFalse(set(env) & set(tf.CREDENTIALS))
        self.assertNotIn(SYNTH["ASC_KEY_P8_BASE64"], " ".join(args))
        self.private = Path(env["API_PRIVATE_KEYS_DIR"]) / "AuthKey_ABCD123456.p8"
        self.assertEqual(self.private.read_bytes(), MOCK_PRIVATE)
        if os.name != "nt":
            self.assertEqual(stat.S_IMODE(self.private.stat().st_mode), 0o600)
        if isinstance(self.result, Exception):
            raise self.result
        return self.result

    def submit(self):
        with patch.object(tf.subprocess, "run", self.fake):
            self.delivery.upload(self.ipa, self.sha, self.options)

    def check_once(self):
        with self.assertRaises(SystemExit):
            self.submit()
        self.assertEqual(len(self.calls), 1)
        self.assertFalse(self.private.parent.exists())
        self.assertNotIn(fx.MARKER, self.log.getvalue())
        self.assertNotIn(SYNTH["ASC_KEY_ID"], self.log.getvalue())

    def test_success(self):
        self.submit()
        self.check_once()

    def test_xcode_26_6_package_submission(self):
        def modern(args, **kw):
            self.assertEqual(args, ["/usr/bin/xcrun", "altool", "--upload-package", str(self.ipa),
                                    "--api-key", SYNTH["ASC_KEY_ID"], "--api-issuer", SYNTH["ASC_ISSUER_ID"]])
            self.private = Path(kw["cwd"]) / "private_keys" / "AuthKey_ABCD123456.p8"
            self.assertEqual(self.private.read_bytes(), MOCK_PRIVATE)
            self.assertEqual(Path(kw["env"]["API_PRIVATE_KEYS_DIR"]), self.private.parent)
            self.calls.append(args)
            return self.result
        self.fake = modern
        with patch.object(tf, "capabilities", return_value=(None, "--api-key", "--api-issuer")):
            self.submit()
        self.check_once()

    def test_ambiguous_timeout(self):
        self.result = subprocess.TimeoutExpired("fake", 1)
        with self.assertRaises(subprocess.TimeoutExpired):
            self.submit()
        self.check_once()

    def test_apple_failure(self):
        self.result = subprocess.CompletedProcess([], 1, b"ITMS-90161", fx.MARKER.encode())
        with self.assertRaises(SystemExit):
            self.submit()
        self.assertIn("ITMS-90161", self.log.getvalue())
        self.check_once()

    def test_ipa_tamper(self):
        self.ipa.write_bytes(b"unverified")
        with self.assertRaises(SystemExit):
            self.submit()
        self.assertEqual(self.calls, [])
        self.assertEqual(list(self.ipa.parent.parent.iterdir()), [self.ipa.parent])

    def test_forbid_production(self):
        self.options["testFlightInternalTestingOnly"] = False
        with self.assertRaises(SystemExit):
            self.submit()
        self.assertEqual(self.calls, [])

    def test_no_leaked_env(self):
        os.environ["IOS_DIST_P12_PASSWORD"] = fx.MARKER
        with self.assertRaises(SystemExit):
            self.submit()
        self.assertEqual(self.calls, [])


class ExportIntegration(unittest.TestCase):
    def setUp(self):
        self.fx = fx.MacExport()
        self.addCleanup(self.fx.doCleanups)
        self.fx.setUp()
        for cm in (patch.dict(os.environ, SYNTH), patch.object(tf, "apple_anchor", return_value=b"root"),
                   patch.object(tf, "OPENSSL", Path("openssl")), patch.object(mac, "APPLE_PROFILE_SIGNER_SHA256", None),
                   patch.object(tf, "import_identity", return_value=fx.CERT)):
            cm.start()
            self.addCleanup(cm.stop)

    def test_one_export(self):
        def upload(ipa, sha, options):
            self.assertEqual(tf.digest(ipa.read_bytes()), sha)
            self.assertTrue(options["testFlightInternalTestingOnly"])
            self.assertFalse(set(tf.CREDENTIALS) & set(os.environ))
        with patch.object(tf.Delivery, "upload", side_effect=upload) as send:
            self.assertEqual(self.fx.run_step("internal"), "")
            send.assert_called_once()
        self.fx.assert_clean()

    def test_bad_pin(self):
        os.environ["IOS_CMS_SIGNER_SHA256"] = "f"*64
        with patch.object(tf.Delivery, "upload") as send:
            self.assertIn("PROFILE_CMS", self.fx.run_step("internal"))
            send.assert_not_called()
        self.assertFalse(self.fx.root.exists())

    def test_unverified_ipa(self):
        with patch.object(policy, "check_ipa", side_effect=SystemExit(fx.MARKER)), patch.object(tf.Delivery, "upload") as send:
            self.assertIn("IPA_CHECK", self.fx.run_step("internal"))
            send.assert_not_called()
        self.fx.assert_clean()

    def test_uploader_crash_cleanup(self):
        with patch.object(tf.Delivery, "upload", side_effect=RuntimeError(fx.MARKER)) as send:
            self.assertIn("UPLOAD", self.fx.run_step("internal"))
            send.assert_called_once()
        self.fx.assert_clean()


if __name__ == "__main__":
    unittest.main()
