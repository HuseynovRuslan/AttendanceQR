"""Try the signing helpers of ios_macos.py with real macOS tools and synthetic samples. No secrets are used.

CI runs it after the unsigned build. From frontend: python3 -B scripts/ios_macos_rehearsal.py

It never signs QRLog, reads the login keychain, or changes trust settings. A pass is not evidence
that a real certificate, a real profile or a signed QRLog build works.

Each result line has a scope:
  QRLog code   a function of ios_macos.py ran with the real tool
  system tool  only the behaviour of a macOS or OpenSSL command was measured

and an outcome: passed, warned (a real answer that needs attention, such as a refusal by macOS),
unclear (the answer proves nothing) or failed (a wrong result, or a fault of the rehearsal itself).
Only a failure fails the job.

The last line, IMPORT_READY, says whether security import takes a synthetic .p12 with the parameters
of the real one (AES-256, MAC salt 8). YES says nothing about signing, export or upload.
"""
from collections import Counter
from contextlib import contextmanager, suppress
from datetime import datetime, timedelta, timezone
import hashlib
import os
from pathlib import Path
import platform
import plistlib
import re
import secrets
import shutil
import subprocess
import sys
from tempfile import TemporaryDirectory
import time
from types import SimpleNamespace
from unittest.mock import patch

import ios_macos as mac

LIMIT = 60  # seconds for one command
QRLOG = "QRLog code"
SYSTEM = "system tool"
SIGNING_INPUTS = ("IOS_DIST_P12_BASE64", "IOS_DIST_P12_PASSWORD", "IOS_TEST_PROFILE_BASE64")

TEAM = "SYNTH12345"
OTHER_TEAM = "OTHER12345"
CONTENT = {"Name": "synthetic-content"}
CLAIMS = {"az.qrlog.rehearsal.text": "sample", "az.qrlog.rehearsal.list": ["one", "two"],
          "az.qrlog.rehearsal.on": True, "az.qrlog.rehearsal.off": False}

# OpenSSL reads the names from this file, so letters such as "Ə" do not depend on the command line.
OPENSSL_CONFIG = """[req]
prompt = no
utf8 = yes
string_mask = utf8only
encrypt_key = no
default_md = sha256
distinguished_name = subject
[subject]
{subject}
[authority]
basicConstraints = critical, CA:TRUE
keyUsage = critical, keyCertSign
[signer]
basicConstraints = critical, CA:FALSE
keyUsage = critical, digitalSignature
extendedKeyUsage = critical, codeSigning
"""
# The older encryption that macOS is known to import. It is the control for every other .p12 sample.
P12_FOR_MACOS = ("-keypbe", "PBE-SHA1-3DES", "-certpbe", "PBE-SHA1-3DES", "-macalg", "sha1")
# The parameters measured in the real .p12. Each sample adds its own MAC salt length.
MEASURED = ("-keypbe", "AES-256-CBC", "-certpbe", "AES-256-CBC", "-macalg", "sha256", "-iter", "2048")
AES = ("PBES2", "PBKDF2", "AES-256-CBC", 2048, "hmacWithSHA256")
LEGACY = ("pbeWithSHA1And3-KeyTripleDES-CBC", 2048)
# What OpenSSL must read back from the control sample. Its salt length is not compared.
CONTROL = {"MAC digest": "sha1", "MAC iterations": 2048, "MAC length": 20, "certificates": LEGACY, "key": LEGACY}

# "openssl pkcs12 -info -noout" describes a file with one certificate and one key in these lines, in this order.
INFO_LINES = (
    ("MAC", r"MAC: ([\w-]+), Iteration (\d+)"),
    ("MAC size", r"MAC length: (\d+), salt length: (\d+)"),
    ("certificates", r"PKCS7 Encrypted data: (.+)"),
    ("certificate bag", r"Certificate bag"),
    ("key container", r"PKCS7 Data"),
    ("key", r"Shrouded Keybag: (.+)"),
)
PBES2 = r"(PBES2), (PBKDF2), ([\w-]+), Iteration (\d+), PRF ([\w-]+)"
OLDER_PBE = r"([\w-]+), Iteration (\d+)"

# Fixed phrases of security import that may be shown. Any other text is only counted.
IMPORT_PHRASES = (("MAC verification failed", "MAC verification failed"),
                  ("Unknown format in import", "unknown format"),
                  ("passphrase you entered is not correct", "passphrase not accepted"))

# What a TestFlight upload needs: upload, platform, Apple ID, bundle ID, version, short version,
# API key and issuer. Only these exact words are looked for in the help of altool.
ALTOOL_OPTIONS = ("--upload-package", "--upload-app", "--platform", "--type", "-t", "--apple-id", "--bundle-id",
                  "--bundle-version", "--bundle-short-version-string", "--api-key", "--apiKey",
                  "--api-issuer", "--apiIssuer")
# Stands in for xcodebuild. It holds a file lock, so the lock shows whether it is still running.
HOLD_LOCK = ("import fcntl, pathlib, sys, time; lock = open(sys.argv[1], 'w'); fcntl.flock(lock, fcntl.LOCK_EX); "
             "pathlib.Path(sys.argv[2]).touch(); time.sleep(60)")


class Failed(Exception):
    """A wrong result. The text is printed, so it may hold only fixed words and numbers."""


class Unclear(Exception):
    """The tool's answer proves nothing. It is reported as a warning and never as a pass."""


class Warned(Exception):
    """A real answer that needs attention, such as a refusal by macOS. Reported as a warning, never as a pass."""


def error_name(error):
    # An unlisted class is reported by its nearest listed parent, as in ios_macos.
    return next((kind.__name__ for kind in type(error).__mro__ if kind in mac.ERROR_KINDS), "OtherError")


def execute(command, data=None):
    return subprocess.run(command, input=data, capture_output=True, timeout=LIMIT)


def wait_for(path, child=None):
    """Waits for a marker file. Returns False when the process ended or the time ran out first."""
    deadline = time.monotonic() + LIMIT
    while not path.exists():
        if (child and child.poll() is not None) or time.monotonic() > deadline:
            return False
        time.sleep(0.05)
    return True


def stage_report(errors):
    """Shows a message of ios_macos only in its fixed form. Any other text is just counted."""
    form = rb"Internal export stopped: [A-Z_]+ \(\w+\)(?:, [A-Z_]+ \(\w+\))?\n"
    return errors.decode().strip() if re.fullmatch(form, errors) else f"message of {len(errors)} bytes"


def p12_parameters(text):
    """Reads the parameters from "openssl pkcs12 -info -noout". Any other description is refused,
    and the refusal gives only counts, because the text itself is never printed."""
    lines = [line.strip() for line in text.splitlines() if line.strip()]
    kinds = [next((name for name, form in INFO_LINES if re.fullmatch(form, line)), None) for line in lines]
    names = [name for name, _ in INFO_LINES]
    if kinds != names:
        unknown = kinds.count(None)
        missing = sum(name not in kinds for name in names)
        repeated = sum(kinds.count(name) > 1 for name in names)
        detail = f"{unknown} unknown, {missing} missing, {repeated} repeated"
        if not (unknown or missing or repeated):
            detail = "in another order"
        raise Failed(f"the OpenSSL description of the synthetic sample was not understood, "
                     f"{len(lines)} lines, {detail}")
    found = {name: re.fullmatch(form, line) for (name, form), line in zip(INFO_LINES, lines)}
    return {"MAC digest": found["MAC"][1], "MAC iterations": int(found["MAC"][2]),
            "MAC length": int(found["MAC size"][1]), "MAC salt": int(found["MAC size"][2]),
            "certificates": cipher(found["certificates"][1]), "key": cipher(found["key"][1])}


def cipher(text):
    """An encryption as OpenSSL names it: PBES2 with its parts, or one older scheme."""
    match = re.fullmatch(PBES2, text)
    if match:
        return match[1], match[2], match[3], int(match[4]), match[5]
    match = re.fullmatch(OLDER_PBE, text)
    if match:
        return match[1], int(match[2])
    raise Failed("the OpenSSL description of the synthetic sample names an unknown encryption")


def differences(found, expected):
    """The names of the expected parameters that differ. OpenSSL versions write names in other letter cases."""
    def normal(value):
        return tuple(map(normal, value)) if isinstance(value, tuple) else str(value).casefold()
    return [name for name, value in expected.items() if normal(found[name]) != normal(value)]


def measured_parameters(salt):
    """The parameters of the real .p12, with the given MAC salt length."""
    return {"MAC digest": "sha256", "MAC iterations": 2048, "MAC length": 32, "MAC salt": salt,
            "certificates": AES, "key": AES}


def describe(found):
    """The parameters in a fixed form. Every word was matched by a pattern of INFO_LINES."""
    def words(value):
        return " ".join(map(str, value))
    return (f"MAC {found['MAC digest']}, {found['MAC iterations']} iterations, {found['MAC length']} bytes, "
            f"salt {found['MAC salt']}; certificates {words(found['certificates'])}; key {words(found['key'])}")


def import_message(result):
    """A refusal of security import in fixed words: the known phrases and status codes, or only a count."""
    data = result.stdout + result.stderr
    text = data.decode(errors="replace")
    known = [label for phrase, label in IMPORT_PHRASES if phrase in text]
    codes = sorted(set(re.findall(r"(?<![\w-])-2[56]\d{3}(?!\d)", text)))
    if not (known or codes):
        return f"exit {result.returncode}, unknown message of {len(data)} bytes"
    return ", ".join([f"exit {result.returncode}", *known, *codes])


def trust_answer(answers):
    """With the trust filter the new keychain must show no valid identity: a synthetic one is never trusted."""
    if len(answers) != 1:
        raise Failed(f"the trust filter was asked {len(answers)} times")
    answer, = answers
    if re.search(rb"^\s*\d+\)", answer.stdout, re.M):
        raise Failed("the trust filter accepted a synthetic identity")
    if answer.returncode != 0 or b"0 valid identities found" not in answer.stdout:
        raise Unclear(f"imported and read back, but the trust filter answered exit {answer.returncode}, "
                      f"stdout {len(answer.stdout)} bytes")
    return "the trust filter refused it as expected"


def has_option(text, option):
    """A whole word only: "--api-key" is not found in "--api-key-subject"."""
    return re.search(rf"(?<![\w-]){re.escape(option)}(?![\w-])", text) is not None


class Rehearsal:
    """Runs the probes one by one. Everything they create stays below one temporary folder."""

    def __init__(self, folder):
        self.folder = folder
        self.password = secrets.token_urlsafe(24)
        self.answers = {}
        self.step = "no command"
        self.result = None
        self.counts = Counter()
        self.import_ready = "UNKNOWN"  # Only p12_salt_8 sets it.
        self.control_imported = False
        self.measured = None
        self.search_list_before = self.search_list()

    # Commands

    def run(self, args, input=None, capture_output=True):
        """Replaces subprocess.run inside ios_macos: real commands, a time limit and a few set answers."""
        command = [str(arg) for arg in args]
        # The first two words are always fixed text, for example "openssl smime".
        name = Path(command[0]).name + " " + command[1]
        if name in self.answers:
            return subprocess.CompletedProcess(command, 0, self.answers[name](command), b"")
        self.step, self.result = name, None
        self.result = execute(command, input)
        return self.result

    def attempt(self, *args, data=None):
        """Runs our own command and ignores the set answers. Returns the result, also of a failed command."""
        with patch.object(self, "answers", {}):
            return self.run(args, data)

    def tool(self, *args, data=None):
        """Runs our own command. A failed command is an error."""
        result = self.attempt(*args, data=data)
        if result.returncode != 0:
            raise mac.ToolError("Command failed")
        return result.stdout

    def secret(self):
        """The synthetic password as OpenSSL reads it from stdin. It is never put on a command line."""
        return (self.password + "\n").encode()

    @contextmanager
    def real_tools(self, answers=None):
        """Lets ios_macos use the real tools. The answers replace commands that refuse every synthetic sample."""
        with patch.object(self, "answers", answers or {}), \
                patch.object(mac, "subprocess", SimpleNamespace(run=self.run)), \
                patch.object(mac, "PROFILE_DIR", self.folder / "profiles"):
            yield

    def last_command(self):
        if self.result is None:
            return self.step + ", not finished"
        return (f"{self.step}, exit {self.result.returncode}, stdout {len(self.result.stdout)} bytes, "
                f"stderr {len(self.result.stderr)} bytes")

    def must_refuse(self, action, step, *errors, answers=None):
        """A refusal counts only when the expected command and error caused it."""
        try:
            with self.real_tools(answers):
                action()
        except mac.Interrupted:
            raise
        except (Exception, SystemExit) as error:
            name = error_name(error)
            if self.step != step or name not in errors:
                raise Failed(f"refused for another reason, {name} after {self.last_command()}") from None
            return f"refused at {step} ({name})"
        raise Failed("accepted")

    # Results

    def check(self, scope, probe):
        """Runs one probe. A failure is printed and the next probe still runs."""
        self.step, self.result = "no command", None
        try:
            outcome, facts = "passed", probe(self)
        except mac.Interrupted:
            raise
        except Unclear as error:
            outcome, facts = "unclear", str(error)
        except Warned as error:
            outcome, facts = "warned", str(error)
        except Failed as error:
            outcome, facts = "failed", str(error)
        except (Exception, SystemExit) as error:
            outcome, facts = "failed", f"{error_name(error)} after {self.last_command()}"
        self.counts[outcome] += 1
        mark = {"passed": "", "warned": "::warning::", "unclear": "::warning::", "failed": "::error::"}[outcome]
        print(f"{mark}{outcome} | {scope} | {probe.__name__} | {facts}", flush=True)

    # Samples

    def certificate(self, name, subject, section="signer", issuer=None):
        """Creates a throwaway key and certificate. Returns the certificate as PEM and DER."""
        config, key, pem = (self.folder / (name + suffix) for suffix in (".cnf", ".key", ".pem"))
        config.write_text(OPENSSL_CONFIG.format(subject=subject), encoding="utf-8")
        new = ("openssl", "req", "-new", "-newkey", "rsa:2048", "-config", config, "-keyout", key)
        if issuer is None:
            self.tool(*new, "-x509", "-extensions", section, "-days", "2", "-out", pem)
        else:
            request = self.tool(*new)
            ca = self.folder / issuer
            self.tool("openssl", "x509", "-req", "-CA", f"{ca}.pem", "-CAkey", f"{ca}.key",
                      "-set_serial", str(secrets.randbelow(10 ** 12) + 1), "-days", "2", "-sha256",
                      "-extfile", config, "-extensions", section, "-out", pem, data=request)
        data = pem.read_bytes()
        return data, self.tool("openssl", "x509", "-outform", "DER", data=data)

    def identity(self, name, subject):
        """Reads the certificate with selected_identity. Only the two keychain answers are set."""
        pem, der = self.certificate(name, subject)
        row = f'  1) {hashlib.sha1(der).hexdigest().upper()} "Apple Distribution: synthetic"\n'
        with self.real_tools({"security find-identity": lambda _: row.encode(),
                              "security find-certificate": lambda _: pem}):
            return mac.selected_identity("unused")

    def envelope(self, signer="pinned", issuer="root"):
        """Signs the sample content as CMS. Returns the envelope and the pin of the approved signer."""
        root, _ = self.certificate("root", "CN = Synthetic root", "authority")
        _, der = self.certificate("pinned", "CN = Synthetic signer", issuer="root")
        if signer != "pinned":
            self.certificate(signer, "CN = Synthetic signer", issuer=issuer)
        files = [self.folder / (signer + suffix) for suffix in (".pem", ".key")]
        data = self.tool("openssl", "smime", "-sign", "-binary", "-nodetach", "-outform", "DER", "-md", "sha256",
                         "-signer", files[0], "-inkey", files[1], data=plistlib.dumps(CONTENT))
        return data, hashlib.sha256(der).hexdigest(), {"security find-certificate": lambda _: root}

    def decode(self, data, pin):
        """Calls decode_profile. The synthetic pin exists only during this call."""
        root = self.decode_folder = self.folder / secrets.token_hex(8)
        root.mkdir()
        (root / "profile.mobileprovision").write_bytes(data)
        with patch.object(mac, "APPLE_PROFILE_SIGNER_SHA256", pin):
            return mac.decode_profile(root)

    def p12(self, *encryption):
        """Returns an importable file with the synthetic identity, and its certificate."""
        _, der = self.certificate("identity", f"CN = Apple Distribution: ÇÖÜ Əİ ({TEAM})\nOU = {TEAM}")
        path = self.folder / "identity.p12"
        self.tool("openssl", "pkcs12", "-export", "-in", self.folder / "identity.pem",
                  "-inkey", self.folder / "identity.key", "-passout", "stdin",
                  *encryption, "-out", path, data=self.secret())
        return path.read_bytes(), der

    def measured_identity(self):
        """One synthetic identity for every measured .p12, so that only the encryption differs. Returns its DER."""
        if self.measured is None:
            _, self.measured = self.certificate("measured", f"CN = Apple Distribution: ÇÖÜ Əİ ({TEAM})\nOU = {TEAM}")
        return self.measured

    def sample(self, encryption, expected=None):
        """Writes a .p12 of the measured identity, then reads its parameters back with OpenSSL.
        A sample without the expected parameters is a fault of the rehearsal, never a macOS result."""
        self.measured_identity()
        path = self.folder / f"sample-{secrets.token_hex(8)}.p12"
        self.tool("openssl", "pkcs12", "-export", "-in", self.folder / "measured.pem",
                  "-inkey", self.folder / "measured.key", *encryption, "-passout", "stdin", "-out", path,
                  data=self.secret())
        found = self.p12_info(path)
        wrong = differences(found, expected or {})
        if wrong:
            raise Failed("the synthetic sample has another " + ", ".join(wrong))
        return path.read_bytes(), found

    def p12_info(self, path):
        """The parameters that OpenSSL reads from a sample with its own password."""
        result = self.attempt("openssl", "pkcs12", "-in", path, "-info", "-noout", "-passin", "stdin",
                              data=self.secret())
        if result.returncode != 0:
            raise Failed("OpenSSL could not read the synthetic sample with its own password")
        # OpenSSL writes these lines to stderr. They are read here and never printed.
        return p12_parameters((result.stdout + result.stderr).decode(errors="replace"))

    def missing_options(self, *options):
        """The options that this OpenSSL does not list. The exit code of -help differs between versions."""
        result = self.attempt("openssl", "pkcs12", "-help")
        text = (result.stdout + result.stderr).decode(errors="replace")
        return [option for option in options if not re.search(rf"(?m)^[ \t]*{re.escape(option)}(?![\w-])", text)]

    def search_list(self):
        return self.tool("security", "list-keychains", "-d", "user")

    def is_clean(self, root):
        return not root.exists() and self.search_list() == self.search_list_before

    def clean(self, root):
        """Runs the real cleanup and checks that nothing is left. An earlier error keeps its own step."""
        step, result = self.step, self.result
        try:
            with self.real_tools():
                mac.cleanup(root)
        except mac.Interrupted:
            raise
        except (Exception, SystemExit) as error:
            raise Failed(f"the cleanup failed, {error_name(error)} after {self.last_command()}") from None
        if not self.is_clean(root):
            raise Failed("the keychain folder or a changed search list was left behind")
        self.step, self.result = step, result

    @contextmanager
    def export_folder(self, p12):
        """A folder like the one the export uses. The cleanup and the check for leftovers run on every way out.
        A cleanup fault replaces the result of the probe, because then nothing else can be trusted."""
        root = self.folder / secrets.token_hex(8)
        root.mkdir(mode=0o700)
        try:
            (root / "identity.p12").write_bytes(p12)
            yield root
        except mac.Interrupted:
            with suppress(Exception, SystemExit):  # The stop is reported. main() still checks the search list.
                self.clean(root)
            raise
        except (Exception, SystemExit):
            self.clean(root)
            raise
        self.clean(root)

    def import_identity(self, p12):
        """Imports a .p12 with the real install_identity into a new keychain, which is removed afterwards.
        Returns the refusal of security import, or None and the answer of the trust filter."""
        trust = []

        def both_answers(command):
            # The real answer with -v is kept. A synthetic identity is never trusted, so QRLog reads
            # the keychain without -v, and must find exactly the one identity of the sample.
            trust.append(self.attempt(*command))
            return self.tool(*(word for word in command if word != "-v"))

        with self.export_folder(p12) as root:
            try:
                with self.real_tools({"security find-identity": both_answers}):
                    identity = mac.install_identity(root, self.password)
            except mac.ToolError:
                if self.step != "security import":
                    raise  # A failure at any other step is a fault, never a refusal.
                return import_message(self.result), None
            if (identity.certificate, identity.team) != (self.measured_identity(), TEAM):
                raise Failed("another identity was read back after the import")
            return None, trust_answer(trust)

    def program(self):
        """Compiles a minimal program. It is never started."""
        path = self.folder / secrets.token_hex(8)
        self.tool("xcrun", "--sdk", "macosx", "clang", "-x", "c", "-", "-o", path,
                  data=b"int main(void) { return 0; }\n")
        return path

    def inspect(self, path):
        """Runs code_inspector. Ad-hoc code has no certificate, so only that file is supplied."""
        def supply_certificate(command):
            Path(command[2].partition("=")[2] + "0").write_bytes(b"synthetic certificate")
            return b""
        with self.real_tools({"codesign -d": supply_certificate}):
            _, claims = mac.code_inspector(self.folder)(path)
        return claims, *self.codesign_output()

    def codesign_output(self):
        """Describes the last answer without its text, and whether it had more than the usual line."""
        output, errors = self.result.stdout, self.result.stderr
        # codesign always names the file. Any other line may be a warning.
        extra = [line for line in errors.splitlines() if line.strip() and not line.startswith(b"Executable=")]
        kind = "empty stdout" if output == b"" else "XML stdout" if output.startswith(b"<?xml") else "other stdout"
        return f"exit {self.result.returncode}, {kind}, {len(extra)} extra stderr lines", bool(extra)


# Probes. Each one returns the facts to print.

def tool_versions(rehearsal):
    def path(name):
        found = shutil.which(name) or "missing"
        return found if found.startswith(("/usr/", "/opt/", "/Library/", "/Applications/")) else "non-system path"

    def version(pattern, *command):
        match = re.search(pattern, rehearsal.tool(*command).decode())
        return match[0] if match else "unknown version"

    openssl = r"(?:OpenSSL|LibreSSL) [\w.]+"
    return ", ".join((
        f"Python {platform.python_version()}",
        "macOS " + version(r"[\d.]+", "sw_vers", "-productVersion"),
        version(r"Xcode [\d.]+", "xcodebuild", "-version"),
        f"{path('openssl')} used by QRLog: {version(openssl, 'openssl', 'version')}",
        f"/usr/bin/openssl: {version(openssl, '/usr/bin/openssl', 'version')}",
        # Neither tool has a documented version option.
        path("security"), path("codesign")))


def altool_options(rehearsal):
    """Runs only --version and --help of altool, never an upload or a validation. The help shows that an
    option is documented, not that it works. Nothing here can fail the build: a gap is only a warning."""
    try:
        version = rehearsal.attempt("xcrun", "altool", "--version")
        usage = rehearsal.attempt("xcrun", "altool", "--help")
    except (OSError, subprocess.TimeoutExpired):
        raise Unclear("altool did not answer, " + rehearsal.last_command()) from None
    number = re.search(r"\d+(?:\.\d+)+", (version.stdout + version.stderr).decode(errors="replace"))
    text = (usage.stdout + usage.stderr).decode(errors="replace")
    upload_lines = "\n".join(line for line in text.splitlines() if has_option(line, "--upload-package"))
    others = [option for option in ALTOOL_OPTIONS[1:] if has_option(text, option)]
    together = [option for option in others if has_option(upload_lines, option)]
    elsewhere = [option for option in others if option not in together]
    missing = [option for option in ALTOOL_OPTIONS if not has_option(text, option)]
    facts = (f"altool {number[0] if number else 'version unknown'}; "
             f"with --upload-package: {', '.join(together) or 'nothing'}; "
             f"elsewhere: {', '.join(elsewhere) or 'nothing'}; not in the help: {', '.join(missing) or 'nothing'}")
    if not upload_lines:
        raise Unclear(f"no --upload-package in the help, exit {usage.returncode}, {facts}")
    return facts


def check_name(rehearsal, person):
    name = f"Apple Distribution: {person} ({TEAM})"
    identity = rehearsal.identity("name", f"CN = {name}\nOU = {TEAM}")
    if (identity.name, identity.team) != (name, TEAM):
        raise Failed("the name or team was read wrongly")
    mac.policy.validate_profile(synthetic_profile(identity), True, identity, TEAM, now())
    return "name, team and dates read, profile rules passed"


def ascii_name(rehearsal):
    return check_name(rehearsal, "Synthetic Company")


def azerbaijani_name(rehearsal):
    return check_name(rehearsal, "ÇÖÜ Əİ")


def line_break_in_name(rehearsal):
    # OpenSSL turns \n into a real line break, so an unsafe reader would see a second field.
    subject = f"CN = Apple Distribution: Synthetic ({TEAM})\\n    OU={TEAM}"
    facts = rehearsal.must_refuse(lambda: rehearsal.identity("forged", subject), "openssl x509", "ValueError")
    der = rehearsal.tool("openssl", "x509", "-outform", "DER", "-in", rehearsal.folder / "forged.pem")
    if f"\n    OU={TEAM}".encode() not in der:
        raise Unclear("the sample name has no line break, so the refusal proves nothing")
    return facts


def wrong_team(rehearsal):
    identity = rehearsal.identity("wrong", f"CN = Apple Distribution: Synthetic ({TEAM})\nOU = {OTHER_TEAM}")
    if identity.team != OTHER_TEAM:
        raise Failed("the team was read wrongly")
    # The profile rules run no command, so the last one is still the certificate reader.
    rehearsal.must_refuse(lambda: mac.policy.validate_profile(synthetic_profile(identity), True, identity, TEAM, now()),
                          "openssl x509", "SystemExit")
    return "read as another team, refused by the profile rules"


def apple_cms_decoder(rehearsal):
    data, _, _ = rehearsal.envelope()
    path = rehearsal.folder / "envelope.der"
    path.write_bytes(data)
    result = rehearsal.run(["security", "cms", "-D", "-i", path])
    same = result.stdout == plistlib.dumps(CONTENT)
    facts = f"{rehearsal.last_command()}, content {'equal' if same else 'different'}"
    if result.returncode != 0 or not same:
        raise Unclear(facts)
    return facts


def cms_accepted(rehearsal):
    data, pin, answers = rehearsal.envelope()
    try:
        with rehearsal.real_tools(answers):
            content = rehearsal.decode(data, pin)
    except (mac.ToolError, ValueError):
        if rehearsal.step != "security cms":
            raise
        # The chain and the pin already passed. Apple's decoder may refuse a signer it does not trust.
        raise Unclear("chain and pin passed, then " + rehearsal.last_command()) from None
    if content != CONTENT:
        raise Failed("the content was read wrongly")
    return "chain, pin and both decoders agree. This is a synthetic signer, not Apple"


def cms_changed_content(rehearsal):
    data, pin, answers = rehearsal.envelope()
    changed = data.replace(b"synthetic-content", b"Synthetic-content")
    if changed == data:
        raise Failed("the sample was not changed")
    return rehearsal.must_refuse(lambda: rehearsal.decode(changed, pin), "openssl smime", "ToolError", answers=answers)


def cms_other_signer(rehearsal):
    data, pin, answers = rehearsal.envelope("other")
    return rehearsal.must_refuse(lambda: rehearsal.decode(data, pin), "openssl x509", "SystemExit", answers=answers)


def cms_untrusted_signer(rehearsal):
    rehearsal.certificate("foreign-root", "CN = Synthetic root", "authority")
    data, pin, answers = rehearsal.envelope("foreign", issuer="foreign-root")
    return rehearsal.must_refuse(lambda: rehearsal.decode(data, pin), "openssl smime", "ToolError", answers=answers)


def cms_with_system_roots(rehearsal):
    # No set answer: the real root list of macOS must not trust the synthetic signer.
    data, pin, _ = rehearsal.envelope()
    facts = rehearsal.must_refuse(lambda: rehearsal.decode(data, pin), "openssl smime", "ToolError")
    count = (rehearsal.decode_folder / "roots.pem").read_bytes().count(b"BEGIN CERTIFICATE")
    if count < 10:
        raise Unclear(f"only {count} system roots were found, so the refusal proves nothing")
    return f"{facts}, {count} system roots read"


def cms_without_pin(rehearsal):
    if mac.APPLE_PROFILE_SIGNER_SHA256 is not None:
        raise Failed("the production pin is no longer empty")
    data, _, answers = rehearsal.envelope()
    return rehearsal.must_refuse(lambda: rehearsal.decode(data, None), "openssl x509", "SystemExit", answers=answers)


def untrusted_identity(rehearsal):
    p12, _ = rehearsal.p12(*P12_FOR_MACOS)
    with rehearsal.export_folder(p12) as root:
        facts = rehearsal.must_refuse(lambda: mac.install_identity(root, rehearsal.password),
                                      "security find-identity", "ValueError")
        if rehearsal.search_list() == rehearsal.search_list_before:
            raise Unclear("the search list did not change, so its restore proves nothing")
    return facts + ", keychain removed, search list restored"


def identity_from_keychain(rehearsal):
    # A synthetic identity is never trusted, and trust settings must not change. Only -v is left out.
    def without_trust_filter(command):
        return rehearsal.tool(*(word for word in command if word != "-v"))

    p12, der = rehearsal.p12(*P12_FOR_MACOS)
    with rehearsal.export_folder(p12) as root:
        with rehearsal.real_tools({"security find-identity": without_trust_filter}):
            identity = mac.install_identity(root, rehearsal.password)
        if (identity.certificate, identity.team) != (der, TEAM):
            raise Failed("the identity was read wrongly")
    return "import, key permissions and certificate reading passed without the trust filter, keychain removed"


def wrong_p12_password(rehearsal):
    p12, _ = rehearsal.p12(*P12_FOR_MACOS)
    with rehearsal.export_folder(p12) as root:
        facts = rehearsal.must_refuse(lambda: mac.install_identity(root, "wrong"), "security import", "ToolError")
    return facts + ", keychain removed, search list restored"


# The .p12 samples. The real file has MAC salt 8 (M8). OpenSSL 3.6 and later write 16 (M16) by default.

def p12_control(rehearsal):
    """The older encryption that macOS is known to import. Without it, a refusal below proves nothing."""
    data, found = rehearsal.sample(P12_FOR_MACOS, CONTROL)
    refusal, trust = rehearsal.import_identity(data)
    if refusal:
        raise Failed("the control sample was refused at security import, " + refusal)
    rehearsal.control_imported = True
    return f"{describe(found)}; imported, one identity with its key read back, {trust}"


def p12_truncated_input(rehearsal):
    """Half of a good file must be refused by the import step itself."""
    data, _ = rehearsal.sample(P12_FOR_MACOS, CONTROL)
    refusal, _ = rehearsal.import_identity(data[:len(data) // 2])
    if refusal is None:
        raise Failed("half of a sample was imported")
    return "half of the control sample was refused at security import, " + refusal


def import_measured(rehearsal, salt):
    """Makes a sample with the parameters of the real file and the given MAC salt length, and imports it."""
    missing = rehearsal.missing_options("-iter", "-macsaltlen")
    if missing:
        raise Unclear(f"this OpenSSL has no {' and no '.join(missing)}, so the sample was not made")
    if not rehearsal.control_imported:
        raise Unclear("the control sample was not imported, so a refusal would prove nothing")
    data, found = rehearsal.sample(MEASURED + ("-macsaltlen", str(salt)), measured_parameters(salt))
    refusal, trust = rehearsal.import_identity(data)
    return refusal, trust, describe(found)


def p12_salt_8(rehearsal):
    """The parameters measured in the real .p12. Only this probe sets IMPORT_READY, and only for the import."""
    try:
        refusal, trust, parameters = import_measured(rehearsal, 8)
    except Unclear as error:
        raise Unclear(f"IMPORT_READY=UNKNOWN, {error}") from None
    if refusal:
        rehearsal.import_ready = "NO"
        raise Warned(f"IMPORT_READY=NO, macOS refused it at security import, {refusal}; {parameters}")
    rehearsal.import_ready = "YES"
    return f"IMPORT_READY=YES for security import only, {trust}; {parameters}"


def p12_salt_16(rehearsal):
    """The default salt length of OpenSSL 3.6 and later. Measured for comparison only."""
    refusal, trust, parameters = import_measured(rehearsal, 16)
    result = f"refused at security import, {refusal}" if refusal else f"imported, {trust}"
    return f"{result}; {parameters}"


def default_p12_encryption(rehearsal):
    """What this OpenSSL writes without options, and whether security import takes it. A measurement only."""
    data, found = rehearsal.sample(())
    shape = next((f"the M{salt} parameters" for salt in (8, 16) if not differences(found, measured_parameters(salt))),
                 "other parameters")
    refusal, trust = rehearsal.import_identity(data)
    result = f"refused at security import, {refusal}" if refusal else f"imported, {trust}"
    return f"this OpenSSL writes {shape} ({describe(found)}), {result}"


def compiled_code(rehearsal):
    # On ARM64 the linker may add an ad-hoc signature by itself.
    result = rehearsal.run(["codesign", "--display", "--verbose=2", rehearsal.program()])
    flags = re.search(rb"flags=0x[0-9a-f]+\(([a-z,-]+)\)", result.stderr)
    return f"exit {result.returncode}, signature flags: {flags[1].decode() if flags else 'none'}"


def unsigned_code(rehearsal):
    path = rehearsal.program()
    rehearsal.tool("codesign", "--remove-signature", path)
    return rehearsal.must_refuse(lambda: mac.code_inspector(rehearsal.folder)(path), "codesign --verify", "ToolError")


def unsigned_entitlements(rehearsal):
    # QRLog stops at --verify before this command. Its answer shows how unsigned code would look.
    path = rehearsal.program()
    rehearsal.tool("codesign", "--remove-signature", path)
    rehearsal.run(["codesign", "--display", "--entitlements", "-", "--xml", path])
    return rehearsal.codesign_output()[0]


def adhoc_without_certificate(rehearsal):
    path = rehearsal.program()
    rehearsal.tool("codesign", "--force", "--sign", "-", path)
    return rehearsal.must_refuse(lambda: mac.code_inspector(rehearsal.folder)(path),
                                 "codesign -d", "ToolError", "SystemExit")


def code_without_entitlements(rehearsal):
    path = rehearsal.program()
    rehearsal.tool("codesign", "--force", "--sign", "-", path)
    claims, facts, warned = rehearsal.inspect(path)
    if claims != {}:
        raise Failed("entitlements were reported, " + facts)
    if warned:
        raise Unclear("read as no entitlements, but codesign also wrote a message, " + facts)
    return "read as no entitlements, " + facts


def code_with_entitlements(rehearsal):
    path = rehearsal.program()
    file = rehearsal.folder / "entitlements.plist"
    file.write_bytes(plistlib.dumps(CLAIMS))
    rehearsal.tool("codesign", "--force", "--sign", "-", "--entitlements", file, path)
    claims, facts, warned = rehearsal.inspect(path)
    if claims != CLAIMS:
        raise Failed("the entitlements were read wrongly, " + facts)
    if warned:
        raise Unclear("every value is equal, but codesign also wrote a message, " + facts)
    return "every value and type is equal, " + facts


def stop_signal(rehearsal):
    """Sends real SIGTERM signals, only to the process that this probe starts."""
    import fcntl  # Not available on Windows, where the synthetic tests also run.

    p12, _ = rehearsal.p12(*P12_FOR_MACOS)
    folder = rehearsal.folder / "stop"
    folder.mkdir()
    (folder / "password").write_text(rehearsal.password)
    with rehearsal.export_folder(p12) as root:
        child = subprocess.Popen([sys.executable, "-B", Path(__file__).resolve(), "stop-sample", folder, root],
                                 stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        try:
            both_sent = False
            if wait_for(folder / "ready", child):
                child.terminate()
                if wait_for(folder / "cleaning", child):
                    child.terminate()  # The second signal must not cut the cleanup short.
                    both_sent = True
            (folder / "continue").touch()
            output, errors = child.communicate(timeout=LIMIT)
        finally:
            if child.poll() is None:
                child.kill()
                child.communicate()
        expected = (1, b"", b"Internal export stopped: ARCHIVE (Interrupted)\n")
        if not both_sent or (child.returncode, output, errors) != expected:
            raise Failed(f"exit {child.returncode}, stdout {len(output)} bytes, {stage_report(errors)}")
        if not rehearsal.is_clean(root):
            raise Failed("the stopped process left its keychain folder or search list behind")
    with (folder / "lock").open() as lock:
        try:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            raise Failed("the command inside the stopped process is still running") from None
    return "two signals, one stage code, keychain removed, search list restored, direct child command ended"


def stop_sample(folder, root):
    """Runs in its own process. The real run() and cleanup() are used, and only the export is a stand-in."""
    cleanup = mac.cleanup

    def export(temp):
        with mac.stage("IDENTITY"), suppress(ValueError):  # The untrusted identity is refused after the import.
            mac.install_identity(temp, (folder / "password").read_text())
        with mac.stage("ARCHIVE"):
            mac.quiet(sys.executable, "-c", HOLD_LOCK, folder / "lock", folder / "ready")

    def paused_cleanup(temp):
        (folder / "cleaning").touch()
        wait_for(folder / "continue")
        cleanup(temp)

    with patch.object(mac, "export", export), patch.object(mac, "cleanup", paused_cleanup), \
            patch.object(mac, "PROFILE_DIR", folder / "profiles"):
        mac.run(["export"], root)


def now():
    return datetime.now(timezone.utc).replace(tzinfo=None)


def synthetic_profile(identity):
    app = f"{TEAM}.{mac.ci.APP_ID}"
    return {"CreationDate": now() - timedelta(days=1), "ExpirationDate": now() + timedelta(days=1),
            "TeamIdentifier": [TEAM], "ApplicationIdentifierPrefix": [TEAM], "Platform": ["iOS"],
            "DeveloperCertificates": [identity.certificate], "UUID": "11111111-2222-3333-4444-555555555555",
            "Entitlements": {"application-identifier": app, "com.apple.developer.team-identifier": TEAM,
                             "get-task-allow": False, "beta-reports-active": True}}


PROBES = (
    (SYSTEM, tool_versions), (SYSTEM, altool_options),
    (QRLOG, ascii_name), (QRLOG, azerbaijani_name), (QRLOG, line_break_in_name), (QRLOG, wrong_team),
    (SYSTEM, apple_cms_decoder),
    (QRLOG, cms_accepted), (QRLOG, cms_changed_content), (QRLOG, cms_other_signer), (QRLOG, cms_untrusted_signer),
    (QRLOG, cms_with_system_roots), (QRLOG, cms_without_pin),
    (QRLOG, untrusted_identity), (QRLOG, identity_from_keychain), (QRLOG, wrong_p12_password),
    # The control must come first: it shows that a refusal of the other samples is about their encryption.
    (QRLOG, p12_control), (QRLOG, p12_truncated_input), (SYSTEM, p12_salt_8), (SYSTEM, p12_salt_16),
    (SYSTEM, default_p12_encryption),
    (SYSTEM, compiled_code), (QRLOG, unsigned_code), (SYSTEM, unsigned_entitlements),
    (QRLOG, adhoc_without_certificate),
    (QRLOG, code_without_entitlements), (QRLOG, code_with_entitlements),
    (QRLOG, stop_signal),
)


def search_list_unchanged(rehearsal):
    """The last safety net, in case a cleanup itself failed."""
    before = rehearsal.search_list_before
    if rehearsal.search_list() == before:
        return "the same as before the rehearsal"
    rehearsal.tool("security", "list-keychains", "-d", "user", "-s", *mac.shlex.split(before.decode()))
    raise Failed("restored late" if rehearsal.search_list() == before else "not restored")


def check_runner():
    mac.require(sys.platform == "darwin" and os.environ.get("GITHUB_ACTIONS") == "true"
                and os.environ.get("RUNNER_ENVIRONMENT") == "github-hosted", "Hosted macOS runner only")
    mac.require(not any(name in os.environ for name in SIGNING_INPUTS), "Signing inputs are not allowed here")


def main(runner_temp):
    start = Path.cwd()
    with TemporaryDirectory(dir=runner_temp, prefix="qrlog-rehearsal-") as name:
        rehearsal = Rehearsal(Path(name).resolve())
        try:
            for scope, probe in PROBES:
                rehearsal.check(scope, probe)
        finally:
            os.chdir(start)  # cleanup() moves into the folder that is deleted next.
            rehearsal.check(SYSTEM, search_list_unchanged)
    counts = rehearsal.counts
    print(f"Rehearsal: {counts['passed']} passed, {counts['warned']} warned, {counts['unclear']} unclear, "
          f"{counts['failed']} failed. Synthetic samples only, no real signing was tested.")
    print(f"IMPORT_READY={rehearsal.import_ready} for the synthetic sample with the parameters of the real .p12, "
          "security import only")
    if counts["failed"]:
        raise SystemExit(1)


if __name__ == "__main__":
    check_runner()
    os.umask(0o077)
    if sys.argv[1:2] == ["stop-sample"]:
        stop_sample(*map(Path, sys.argv[2:]))
    else:
        mac.require(len(sys.argv) == 1, "Unexpected arguments")
        mac.on_stop_signals(mac.interrupt)
        main(Path(os.environ["RUNNER_TEMP"]).resolve())
