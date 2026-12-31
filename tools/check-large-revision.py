"""Check a completed large save or simulated session with libfsapfs. Never launches a host."""
import hashlib
import io
from pathlib import Path
import re
import runpy
import stat
import struct
import sys

helpers = runpy.run_path(str(Path(__file__).with_name("check-interop.py")))
check = helpers["require"]
checksum = runpy.run_path(str(Path(__file__).with_name("native-apfs-cow.py")))["checksum"]
SIZES = (1 << 30, 4 << 30, 16 << 30, 64 << 30)
LIMITS = {192: 8, 512: 12, 1024: 20, 4096: 35, 16384: 98, 65536: 280}


def transcript():
    check(not sys.stdin.isatty(), "Pipe a successful synthetic large image test into this command")
    report = sys.stdin.buffer.read(4097)
    check(len(report) <= 4096, "Test report too large")
    lines = report.removeprefix(b"\xef\xbb\xbf").splitlines()
    disk = None
    if len(lines) >= 7 and lines[-2].startswith(b"DISK  "):
        disk = re.fullmatch(rb"DISK  (512|4096) ([A-F0-9]{64}) ([A-F0-9]{64})", lines.pop(-2))
        check(disk and disk[2] != disk[3], "Invalid disk report")
    check(6 <= len(lines) <= 32 and all(row.startswith(b"STEP  ") for row in lines[3:-2]),
          "Incomplete or mixed test output")
    result = re.fullmatch(rb"LARGE  (large-(?:copy|session|disk|disk-session)-[a-f0-9]{32}) ([0-9]{9,11}) ([0-9A-F]{64}) "
                          rb"([0-9A-F]{64}) ([0-9A-F]{64}) ([1-9][0-9]{0,8})", lines[-2])
    offset = re.fullmatch(rb"OFFSET  ([1-9][0-9]{0,10})", lines[1])
    check(result and offset, "Invalid large save result")
    folder, length, source, journal, saved, allocated = result.groups()
    session = folder.startswith((b"large-session-", b"large-disk-session-"))
    check(folder.startswith(b"large-disk-") == bool(disk), "Missing or unexpected GPT hashes")
    label = (b"disk session" if session else b"disk") if disk else b"session" if session else b"stored revision"
    check(re.fullmatch(rb"PASS  [1-9][0-9]* large " + label + b" checks", lines[-1]), "Missing completion")
    if session:
        phases = [b"CheckingSource", b"CheckingWorkspace", b"WritingImage", b"ReadingImage",
                  b"ComparingImage", b"Flushed", b"Drained"]
        check(re.fullmatch(rb"STEP  Budget [0-9]+ [0-9]+ [0-9]+", lines[3]) and
              lines[4:-2] == [b"STEP  " + phase for phase in phases], "Incomplete session")
    check(lines[0] == b"START  " + folder + b" " + length and
          re.fullmatch(b"ORIGINAL  " + source + rb" [1-9][0-9]{0,8}", lines[2]), "Mismatched source")
    size, start = int(length), int(offset[1])
    allowed = tuple(mib << 20 for mib in LIMITS) if disk else SIZES
    check(size in allowed and size // 4 < start < size - 190017 and start % 4096 == 0 and
          int(allocated) < 256 << 20 and source != saved, "Unexpected size, offset or allocation")
    if session and disk:
        seed, minimum, edit = map(int, lines[3].split()[2:])
        mib = 1 << 20
        ceiling = {192: 128, 512: 128, 1024: 256, 4096: 512, 16384: 2048, 65536: 2048}
        apfs_seed = seed - 2 * mib
        growth = min(size - apfs_seed, edit + 8 * mib)
        log = edit + 4096 * (2 + edit // 65536)
        check(0 < apfs_seed <= size and apfs_seed % (4 * mib) == 0 and
              int(lines[2].split()[-1]) <= seed and edit == ceiling[size // mib] * mib and
              minimum == seed + growth + log + 146 * mib, "Unexpected disk session budget")
    return folder.decode("ascii"), size, start, (source, journal, saved), disk


def body(seed, size):
    return bytes((73 * i + 41 * seed) & 255 for i in range(size))


class Earlier(io.RawIOBase):
    """Select an earlier checkpoint in memory without altering the file.

    The second reader discovers newer descriptors even with an old primary.
    Expose the selected stored superblock at zero and hide only subsequent
    descriptor pairs. Leave object maps, allocation data and files untouched.
    """

    def __init__(self, source, header, hidden):
        check(isinstance(header, bytes) and len(header) == 4096 and header[32:36] == b"NXSB",
              "An earlier view needs a complete stored superblock page")
        self.source = source
        self.pages = {0: header, **{block: bytes(4096) for block in hidden}}
        source.seek(0)

    def seekable(self):
        return True

    def readable(self):
        return True

    def tell(self):
        return self.source.tell()

    def seek(self, offset, whence=0):
        return self.source.seek(offset, whence)

    def readinto(self, dest):
        pos = self.tell()
        length = self.source.readinto(dest)
        for block, page in self.pages.items():
            start = block * 4096
            lo, hi = max(pos, start), min(pos + length, start + 4096)
            if lo < hi:
                dest[lo - pos:hi - pos] = page[lo - start:hi - start]
        return length


def descriptor_pairs(stream, size, last):
    # Only these synthetic layouts and their first six transactions. Nothing
    # here implements a general APFS recovery or checkpoint selection policy.
    stream.seek(0)
    primary = stream.read(4096)
    # The small sparse-file lab reuses this descriptor layout. Keep
    # the large disk command's allowed report sizes unchanged.
    limit = 8 if size == 4 << 20 else LIMITS[size >> 20]
    check(len(primary) == 4096 and checksum(primary) == int.from_bytes(primary[:8], "little") and
          primary[32:36] == b"NXSB" and int.from_bytes(primary[16:24], "little") == last and
          struct.unpack_from("<I4xQ", primary, 104) == (limit, 1), "Unexpected primary or descriptor area")
    pages = [primary] + [stream.read(4096) for _ in range(limit)]
    versions = range(last - 2, last + 1)
    slots = {xid: 2 + (2 * xid - 2) % limit for xid in versions}
    check([i for i, page in enumerate(pages) if i and page[32:36] == b"NXSB"] ==
          sorted(slots.values()), "Unexpected retained checkpoints")
    for xid in versions:
        slot = slots[xid]
        nx, mapping = pages[slot], pages[slot - 1]
        for page, oid, kind in ((nx, 1, 0x80000001), (mapping, slot - 1, 0x4000000c)):
            check(len(page) == 4096 and checksum(page) == int.from_bytes(page[:8], "little") and
                  struct.unpack_from("<QQII", page, 8) == (oid, xid, kind, 0), "Invalid descriptor pair")
        check(nx[72:88] == primary[72:88] and nx[104:128] == primary[104:128] and
              struct.unpack_from("<II", nx, 136) == (slot - 2, 2), "Mismatched descriptor identity or position")
    return {xid: (slot, pages[slot]) for xid, slot in slots.items()}


def checkpoints(stream, size, last):
    """Keep the raw NXSB page interface for file-content verifiers."""
    return {xid: page for xid, (_, page) in descriptor_pairs(stream, size, last).items()}


def read_history(reader, stream, size, start, last):
    headers = descriptor_pairs(stream, size, last)
    # Check the unmodified file first. A redirected read cannot establish
    # whether the independent library opens the current version directly.
    current = inspect(reader, stream, size, start, last, last)
    for xid, (_, header) in headers.items():
        if xid < last:
            newer = [n for version, (slot, _) in headers.items() if version > xid for n in (slot - 1, slot)]
            with Earlier(stream, header, newer) as view:
                check(inspect(reader, view, size, start, xid, last) == current, "Changed historical identity")
    print("HISTORY  " + ", ".join(map(str, headers)))
    return current


def placement(entry, start, xid, size):
    # 190017 bytes occupy 47 pages. The edit starts on the last byte of
    # page 15 and ends four bytes into page 32, counting from zero.
    page, band = 4096, 4 << 20
    if xid < 4:
        offset, length, flags = entry.get_extent(0)
        check(entry.number_of_extents == 1 and 0 < offset < start and offset % page == 0 and
              length == 47 * page and flags == 0, "Unexpected earlier data extent")
        return
    if xid == 4:
        check(entry.number_of_extents == 1 and entry.get_extent(0) == (start, 47 * page, 0),
              "Initial extent disagrees with the test receipt")
        return
    check(entry.number_of_extents == 3 and entry.get_extent(0) == (start, 15 * page, 0) and
          entry.get_extent(2) == (start + 33 * page, 14 * page, 0), "Moved or lost unchanged neighbors")
    offset, length, flags = entry.get_extent(1)
    # The small, lightly populated profiles allocate from the first
    # available pages. Only images over 512 MiB prefer the old data band.
    expected_band = start // band if size > 512 << 20 else 0
    check(length == 18 * page and flags == 0 and offset > 0 and offset % page == 0 and
          offset // band == expected_band == (offset + length - 1) // band and
          (offset + length <= start or offset >= start + 47 * page), "Unexpected replacement extent")
    print(f"EXTENT  {length} replacement bytes at {offset}, both original neighbors retained")


def inspect(reader, stream, size, start, xid, last):
    original = body(20, 190017)
    expected = {"source.bin": (16, original)}
    if xid >= 5:
        expected["source.bin"] = (16, original[:65535] + body(21, 65541) + original[131076:])
    if xid == last and last >= 5:
        expected["note"] = (17, body(22, 919))
    stream.seek(0)
    header = stream.read(4096)
    check(header[32:36] == b"NXSB" and int.from_bytes(header[16:24], "little") == xid, "Unexpected primary")
    stream.seek(start)
    check(stream.read(len(original)) == original, "Earlier physical data changed")
    stream.seek(-1, 2)
    check(stream.read(1) == b"\xc7", "Lost trailing free-space marker")
    stream.seek(0)
    image = reader.container()
    image.open_file_object(stream)
    try:
        check(image.size == size and image.number_of_volumes == 1, "Unexpected container")
        volume = image.volumes[0]
        root = volume.root_directory
        check(volume.name == "Large example" and root.identifier == 2 and
              root.number_of_sub_file_entries == len(expected), "Unexpected volume")
        for entry in root.sub_file_entries:
            check(entry.name in expected, "Unexpected or repeated entry")
            identifier, data = expected.pop(entry.name)
            check(entry.identifier == identifier and entry.parent_identifier == 2 and entry.file_mode == 0o100644
                  and entry.size == len(data) and entry.read(len(data)) == data, "Unexpected file record or contents")
            found = root.get_sub_file_entry_by_name(entry.name)
            check(found and found.identifier == identifier and found.read(len(data)) == data, "Lookup mismatch")
            check(entry.number_of_extended_attributes == int(identifier == 17), "Wrong attribute count")
            if identifier == 16:
                placement(entry, start, xid, size)
            else:
                hint = entry.get_extended_attribute_by_name("APFSReader.WindowsFileHints")
                check(hint and hint.size == 12 and hint.read(12) == b"APFSWIN1\x00\x20\x00\x00",
                      "Wrong NotContentIndexed hint")
        check(not expected, "Missing entries")
        return header[72:88], volume.identifier
    finally:
        image.close()


def main():
    check(len(sys.argv) == 1, "Only accepts test output on stdin")
    folder, size, start, digests, disk = transcript()
    import pyfsapfs
    check(pyfsapfs.get_version() == "20261030", "Use tools/interop-requirements.txt")
    directory = helpers["SCRATCH"] / folder
    for part in (directory.parent.parent, directory.parent, directory):
        check(not part.lstat().st_file_attributes & 0x441400 and part.is_dir(), "Unexpected scratch directory")
        helpers["ordinary"](part)
    identities, guids = [], set()
    session = folder.startswith(("large-session-", "large-disk-session-"))
    suffix = ".img" if disk else ".apfs"
    journal = "saved" + suffix + ".apfswork" if session else "edits.apfswork"
    outputs = (("source" + suffix, 4), (journal, 0), ("saved" + suffix, 6 if session else 5))
    pad = 1 << 20
    stored = size + 2 * pad if disk else size
    for (name, xid), digest in zip(outputs, digests, strict=True):
        path = directory / name
        info = path.lstat()
        check(stat.S_ISREG(info.st_mode) and not info.st_file_attributes & 0x441400 and info.st_nlink == 1 and
              (info.st_size == stored and info.st_file_attributes & stat.FILE_ATTRIBUTE_SPARSE_FILE
               if xid else 0 < info.st_size < 1 << 20), "Unexpected output file")
        helpers["ordinary"](path)
        with path.open("rb") as stream:
            view = stream
            if disk and xid:
                gpt = runpy.run_path(str(Path(__file__).with_name("check-gpt-interop.py")))
                whole, part = hashlib.sha256(), hashlib.sha256()
                front = stream.read(pad)
                whole.update(front)
                for _ in range(size // pad):
                    band = stream.read(pad)
                    check(len(band) == pad, "Short partition read")
                    whole.update(band)
                    part.update(band)
                back = stream.read(pad)
                whole.update(back)
                guids.update(gpt["frame"](front, back, int(disk[1]), size))
                check(whole.hexdigest().upper().encode() == disk[2 if xid == 4 else 3], "Wrong disk digest")
                view = gpt["Partition"](stream, size)
            else:
                part = hashlib.file_digest(stream, "sha256")
            check(part.hexdigest().upper().encode() == digest, f"Wrong digest for {name}")
            if xid:
                identities.append(read_history(pyfsapfs, view, size, start, xid))
    check(identities[0] == identities[1], "Changed container or volume UUID")
    if disk:
        check(len(guids) == 4, "Reused GPT identity")
        print(f"PASS  {size >> 20} MiB, five digests, both GPT frames, six views, IDs, lookups and hints")
    else:
        print(f"PASS  {size >> 30} GiB, three digests, data at byte {start}, six views, IDs, lookups and hints")


if __name__ == "__main__":
    main()
