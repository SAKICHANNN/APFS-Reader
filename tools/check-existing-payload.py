"""Independently check the large journal payload from a synthetic test run."""
import hashlib
from pathlib import Path
import re
import runpy
import stat
import sys

here = Path(__file__).resolve()
helpers = runpy.run_path(str(here.with_name("check-interop.py")))
history = runpy.run_path(str(here.with_name("check-large-revision.py")))
check = helpers["require"]
CAPACITY = 1 << 30
LENGTH = 256 << 20
WINDOW = 1 << 16
CROSSING = 128 << 20
PATTERN = bytes((i * 73 + j) & 255 for j in range(256) for i in range(256)) * 2


def expected(window, patched):
    index = 256 * ((41 * window + 17 * (window >> 8)) & 255)
    data = PATTERN[index:index + WINDOW]
    if patched:
        if window == CROSSING // WINDOW - 1:
            return data[:-2] + bytes([17, 63])
        if window == CROSSING // WINDOW:
            return bytes([97, 213]) + data[2:]
    return data


def transcript():
    check(len(sys.argv) == 1 and sys.flags.isolated and not sys.stdin.isatty(),
          "Pipe existing-payload output to python -I -B -X utf8 tools/check-existing-payload.py")
    raw = sys.stdin.buffer.read(1025)
    lines = raw.removeprefix(b"\xef\xbb\xbf").splitlines()
    check(len(raw) <= 1024 and len(lines) == 8 and lines[1] == b"STEP  Seeded" and
          re.fullmatch(rb"STEP  Filled [1-9][0-9]{8}", lines[2]) and
          lines[3:5] == [b"STEP  Flushed", b"STEP  Released"] and
          re.fullmatch(rb"USAGE  [0-9]+ [0-9]+ [0-9]+", lines[5]) and
          re.fullmatch(rb"PASS  [1-9][0-9]* stored payload checks", lines[7]), "Incomplete payload test")
    result = re.fullmatch(rb"PAYLOAD  (payload-[0-9a-f]{32})((?: [0-9A-F]{64}){4})", lines[6])
    check(result and lines[0] == b"START  " + result[1] + b" " + str(LENGTH).encode(), "Wrong payload case")
    return helpers["SCRATCH"] / result[1].decode("ascii"), result[2].split()


def inspect(reader, stream, xid, full, patched):
    stream.seek(0)
    nx = stream.read(4096)
    check(nx[32:36] == b"NXSB" and int.from_bytes(nx[16:24], "little") == xid, "Unexpected checkpoint")
    stream.seek(0)
    image = reader.container()
    image.open_file_object(stream)
    try:
        check(image.size == CAPACITY and image.number_of_volumes == 1, "Wrong image layout")
        volume = image.volumes[0]
        root = volume.root_directory
        check(volume.name == "Generated" and root.identifier == 2 and
              root.number_of_sub_file_entries == int(xid > 1), "Unexpected volume or file count")
        if xid > 1:
            entry = root.get_sub_file_entry_by_name("data.bin")
            check(entry and entry.identifier == 16 and entry.parent_identifier == 2 and
                  entry.file_mode == 0o100644 and entry.size == (LENGTH if full else 0), "Unexpected file")
            if full:
                for index in range(LENGTH // WINDOW):
                    check(entry.read(WINDOW) == expected(index, patched), f"Wrong data at byte {index * WINDOW}")
                check(entry.get_offset() == LENGTH and not entry.read(1), "Unexpected data past EOF")
                entry.seek(CROSSING - 2)
                left = expected(CROSSING // WINDOW - 1, patched)
                right = expected(CROSSING // WINDOW, patched)
                check(entry.read(4) == left[-2:] + right[:2], "Wrong boundary after seek")
        return nx[72:88], volume.identifier
    finally:
        image.close()


def main():
    directory, digests = transcript()
    helpers["ordinary"](directory)
    import pyfsapfs
    check(pyfsapfs.get_version() == "20261030", "Use tools/interop-requirements.txt")
    names = (("source.apfs", 1), ("saved.apfs.apfswork", 0), ("saved.apfs", 4), ("replay.apfs", 2))
    identities = []
    for (leaf, xid), digest in zip(names, digests, strict=True):
        path = directory / leaf
        helpers["ordinary"](path)
        info = path.lstat()
        check(stat.S_ISREG(info.st_mode) and info.st_nlink == 1 and
              (info.st_size == CAPACITY and info.st_file_attributes & stat.FILE_ATTRIBUTE_SPARSE_FILE
               if xid else LENGTH < info.st_size < LENGTH * 2), "Unexpected payload file")
        with path.open("rb") as stream:
            check(hashlib.file_digest(stream, "sha256").hexdigest().upper().encode() == digest, "Digest mismatch")
            if xid:
                identities.append(inspect(pyfsapfs, stream, xid, xid > 1, xid > 1))
            if xid == 4:
                for old, header in history["checkpoints"](stream, CAPACITY, xid).items():
                    if old == xid:
                        continue
                    with history["Earlier"](stream, header, range(2 * old + 1, 9)) as view:
                        identities.append(inspect(pyfsapfs, view, old, old > 2, False))
    check(len(identities) == 5 and all(value == identities[0] for value in identities), "APFS IDs changed")
    print(f"PASS  {LENGTH} bytes before and after the patch and after replay, five views, four digests and EOF")


if __name__ == "__main__":
    main()
