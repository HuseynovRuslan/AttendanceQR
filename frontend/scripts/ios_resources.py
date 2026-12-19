"""Transfer only the unsigned test web bundle and Capacitor's two generated files."""
import importlib.util
import io
import json
import os
from pathlib import Path
import re
import stat
import sys
from tempfile import TemporaryDirectory
from zipfile import ZipFile, ZIP_DEFLATED

from ios_preflight import REF, REPO, require, request, unique

spec = importlib.util.spec_from_file_location("ios_unsigned", Path(__file__).with_name("ios-unsigned.py"))
ci = importlib.util.module_from_spec(spec)
spec.loader.exec_module(ci)

CONFIG = ("config.xml", "capacitor.config.json")
EMPTY = {"cordova.js": ci.digest(b""), "cordova_plugins.js": ci.digest(b"")}


def context(env):
    return {"sha": env["GITHUB_SHA"], "run": env["GITHUB_RUN_ID"],
            "attempt": env["GITHUB_RUN_ATTEMPT"], "build": request(env)}


def manifest_bytes(scope, files):
    return json.dumps({"context": scope, "files": files}, sort_keys=True).encode()


def check_chunks(root, files):
    # Reject even a Vite-looking script if the verified entry graph never loads it.
    pending = ["index.html"]
    visited = set()
    while pending:
        name = pending.pop()
        if name in visited:
            continue
        visited.add(name)
        for chunk in re.findall(rb'(?<![\w.-])[\w.-]{1,100}-[\w-]{8}\.js\b', ci.regular(root / name)):
            child = "assets/" + chunk.decode("ascii")
            if child in files:
                pending.append(child)
    require(all(name in visited or name in EMPTY for name in files if name.endswith(".js")),
            "Unreferenced JavaScript")


def resources(target, expected):
    ci.check_copy(target, expected)
    require(expected.get(ci.INTRO) == ci.INTRO_SHA and b"qrlog-winter" in ci.regular(target / "public/index.html")
            and EMPTY.items() <= expected.items(), "Missing test assets")
    for name in expected:
        require(re.fullmatch(r"[\w-]+(?:/[\w-]+)*(?:\.[\w-]+)+", name, re.ASCII)
                and (name in {*EMPTY, "index.html", ci.INTRO, "qrlog-profile.json", "version.json",
                              "manifest.webmanifest", "apple-touch-icon.png", "icon-192.png", "icon-512.png"}
                     or re.fullmatch(r"assets/[\w.-]+-[\w-]{8}\.(?:js|css|webp)", name)
                     or re.fullmatch(r"(?:brand|pwa/(?:qrlog|bax)|fonts)/[\w-]+\.(?:png|svg|jpg|woff2)", name)
                     or name == "brand/README.md"), "Unexpected web file")
    check_chunks(target / "public", expected)
    widget = ci.ElementTree.fromstring(ci.regular(target / "config.xml"))
    ns = "{http://www.w3.org/ns/widgets}"
    require(widget.tag == ns + "widget" and widget.attrib == {"version": "1.0.0"}
            and len(widget) == 1 and widget[0].tag == ns + "access"
            and widget[0].attrib == {"origin": "*"} and not len(widget[0]), "Unexpected Cordova config")
    return {**{"public/" + name: value for name, value in expected.items()},
            **{key: ci.digest(ci.regular(target / key)) for key in CONFIG}}


def checked_entries(archive, limit):
    names = set()
    total = 0
    for item in archive.infolist():
        name = item.filename.rstrip("/")
        parts = name.split("/")
        mode = stat.S_IFMT(item.external_attr >> 16)
        total += item.file_size
        require(name and item.orig_filename == item.filename and not any(p in ("", ".", "..") for p in parts)
                and "\\" not in name and ":" not in name and name.casefold() not in names
                and mode in (0, stat.S_IFDIR if item.is_dir() else stat.S_IFREG)
                and total <= limit and len(names) < 4096, "Unsafe archive entry")
        names.add(name.casefold())
        yield item


def pack(target, dist, output, scope):
    files = resources(target, {**ci.web_hashes(dist), **EMPTY})
    manifest = manifest_bytes(scope, files)
    with ZipFile(output, "x", ZIP_DEFLATED) as archive:
        archive.writestr("manifest.json", manifest)
        for name, expected in files.items():
            data = ci.regular(target / name)
            require(ci.digest(data) == expected, "Resource changed during packaging")
            archive.writestr(name, data)
    return ci.digest(manifest)


def restore(data, target, scope, checksum):
    with ZipFile(io.BytesIO(data)) as archive:
        entries = list(checked_entries(archive, 64 << 20))
        manifest = archive.read("manifest.json")
        require(ci.digest(manifest) == checksum, "Manifest checksum mismatch")
        record = json.loads(manifest, object_pairs_hook=unique)
        files = record["files"]
        require(record["context"] == scope and {entry.filename for entry in entries} == set(files) | {"manifest.json"}
                and all(name in CONFIG or name.startswith("public/") for name in files), "Wrong run or resource list")
        for path in (target, *target.parents, *(target / name for name in (*CONFIG, "public"))):
            require(not path.is_symlink(), "Linked destination")
        require(target.is_dir() and not any((target / name).exists() for name in (*CONFIG, "public")),
                "Generated destination already exists")
        for name, expected in files.items():
            content = archive.read(name)
            require(ci.digest(content) == expected, "Changed resource")
            path = target / name
            path.parent.mkdir(parents=True, exist_ok=True)
            with path.open("xb") as stream:
                stream.write(content)
    web = {name[7:]: value for name, value in files.items() if name.startswith("public/")}
    require(resources(target, web) == files, "Unexpected transferred resources")
    return web


def rehearsal_context(env):
    require(env["GITHUB_EVENT_NAME"] == "push" and env["GITHUB_REPOSITORY"] == REPO
            and env["GITHUB_REF"] == REF and re.fullmatch("[0-9a-f]{40}", env["GITHUB_SHA"])
            and all(re.fullmatch("[1-9][0-9]*", env[key]) for key in ("GITHUB_RUN_ID", "GITHUB_RUN_ATTEMPT")),
            "Invalid unsigned rehearsal context")
    return {"purpose": "unsigned-rehearsal", "sha": env["GITHUB_SHA"],
            "run": env["GITHUB_RUN_ID"], "attempt": env["GITHUB_RUN_ATTEMPT"]}


def rehearse(target, dist, temp, scope):
    with TemporaryDirectory(dir=temp) as folder:
        root = Path(folder).resolve()
        bundle = root / "resources.zip"
        checksum = pack(target, dist, bundle, scope)
        dest = root / "restored"
        dest.mkdir()
        web = restore(ci.regular(bundle), dest, scope, checksum)
        files = resources(target, web)
        require(ci.digest(manifest_bytes(scope, files)) == checksum, "Manifest changed")
        for name in files:
            require(ci.regular(target / name) == ci.regular(dest / name), "Restored bytes differ")
        print(f"Rehearsal verified {len(files)} files, manifest SHA256 {checksum}")


if __name__ == "__main__":
    if sys.argv[1:] == ["rehearse"]:
        rehearse(ci.TARGET, Path("dist"), Path(os.environ["RUNNER_TEMP"]), rehearsal_context(os.environ))
        sys.exit(0)
    require(sys.argv[1:] == ["pack"], "Expected pack")
    path = Path(os.environ["RUNNER_TEMP"]).resolve() / "resources.zip"
    checksum = pack(ci.TARGET, Path("dist"), path, context(os.environ))
    with open(os.environ["GITHUB_OUTPUT"], "a") as stream:
        print("manifest=" + checksum, file=stream)
