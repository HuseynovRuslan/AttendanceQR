"""Shows, without any secret, which SDK signature records Xcode writes for QRLog Test.

CI runs it after the unsigned build. From frontend: python3 -B scripts/ios_sdk_signatures.py

It archives the reviewed project with signing disabled, applies the real rule to the archive and deletes it.
An IPA cannot be exported without a certificate, so this says nothing about the copies inside an IPA.
The job has no secrets, therefore the names that Xcode chose may be printed.
"""
import os
from pathlib import Path
import plistlib
import sys
from tempfile import TemporaryDirectory

import ios_macos as mac
import ios_signing as policy
import ios_testflight as tf


def show(archive):
    print("Archive holds: " + ", ".join(sorted(path.name for path in archive.iterdir())))
    names = sorted(path.relative_to(archive).as_posix() for path in (archive / "Signatures").rglob("*"))
    print("SDK signature records: " + (", ".join(names) or "none"), flush=True)
    for name, record in policy.sdk_signatures(archive).items():
        print(f"{name}: {len(record)} bytes, SDK signed: {plistlib.loads(record).get('signed') is True}")
    print("Verified the SDK signature records of an unsigned archive")


def main(runner_temp):
    tf.secret_free_runner()
    with TemporaryDirectory(dir=runner_temp, prefix="qrlog-archive-") as name:
        temp = Path(name).resolve()
        unsigned = (*mac.xcode(temp), "CODE_SIGNING_ALLOWED=NO")
        mac.quiet(*unsigned, "-resolvePackageDependencies")
        mac.gate.verify_checkout(temp / "packages")
        archive = temp / "App.xcarchive"
        mac.quiet(*unsigned, "-archivePath", archive, "archive")
        mac.gate.verify_checkout(temp / "packages")
        show(archive)


if __name__ == "__main__":
    mac.require(sys.argv[1:] == [], "No arguments expected")
    main(os.environ["RUNNER_TEMP"])
