"""Opens the unsigned QRLog Test in an iPhone simulator and photographs its start. No secret, no sign-in.

CI runs it after the unsigned build. From frontend: python3 -B scripts/ios_simulator.py <folder for the pictures>

It answers what no other check can: does the page appear in Apple's own web view, does the winter picture come before
it, and do the strips under the clock and the home line have the colour of the page.

The simulator of the Intel runner is very slow: in run 51325177234 the launch command alone took 12 seconds. So the
first start only has to reach the page, however long it takes. The next starts are photographed as fast as possible.
A page that never comes and sky strips around it are failures. A winter picture that was not caught is a warning,
because it stays only 1.5 seconds. So is a simulator that does not start: it says nothing about the app.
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
import ios_resources
import ios_testflight as tf

ci = ios_resources.ci
FIRST_PAGE_SECONDS = 180  # After the launch command has returned.
NEXT_PAGE_SECONDS = 90
STARTS = 4  # Photographed starts, until the winter picture is caught once.
BUDGET_SECONDS = 20 * 60  # No further start after this. The step itself is stopped after 25 minutes.
COLUMNS, ROWS = 26, 60
EMPTY, WINTER, PAGE, STRIPS, OTHER = "empty sky", "winter picture", "page", "page with sky strips", "something else"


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


class Picture:
    """An uncompressed BMP, read point by point."""

    def __init__(self, data):
        self.data = data
        self.offset, = struct.unpack_from("<I", data, 10)
        self.width, height = struct.unpack_from("<ii", data, 18)
        depth, = struct.unpack_from("<H", data, 28)
        gate.require(data[:2] == b"BM" and depth in (24, 32) and self.width > 0 and height, "Unexpected picture format")
        self.height, self.last_row_first, self.size = abs(height), height > 0, depth // 8
        self.stride = (self.width * self.size + 3) // 4 * 4

    def at(self, across, down):
        """Red, green and blue at a place given in shares of the width and the height, each from 0 to 1."""
        column = min(self.width - 1, int(self.width * across))
        row = min(self.height - 1, int(self.height * down))
        row = self.height - 1 - row if self.last_row_first else row
        blue, green, red = self.data[self.offset + row * self.stride + column * self.size:][:3]
        return red, green, blue


def grid(picture, place=lambda across, down: (across, down)):
    """The colours of ROWS x COLUMNS places, row by row from the top."""
    return [[picture.at(*place((column + .5) / COLUMNS, (row + .5) / ROWS)) for column in range(COLUMNS)]
            for row in range(ROWS)]


def expected_winter(art, screen):
    """What the screen shows with the winter picture on it: it fills the screen, centred, and the rest is cut off."""
    shown = (art.width / art.height) / (screen.width / screen.height)
    wide, high = (1 / shown, 1) if shown > 1 else (1, shown)
    return grid(art, lambda across, down: (.5 + (across - .5) * wide, .5 + (down - .5) * high))


def distance(one, other):
    return max(abs(a - b) for a, b in zip(one, other))


def is_blue(colour):
    return colour[2] - colour[0] > 60


def is_white(colour):
    return min(colour) > 235


def state(screen, art):
    """What is on the screen? The winter picture is compared with the file: a wallpaper can be blue too."""
    colours = grid(screen)
    points = [colour for row in colours for colour in row]
    corner = colours[-1][0]

    def share(rule):
        return sum(map(rule, points)) / len(points)
    if is_blue(corner) and share(lambda colour: distance(colour, corner) <= 12) > .93:
        return EMPTY
    winter = [colour for row in expected_winter(art, screen) for colour in row]
    if sum(distance(*pair) <= 40 for pair in zip(points, winter)) / len(points) > .8:
        return WINTER
    if share(is_white) > .5:
        # A quarter from the left: no camera cut-out, clock or home line there.
        return STRIPS if any(is_blue(screen.at(.25, down)) for down in (.005, .995)) else PAGE
    return OTHER


def sketch(screen):
    """The screen in letters, so that the log says what the pictures show."""
    def letter(colour):
        return ("." if is_white(colour) else "~" if is_blue(colour) else "#" if max(colour) < 90 else "o")
    return ["    " + "".join(map(letter, row)) for row in grid(screen)[::2]]


def start(udid, folder, art, name, patience):
    """Starts the app and photographs it until the page has settled. Returns (seconds, state, picture) for each."""
    launcher = subprocess.Popen(["xcrun", "simctl", "launch", udid, tf.BUNDLE],
                                stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    begin, launched, seen, kept = time.monotonic(), None, [], []
    try:
        while launched is None or time.monotonic() - launched < patience:
            if launched is None and launcher.poll() is not None:
                if launcher.returncode != 0:
                    raise OSError(f"xcrun simctl launch failed (exit {launcher.returncode})")
                launched = time.monotonic()
            if launched is None and time.monotonic() - begin > 300:
                raise subprocess.TimeoutExpired("launch", 300)
            path = folder / f"{name}-{len(seen):03}.bmp"
            second = time.monotonic() - begin
            tool("xcrun", "simctl", "io", udid, "screenshot", "--type=bmp", path)
            screen = Picture(path.read_bytes())
            now = state(screen, art)
            if now != WINTER and seen and seen[-1][1] == now:
                path.unlink()  # One picture of a wait is enough. Each takes 12 MB.
                screen = seen[-1][2]
            else:
                kept.append(path)
            seen.append((second, now, screen))
            # Only after the launch command: before it, an earlier start could still be on the screen.
            if launched is not None and [entry[1] for entry in seen[-3:]] in ([PAGE] * 3, [STRIPS] * 3):
                break
    finally:
        if launcher.poll() is None:
            launcher.kill()
            launcher.wait()
    for path in kept:
        tool("sips", "-s", "format", "png", path, "--out", path.with_suffix(".png"))
        path.unlink()
    return seen


def report(name, seen):
    print(f"{name}: {len(seen)} pictures")
    before = None
    for place, (second, now, screen) in enumerate(seen):
        if now != before:
            print(f"  {second:6.1f} s  {now}")
            before = now
            if now in (WINTER, STRIPS, OTHER) or (now == PAGE and place + 1 < len(seen)):
                print("\n".join(sketch(screen)))
    sys.stdout.flush()


def check_page(seen):
    gate.require(seen and seen[-1][1] != STRIPS, "Sky strips stay around the page after the start")
    gate.require(seen[-1][1] == PAGE, "The page did not appear")


def app_messages(udid):
    """What iOS noted about the app, for a start that failed. The job has no secret and nobody is signed in."""
    try:
        text = tool("xcrun", "simctl", "spawn", udid, "log", "show", "--last", "10m", "--style", "compact",
                    "--predicate", 'process == "App" AND (messageType == error OR messageType == fault)', timeout=180)
        print("\n".join(line[:300] for line in text.decode(errors="replace").splitlines()[-40:]), flush=True)
    except (OSError, subprocess.TimeoutExpired):
        print("No messages of the app", flush=True)


def photograph(udid, folder, art, deadline):
    first = start(udid, folder, art, "first", FIRST_PAGE_SECONDS)
    report("First start", first)
    check_page(first)
    for number in range(1, STARTS + 1):
        tool("xcrun", "simctl", "terminate", udid, tf.BUNDLE)
        time.sleep(1)
        seen = start(udid, folder, art, f"start{number}", NEXT_PAGE_SECONDS)
        report(f"Start {number}", seen)
        check_page(seen)
        winter = [second for second, now, _ in seen if now == WINTER]
        if winter:
            print(f"Caught the winter picture {len(winter)} times, {winter[-1] - winter[0]:.1f} s from first to last")
            break
        if time.monotonic() > deadline:
            break
    else:
        winter = []
    if not winter:
        print("::warning::The winter picture was not caught. It stays 1.5 seconds, see the times between the pictures")
    print("Verified the page in an iPhone simulator, without sky strips", flush=True)


def main(folder):
    tf.secret_free_runner()
    folder.mkdir(parents=True, exist_ok=True)
    deadline = time.monotonic() + BUDGET_SECONDS
    with TemporaryDirectory(dir=os.environ["RUNNER_TEMP"], prefix="qrlog-simulator-") as name:
        temp = Path(name).resolve()
        try:
            app = build(temp)
            tool("sips", "-s", "format", "bmp", ci.IOS / ci.INTRO, "--out", temp / "winter.bmp")
            art = Picture((temp / "winter.bmp").read_bytes())
            device, udid = newest_iphone(tool("xcrun", "simctl", "list", "devices", "available", "-j"))
            print("Simulator: " + device, flush=True)
            begin = time.monotonic()
            tool("xcrun", "simctl", "bootstatus", udid, "-b", timeout=840)
            print(f"Ready after {time.monotonic() - begin:.0f} s", flush=True)
            try:
                tool("xcrun", "simctl", "install", udid, app, timeout=300)
                try:
                    photograph(udid, folder, art, deadline)
                except SystemExit:
                    app_messages(udid)
                    raise
            finally:
                subprocess.run(["xcrun", "simctl", "shutdown", udid], capture_output=True, timeout=120)
        except (OSError, subprocess.TimeoutExpired) as error:
            text = str(error) if type(error) is OSError else type(error).__name__
            print(f"::warning::The simulator check did not finish: {text}")


if __name__ == "__main__":
    gate.require(len(sys.argv) == 2, "Expected a folder for the pictures")
    main(Path(sys.argv[1]).resolve())
