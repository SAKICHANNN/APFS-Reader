"""Compare generated APFS images with libfsapfs. No user inputs or drive letters."""
import hashlib
import io
import os
from pathlib import Path
import re
import stat
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[1]
TESTS = ROOT / "tests/bin/Release/net10.0-windows/Apfs.Tests.exe"
SCRATCH = ROOT / "artifacts/scratch"
LENGTHS = {"transaction": 4 << 20, "siblings": 16 << 20, "local": 16 << 20}
FIRST, LAST = "13976149490633136", "30014987371679333"
ALBUM, FILM = "album-HDR-761332.jpg", "🎞️1392355.heic"
STAMP = 1770000000123456700


def require(condition, detail):
    if not condition:
        raise ValueError(detail)


def ordinary(path):
    require(path.is_relative_to(ROOT) and path.resolve() == path, "Unexpected checkout path")
    for part in (path, *path.parents):
        if part.exists():
            require(not part.lstat().st_file_attributes & 0x441400, "Expected ordinary local files")


def generate():
    ordinary(TESTS)
    ordinary(SCRATCH)
    if not TESTS.is_file():
        raise SystemExit("Build the Release tests first with tools/verify.py build.")
    process = subprocess.run([TESTS, "interop-images"], cwd=ROOT, check=True, stdout=subprocess.PIPE,
                             stdin=subprocess.DEVNULL, timeout=180)
    sys.stdout.buffer.write(process.stdout)
    sys.stdout.buffer.flush()
    return process.stdout


def outputs(report):
    paths = {}
    folder = None
    for line in report.splitlines():
        if not line.startswith(b"INTEROP"):
            continue
        result = re.fullmatch(rb"INTEROP  (interop-[0-9a-f]{32}) (transaction|siblings|local) ([0-9]+) ([A-F0-9]{64})", line)
        require(result is not None, "Invalid generated image marker")
        name, kind, length, digest = (value.decode("ascii") for value in result.groups())
        require(folder in (None, name) and kind not in paths, "Mixed or repeated test generation")
        folder = name
        require(length == str(LENGTHS[kind]), "Unexpected test image length")
        path = SCRATCH / name / (kind + ".apfs")
        ordinary(path)
        require(path.stat().st_nlink == 1 and path.is_file(), "Expected an ordinary test image")
        paths[kind] = path, digest
    require(paths.keys() == LENGTHS.keys(), "Missing interoperability image")
    return paths


def expected(kind):
    # None is a directory. Empty bytes are a zero-length regular file.
    if kind == "transaction":
        return {"Archive": None, "Archive/收件箱": None, "empty.txt": b"",
                "Archive/note.txt": b"checkpoint two\n",
                "Archive/收件箱/clip.bin": bytes((j * 31 + 3) % 251 for j in range(65539))}
    if kind == "siblings":
        items = {f"frame-{i:05d}.jpg": b"" for i in range(4096)}
        items["Archive"] = None
        for name, number, size in ((FILM, 16, 4103), (ALBUM, 17, 4131), (LAST, 18, 131), (FIRST, 19, 119),
                                   ("Archive/" + FIRST, 21, 3), ("Archive/" + LAST, 22, 13)):
            items[name] = bytes((19 * number + i) % 256 for i in range(size))
        return items
    require(kind == "local", "Unexpected image")
    items = {f"IMG_{i:06d}.jpg": b"" for i in range(6, 32768) if i not in (37, 500)}
    items.update({name: b"" for name in (FIRST, LAST, ALBUM, FILM, "旅行.jpg")})
    items["图" * 240] = b""
    items["z" * 234 + "📷.jpg"] = b""
    items["replacement.raw"] = bytes([7, 2, 9, 11, 16, 5, 4])
    return items


def check_directory(root, kind):
    remaining = expected(kind)
    total = len(remaining)
    seen = {root.identifier}
    folders = [(root, "")]
    hints = {
        "z" * 234 + "📷.jpg": b"APFSWIN1\x00\x21\x00\x00",
        "IMG_000006.jpg": b"APFSWIN1\x00\x20\x00\x00",
        "IMG_000007.jpg": b"APFSWIN1\x00\x01\x00\x00",
        "IMG_000008.jpg": b"APFSWIN2\x04\x00\x00\x00",
        "IMG_000009.jpg": b"APFSWIN2\x04\x21\x00\x00",
    }
    payload, lookups = 0, 0
    while folders:
        parent, prefix = folders.pop()
        for entry in parent.sub_file_entries:
            path = prefix + entry.name
            require(path in remaining, f"Unexpected or repeated path {path}")
            content = remaining.pop(path)
            require(entry.parent_identifier == parent.identifier and entry.identifier not in seen,
                    f"Wrong parent or duplicate file ID at {path}")
            seen.add(entry.identifier)
            if kind == "siblings":
                times = (entry.get_creation_time_as_integer(), entry.get_modification_time_as_integer(),
                         entry.get_inode_change_time_as_integer(), entry.get_access_time_as_integer())
                require(times == (STAMP, STAMP + 100, STAMP + 200, STAMP + 300), f"Time mismatch at {path}")
            if content is None:
                require(stat.S_ISDIR(entry.file_mode), f"Expected a directory at {path}")
                folders.append((entry, path + "/"))
            else:
                require(stat.S_ISREG(entry.file_mode) and entry.size == len(content), f"Wrong size or type at {path}")
                if kind == "local":
                    mode = 0o444 if path == "旅行.jpg" else 0o644
                    require(stat.S_IMODE(entry.file_mode) == mode, f"Wrong file permissions at {path}")
                    require(entry.number_of_extended_attributes == int(path in hints), f"Attribute count at {path}")
                    if path in hints:
                        hint = entry.get_extended_attribute_by_name("APFSReader.WindowsFileHints")
                        require(hint is not None and hint.size == 12 and
                                hint.read(12) == hints.pop(path),
                                f"Wrong Windows file hints at {path}")
                if content:
                    require(entry.read(len(content)) == content, f"Wrong file data at {path}")
                    payload += len(content)
            if content or len(entry.name) > 200 or entry.name in (FIRST, LAST, FILM, ALBUM, "旅行.jpg"):
                # A B-tree enumeration alone can miss a name lookup problem.
                found = parent.get_sub_file_entry_by_name(entry.name)
                require(found is not None and found.name == entry.name and found.identifier == entry.identifier,
                        f"Lookup disagrees with enumeration at {path}")
                if content:
                    require(found.read(len(content)) == content, f"Wrong lookup payload at {path}")
                lookups += 1
    require(not remaining, f"{len(remaining)} entries missing from {kind}")
    require(kind != "local" or not hints, "Expected Windows file hints missing")
    return total, payload, lookups


def verify(reader, report):
    for kind, (path, digest) in outputs(report).items():
        with path.open("rb") as source:
            data = source.read(LENGTHS[kind] + 1)
        require(len(data) == LENGTHS[kind] and hashlib.sha256(data).hexdigest().upper() == digest,
                "Generated image changed before independent readback")
        image = reader.container()
        with io.BytesIO(data) as stream:
            image.open_file_object(stream)
            try:
                require(image.size == len(data) and image.number_of_volumes == 1, f"Bad container in {kind}")
                volume = image.volumes[0]
                label = "Scale" if kind == "local" else "Windows 交换卷"
                require(volume.name == label and volume.root_directory.identifier == 2, f"Bad volume in {kind}")
                count, size, lookups = check_directory(volume.root_directory, kind)
            finally:
                image.close()
        print(f"PASS  {kind}  {count:,} entries, {size:,} payload bytes, {lookups} exact lookups")


if __name__ == "__main__":
    if os.name != "nt" or not sys.flags.isolated or len(sys.argv) != 1:
        raise SystemExit("Run on x64 Windows with python -I -B -X utf8 tools/check-interop.py")
    import pyfsapfs
    require(pyfsapfs.get_version() == "20261030", "Use the pinned optional reader in tools/interop-requirements.txt")
    print("Independent APFS reader", pyfsapfs.get_version(), flush=True)
    verify(pyfsapfs, generate())
