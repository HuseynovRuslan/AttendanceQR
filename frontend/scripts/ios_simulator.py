"""Opens the unsigned QRLog Test in an iPhone simulator and photographs its start. No secret, no sign-in.

CI runs it after the unsigned build. From frontend: python3 -B scripts/ios_simulator.py <folder for the pictures>

It answers what no other check can: does the winter picture appear in Apple's own web view, and do the strips under
the clock and the home line have the colour of the page. A simulator that will not start is only a warning, because
it says nothing about the app. A sky-coloured strip after the start is a failure.
"""
import json
import os
from pathlib import Path
import struct
import subprocess
import sys
from tempfile import TemporaryDirectory
import time

import ios_preflight as gate
import ios_testflight as tf

BUNDLE = tf.BUNDLE
START_SECONDS = 14  # Long enough for a cold start on a slow runner, the picture and the page after it.


def tool(*command, timeout=120):
    result = subprocess.run([str(word) for word in command], capture_output=True, timeout=timeout)
    if result.returncode != 0:
        raise OSError(f"{command[0]} {command[1]} {command[2]} failed (exit {result.returncode})")
    return result.stdout


def build(temp):
    base = ["xcodebuild", "-project", gate.PROJECT, "-scheme", "App", "-configuration", "Release",
            "-destination", "generic/platform=iOS Simulator", "-derivedDataPath", temp / "DerivedData",
            "-clonedSourcePackagesDirPath", temp / "packages", *gate.PACKAGE_FLAGS, "CODE_SIGNING_ALLOWED=NO"]
    tool(*base, "-resolvePackageDependencies", timeout=600)
    gate.verify_checkout(temp / "packages")
    tool(*base, "build", timeout=900)
    return temp / "DerivedData/Build/Products/Release-iphonesimulator/App.app"


def newest_iphone(listing):
    """The first plain iPhone of the newest iOS. Every one of them has a clock area and a home line."""
    found = []
    for runtime, devices in json.loads(listing)["devices"].items():
        name = runtime.rpartition(".")[2]
        if name.startswith("iOS-"):
            version = tuple(int(part) for part in name.split("-")[1:])
            found += [(version, device["name"], device["udid"]) for device in devices
                      if device["name"].startswith("iPhone") and device.get("isAvailable", True)]
    gate.require(found, "No iPhone simulator")
    newest = max(version for version, _, _ in found)
    return min((name, udid) for version, name, udid in found if version == newest)


def is_sky(picture, place):
    """Is the middle of the row at this height (0 top, 1 bottom) sky blue? Reads an uncompressed BMP."""
    offset, = struct.unpack_from("<I", picture, 10)
    width, height = struct.unpack_from("<ii", picture, 18)
    depth, = struct.unpack_from("<H", picture, 28)
    gate.require(picture[:2] == b"BM" and depth in (24, 32) and height, "Unexpected picture format")
    size = depth // 8
    row = min(abs(height) - 1, int(abs(height) * place))
    row = row if height < 0 else height - 1 - row  # A positive height means that the last row comes first.
    # A quarter from the left: no camera cut-out, clock or home line there.
    blue, _, red = picture[offset + row * ((width * size + 3) // 4 * 4) + width // 4 * size:][:3]
    return blue - red > 60


def photograph(udid, folder):
    """Pictures from the moment of the start. Returns (seconds, sky under the clock, sky at the home line) for each."""
    seen = []
    start = time.monotonic()
    tool("xcrun", "simctl", "launch", udid, BUNDLE)
    while (now := time.monotonic() - start) < START_SECONDS:
        name = folder / f"start-{len(seen):02}"
        tool("xcrun", "simctl", "io", udid, "screenshot", "--type=bmp", name.with_suffix(".bmp"))
        picture = name.with_suffix(".bmp").read_bytes()
        seen.append((now, is_sky(picture, .005), is_sky(picture, .995)))
        tool("sips", "-s", "format", "png", name.with_suffix(".bmp"), "--out", name.with_suffix(".png"))
        name.with_suffix(".bmp").unlink()
    return seen


def judge(seen):
    for second, top, bottom in seen:
        print(f"{second:5.1f} s: {'sky' if top else 'page'} under the clock, "
              f"{'sky' if bottom else 'page'} at the home line")
    sky = [second for second, top, bottom in seen if top and bottom]
    print(f"Winter picture or launch screen seen in {len(sky)} of {len(seen)} pictures", flush=True)
    gate.require(seen and not seen[-1][1] and not seen[-1][2], "Sky strips stay around the page after the start")


def main(folder):
    tf.secret_free_runner()
    folder.mkdir(parents=True, exist_ok=True)
    with TemporaryDirectory(dir=os.environ["RUNNER_TEMP"], prefix="qrlog-simulator-") as name:
        try:
            app = build(Path(name).resolve())
            device, udid = newest_iphone(tool("xcrun", "simctl", "list", "devices", "available", "-j"))
            print("Simulator: " + device, flush=True)
            tool("xcrun", "simctl", "bootstatus", udid, "-b", timeout=600)
            try:
                tool("xcrun", "simctl", "install", udid, app, timeout=300)
                seen = photograph(udid, folder)
            finally:
                subprocess.run(["xcrun", "simctl", "shutdown", udid], capture_output=True, timeout=120)
        except (OSError, subprocess.TimeoutExpired) as error:
            text = str(error) if type(error) is OSError else type(error).__name__
            print(f"::warning::The simulator check did not finish: {text}")
            return
    judge(seen)


if __name__ == "__main__":
    gate.require(len(sys.argv) == 2, "Expected a folder for the pictures")
    main(Path(sys.argv[1]).resolve())
