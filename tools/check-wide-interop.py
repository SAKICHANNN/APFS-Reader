"""Independent large-file round trip. No user files, mounts or materialized image."""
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
LENGTH = 11_318_484_975
EXPECTED_SHA256 = "13a41541ac69ff58d18d9be2227f0c4c81d262d978e4d7c825aeff6867a33a43"
BLOCK = 4096
WINDOW = 1 << 20
PATTERN = bytes(((i * 37 + 17) ^ (i >> 7)) & 255 for i in range(BLOCK))


def require(condition, detail):
    if not condition:
        raise ValueError(detail)


class Image(io.RawIOBase):
    """Only expose the generated image to the second reader."""

    def __init__(self, child):
        super().__init__()
        self.child = child
        self.offset = self.requests = self.transferred = 0
        require(child.stdout.read(16) == struct.pack("<8sq", b"APFS64v1", SIZE), "Missing test image")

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


def expected(offset, count):
    first = offset // BLOCK
    end = (offset + count + BLOCK - 1) // BLOCK
    data = bytearray(PATTERN * (end - first))
    for block in range(first, end):
        struct.pack_into("<Q", data, (block - first) * BLOCK, block * BLOCK)
    start = offset % BLOCK
    return data[start:start + count]


def payload(entry):
    require(entry.name == "Footage.bin" and entry.identifier == 16 and entry.size == LENGTH, "Bad file record")
    # Start near EOF. Jump backwards across multiple 32-bit boundaries.
    probes = [LENGTH - 8193, 8 << 30, (1 << 32) - 1, 0, (10 << 30) + 3, (1 << 31) - 5, (8 << 30) - 7]
    for start in probes:
        data = entry.read_buffer_at_offset(16385, start)
        require(data == expected(start, min(16385, LENGTH - start)), f"Random read mismatch at {start}")
    entry.seek(-1, os.SEEK_END)
    require(entry.get_offset() == LENGTH - 1 and entry.read(2) == expected(LENGTH - 1, 1) and
            entry.get_offset() == LENGTH and not entry.read(1), "Wrong file end")
    print(f"PASS  {len(probes)} random windows and EOF", flush=True)
    entry.seek(0, os.SEEK_SET)
    digest = hashlib.sha256()
    for start in range(0, LENGTH, WINDOW):
        data = entry.read(WINDOW)
        require(data == expected(start, min(WINDOW, LENGTH - start)), f"Sequential read mismatch at {start}")
        digest.update(data)
    require(entry.get_offset() == LENGTH and not entry.read(1), "Unexpected data past EOF")
    require(digest.hexdigest() == EXPECTED_SHA256, "File differs from the fixed large-file fixture")
    return digest.hexdigest()


def verify(reader, stream):
    image = reader.container()
    image.open_file_object(stream)
    try:
        require(image.size == SIZE and image.number_of_volumes == 1, "Bad container")
        volume = image.volumes[0]
        root = volume.root_directory
        require(volume.name == "APFS Video" and root.identifier == 2 and
                [entry.name for entry in root.sub_file_entries] == ["Footage.bin"], "Bad volume")
        entry = root.get_sub_file_entry_by_name("Footage.bin")
        require(entry is not None, "Exact lookup failed")
        return payload(entry)
    finally:
        image.close()


def run(reader):
    require(TESTS.is_file() and TESTS.resolve() == TESTS, "Build the Release tests first in a local checkout")
    for part in (TESTS, *TESTS.parents):
        require(not part.lstat().st_file_attributes & 0x441400, "Expected ordinary local files")
    with subprocess.Popen([TESTS, "interop-wide-stream"], cwd=ROOT, stdin=subprocess.PIPE,
                          stdout=subprocess.PIPE, creationflags=subprocess.CREATE_NO_WINDOW) as child:
        timer = threading.Timer(360, child.kill)
        timer.start()
        try:
            raw = Image(child)
            with io.BufferedReader(raw, buffer_size=128 << 10) as stream:
                digest = verify(reader, stream)
            child.stdin.write(bytes(12))
            child.stdin.flush()
            require(child.wait(timeout=15) == 0 and child.stdout.read(1) == b"", "Image generator failed")
        finally:
            timer.cancel()
            timer.join()
            if child.poll() is None:
                child.kill()
    print(f"PASS  {LENGTH:,} bytes, SHA-256 {digest}")
    print(f"Image reads  {raw.requests:,} calls, {raw.transferred:,} bytes")


if __name__ == "__main__":
    if os.name != "nt" or not sys.flags.isolated or len(sys.argv) != 1:
        raise SystemExit("Run on x64 Windows with python -I -B -X utf8 tools/check-wide-interop.py")
    import pyfsapfs
    require(pyfsapfs.get_version() == "20261030", "Use the pinned optional reader in tools/interop-requirements.txt")
    print("Independent APFS reader", pyfsapfs.get_version(), flush=True)
    run(pyfsapfs)
