"""Independent large-file round trip. No user files, mounts or materialized image."""
from dataclasses import dataclass
import hashlib
import io
import os
from pathlib import Path
import struct
import subprocess
import sys
import threading

ROOT = Path(__file__).resolve().parents[1]
TESTS = ROOT / "tests/bin/Release/net10.0-windows/Apfs.Tests.exe"
SIZE = 64 << 30
WINDOW = 1 << 20


@dataclass(frozen=True)
class Fixture:
    mode: str
    magic: bytes
    volume: str
    name: str
    length: int
    digest: str


TRANSACTION = Fixture(
    "interop-wide-stream", b"APFS64v1", "APFS Video", "Footage.bin", 11_318_484_975,
    "13a41541ac69ff58d18d9be2227f0c4c81d262d978e4d7c825aeff6867a33a43",
)
PATCH = Fixture(
    "interop-patch-stream", b"APFSPT64", "APFS Video", "Footage.bin", TRANSACTION.length,
    "dfc549d41e2a42adbd5e3a66904fe8d50672b6c2b4735b091ef0c7095fb7dbb5",
)
IMPORT = Fixture(
    "interop-import-stream", b"APFSIM64", "Windows 交换卷", "full.bin", 11_318_484_975,
    "ecc89560d816c6d39f784f102e46a57d06195d6b9d46ede5d8ed0be946177c59",
)
LOCAL = Fixture(
    "interop-local-stream", b"APFSLD32", "Dense", "video.bin", (32 << 30) - 4096,
    "6ac9d5163d61aa70ee92d945f07d4ecedc49aa730466cf9308b5f9330e98e201",
)


def require(condition, detail):
    if not condition:
        raise ValueError(detail)


class Image(io.RawIOBase):
    """Only expose the generated image to the second reader."""

    def __init__(self, child, spec):
        super().__init__()
        self.child = child
        self.offset = self.requests = self.transferred = 0
        require(child.stdout.read(16) == struct.pack("<8sq", spec.magic, SIZE), "Missing test image")

    def seekable(self):
        return True

    def readable(self):
        return True

    def tell(self):
        return self.offset

    def seek(self, offset, whence=0):
        require(whence in (0, 1, 2), "Bad seek mode")
        position = (0, self.offset, SIZE)[whence] + offset
        require(0 <= position <= SIZE, "Seek outside the test image")
        self.offset = position
        return position

    def readinto(self, target):
        size = min(len(target), WINDOW, SIZE - self.offset)
        if not size:
            return 0
        self.child.stdin.write(struct.pack("<qi", self.offset, size))
        self.child.stdin.flush()
        data = self.child.stdout.read(size)
        require(len(data) == size, "Short response from image generator")
        target[:size] = data
        self.offset += size
        self.requests += 1
        self.transferred += size
        return size


def expected(spec, pattern, offset, count):
    size = len(pattern)
    first = offset // size
    end = (offset + count + size - 1) // size
    data = bytearray(pattern) * (end - first)
    for block in range(first, end):
        struct.pack_into("<Q", data, (block - first) * size, block * size)
    start = offset % size
    result = data[start:start + count]
    if spec == PATCH:
        for at, length, key in ((4294967291, 8198, 33), (8589934585, 131087, 34), (spec.length - 37, 37, 35)):
            lo = max(at, offset)
            hi = min(at + length, offset + count)
            if lo < hi:
                result[lo - offset:hi - offset] = bytes((i * 73 + key * 41) & 255 for i in range(lo - at, hi - at))
    return result


def payload(entry, spec):
    length = spec.length
    require(entry.name == spec.name and entry.identifier == 16 and entry.size == length, "Bad file record")
    # Start near EOF. Jump backwards across multiple 32-bit boundaries.
    probes = [length - 8193, 8 << 30, (1 << 32) - 1, 0, (10 << 30) + 3, (1 << 31) - 5, (8 << 30) - 7]
    if spec == LOCAL:
        # Pin the first seeded page without relying on a specific .NET
        # random generator in Python. Also pin the entire file below.
        pattern = entry.read_buffer_at_offset(65536, 0)
        require(len(pattern) == 65536 and hashlib.sha256(pattern).hexdigest() ==
                "223bf6a1641d7805eb10b45516e6095ae78b91f0e441dd0bf0b183c884df8d69",
                "Unexpected first local page")
        probes += [(16 << 30) - 7, (24 << 30) + 3, (31 << 30) - 1, length - 65537]
    else:
        page = 65536 if spec == IMPORT else 4096
        pattern = bytes(((i * 37 + 17) ^ (i >> 7)) & 255 for i in range(page))
        if spec == IMPORT:
            probes += [65536 - 5, (8 << 30) + 65536 - 4, length - 65537]
    if spec == PATCH:
        probes += [(4 << 30) - 11, (8 << 30) + 131070, length - 41]
    for start in probes:
        data = entry.read_buffer_at_offset(16385, start)
        require(data == expected(spec, pattern, start, min(16385, length - start)), f"Random read mismatch at {start}")
    entry.seek(-1, os.SEEK_END)
    require(entry.get_offset() == length - 1 and entry.read(2) == expected(spec, pattern, length - 1, 1) and
            entry.get_offset() == length and not entry.read(1), "Wrong file end")
    print(f"PASS  {len(probes)} random windows and EOF", flush=True)
    entry.seek(0, os.SEEK_SET)
    digest = hashlib.sha256()
    for start in range(0, length, WINDOW):
        data = entry.read(WINDOW)
        require(data == expected(spec, pattern, start, min(WINDOW, length - start)), f"Sequential read mismatch at {start}")
        digest.update(data)
        if (start + len(data)) % (8 << 30) == 0:
            print(f"CHECKED {start + len(data):,} bytes", flush=True)
    require(entry.get_offset() == length and not entry.read(1), "Unexpected data past EOF")
    require(digest.hexdigest() == spec.digest, "File differs from the fixed large-file fixture")
    return digest.hexdigest()


def verify(reader, stream, spec):
    image = reader.container()
    image.open_file_object(stream)
    try:
        require(image.size == SIZE and image.number_of_volumes == 1, "Bad container")
        volume = image.volumes[0]
        root = volume.root_directory
        require(volume.name == spec.volume and root.identifier == 2 and
                [entry.name for entry in root.sub_file_entries] == [spec.name], "Bad volume")
        entry = root.get_sub_file_entry_by_name(spec.name)
        require(entry is not None, "Exact lookup failed")
        return payload(entry, spec)
    finally:
        image.close()


def run(reader, spec):
    require(TESTS.is_file() and TESTS.resolve() == TESTS, "Build the Release tests first in a local checkout")
    for part in (TESTS, *TESTS.parents):
        require(not part.lstat().st_file_attributes & 0x441400, "Expected ordinary local files")
    require(os.environ.get("APFS_LAB_CHECKOUT", str(ROOT)) == str(ROOT), "Clear any stale APFS_LAB_CHECKOUT")
    env = dict(os.environ, APFS_BUILD_OFFLINE="1", APFS_LAB_CHECKOUT=str(ROOT))
    with subprocess.Popen([TESTS, spec.mode], cwd=ROOT, stdin=subprocess.PIPE, env=env,
                          stdout=subprocess.PIPE, creationflags=subprocess.CREATE_NO_WINDOW) as child:
        timer = threading.Timer(360 if spec in (TRANSACTION, PATCH) else 1500, child.kill)
        timer.start()
        try:
            raw = Image(child, spec)
            with io.BufferedReader(raw, buffer_size=128 << 10) as stream:
                digest = verify(reader, stream, spec)
            child.stdin.write(bytes(12))
            child.stdin.flush()
            require(child.wait(timeout=15) == 0 and child.stdout.read(1) == b"", "Image generator failed")
        finally:
            timer.cancel()
            timer.join()
            if child.poll() is None:
                child.kill()
    print(f"PASS  {spec.length:,} bytes, SHA-256 {digest}")
    print(f"Image reads  {raw.requests:,} calls, {raw.transferred:,} bytes")


if __name__ == "__main__":
    modes = {(): TRANSACTION, ("--local",): LOCAL, ("--imported",): IMPORT, ("--patched",): PATCH}
    if os.name != "nt" or not sys.flags.isolated or tuple(sys.argv[1:]) not in modes:
        raise SystemExit("Run on x64 Windows with python -I -B -X utf8 tools/check-wide-interop.py [--local | --imported | --patched]")
    import pyfsapfs
    require(pyfsapfs.get_version() == "20261030", "Use the pinned optional reader in tools/interop-requirements.txt")
    print("Independent APFS reader", pyfsapfs.get_version(), flush=True)
    run(pyfsapfs, modes[tuple(sys.argv[1:])])
