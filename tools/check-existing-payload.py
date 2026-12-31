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
# Closed set of generated image sizes and independent change limits.
PROFILES = ((1 << 30, 256 << 20), (4 << 30, 512 << 20), (16 << 30, 2 << 30))
LONG_FILE = (1536 << 20) + 12345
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


def sparse_window(start, size, final, portion):
    data = bytearray(size)
    marks = [(0, 87), (portion - 2, 17), (portion - 1, 63)]
    if final:
        marks.extend([(portion, 97), (portion + 1, 213), (2 * portion - 4096 - 1, 251)])
    for at, value in marks:
        if start <= at < start + size:
            data[at - start] = value
    return data


def transcript():
    check(len(sys.argv) == 1 and sys.flags.isolated and not sys.stdin.isatty(),
          "Pipe existing-payload output to python -I -B -X utf8 tools/check-existing-payload.py")
    raw = sys.stdin.buffer.read(1025)
    lines = raw.removeprefix(b"\xef\xbb\xbf").splitlines()
    cumulative = len(lines) == 9 and lines[4] == b"STEP  Combined 0"
    if cumulative:
        del lines[4]
    filled = rb"STEP  Filled [1-9][0-9]{5}" if cumulative else rb"STEP  Filled [1-9][0-9]{8,9}"
    check(len(raw) <= 1024 and len(lines) == 8 and lines[1] == b"STEP  Seeded" and
          re.fullmatch(filled, lines[2]) and
          lines[3:5] == [b"STEP  Flushed", b"STEP  Released"] and
          re.fullmatch(rb"USAGE  [0-9]+ [0-9]+ [0-9]+", lines[5]) and
          re.fullmatch(rb"PASS  [1-9][0-9]* stored payload checks", lines[7]), "Incomplete payload test")
    prefix = b"aggregate" if cumulative else b"payload"
    result = re.fullmatch(rb"PAYLOAD  (" + prefix + rb"-[0-9a-f]{32})((?: [0-9A-F]{64}){4})", lines[6])
    check(result, "Wrong payload case")
    for capacity, portion in PROFILES:
        if not cumulative and capacity == 16 << 30:
            portion = LONG_FILE
        final = 2 * portion - 4096 if cumulative else portion
        if lines[0] == b"START  " + result[1] + b" " + str(final).encode():
            stored = int(lines[2].split()[-1])
            saved, replay, working = map(int, lines[5].split()[1:])
            check(working > 0 and stored % 4096 == 0, "Invalid memory or journal usage")
            if cumulative:
                check(0 < saved < 48 << 20 and 0 < replay < 48 << 20 and 65536 < stored < 1 << 20,
                      "Invalid sparse usage")
            else:
                check(portion < saved <= capacity and portion < replay <= capacity and portion < stored < portion * 2,
                      "Missing stored payload")
            return helpers["SCRATCH"] / result[1].decode("ascii"), result[2].split(), cumulative, capacity, portion, stored
    raise ValueError("Unsupported payload length")


def sparse_map(entry, portion, final, capacity):
    # A local journal window stores the complete prefix through the
    # final edit. Gaps start at the next full APFS block boundary.
    want = [(4096, portion - WINDOW)]
    if final:
        want.append((portion + 4096, 2 * portion - WINDOW))
    check(0 < entry.number_of_extents <= 35, "Unexpected sparse extent count")
    logical = 0
    holes, physical = [], set()
    for index in range(entry.number_of_extents):
        start, length, flags = entry.get_extent(index)
        check(flags == 0 and 0 < length <= entry.size - logical and 0 <= start <= capacity - length and
              start % 4096 == length % 4096 == 0, "Invalid extent in sparse file")
        if start == 0:
            holes.append((logical, logical + length))
        else:
            check(length <= 33 * 4096, "Unexpected dense allocation")
            for page in range(start, start + length, 4096):
                check(page not in physical, "Duplicate physical page")
                physical.add(page)
        logical += length
    check(logical == entry.size and holes == want and len(physical) == (33 if final else 17),
          "Incorrect sparse APFS file mapping")


def inspect(reader, stream, xid, full, patched, cumulative, capacity, portion):
    stream.seek(0)
    nx = stream.read(4096)
    check(nx[32:36] == b"NXSB" and int.from_bytes(nx[16:24], "little") == xid, "Unexpected checkpoint")
    stream.seek(0)
    image = reader.container()
    image.open_file_object(stream)
    try:
        check(image.size == capacity and image.number_of_volumes == 1, "Wrong image layout")
        volume = image.volumes[0]
        root = volume.root_directory
        check(volume.name == "Generated" and root.identifier == 2 and
              root.number_of_sub_file_entries == int(xid > 1), "Unexpected volume or file count")
        if xid > 1:
            entry = root.get_sub_file_entry_by_name("data.bin")
            length = 2 * portion - 4096 if cumulative and patched else portion
            check(entry and entry.identifier == 16 and entry.parent_identifier == 2 and
                  entry.file_mode == 0o100644 and entry.size == (length if full else 0), "Unexpected file")
            if full:
                for at in range(0, length, WINDOW):
                    take = min(WINDOW, length - at)
                    data = sparse_window(at, take, patched, portion) if cumulative else expected(at // WINDOW, patched)[:take]
                    check(entry.read(take) == data, f"Wrong data at byte {at}")
                check(entry.get_offset() == length and not entry.read(1), "Unexpected data past EOF")
                if cumulative:
                    sparse_map(entry, portion, patched, capacity)
                    entry.seek(portion - 2)
                    seam = bytes([17, 63, 97, 213] if patched else [17, 63])
                else:
                    entry.seek(CROSSING - 2)
                    left = expected(CROSSING // WINDOW - 1, patched)
                    right = expected(CROSSING // WINDOW, patched)
                    seam = left[-2:] + right[:2]
                check(entry.read(4) == seam, "Wrong boundary after seek")
                if not cumulative and portion == LONG_FILE:
                    entry.seek(length - 17)
                    tail = expected(length // WINDOW, patched)[:length % WINDOW]
                    check(entry.read(18) == tail[-17:] and entry.get_offset() == length and not entry.read(1),
                          "Unexpected bytes at the end of the short final journal window")
                if cumulative and patched:
                    entry.seek(length - 1)
                    check(entry.get_offset() == length - 1 and entry.read(2) == bytes([251]) and
                          entry.get_offset() == length and not entry.read(1), "Wrong last byte after seek")
        return nx[72:88], volume.identifier
    finally:
        image.close()


def main():
    directory, digests, cumulative, capacity, portion, stored = transcript()
    maximum = (1 << 20) if cumulative else portion * 2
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
              (info.st_size == capacity and info.st_file_attributes & stat.FILE_ATTRIBUTE_SPARSE_FILE
               if xid else stored < info.st_size < maximum), "Unexpected payload file")
        with path.open("rb") as stream:
            check(hashlib.file_digest(stream, "sha256").hexdigest().upper().encode() == digest, "Digest mismatch")
            if xid:
                identities.append(inspect(pyfsapfs, stream, xid, xid > 1, xid > 1, cumulative, capacity, portion))
            if xid == 4:
                for old, header in history["checkpoints"](stream, capacity, xid).items():
                    if old == xid:
                        continue
                    with history["Earlier"](stream, header, range(2 * old + 1, 9)) as view:
                        identities.append(inspect(pyfsapfs, view, old, old > 2, False, cumulative, capacity, portion))
    check(len(identities) == 5 and all(value == identities[0] for value in identities), "APFS IDs changed")
    final = 2 * portion - 4096 if cumulative else portion
    print(f"PASS  {portion} bytes before, {final} after and on replay, five views, four digests and EOF")


if __name__ == "__main__":
    main()
