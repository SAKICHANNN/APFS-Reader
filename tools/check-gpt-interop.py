"""Check newly generated GPT files with an independent APFS reader. No mounts."""
from contextlib import ExitStack
from hashlib import sha256
import os
from pathlib import Path
import re
import runpy
from struct import unpack_from
import subprocess
import sys
from uuid import UUID
from zlib import crc32


PAD = 1 << 20
PROFILES = {192: "gpt-sparse-stage", 4096: "gpt-wide", 16384: "gpt-wide-16", 65536: "gpt-wide-64"}
APFS = UUID("7c3457ef-0000-11aa-aa11-00306543ecac")


def check(ok, message):
    if not ok:
        raise ValueError(message)


def frame(front, back, sec, size):
    """Verify both complete padding regions and return the disk and partition IDs."""
    check(len(front) == len(back) == PAD and sec in (512, 4096) and
          4 << 20 <= size <= 64 << 30 and size % 4096 == 0, "Unexpected disk geometry")
    last, tables = (size + 2 * PAD) // sec - 1, 16384 // sec
    cylinder, track = divmod(last, 255 * 63)
    head, index = divmod(track, 63)
    chs = b"\xff" * 3 if cylinder > 1023 else bytes((head, (index + 1) | ((cylinder >> 8) << 6), cylinder & 255))
    check(front[:446] == bytes(446) and front[446:454] == b"\0\0\2\0\xee" + chs and
          unpack_from("<II", front, 454) == (1, last) and
          front[462:sec] == bytes(48) + b"\x55\xaa" + bytes(sec - 512), "Protective MBR mismatch")
    entries = front[2*sec:2*sec+16384]
    check(entries == back[-sec-16384:-sec] and not any(memoryview(front)[(tables+2)*sec:]) and
          not any(memoryview(back)[:-(tables+1)*sec]), "GPT tables or alignment space disagree")
    kind, part, first, final, flags, name = unpack_from("<16s16sQQQ72s", entries)
    partition = UUID(bytes_le=part)
    check(UUID(bytes_le=kind) == APFS and partition.int and partition != APFS and
          first * sec == PAD and (final + 1) * sec == PAD + size and not flags and
          name == "APFS".encode("utf-16le") + bytes(64) and not any(entries[128:]), "Invalid APFS entry")
    ids = set()
    for header, here, other, table in ((front[sec:2*sec], 1, last, 2), (back[-sec:], last, 1, last-tables)):
        sig, rev, n, crc, reserved, at, alt, start, stop, uid, pos, count, length, array_crc = unpack_from(
            "<8sIIIIQQQQ16sQIII", header)
        check((sig, rev, n, reserved, at, alt, start, stop, pos, count, length) ==
              (b"EFI PART", 65536, 92, 0, here, other, tables+2, last-tables-1, table, 128, 128),
              "GPT header mismatch")
        check(not any(header[92:]) and crc32(header[:16] + bytes(4) + header[20:92]) == crc and
              crc32(entries) == array_crc, "GPT header or table checksum mismatch")
        ids.add(UUID(bytes_le=uid))
    check(len(ids) == 1, "Primary and backup disk IDs disagree")
    disk = ids.pop()
    check(disk.int and disk not in (APFS, partition), "Invalid or reused disk ID")
    return disk, partition


def reject_changes(front, back, sec, size):
    # Mutate only private memory. Some of these regions are outside all
    # checksums, so a header CRC check alone cannot detect the changes.
    offsets = ((0, 451), (0, sec + 16), (0, sec * 2 + 32), (0, PAD - 1),
               (1, 0), (1, PAD - sec - 1), (1, PAD - sec + 16))
    pair = bytearray(front), bytearray(back)
    for side, offset in offsets:
        pair[side][offset] ^= 1
        try:
            frame(*pair, sec, size)
        except ValueError:
            continue
        finally:
            pair[side][offset] ^= 1
        raise RuntimeError("Modified GPT region was accepted")


class Partition:
    """Restrict the second implementation to the APFS extent of a pinned file."""

    def __init__(self, stream, size):
        self.stream, self.size = stream, size
        self.seek(0)

    def tell(self):
        return self.stream.tell() - PAD

    def seek(self, offset, whence=0):
        check(whence in (0, 1, 2), "Invalid seek mode")
        at = (0, self.tell(), self.size)[whence] + offset
        check(0 <= at <= self.size, "Seek outside the partition")
        return self.stream.seek(PAD + at) - PAD

    def read(self, length):
        check(0 <= length <= 8 * PAD, "Unbounded reader request")
        length = min(length, self.size - self.tell())
        data = self.stream.read(length)
        check(len(data) == length, "Short partition read")
        return data

    def readinto(self, dest):
        data = self.read(len(dest))
        dest[:len(data)] = data
        return len(data)


def payload(root, mib):
    if mib == 192:
        check({e.name for e in root.sub_file_entries} == {"目录", "empty.txt"}, "Wrong directory listing")
        check(root.get_sub_file_entry_by_name("empty.txt").size == 0, "Missing empty file")
        folder = root.get_sub_file_entry_by_name("目录")
        check([e.name for e in folder.sub_file_entries] == ["改名.raw"], "Stale filename after rename")
        item = folder.get_sub_file_entry_by_name("改名.raw")
        check(item.size == 17 and item.read(17) == bytes((i * 37 + 3) % 251 for i in range(17)),
              "Renamed and shortened file changed")
        return item.size

    check([e.name for e in root.sub_file_entries] == ["large.bin"], "Unexpected volume contents")
    item = root.get_sub_file_entry_by_name("large.bin")
    size = {4096: 12_271, 16384: 2_827_255_791, 65536: 11_318_484_975}[mib]
    check(item.size == size, "Incorrect large file length")
    # Derive the expected bytes from the file offset, independently of the
    # disk layout. Each three-byte marker straddles a chunk boundary.
    markers = {0: 91, size-1: 63}
    for position in (1 << 31, 1 << 32, 1 << 33):
        if position < size:
            for delta in (-1, 0, 1):
                markers[position + delta] = (49 if position == 1 << 31 else 63) + delta
    blank = bytes(PAD)
    for at in range(0, size, PAD):
        expected = blank[:min(PAD, size - at)]
        for offset, value in markers.items():
            if at <= offset < at + len(expected):
                i = offset - at
                expected = expected[:i] + bytes([value]) + expected[i+1:]
        check(item.read(len(expected)) == expected, f"File bytes disagree in the window starting at {at}")
    return size


def verify(stream, sec, mib, whole, inner, reader):
    size = mib * PAD
    disk, apfs = sha256(), sha256()
    front = stream.read(PAD)
    disk.update(front)
    chunk = bytearray(PAD)
    for _ in range(mib):
        check(stream.readinto(chunk) == PAD, "Short image read")
        disk.update(chunk)
        apfs.update(chunk)
    del chunk
    back = stream.read(PAD)
    disk.update(back)
    check(not stream.read(1) and disk.hexdigest().upper() == whole and apfs.hexdigest().upper() == inner,
          "Unexpected logical size, disk hash or partition hash")
    identities = frame(front, back, sec, size)
    reject_changes(front, back, sec, size)
    del front, back
    image = reader.container()
    image.open_file_object(Partition(stream, size))
    try:
        check(image.size == size and image.number_of_volumes == 1, "Unexpected APFS container")
        volume = image.volumes[0]
        check(volume.name == "相册 Lab" and volume.root_directory.identifier == 2, "Unexpected APFS volume")
        length = payload(volume.root_directory, mib)
    finally:
        image.close()
    print(f"PASS  {sec}-byte sectors, {size+2*PAD:,} disk bytes and {length:,} payload bytes", flush=True)
    return identities


def parse(report):
    folders = re.findall(rb"^PARTITION  (partition-[0-9a-f]{32})\r?$", report, re.MULTILINE)
    rows = [re.fullmatch(rb"GPT  (512|4096) ([A-F0-9]{64}) ([A-F0-9]{64})(?: allocated [0-9]+)?", line)
            for line in report.splitlines() if line.startswith(b"GPT")]
    check(len(folders) == 1 and len(rows) == 2 and all(rows), "Missing or ambiguous generation report")
    check([row[1] for row in rows] == [b"512", b"4096"] and rows[0][3] == rows[1][3] and
          len({rows[0][2], rows[1][2], rows[0][3]}) == 3, "Wrong sector pair or digest relationship")
    return folders[0].decode("ascii"), [(int(row[1]), row[2].decode(), row[3].decode()) for row in rows]


def readback(host, mib, report, reader):
    name, pairs = parse(report)
    folder = host["ART"] / "scratch" / name
    identities = set()
    pin = host["pin"]
    with ExitStack() as held:
        for parent in (host["ROOT"], host["ART"], folder.parent, folder):
            pin(held, parent, True)
        for sec, whole, inner in pairs:
            prefix = "sparse" if mib == 192 else "wide"
            path = folder / f"{prefix}-{sec}.img"
            pin(held, path)
            check(path.stat().st_size == (mib + 2) * PAD, "Incorrect image length")
            with path.open("rb") as stream:
                identities.update(verify(stream, sec, mib, whole, inner, reader))
    check(len(identities) == 4, "Repeated disk or partition identity")


def main():
    if (os.name != "nt" or not sys.flags.isolated or len(sys.argv) > 2 or
            len(sys.argv) == 2 and sys.argv[1] not in {str(size) for size in PROFILES}):
        raise SystemExit("Run python -I -B -X utf8 tools/check-gpt-interop.py [192|4096|16384|65536]")
    import pyfsapfs
    check(pyfsapfs.get_version() == "20261030", "Use the pinned reader in tools/interop-requirements.txt")
    mib = int(sys.argv[1]) if len(sys.argv) == 2 else 192
    host = runpy.run_path(str(Path(__file__).with_name("check-workspace-host.py")))
    root = host["ROOT"]
    tests = root / "tests/bin/Release/net10.0-windows/Apfs.Tests.exe"
    env = os.environ.copy()
    env.update(APFS_BUILD_OFFLINE="1", APFS_LAB_CHECKOUT=str(root))
    with ExitStack() as held:
        host["pin"](held, tests)
        run = subprocess.run([tests, PROFILES[mib]], cwd=root, env=env, check=True, stdin=subprocess.DEVNULL,
                             stdout=subprocess.PIPE, timeout=3600)
    sys.stdout.buffer.write(run.stdout)
    sys.stdout.buffer.flush()
    readback(host, mib, run.stdout, pyfsapfs)


if __name__ == "__main__":
    main()
