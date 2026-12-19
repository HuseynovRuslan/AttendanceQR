"""Offline model only. No uploader, credential input, Apple client or network transport."""
from pathlib import Path
import plistlib
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import Mock
from zipfile import ZipFile

import ios_preflight as gate
import ios_signing as policy
import test_ios_signing as fixtures


class Delivery(unittest.TestCase):
    def setUp(self):
        self.product = fixtures.Product()
        self.addCleanup(self.product.doCleanups)
        self.product.setUp()
        self.product.signed()
        self.ipa = self.product.temp / "synthetic.ipa"
        self.env = dict(fixtures.ENV)
        self.options = policy.export_options(fixtures.TEAM, fixtures.UUID)
        self.attempts = set()
        self.transport = Mock(return_value="accepted")
        self.pack()
        self.reviewed = gate.digest(gate.regular(self.ipa))

    def pack(self):
        with ZipFile(self.ipa, "w") as archive:
            for path in self.product.app.rglob("*"):
                if path.is_file():
                    archive.write(path, "Payload/" + path.relative_to(self.product.temp).as_posix())

    def simulate(self, approved=False):
        gate.require(approved is True, "Separate approval required")
        build = gate.request(self.env)
        gate.require(self.options.get("testFlightInternalTestingOnly") is True
                     and self.options == policy.export_options(fixtures.TEAM, fixtures.UUID),
                     "Internal-only export required")
        payload = gate.regular(self.ipa)
        gate.require(gate.digest(payload) == self.reviewed, "Changed IPA")
        with TemporaryDirectory() as directory:
            root = Path(directory).resolve()
            copy = root / "checked.ipa"
            copy.write_bytes(payload)
            web, _, *identity = self.product.args
            policy.check_ipa(copy, root, web, build, *identity, self.product.inspect)
        key = (fixtures.ci.APP_ID, "1.0", build)
        gate.require(key not in self.attempts, "Duplicate or unresolved delivery")
        # Reserve before the mock call. Even a timeout consumes this attempt.
        self.attempts.add(key)
        return self.transport(payload, self.env["GITHUB_SHA"])

    def test_disabled_and_duplicate(self):
        with self.assertRaises(SystemExit):
            self.simulate()
        self.transport.assert_not_called()
        self.assertEqual(self.simulate(True), "accepted")
        with self.assertRaises(SystemExit):
            self.simulate(True)
        self.transport.assert_called_once_with(gate.regular(self.ipa), self.env["GITHUB_SHA"])

    def test_unknown_outcome_never_retries(self):
        self.transport.side_effect = TimeoutError
        with self.assertRaises(TimeoutError):
            self.simulate(True)
        with self.assertRaises(SystemExit):
            self.simulate(True)
        self.transport.assert_called_once()

    def test_unreviewed_inputs(self):
        for key, value in (("LATEST_BUILD", ""), ("LATEST_BUILD", "2"), ("GITHUB_SHA", "b" * 40),
                           ("GITHUB_REF", "refs/heads/main"), ("BUILD_NUMBER", "3")):
            self.env = {**fixtures.ENV, key: value}
            with self.subTest(key=key), self.assertRaises(SystemExit):
                self.simulate(True)
        self.env = dict(fixtures.ENV)
        self.options["testFlightInternalTestingOnly"] = False
        with self.assertRaises(SystemExit):
            self.simulate(True)
        self.options["testFlightInternalTestingOnly"] = True
        with self.ipa.open("ab") as stream:
            stream.write(b"modified")
        with self.assertRaisesRegex(SystemExit, "Changed IPA"):
            self.simulate(True)
        self.transport.assert_not_called()

    def test_reject_wrong_bundle_version_or_unsigned_ipa_even_with_new_digest(self):
        info = self.product.app / "Info.plist"
        for change in ({"CFBundleIdentifier": "az.qrlog.app"}, {"CFBundleShortVersionString": "1.1"}, {}):
            info.write_bytes(plistlib.dumps({**self.product.info, **change}))
            if not change:
                (self.product.app / "_CodeSignature/CodeResources").unlink()
            self.pack()
            self.reviewed = gate.digest(gate.regular(self.ipa))
            with self.assertRaises(SystemExit):
                self.simulate(True)
        self.transport.assert_not_called()


if __name__ == "__main__":
    unittest.main()
