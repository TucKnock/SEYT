"""Prepare the official unpacked Edge add-ons for the LCD browser build."""

import argparse
import hashlib
import io
import json
from pathlib import Path
import shutil
import stat
import tempfile
from urllib.request import Request, urlopen
import zipfile


DEFAULT_DESTINATION = Path(__file__).resolve().parent / "ClientPlugin" / "bin" / "Release" / "net48"
SPONSORBLOCK_PACKAGE = "SponsorBlock-6.1.7-lcd1"
SHARED_PACKAGE = "SponsorBlock-6.1.7-shared1"
CONTENT_HASH = "a5fa1f1ca2498cc1a6350e5b7670fec9d17d9f4d6c3450b78df911a7fef6d593"
SPONSORBLOCK_WELCOME = b'chrome.tabs.create({url:chrome.runtime.getURL("/help/index.html")});'
SPONSORBLOCK_BACKGROUND = "1bdba00ed0f6ecfa4e15ba2d2a291b46595cfb17f19eedbf344fd2067460c3b6"
SPONSORBLOCK_LCD_BACKGROUND = "3d2a6c92cdbdc79b24b6edb2cadbda23b9edbc36fe0e4bd845170f36bb6460fc"
PACKAGES = (
    (
        SPONSORBLOCK_PACKAGE,
        "6.1.7",
        "https://github.com/ajayyy/SponsorBlock/releases/download/6.1.7/EdgeExtension.zip",
        "efa3c25f01955a7d76b4c0c7529851d007609ad82d9824c9a0be5acedec52bf1",
    ),
    (
        "uBlockOriginLite-2026.1124.1811",
        "2026.1124.1811",
        "https://github.com/uBlockOrigin/uBOL-home/releases/download/2026.1124.1811/uBOLite_2026.1124.1811.edge.zip",
        "9f40380e26662ef755848106862dce7820c3f4541a21abc16778e5832a08b647",
    ),
)
MARKER = ".lcd-package.sha256"
WINDOWS_RESERVED_NAMES = {"CON", "PRN", "AUX", "NUL"} | {
    prefix + suffix for prefix in ("COM", "LPT") for suffix in "123456789¹²³"
}


def manifest_matches(folder, version):
    manifest = json.loads((folder / "manifest.json").read_text(encoding="utf-8-sig"))
    return manifest.get("manifest_version") == 3 and manifest.get("version") == version


def already_prepared(folder, version, expected_marker):
    marker = folder / MARKER
    if not marker.is_file() or marker.read_text(encoding="ascii").strip() != expected_marker:
        return False
    if not (folder / "manifest.json").is_file() or not manifest_matches(folder, version):
        return False
    if folder.name != SPONSORBLOCK_PACKAGE:
        return True
    background = folder / "js" / "background.js"
    return background.is_file() and hashlib.sha256(background.read_bytes()).hexdigest() == SPONSORBLOCK_LCD_BACKGROUND


def suppress_sponsorblock_welcome(folder):
    # Local adaptation of SponsorBlock 6.1.7 (GPL-3.0-or-later). Only suppress the
    # unsolicited tab from onInstalled. Manual Help and first-run setup stay intact.
    background = folder / "js" / "background.js"
    original = background.read_bytes()
    if hashlib.sha256(original).hexdigest() != SPONSORBLOCK_BACKGROUND or original.count(SPONSORBLOCK_WELCOME) != 1:
        raise ValueError("Unexpected SponsorBlock background script")
    patched = original.replace(SPONSORBLOCK_WELCOME, b"", 1)
    if hashlib.sha256(patched).hexdigest() != SPONSORBLOCK_LCD_BACKGROUND:
        raise ValueError("Unexpected patched SponsorBlock background script")
    background.write_bytes(patched)


def unpack(data, folder):
    seen = set()
    with zipfile.ZipFile(io.BytesIO(data)) as archive:
        for member in archive.infolist():
            parts = member.orig_filename.removesuffix("/").split("/")
            if any(
                not part or part != part.rstrip(" .")
                or any(character in '\\:<>"|?*' or ord(character) < 32 for character in part)
                or part.split(".", 1)[0].upper() in WINDOWS_RESERVED_NAMES for part in parts
            ):
                raise ValueError(f"Unsafe archive path: {member.orig_filename!r}")

            expected_type = stat.S_IFDIR if member.is_dir() else stat.S_IFREG
            member_type = stat.S_IFMT(member.external_attr >> 16)
            if member_type not in (0, expected_type):
                raise ValueError(f"Unsupported archive entry: {member.orig_filename!r}")

            key = "/".join(parts).casefold()
            if key in seen or key == MARKER:
                raise ValueError(f"Duplicate archive entry: {member.orig_filename!r}")
            seen.add(key)

            target = folder.joinpath(*parts)
            if member.is_dir():
                target.mkdir(parents=True, exist_ok=True)
            else:
                target.parent.mkdir(parents=True, exist_ok=True)
                with archive.open(member) as source, target.open("xb") as output:
                    shutil.copyfileobj(source, output)


def prepare(root, name, version, url, digest):
    target = root / name
    marker = digest + "\n" + SPONSORBLOCK_LCD_BACKGROUND if name == SPONSORBLOCK_PACKAGE else digest
    if already_prepared(target, version, marker):
        print(f"Already prepared: {target}")
        return
    if target.exists():
        raise ValueError(f"Existing folder does not match the pinned package: {target}")

    request = Request(url, headers={"User-Agent": "ELD-LcdBrowser-Extensions/1.0"})
    with urlopen(request, timeout=30) as response:
        data = response.read()
    if hashlib.sha256(data).hexdigest() != digest:
        raise ValueError(f"SHA-256 mismatch for {name}")

    with tempfile.TemporaryDirectory(prefix=f".{name}-", dir=root) as staging:
        folder = Path(staging) / name
        folder.mkdir()
        unpack(data, folder)
        if not manifest_matches(folder, version):
            raise ValueError(f"Unexpected manifest for {name}")
        if name == SPONSORBLOCK_PACKAGE:
            suppress_sponsorblock_welcome(folder)
        (folder / MARKER).write_text(marker + "\n", encoding="ascii")
        try:
            folder.rename(target)
        except OSError:
            if not already_prepared(target, version, marker):
                raise

    print(f"Prepared: {target}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--destination", type=Path, default=DEFAULT_DESTINATION, help="Plugin build directory")
    args = parser.parse_args()
    root = (args.destination / "BrowserExtensions").resolve()
    try:
        root.mkdir(parents=True, exist_ok=True)
        for package in PACKAGES:
            prepare(root, *package)
        prepare_shared(root)
    except (OSError, ValueError, zipfile.BadZipFile) as error:
        parser.exit(1, f"{error}\n")


def prepare_shared(root):
    source = root / SPONSORBLOCK_PACKAGE
    content = (source / "js/content.js").read_bytes()
    selector = b"t.getCategorySelection=function(e){"
    if hashlib.sha256(content).hexdigest() != CONTENT_HASH or content.count(selector) != 1:
        raise ValueError("Unexpected SponsorBlock content script")
    # The official UI marks sponsors on YouTube. The world clock performs the shared seek.
    patched = content.replace(selector, selector +
        b'return{name:e.category,option:e.category==="sponsor"?s.CategorySkipOption.ShowOverlay:s.CategorySkipOption.Disabled};', 1)
    target = root / SHARED_PACKAGE
    if target.exists():
        if (target / "js/content.js").read_bytes() != patched:
            raise ValueError(f"Unexpected shared SponsorBlock content: {target}")
        return
    with tempfile.TemporaryDirectory(prefix=".shared-", dir=root) as staging:
        prepared = Path(staging) / SHARED_PACKAGE
        shutil.copytree(source, prepared)
        (prepared / "js/content.js").write_bytes(patched)
        prepared.rename(target)


if __name__ == "__main__":
    main()
