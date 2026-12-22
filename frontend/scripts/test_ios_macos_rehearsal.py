"""Offline checks of the macOS rehearsal. From frontend: python -B scripts/test_ios_macos_rehearsal.py

OpenSSL is real here. security, codesign, altool and the compiler are fakes, so a pass is not a macOS result.
An OpenSSL without -macsaltlen, such as 1.1.1, gets it imitated by the fake, as FakeMac.pkcs12 describes.
"""
from contextlib import redirect_stdout
from functools import lru_cache
import hashlib
import io
import os
from pathlib import Path
import re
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

# "openssl pkcs12 -info -noout" as OpenSSL 1.1.1 writes it for the parameters of the real .p12 (M8).
AES = "PBES2, PBKDF2, AES-256-CBC, Iteration 2048, PRF hmacWithSHA256"
INFO_M8 = f"""MAC: sha256, Iteration 2048
MAC length: 32, salt length: 8
PKCS7 Encrypted data: {AES}
Certificate bag
PKCS7 Data
Shrouded Keybag: {AES}
"""
INFO_M16 = INFO_M8.replace("salt length: 8", "salt length: 16")
INFO_LEGACY = """MAC: sha1, Iteration 2048
MAC length: 20, salt length: 8
PKCS7 Encrypted data: pbeWithSHA1And3-KeyTripleDES-CBC, Iteration 2048
Certificate bag
PKCS7 Data
Shrouded Keybag: pbeWithSHA1And3-KeyTripleDES-CBC, Iteration 2048
"""
# The fake answers "pkcs12 -help" with these lines, so a test does not depend on the local OpenSSL.
PKCS12_HELP = b"""Usage: pkcs12 [options]
 -noiter             Don't use encryption iteration
 -iter +int          Specify the iteration count for encryption and MAC
 -maciter            Unused, kept for backwards compatibility
 -macalg val         Digest algorithm to use in MAC (default SHA256)
 -macsaltlen +int    Specify the salt len for MAC
"""
# Look-alike words are there on purpose: --api-key-subject is not --api-key.
ALTOOL_HELP = b"""Usage: altool [options]
  --upload-package <file> --type {macos | ios} --apple-id <id> --bundle-id <id> --bundle-version <version> \
--bundle-short-version-string <string> --apiKey <key> --apiIssuer <id>
  --upload-app -f <file> -t <type>   Deprecated.
  --api-key-subject <user>   Other words: --platforms --api-issuer-id
"""
REFUSED = b"security: SecKeychainItemImport: Unknown format in import.\n"
WRONG_PASSWORD = b"security: SecKeychainItemImport: MAC verification failed during PKCS12 import (wrong password?)\n"


def openssl(*args, data=None):
    return run_command(["openssl", *map(str, args)], input=data, capture_output=True)


@lru_cache(maxsize=None)
def local_options():
    """The options of interest that the local OpenSSL really has. OpenSSL 1.1.1 has neither."""
    result = openssl("pkcs12", "-help")
    text = (result.stdout + result.stderr).decode(errors="replace")
    return {option for option in ("-iter", "-macsaltlen") if re.search(rf"(?m)^[ \t]*{option}(?![\w-])", text)}


def digest(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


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
        self.commands = []
        self.failing = set()  # security commands that fail, such as "delete-keychain"
        self.refuses = lambda salt, legacy: False  # which .p12 files security import refuses
        self.accepts_anything = False  # security import succeeds even when it cannot read the file
        self.substitute = b""  # a certificate the keychain shows instead of the imported one
        self.hides_identity = False
        self.info_fails = False
        self.info_edit = lambda text: text
        self.pkcs12_help = PKCS12_HELP
        self.salts = {}  # imitated salt lengths, by the digest of the file
        self.altool = {"--version": (0, b"altool v26.10.1 (174001)\n", b""), "--help": (0, ALTOOL_HELP, b"")}

    def __call__(self, command, data=None):
        self.commands.append(command)
        name = Path(command[0]).name
        if name == "openssl" and command[0] == name:
            args = [self.reader if word == READER else word for word in command[1:]]
            if args[0] != "pkcs12":
                return openssl(*args, data=data)
            code, output, errors = self.pkcs12(args, data)
        else:
            code, output, errors = getattr(self, name)(command)
        return subprocess.CompletedProcess(command, code, output, errors + MARKER.encode() if code else errors)

    def pkcs12(self, args, data):
        """Real OpenSSL. An option that the local OpenSSL lacks is imitated: -iter only with its default 2048,
        and -macsaltlen by changing the salt length that -info shows. Such an OpenSSL always writes 8."""
        if args[1:] == ["-help"]:
            return 0, self.pkcs12_help, b""
        if "-info" in args and self.info_fails:
            return 1, b"", b"Mac verify error: invalid password?\n"
        salt = None
        for option in ("-iter", "-macsaltlen"):
            if option in args and option not in local_options():
                at = args.index(option)
                value = args.pop(at + 1)
                args.pop(at)
                if option == "-iter":
                    assert value == "2048", "only the default iteration count can be imitated"
                else:
                    salt = value
        result = openssl(*args, data=data)
        if result.returncode != 0 or "-info" not in args:
            if salt is not None and result.returncode == 0:
                self.salts[digest(args[args.index("-out") + 1])] = salt
            return result.returncode, result.stdout, result.stderr
        text = result.stdout + result.stderr
        imitated = self.salts.get(digest(args[args.index("-in") + 1]))
        if imitated:
            assert b"salt length: 8" in text
            text = text.replace(b"salt length: 8", b"salt length: " + imitated.encode())
        return 0, b"", self.info_edit(text)

    def openssl(self, command):
        return 0, b"LibreSSL 3.3.6\n", b""

    def sw_vers(self, command):
        return 0, b"26.2\n", b""

    def xcodebuild(self, command):
        return 0, b"Xcode 26.6\nBuild version 17X99\n", b""

    def xcrun(self, command):
        if command[1] == "altool":
            answer = self.altool[command[2]]
            if isinstance(answer, BaseException):
                raise answer
            return answer
        Path(command[-1]).write_bytes(b"synthetic program")
        self.code[command[-1]] = b""
        return 0, b"", b""

    def import_sample(self, path, password):
        """Like security import. Only refuses(), the password and the switches decide the answer."""
        secret = (password + "\n").encode()
        info = openssl("pkcs12", "-in", path, "-info", "-noout", "-passin", "stdin", data=secret)
        if info.returncode != 0 and not self.accepts_anything:
            return 1, b"", WRONG_PASSWORD
        if info.returncode == 0:
            text = info.stdout + info.stderr
            salt = int(self.salts.get(digest(path)) or re.search(rb"salt length: (\d+)", text)[1])
            if self.refuses(salt, b"MAC: sha1," in text):
                return 1, b"", REFUSED
        certificate = openssl("pkcs12", "-in", path, "-nokeys", "-passin", "stdin", data=secret).stdout
        self.imported = self.substitute or certificate
        return 0, b"", b""

    def security(self, command):
        name = command[1]
        if name in self.failing:
            return 1, b"", b"synthetic failure\n"
        if name == "list-keychains" and "-s" not in command:
            return 0, self.search_list.encode(), b""
        if name == "list-keychains" and not (self.keeps_search_list and "login" in command[-1]):
            self.search_list = "".join(f'    "{path}"\n' for path in command[command.index("-s") + 1:])
        elif name == "create-keychain":
            Path(command[-1]).write_bytes(b"synthetic keychain")
        elif name == "delete-keychain":
            Path(command[-1]).unlink()
        elif name == "import":
            return self.import_sample(command[2], command[command.index("-P") + 1])
        elif name == "find-identity" and self.hides_identity:
            return 0, b"     0 identities found\n", b""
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
        mark = {"passed": "", "warned": "::warning::", "unclear": "::warning::", "failed": "::error::"}[outcome]
        lines = []
        for probe in probes:
            with self.subTest(probe=probe.__name__):
                found, line = self.check(probe)
                self.assertEqual(found, mark + outcome, line)
                lines.append(line)
        return lines[-1] if lines else ""

    def assert_clean(self):
        self.assertEqual(self.mac.search_list, LOGIN)
        self.assertEqual(list(self.temp.rglob("*.keychain-db")), [])

    def imports(self):
        return sum(command[:2] == ["security", "import"] for command in self.mac.commands)

    def test_every_probe_passes_with_the_expected_tools(self):
        probes = [probe for _, probe in rehearsal.PROBES if probe is not rehearsal.stop_signal]
        self.expect("passed", *probes, rehearsal.search_list_unchanged)
        self.assert_clean()
        self.assertEqual(self.rehearsal.import_ready, "YES")

    # The .p12 samples. The real file has MAC salt 8 (M8). OpenSSL 3.6 and later write 16 (M16) by default.

    def test_salt_8_and_16_are_told_apart(self):
        # OpenSSL 4 also gives the SHA-1 control a 16-byte salt. Only reject the AES M16 sample.
        self.mac.refuses = lambda salt, legacy: not legacy and salt == 16
        self.assertFalse(self.mac.refuses(16, True))
        self.assertTrue(self.mac.refuses(16, False))
        self.expect("passed", rehearsal.p12_control)
        line = self.expect("passed", rehearsal.p12_salt_8)
        self.assertIn("IMPORT_READY=YES for security import only", line)
        self.assertIn("salt 8;", line)
        line = self.expect("passed", rehearsal.p12_salt_16)
        self.assertIn("salt 16;", line)
        self.assertIn("refused at security import, exit 1, unknown format", line)
        self.assertEqual(self.rehearsal.import_ready, "YES")  # Only the M8 sample decides it.
        self.assert_clean()

    def test_refused_format_is_a_warning_and_not_a_failure(self):
        self.mac.refuses = lambda salt, legacy: not legacy
        self.expect("passed", rehearsal.p12_control)
        line = self.expect("warned", rehearsal.p12_salt_8)
        self.assertIn("IMPORT_READY=NO, macOS refused it at security import, exit 1, unknown format", line)
        self.assertEqual(self.rehearsal.import_ready, "NO")
        self.assert_clean()

    def test_openssl_without_the_options_leaves_it_unknown(self):
        self.expect("passed", rehearsal.p12_control)
        for option in (b"-macsaltlen", b"-iter"):
            with self.subTest(option=option):
                self.mac.pkcs12_help = PKCS12_HELP.replace(b" " + option + b" ", b" -no" + option[1:] + b" ")
                self.assertIn("IMPORT_READY=UNKNOWN, this OpenSSL has no " + option.decode(),
                              self.expect("unclear", rehearsal.p12_salt_8))
        self.assertFalse(any("-macsaltlen" in command for command in self.mac.commands))
        self.assertEqual(self.rehearsal.import_ready, "UNKNOWN")

    def test_a_refusal_counts_only_after_the_control_sample(self):
        self.mac.refuses = lambda salt, legacy: True
        self.assertIn("the control sample was refused", self.expect("failed", rehearsal.p12_control))
        self.assertIn("IMPORT_READY=UNKNOWN, the control sample was not imported",
                      self.expect("unclear", rehearsal.p12_salt_8))
        self.assertEqual(self.rehearsal.import_ready, "UNKNOWN")

    def test_wrong_sample_parameters_are_a_fault_of_the_test(self):
        self.expect("passed", rehearsal.p12_control)
        before = self.imports()
        edits = (lambda text: re.sub(rb"salt length: \d+", b"salt length: 9", text),
                 lambda text: text.replace(b"hmacWithSHA256", b"hmacWithSHA1", 1),
                 lambda text: text.replace(b"AES-256-CBC", b"AES-128-CBC"),
                 lambda text: text.replace(b"MAC: sha256", b"MAC: sha1"),
                 lambda text: re.sub(rb"PKCS7 Data\r?\n", b"", text),
                 lambda text: text + b"Certificate bag\n",
                 lambda text: text + MARKER.encode() + b"\n",
                 lambda text: re.sub(rb"(Certificate bag\r?\n)(PKCS7 Data\r?\n)", rb"\2\1", text))
        for number, edit in enumerate(edits):
            with self.subTest(number=number), patch.object(self.mac, "info_edit", edit):
                line = self.expect("failed", rehearsal.p12_salt_8, rehearsal.p12_salt_16)
                self.assertIn("the synthetic sample", line)
        self.mac.info_fails = True
        self.assertIn("could not read the synthetic sample with its own password",
                      self.expect("failed", rehearsal.p12_salt_8))
        # A fault of the test never reaches macOS, so it can never look like a refusal.
        self.assertEqual((self.imports(), self.rehearsal.import_ready), (before, "UNKNOWN"))
        self.assert_clean()

    def test_false_success_is_never_a_pass(self):
        self.expect("passed", rehearsal.p12_control)
        team = rehearsal.TEAM
        other, _ = self.rehearsal.certificate("other", f"CN = Apple Distribution: Other ({team})\nOU = {team}")
        for switch, value in (("substitute", other), ("trusts_everyone", True), ("hides_identity", True)):
            with self.subTest(switch=switch), patch.object(self.mac, switch, value):
                self.expect("failed", rehearsal.p12_salt_8, rehearsal.p12_salt_16, rehearsal.default_p12_encryption)
                self.assertEqual(self.rehearsal.import_ready, "UNKNOWN")
                self.assert_clean()
        self.mac.accepts_anything = True
        self.expect("failed", rehearsal.p12_truncated_input)
        self.assert_clean()

    def test_an_error_at_another_step_is_not_a_refusal(self):
        self.expect("passed", rehearsal.p12_control)
        for step in ("create-keychain", "set-key-partition-list", "find-certificate"):
            with self.subTest(step=step), patch.object(self.mac, "failing", {step}):
                self.assertIn(f"ToolError after security {step}, exit 1", self.expect("failed", rehearsal.p12_salt_8))
                self.assert_clean()
        self.assertEqual(self.rehearsal.import_ready, "UNKNOWN")

    def test_cleanup_runs_on_every_way_out(self):
        self.mac.refuses = lambda salt, legacy: not legacy
        self.expect("passed", rehearsal.p12_control)
        with patch.object(self.mac, "failing", {"delete-keychain"}):
            self.assertIn("the cleanup failed", self.expect("failed", rehearsal.p12_salt_8))
        self.mac.keeps_search_list = True
        self.assertIn("left behind", self.expect("failed", rehearsal.p12_salt_8))
        self.mac.keeps_search_list = False
        self.expect("failed", rehearsal.search_list_unchanged)  # It restores the list late.
        self.expect("warned", rehearsal.p12_salt_8)
        self.assert_clean()

    def test_export_folder_cleans_up_after_any_error(self):
        def leave(error):
            with self.rehearsal.export_folder(b"synthetic") as root, self.rehearsal.real_tools():
                chain = root / "ios.keychain-db"
                (root / "search-list").write_bytes(mac.quiet("security", "list-keychains", "-d", "user"))
                mac.quiet("security", "create-keychain", "-p", "synthetic", chain)
                mac.quiet("security", "list-keychains", "-d", "user", "-s", chain)
                raise error

        for error in (rehearsal.Warned("synthetic"), ValueError("synthetic"), mac.Interrupted(1)):
            with self.subTest(error=type(error).__name__), self.assertRaises(type(error)):
                leave(error)
            self.assert_clean()
        with patch.object(self.mac, "failing", {"delete-keychain"}):
            with self.assertRaises(rehearsal.Failed):
                leave(rehearsal.Warned("synthetic"))
            with self.assertRaises(mac.Interrupted):  # A stop is still reported as a stop.
                leave(mac.Interrupted(1))
        self.assert_clean()

    def test_truncated_input_is_refused_by_security_import(self):
        line = self.expect("passed", rehearsal.p12_truncated_input)
        self.assertIn("half of the control sample was refused at security import, exit 1, "
                      "MAC verification failed", line)

    def test_the_password_never_reaches_an_openssl_command_line(self):
        self.expect("passed", rehearsal.identity_from_keychain, rehearsal.p12_control, rehearsal.p12_salt_8,
                    rehearsal.p12_salt_16, rehearsal.default_p12_encryption)
        password = self.rehearsal.password
        shown = [command[:2] for command in self.mac.commands if any(password in word for word in command)]
        # The real install_identity still passes it to security import as an argument. That risk is reported.
        self.assertEqual(shown, [["security", "import"]] * self.imports())
        self.assertTrue(all("stdin" in command for command in self.mac.commands
                            if command[:2] == ["openssl", "pkcs12"] and "-help" not in command))

    def test_default_encryption_is_measured_and_not_assumed(self):
        line = self.expect("passed", rehearsal.default_p12_encryption)
        self.assertRegex(line, r"this OpenSSL writes (the M8 parameters|the M16 parameters|other parameters) "
                               r"\(MAC .+\), imported, the trust filter refused it as expected")
        self.mac.refuses = lambda salt, legacy: True
        self.assertIn("), refused at security import, exit 1, unknown format",
                      self.expect("passed", rehearsal.default_p12_encryption))
        # The old probe counted a ValueError as an import. A missing identity must fail instead.
        self.mac.refuses = lambda salt, legacy: False
        self.mac.hides_identity = True
        line = self.expect("failed", rehearsal.default_p12_encryption)
        self.assertIn("ValueError after security find-identity", line)

    # altool. Only --version and --help may run.

    def test_altool_options_are_read_as_whole_words(self):
        line = self.expect("passed", rehearsal.altool_options)
        self.assertIn("| altool 26.10.1; with --upload-package: --type, --apple-id, --bundle-id, --bundle-version, "
                      "--bundle-short-version-string, --apiKey, --apiIssuer; elsewhere: --upload-app, -t; "
                      "not in the help: --platform, --api-key, --api-issuer", line)
        self.assertEqual([command[2:] for command in self.mac.commands if command[:2] == ["xcrun", "altool"]],
                         [["--version"], ["--help"]])

    def test_altool_answers_that_prove_nothing_are_unclear(self):
        self.mac.altool["--version"] = (1, b"", b"")
        self.assertIn("| altool version unknown;", self.expect("passed", rehearsal.altool_options))
        for answer in ((1, b"", b""), (0, b"Usage: altool --upload-app -f <file>\n", b""),
                       subprocess.TimeoutExpired([MARKER], 60), FileNotFoundError(MARKER)):
            with self.subTest(answer=answer):
                self.mac.altool["--help"] = answer
                self.expect("unclear", rehearsal.altool_options)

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

        def warned(_):
            raise rehearsal.Warned("look")

        start = Path.cwd()
        cases = (((("scope", good),), None, "2 passed, 0 warned, 0 unclear, 0 failed"),
                 ((("scope", warned),), None, "1 passed, 1 warned, 0 unclear, 0 failed"),
                 ((("scope", bad), ("scope", good)), 1, "2 passed, 0 warned, 0 unclear, 1 failed"))
        for probes, code, summary in cases:
            log = io.StringIO()
            with self.subTest(summary=summary), patch.object(rehearsal, "PROBES", probes), redirect_stdout(log):
                if code:
                    with self.assertRaises(SystemExit) as stopped:
                        rehearsal.main(self.temp)
                    self.assertEqual(stopped.exception.code, code)
                else:
                    rehearsal.main(self.temp)
                self.assertIn("Rehearsal: " + summary + ".", log.getvalue())
                # Only the M8 probe can set it, and it did not run here.
                self.assertTrue(log.getvalue().endswith("\nIMPORT_READY=UNKNOWN for the synthetic sample with the "
                                                        "parameters of the real .p12, security import only\n"))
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


class Parameters(unittest.TestCase):
    """The reader of "openssl pkcs12 -info" and of the answers of security import. No tool runs here."""

    def test_salt_8_and_16(self):
        m8, m16 = rehearsal.p12_parameters(INFO_M8), rehearsal.p12_parameters(INFO_M16)
        self.assertEqual(rehearsal.differences(m8, rehearsal.measured_parameters(8)), [])
        self.assertEqual(rehearsal.differences(m8, rehearsal.measured_parameters(16)), ["MAC salt"])
        self.assertEqual(rehearsal.differences(m16, rehearsal.measured_parameters(16)), [])
        self.assertEqual(rehearsal.differences(rehearsal.p12_parameters(INFO_LEGACY), rehearsal.CONTROL), [])
        self.assertEqual(rehearsal.describe(m8), "MAC sha256, 2048 iterations, 32 bytes, salt 8; "
                         "certificates PBES2 PBKDF2 AES-256-CBC 2048 hmacWithSHA256; "
                         "key PBES2 PBKDF2 AES-256-CBC 2048 hmacWithSHA256")

    def test_windows_line_ends_and_letter_case(self):
        text = INFO_M8.replace("\n", "\r\n").replace("AES-256-CBC", "aes-256-cbc").replace("sha256", "SHA256")
        self.assertEqual(rehearsal.differences(rehearsal.p12_parameters(text), rehearsal.measured_parameters(8)), [])

    def test_unexpected_descriptions_are_refused_by_counts_only(self):
        lines = INFO_M8.splitlines()
        cases = {"missing": lines[:-1], "repeated": lines + lines[3:4], "unknown": lines + [MARKER],
                 "order": [lines[1], lines[0], *lines[2:]], "mixed": lines + INFO_LEGACY.splitlines(),
                 "cipher": [*lines[:5], f"Shrouded Keybag: PBES2, scrypt, AES-256-CBC, {MARKER}"], "empty": []}
        for name, case in cases.items():
            with self.subTest(name), self.assertRaises(rehearsal.Failed) as refused:
                rehearsal.p12_parameters("\n".join(case))
            for private in (MARKER, "AES", "scrypt", "sha"):
                self.assertNotIn(private, str(refused.exception))

    def test_only_known_import_messages_are_shown(self):
        def message(code, errors):
            return rehearsal.import_message(subprocess.CompletedProcess([], code, b"", errors))

        self.assertEqual(message(1, WRONG_PASSWORD + MARKER.encode()), "exit 1, MAC verification failed")
        self.assertEqual(message(1, REFUSED), "exit 1, unknown format")
        self.assertEqual(message(1, f"{MARKER} (-25257) error -26275".encode()), "exit 1, -25257, -26275")
        for unknown in (MARKER.encode(), b"-252570", b"x-25257", b"\xff"):
            self.assertEqual(message(2, unknown), f"exit 2, unknown message of {len(unknown)} bytes")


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
