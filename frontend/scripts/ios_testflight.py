"""QRLog Test only. No network during probe or rehearse. One explicit ASC submission per dispatch."""
import base64
import hashlib
import os
from pathlib import Path
import platform
import re
import secrets
import subprocess
import sys
from tempfile import TemporaryDirectory

import ios_preflight as gate
from ios_preflight import require, digest, regular

APPLE_ROOT = "b0b1730ecbc7ff4505142c49f1295e6eda6bcaed7e2c68c5be91b5a11001f024"
FLOW = gate.REPO + "/.github/workflows/ios-testflight.yml@" + gate.REF
UNSIGNED_FLOW = gate.REPO + "/.github/workflows/ios-unsigned.yml@" + gate.REF
BUNDLE = "az.qrlog.app.dev"
VERSION = "1.0"
APP_ID = "6848161381"
KEYS = ("ASC_KEY_ID", "ASC_ISSUER_ID", "ASC_KEY_P8_BASE64")
CREDENTIALS = (*KEYS, "IOS_DIST_P12_BASE64", "IOS_DIST_P12_PASSWORD", "IOS_TEST_PROFILE_BASE64")
REFUSAL = "TestFlight-only dispatch required"
# Why altool did not confirm an upload. Apple does not document these texts. They come from real Xcode 26 output
# in fastlane issues 29820 and 30130, waddle issues 240 and 390, frict-ios pull requests 10 and 14, and Bitrise tests.
REASONS = (
    ("APPLE_ID_MISSING", r"expected apple id argument"),
    ("APP_NOT_FOUND", r"determine the apple ?id from bundle ?id|no suitable application records"),
    ("NOT_AUTHENTICATED", r"status code 401|unable to authenticate|failed to authenticate|not_authorized"),
    ("ROLE_NOT_ALLOWED", r"status code 403|forbidden"),
    ("AGREEMENT_PENDING", r"license agreement|agreements?,? .{0,40}(?:missing|expired|accept)"),
    ("BUILD_ALREADY_USED", r"attribute\.invalid\.duplicate|bundle version must be higher"),
    ("VERSION_CLOSED", r"invalid pre-release train|closed for new build"),
    ("UPLOAD_LIMIT", r"upload limit"),
    ("PACKAGE_REFUSED", r"validation_error|validation failed|bundle is invalid"),
    ("APPLE_SERVER_ERROR", r"status code 5\d\d|internal server error"),
    ("NETWORK", r"timed out|network connection|could not connect"),
    ("ARGUMENT_REFUSED", r"unrecognized|unknown option|argument is missing"),
    ("TOOL_CRASHED", r"uncaught exception|freed pointer"),
)


def homebrew(machine):
    # Homebrew's fixed location on Intel and on Apple silicon.
    return Path("/usr/local" if machine == "x86_64" else "/opt/homebrew")


BREW = homebrew(platform.machine())
OPENSSL = BREW / "bin/openssl"


def dispatch(env):
    build = gate.request(env)
    require(env.get("GITHUB_WORKFLOW_REF") == FLOW and env.get("GITHUB_WORKFLOW_SHA") == env["GITHUB_SHA"]
            and env.get("GITHUB_RUN_ATTEMPT") == "1" and env.get("TF_MODE") in ("verify", "internal"),
            REFUSAL)
    return build


def apple_anchor(pem):
    # Apple Support HT126047. Never trust a root supplied by the profile.
    roots = re.findall(rb"-----BEGIN CERTIFICATE-----\s*(.*?)\s*-----END CERTIFICATE-----", pem, re.S)
    matching = [block for block in roots
                if digest(base64.b64decode(b"".join(block.split()), validate=True)) == APPLE_ROOT]
    require(len(matching) == 1, "Apple Root CA unavailable")
    return b"-----BEGIN CERTIFICATE-----\n" + matching[0] + b"\n-----END CERTIFICATE-----\n"


def altool_flags(help_text):
    def tokens(s):
        return set(re.findall(r"(?<![\w-])--?[A-Za-z][A-Za-z0-9-]*", s))
    words = tokens(help_text)
    # Xcode 26.6 run 51043018163: the package example includes both API flags, but --bundle-id is absent.
    # Without --apple-id this altool refuses the package (error 29) or looks for the app by itself, and
    # az.qrlog.app is a prefix of our bundle ID. With all of them it delivered frict-ios 0.0.4.
    modern = {"--upload-package", "--api-key", "--api-issuer"}
    if "--bundle-id" not in words and any(modern <= tokens(s) for s in help_text.splitlines()):
        require({"--platform", "--apple-id", "--bundle-version", "--bundle-short-version-string"} <= words,
                "No supported upload-package")
        return "--platform", "--api-key", "--api-issuer"
    require({"--upload-package", "--apple-id", "--bundle-id", "--bundle-version",
             "--bundle-short-version-string"} <= words, "No supported upload-package")
    def pick(*choices):
        for name in choices:
            if name in words:
                return name
        raise SystemExit("No supported altool authentication or platform flag")
    return pick("-t", "--type", "--platform"), pick("--apiKey", "--api-key"), pick("--apiIssuer", "--api-issuer")


def checked(*command, data=None, timeout=60):
    result = subprocess.run(command, input=data, capture_output=True, timeout=timeout)
    require(result.returncode == 0, "Local tool check failed")
    return result.stdout


def judge(status, output):
    """Reads altool's answer: is the delivery certain, and what may be logged. Its own text is never shown.

    altool of Xcode 26 can exit 0 after a failed upload and can print an ERROR line before a good one. So only
    its success line with one delivery ID counts, and nothing may contradict it.
    """
    lines = [line.strip() for line in output.decode(errors="replace").splitlines()]
    def places(pattern):
        return [place for place, line in enumerate(lines) if re.search(pattern, line)]
    errors = places(r"(?i)(?:^|[^\w/-])error:")
    success = places(r"^UPLOAD SUCCEEDED(?! with [1-9]\d* error)\b")
    delivery = places(r"^Delivery UUID: [0-9A-Fa-f]{8}(?:-[0-9A-Fa-f]{4}){3}-[0-9A-Fa-f]{12}$")
    refused = places(r"(?i)^ERROR:|UPLOAD FAILED|VALIDATION FAILED|\bITMS-\d")
    certain = (status == 0 and len(success) == len(delivery) == 1 and not refused
               and all(place < success[0] for place in errors) and success[0] < delivery[0])
    report = ["UPLOAD result: " + ("CONFIRMED" if certain else "NOT_CONFIRMED"),
              f"UPLOAD facts: exit={int(status)} error_lines={len(errors)} success_lines={len(success)} "
              f"delivery_ids={len(delivery)}"]
    numbers = {int(number) for place in errors
               for pair in re.findall(r"\((-?\d{1,5})\)|status code (\d{3})\b", lines[place])
               for number in pair if number}
    if numbers:
        report.append("UPLOAD numbers: " + " ".join(map(str, sorted(numbers)[:10])))
    if not certain:
        reasons = [name for name, pattern in REASONS if places("(?i)" + pattern)]
        if success or delivery:
            reasons.insert(0, "BUILD_MAY_BE_DELIVERED")
        report.append("UPLOAD reasons: " + (" ".join(reasons) or "UNKNOWN"))
    return certain, report


def capabilities():
    r = subprocess.run(["/usr/bin/xcrun", "altool", "--help"], capture_output=True, timeout=60)
    require(r.returncode == 0, "No altool")
    return altool_flags((r.stdout + r.stderr).decode(errors="replace"))


def openssl_prefix():
    # On Intel, /usr/local also holds other software. Only a package in the Homebrew Cellar is accepted.
    executable = OPENSSL.resolve(strict=True)
    prefix = executable.parent.parent
    headers = prefix / "include/openssl"
    require(prefix.is_relative_to(BREW / "Cellar") and (headers / "pkcs12.h").is_file()
            and (prefix / "lib/libcrypto.dylib").is_file(), "Missing Homebrew OpenSSL development files")
    # "openssl version" names the executable and the libcrypto it loaded. Both must match the headers.
    expected = re.findall(r'(?m)^#[ \t]*define[ \t]+OPENSSL_VERSION_STR[ \t]+"([^"]+)"',
                          (headers / "opensslv.h").read_text())
    found = re.findall(r"OpenSSL (\S+)", checked(executable, "version").decode())
    require(len(expected) == 1 and found == expected * 2, "OpenSSL executable, libcrypto and headers differ")
    return prefix


def build_helper(root):
    prefix = openssl_prefix()
    exe = root / "qrlog-import"
    source = Path(__file__).resolve().with_name("ios_import.c")
    regular(source)
    checked("/usr/bin/xcrun", "clang", "-std=c11", "-O2", "-Wno-deprecated-declarations",
            "-I" + str(prefix / "include"), "-L" + str(prefix / "lib"), source, "-lcrypto",
            "-framework", "Security", "-framework", "CoreFoundation", "-o", exe)
    return exe


def import_identity(exe, p12, chain, password):
    require(password and "\x00" not in password and len(password.encode()) < 4096, "Invalid password format")
    cert = checked(exe, p12, chain, data=password.encode())
    require(0 < len(cert) < 65536, "Missing imported certificate")
    return cert


def synthetic(exe, folder):
    # Run the exact key importer with a throwaway identity before access to real credentials.
    chain = folder / "probe.keychain-db"
    password = secrets.token_urlsafe(32)
    unlock = secrets.token_urlsafe(32)
    p12 = folder / "fixture.p12"
    key, cert = folder / "fixture.key", folder / "fixture.pem"
    before = checked("/usr/bin/security", "list-keychains", "-d", "user")
    try:
        checked(OPENSSL, "req", "-x509", "-newkey", "rsa:2048", "-days", "1", "-sha256",
                "-subj", "/CN=QRLog temporary signing probe", "-addext", "keyUsage=digitalSignature",
                "-addext", "extendedKeyUsage=codeSigning", "-addext", "basicConstraints=critical,CA:FALSE",
                "-passout", "stdin", "-keyout", key, "-out", cert, data=(password + "\n").encode())
        checked(OPENSSL, "pkcs12", "-export", "-inkey", key, "-in", cert, "-out", p12,
                "-passin", "stdin", "-passout", "stdin", "-macalg", "sha256", "-macsaltlen", "8",
                "-iter", "2048", "-keypbe", "AES-256-CBC", "-certpbe", "AES-256-CBC",
                data=((password + "\n") * 2).encode())
        expected = checked(OPENSSL, "x509", "-in", cert, "-outform", "DER")
        checked("/usr/bin/security", "create-keychain", "-p", unlock, chain)
        checked("/usr/bin/security", "unlock-keychain", "-p", unlock, chain)
        require(import_identity(exe, p12, chain, password) == expected, "Test identity mismatch")
        checked("/usr/bin/security", "set-key-partition-list", "-S", "apple-tool:,apple:,codesign:",
                "-s", "-k", unlock, chain)
        fingerprint = hashlib.sha1(expected).hexdigest().upper().encode()
        identities = checked("/usr/bin/security", "find-identity", "-p", "codesigning", chain)
        require(fingerprint in identities, "Synthetic key and certificate not paired")
        # Self-signed sample cannot establish Apple trust. No change to system trust settings.
        print("Verified isolated M8 import and certificate/key pairing (synthetic)")
    finally:
        if chain.exists():
            checked("/usr/bin/security", "delete-keychain", chain)
        require(before == checked("/usr/bin/security", "list-keychains", "-d", "user"), "Search list changed")


class Delivery:
    def __init__(self, env):
        self.key, self.issuer, self.encoded = (env.pop(name) for name in KEYS)
        self.build = dispatch(env)
        self.pin = env["IOS_CMS_SIGNER_SHA256"].lower()
        self.used = False
        require(env["TF_MODE"] == "internal" and env["IOS_ASC_APP_ID"] == APP_ID, REFUSAL)
        require(re.fullmatch("[0-9a-f]{64}", self.pin) and self.pin not in (APPLE_ROOT, "0"*64),
                "Missing independently reviewed CMS fingerprint")
        require(re.fullmatch("[A-Z0-9]{10}", self.key) and re.fullmatch(
            r"[0-9A-Fa-f]{8}-(?:[0-9A-Fa-f]{4}-){3}[0-9A-Fa-f]{12}", self.issuer), "Invalid ASC identifiers")
        self.p8 = base64.b64decode(self.encoded, validate=True).strip() + b"\n"
        require(re.fullmatch(rb"-----BEGIN PRIVATE KEY-----\r?\n[A-Za-z0-9+/=\r\n]+\n-----END PRIVATE KEY-----\n",
                             self.p8), "Bad API key format")

    def upload(self, ipa, sha, options):
        require(not self.used and options.get("method") == "app-store-connect"
                and options.get("destination") == "export" and options.get("testFlightInternalTestingOnly") is True
                and set(options["provisioningProfiles"]) == {BUNDLE}, REFUSAL)
        require(not any(os.environ.get(key) for key in CREDENTIALS), "Leaked environment")
        platform, key_flag, issuer_flag = capabilities()
        with TemporaryDirectory(dir=ipa.parent.parent, prefix="asc-") as directory:
            keydir = Path(directory) / "private_keys"
            keydir.mkdir(mode=0o700)
            private = keydir / ("AuthKey_" + self.key + ".p8")
            with os.fdopen(os.open(private, os.O_EXCL | os.O_CREAT | os.O_WRONLY, 0o600), "wb") as f:
                f.write(self.p8)
            env = {k: v for k, v in os.environ.items() if k in (
                "HOME", "TMPDIR", "DEVELOPER_DIR", "LANG", "LC_ALL", "USER", "LOGNAME", "CFFIXED_USER_HOME")}
            env["PATH"] = "/usr/bin:/bin:/usr/sbin:/sbin"
            env["API_PRIVATE_KEYS_DIR"] = str(keydir)
            require(digest(regular(ipa)) == sha, "IPA changed after verification")
            self.used = True
            # The complete set always goes along, so altool never has to guess which app is meant.
            args = ["/usr/bin/xcrun", "altool", "--upload-package", str(ipa), platform, "ios",
                    "--apple-id", APP_ID, "--bundle-id", BUNDLE,
                    "--bundle-version", self.build, "--bundle-short-version-string", VERSION,
                    key_flag, self.key, issuer_flag, self.issuer]
            print("Submitting verified QRLog Test 1.0 (" + self.build + ") once. Check ASC before any retry.", flush=True)
            try:
                # One stream keeps the order of altool's lines.
                result = subprocess.run(args, env=env, cwd=directory, stdout=subprocess.PIPE,
                                        stderr=subprocess.STDOUT, timeout=900,
                                        stdin=subprocess.DEVNULL, start_new_session=True)
            except subprocess.TimeoutExpired:
                print("UPLOAD result: NOT_CONFIRMED\nUPLOAD reasons: BUILD_MAY_BE_DELIVERED TIMED_OUT", flush=True)
                raise
            codes = sorted(set(re.findall(rb"\bITMS-[0-9]{4,6}\b", result.stdout)))
            if codes:
                print("Apple codes " + ", ".join(x.decode("ascii") for x in codes[:10]))
            certain, report = judge(result.returncode, result.stdout)
            print("\n".join(report), flush=True)
            require(certain, "Inspect App Store Connect before retry")
        print("altool confirmed the upload. Verify processing in QRLog Test > TestFlight.", flush=True)


def secret_free_runner():
    require(sys.platform == "darwin" and os.environ.get("RUNNER_ENVIRONMENT") == "github-hosted"
            and not any(os.environ.get(key) for key in CREDENTIALS), "Expected secret-free macOS runner")


def probe():
    secret_free_runner()
    dispatch(os.environ)
    synthetic_check()


def rehearse():
    # The same check for the unsigned push build. It is not a dispatch: probe, internal and Delivery stay closed to it.
    secret_free_runner()
    expected = {"GITHUB_EVENT_NAME": "push", "GITHUB_REPOSITORY": gate.REPO, "GITHUB_REF": gate.REF,
                "GITHUB_WORKFLOW_REF": UNSIGNED_FLOW}
    require(expected.items() <= dict(os.environ).items() and "TF_MODE" not in os.environ,
            "Unsigned push build required")
    synthetic_check()


def synthetic_check():
    capabilities()
    prefix = openssl_prefix()
    print(f"Homebrew {prefix.parent.name} {prefix.name} on {platform.machine()}: "
          "executable, libcrypto and headers match")
    with TemporaryDirectory(dir=os.environ["RUNNER_TEMP"]) as name:
        root = Path(name).resolve()
        synthetic(build_helper(root), root)


if __name__ == "__main__":
    require(sys.argv[1:] in (["probe"], ["rehearse"]), "Only a secret-free probe or rehearsal is available")
    os.umask(0o077)
    probe() if sys.argv[1] == "probe" else rehearse()
