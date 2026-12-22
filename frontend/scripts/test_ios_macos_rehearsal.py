"""Offline checks of the macOS rehearsal. From frontend: python -B scripts/test_ios_macos_rehearsal.py

OpenSSL is real here. security, codesign and the compiler are fakes, so a pass is not a macOS result.
"""
from contextlib import redirect_stdout
import hashlib
import io
import os
from pathlib import Path
import shutil
import subprocess
import sys
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest
from unittest.mock import patch

import ios_macos as mac
import ios_macos_rehearsal as rehearsal

MARKER = "PRIVATE-MARKER"
LOGIN = '    "/Users/synthetic/login.keychain-db"\n'
READER = "sep_multiline,utf8,esc_ctrl"
run_command = subprocess.run


def openssl(*args, data=None):
    return run_command(["openssl", *map(str, args)], input=data, capture_output=True)


class FakeChild:
    """The process that stop_signal starts. By default it stops cleanly after two signals."""

    def __init__(self, cleanup, code=1, errors=b"Internal export stopped: ARCHIVE (Interrupted)\n", early=False):
        self.cleanup, self.returncode, self.errors, self.early = cleanup, code, errors, early
        self.signals = 0

    def __call__(self, command, **_):
        self.folder, self.root = command[-2:]
        if not self.early:
            (self.folder / "ready").touch()
        return self

    def poll(self):
        # Still running until the second signal, unless it ended early by itself.
        return self.returncode if self.early or self.signals == 2 else None

    def terminate(self):
        self.signals += 1
        (self.folder / "cleaning").touch()

    def communicate(self, timeout=None):
        self.cleanup(self.root)
        (self.folder / "lock").touch()
        return b"", self.errors


class FakeMac:
    """Answers like the macOS tools. The switches below make one tool behave differently."""

    def __init__(self, roots):
        self.roots = roots
        self.search_list = LOGIN
        self.imported = b""
        self.code = {}
        self.trusts_everyone = False
        self.cms_refuses = False
        self.keeps_search_list = False
        self.loses_entitlements = False
        self.message = ""
        self.reader = READER
        self.entitlement_commands = set()

    def __call__(self, command, data=None):
        name = Path(command[0]).name
        if name == "openssl" and command[0] == name:
            return openssl(*(self.reader if word == READER else word for word in command[1:]), data=data)
        code, output, errors = getattr(self, name)(command)
        return subprocess.CompletedProcess(command, code, output, errors + MARKER.encode() if code else errors)

    def openssl(self, command):
        return 0, b"LibreSSL 3.3.6\n", b""

    def sw_vers(self, command):
        return 0, b"26.2\n", b""

    def xcodebuild(self, command):
        return 0, b"Xcode 26.6\nBuild version 17X99\n", b""

    def xcrun(self, command):
        Path(command[-1]).write_bytes(b"synthetic program")
        self.code[command[-1]] = b""
        return 0, b"", b""

    def security(self, command):
        name = command[1]
        if name == "list-keychains" and "-s" not in command:
            return 0, self.search_list.encode(), b""
        if name == "list-keychains" and not (self.keeps_search_list and "login" in command[-1]):
            self.search_list = "".join(f'    "{path}"\n' for path in command[command.index("-s") + 1:])
        elif name == "create-keychain":
            Path(command[-1]).write_bytes(b"synthetic keychain")
        elif name == "delete-keychain":
            Path(command[-1]).unlink()
        elif name == "import":
            result = openssl("pkcs12", "-in", command[2], "-nokeys", "-passin", "pass:" + command[command.index("-P") + 1])
            self.imported = result.stdout
            return result.returncode, b"", b""
        elif name == "find-identity":
            der = openssl("x509", "-outform", "DER", data=self.imported).stdout
            row = f'  1) {hashlib.sha1(der).hexdigest().upper()} "Apple Distribution: {MARKER}"\n'
            shown = "-v" not in command or self.trusts_everyone
            return 0, row.encode() if shown else b"     0 valid identities found\n", b""
        elif name == "find-certificate":
            return 0, self.roots * 12 if "-a" in command else self.imported, b""
        elif name == "cms":
            if self.cms_refuses:
                return 1, b"", b""
            result = openssl("smime", "-verify", "-noverify", "-binary", "-inform", "DER", "-in", command[-1])
            return result.returncode, result.stdout.replace(b"\r\n", b"\n"), b""
        return 0, b"", b""

    def codesign(self, command):
        path, about = command[-1], f"Executable={command[-1]}\n{self.message}".encode()
        if "--xml" in command:
            self.entitlement_commands.add(tuple(command[:-1]))
        if "--sign" in command:
            claims = b""
            if "--entitlements" in command and not self.loses_entitlements:
                claims = Path(command[command.index("--entitlements") + 1]).read_bytes()
            self.code[path] = claims
        elif "--remove-signature" in command:
            del self.code[path]
        elif path not in self.code:
            return 1, b"", b"code object is not signed at all\n"
        elif "--entitlements" in command:
            return 0, self.code[path], about
        elif "--verbose=2" in command:
            return 0, b"", about + b"CodeDirectory v=20400 size=1 flags=0x20002(adhoc,linker-signed) hashes=1\n"
        return 0, b"", about


@unittest.skipUnless(shutil.which("openssl"), "OpenSSL is not installed")
class Probes(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        with TemporaryDirectory() as folder:
            config = Path(folder) / "root.cnf"
            config.write_text(rehearsal.OPENSSL_CONFIG.format(subject="CN = Unrelated root"))
            cls.roots = openssl("req", "-x509", "-newkey", "rsa:2048", "-config", config, "-extensions", "authority",
                                "-keyout", Path(folder) / "root.key").stdout

    def setUp(self):
        folder = TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.addCleanup(os.chdir, Path.cwd())
        self.temp = Path(folder.name).resolve()
        self.mac = FakeMac(self.roots)
        self.use(patch.object(rehearsal, "execute", self.mac))
        self.rehearsal = rehearsal.Rehearsal(self.temp)

    def use(self, change):
        change.start()
        self.addCleanup(change.stop)

    def check(self, probe):
        """Returns the outcome and the printed line. No line may show private text."""
        log = io.StringIO()
        with redirect_stdout(log):
            self.rehearsal.check("scope", probe)
        line = log.getvalue()
        for private in (MARKER, self.rehearsal.password, str(self.temp), rehearsal.TEAM, "ÇÖÜ"):
            self.assertNotIn(private, line)
        self.assertEqual(line.count("\n"), 1)
        return line.split(" | ")[0], line

    def expect(self, outcome, *probes):
        mark = {"passed": "", "unclear": "::warning::", "failed": "::error::"}[outcome]
        for probe in probes:
            with self.subTest(probe=probe.__name__):
                found, line = self.check(probe)
                self.assertEqual(found, mark + outcome, line)

    def test_every_probe_passes_with_the_expected_tools(self):
        probes = [probe for _, probe in rehearsal.PROBES if probe is not rehearsal.stop_signal]
        self.expect("passed", *probes, rehearsal.search_list_unchanged)
        self.assertEqual(self.mac.search_list, LOGIN)
        self.assertEqual(list(self.temp.rglob("*.keychain-db")), [])

    def test_unsafe_profile_reader_is_found(self):
        self.use(patch.object(mac, "decode_profile", lambda temp: rehearsal.CONTENT))
        self.expect("failed", rehearsal.cms_changed_content, rehearsal.cms_other_signer,
                    rehearsal.cms_untrusted_signer, rehearsal.cms_with_system_roots, rehearsal.cms_without_pin)

    def test_reader_that_refuses_everything_is_found(self):
        def refuse(temp):
            raise SystemExit("synthetic")
        self.use(patch.object(mac, "decode_profile", refuse))
        self.expect("failed", rehearsal.cms_accepted, rehearsal.cms_changed_content, rehearsal.cms_untrusted_signer)

    def test_production_pin_must_stay_empty(self):
        self.use(patch.object(mac, "APPLE_PROFILE_SIGNER_SHA256", "a" * 64))
        self.expect("failed", rehearsal.cms_without_pin)

    def test_decoder_that_refuses_synthetic_signers_is_unclear(self):
        self.mac.cms_refuses = True
        self.expect("unclear", rehearsal.apple_cms_decoder, rehearsal.cms_accepted)

    def test_missing_system_roots_are_unclear(self):
        self.mac.roots = b""
        self.expect("unclear", rehearsal.cms_with_system_roots)

    def test_older_name_options_are_found(self):
        self.mac.reader = "sep_multiline,esc_ctrl"
        self.expect("failed", rehearsal.azerbaijani_name)
        self.mac.reader = "sep_multiline,utf8"
        self.expect("failed", rehearsal.line_break_in_name)

    def test_name_without_a_line_break_proves_nothing(self):
        certificate = self.rehearsal.certificate

        def plain(name, subject, *args, **options):
            return certificate(name, subject.replace("\\n", " "), *args, **options)

        self.use(patch.object(self.rehearsal, "certificate", plain))
        self.expect("unclear", rehearsal.line_break_in_name)

    def test_accepted_untrusted_identity_is_found(self):
        self.mac.trusts_everyone = True
        self.expect("failed", rehearsal.untrusted_identity)

    def test_leftovers_are_found_and_the_search_list_is_restored(self):
        self.mac.keeps_search_list = True
        self.expect("failed", rehearsal.wrong_p12_password)
        self.mac.keeps_search_list = False
        self.expect("failed", rehearsal.search_list_unchanged)
        self.expect("passed", rehearsal.search_list_unchanged)

    def test_codesign_answers(self):
        self.mac.message = "warning: " + MARKER + "\n"
        self.expect("unclear", rehearsal.code_without_entitlements, rehearsal.code_with_entitlements)
        self.mac.message = ""
        self.mac.loses_entitlements = True
        self.expect("failed", rehearsal.code_with_entitlements)

    def test_slow_command_is_reported_without_its_text(self):
        def slow(command, data=None):
            raise subprocess.TimeoutExpired([MARKER], 60, output=MARKER)
        self.use(patch.object(rehearsal, "execute", slow))
        self.assertIn("OtherError after openssl req, not finished", self.check(rehearsal.ascii_name)[1])

    def test_interrupt_is_not_a_result(self):
        def stopped(_):
            raise mac.Interrupted(1)
        with self.assertRaises(mac.Interrupted):
            self.rehearsal.check("scope", stopped)
        self.assertFalse(self.rehearsal.counts)

    def test_main_reports_and_cleans_up(self):
        def good(_):
            return "fine"

        def bad(_):
            raise rehearsal.Failed("wrong")

        start = Path.cwd()
        for probes, code in (((("scope", good),), None), ((("scope", bad), ("scope", good)), 1)):
            log = io.StringIO()
            with self.subTest(code=code), patch.object(rehearsal, "PROBES", probes), redirect_stdout(log):
                if code:
                    with self.assertRaises(SystemExit) as stopped:
                        rehearsal.main(self.temp)
                    self.assertEqual(stopped.exception.code, code)
                else:
                    rehearsal.main(self.temp)
                self.assertIn("2 passed, 0 unclear, " + ("1 failed" if code else "0 failed"), log.getvalue())
                self.assertEqual((list(self.temp.iterdir()), Path.cwd()), ([], start))

    def test_stop_probe_judges_the_outcome(self):
        # A fake process and a fake file lock. Only macOS can show how a real process behaves.
        def cleanup(root):
            with self.rehearsal.real_tools():
                mac.cleanup(root)

        def busy(*_):
            raise BlockingIOError

        early = b"Internal export stopped: IDENTITY (ToolError)\n"
        cases = (("passed", FakeChild(cleanup), None), ("failed", FakeChild(lambda root: None), None),
                 ("failed", FakeChild(cleanup, errors=early, early=True), None),
                 ("failed", FakeChild(cleanup, code=0), None),
                 ("failed", FakeChild(cleanup, errors=MARKER.encode()), None),
                 ("failed", FakeChild(cleanup), busy))
        for number, (outcome, child, lock) in enumerate(cases):
            fcntl = SimpleNamespace(flock=lock or (lambda *_: None), LOCK_EX=2, LOCK_NB=4)
            # Replace the name only inside the rehearsal. The samples still need the real subprocess.
            processes = SimpleNamespace(Popen=child, PIPE=None, CompletedProcess=subprocess.CompletedProcess)
            with self.subTest(number=number), patch.dict(sys.modules, fcntl=fcntl), \
                    patch.object(rehearsal, "subprocess", processes):
                self.expect(outcome, rehearsal.stop_signal)
                self.assertEqual((child.signals, self.mac.search_list), (0 if child.early else 2, LOGIN))
                self.assertFalse(child.root.exists())
            shutil.rmtree(self.temp / "stop")

    def test_only_a_fixed_stage_message_is_shown(self):
        message = b"Internal export stopped: ARCHIVE (ToolError), CLEANUP (OSError)\n"
        self.assertEqual(rehearsal.stage_report(message), message.decode().strip())
        for other in (MARKER.encode(), message + MARKER.encode(), b"\xff", message * 2):
            self.assertEqual(rehearsal.stage_report(other), f"message of {len(other)} bytes")

    def test_unsigned_code_is_measured_with_the_command_of_the_inspector(self):
        self.expect("passed", rehearsal.unsigned_entitlements, rehearsal.code_with_entitlements)
        self.assertEqual(len(self.mac.entitlement_commands), 1)

    def test_lock_holder_is_valid_python(self):
        compile(rehearsal.HOLD_LOCK, "lock", "exec")

    def test_stopped_sample_cleans_up(self):
        # The signal itself is simulated. Only macOS can prove the real one.
        folder, root = self.temp / "stop", self.temp / "root"
        folder.mkdir()
        root.mkdir()
        (folder / "password").write_text(self.rehearsal.password)
        (folder / "continue").touch()
        (root / "identity.p12").write_bytes(self.rehearsal.p12()[0])

        def answer(args, input=None, capture_output=False):
            if args[0] == sys.executable:
                self.assertNotEqual(self.mac.search_list, LOGIN)
                mac.interrupt()
            return self.mac([str(arg) for arg in args], input)

        with patch.object(mac, "subprocess", SimpleNamespace(run=answer)), patch.object(mac.signal, "signal"), \
                self.assertRaises(SystemExit) as stopped:
            rehearsal.stop_sample(folder, root)
        self.assertEqual(str(stopped.exception), "Internal export stopped: ARCHIVE (Interrupted)")
        self.assertTrue(self.rehearsal.is_clean(root))
        self.assertTrue((folder / "cleaning").exists())


class Runner(unittest.TestCase):
    HOSTED = {"GITHUB_ACTIONS": "true", "RUNNER_ENVIRONMENT": "github-hosted"}

    def test_only_a_hosted_runner_without_signing_inputs(self):
        with patch.object(sys, "platform", "darwin"):
            with patch.dict(os.environ, self.HOSTED):
                rehearsal.check_runner()
            for change in ({"GITHUB_ACTIONS": ""}, {"RUNNER_ENVIRONMENT": "self-hosted"},
                           *({name: MARKER} for name in rehearsal.SIGNING_INPUTS)):
                with self.subTest(change=list(change)), patch.dict(os.environ, {**self.HOSTED, **change}), \
                        self.assertRaises(SystemExit):
                    rehearsal.check_runner()
        with patch.object(sys, "platform", "win32"), patch.dict(os.environ, self.HOSTED), self.assertRaises(SystemExit):
            rehearsal.check_runner()


if __name__ == "__main__":
    unittest.main()
