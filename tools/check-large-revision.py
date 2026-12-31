"""Check a completed large save or simulated session with libfsapfs. Never launches a host."""
import hashlib
from pathlib import Path
import re
import runpy
import stat
import sys

helpers = runpy.run_path(str(Path(__file__).with_name("check-interop.py")))
check = helpers["require"]
SIZES = (1 << 30, 4 << 30, 16 << 30)


def transcript():
    check(not sys.stdin.isatty(), "Pipe a successful synthetic large image test into this command")
    report = sys.stdin.buffer.read(4097)
    check(len(report) <= 4096, "Test report too large")
    lines = report.removeprefix(b"\xef\xbb\xbf").splitlines()
    check(6 <= len(lines) <= 32 and all(row.startswith(b"STEP  ") for row in lines[3:-2]),
          "Incomplete or mixed test output")
    result = re.fullmatch(rb"LARGE  (large-(?:copy|session)-[a-f0-9]{32}) ([0-9]{10,11}) ([0-9A-F]{64}) "
                          rb"([0-9A-F]{64}) ([0-9A-F]{64}) ([1-9][0-9]{0,8})", lines[-2])
    offset = re.fullmatch(rb"OFFSET  ([1-9][0-9]{0,9})", lines[1])
    check(result and offset, "Invalid large save result")
    folder, length, source, journal, saved, allocated = result.groups()
    session = folder.startswith(b"large-session-")
    label = b"session" if session else b"stored revision"
    check(re.fullmatch(rb"PASS  [1-9][0-9]* large " + label + b" checks", lines[-1]), "Missing completion")
    if session:
        phases = [b"CheckingSource", b"CheckingWorkspace", b"WritingImage", b"ReadingImage",
                  b"ComparingImage", b"Flushed", b"Drained"]
        check(re.fullmatch(rb"STEP  Budget [0-9]+ [0-9]+ [0-9]+", lines[3]) and
              lines[4:-2] == [b"STEP  " + phase for phase in phases], "Incomplete session")
    check(lines[0] == b"START  " + folder + b" " + length and
          re.fullmatch(b"ORIGINAL  " + source + rb" [1-9][0-9]{0,8}", lines[2]), "Mismatched source")
    size, start = int(length), int(offset[1])
    check(size in SIZES and size // 4 < start < size - 190017 and start % 4096 == 0 and
          int(allocated) < 256 << 20 and source != saved, "Unexpected size, offset or allocation")
    return folder.decode("ascii"), size, start, (source, journal, saved)


def body(seed, size):
    return bytes((73 * i + 41 * seed) & 255 for i in range(size))


def placement(entry, start, xid):
    # 190017 bytes occupy 47 pages. The edit starts on the last byte of
    # page 15 and ends four bytes into page 32, counting from zero.
    page, band = 4096, 4 << 20
    if xid == 4:
        check(entry.number_of_extents == 1 and entry.get_extent(0) == (start, 47 * page, 0),
              "Initial extent disagrees with the test receipt")
        return
    check(entry.number_of_extents == 3 and entry.get_extent(0) == (start, 15 * page, 0) and
          entry.get_extent(2) == (start + 33 * page, 14 * page, 0), "Moved or lost unchanged neighbors")
    offset, length, flags = entry.get_extent(1)
    check(length == 18 * page and flags == 0 and offset % page == 0 and
          offset // band == start // band == (offset + length - 1) // band and
          (offset + length <= start or offset >= start + 47 * page), "Unexpected replacement extent")
    print(f"EXTENT  {length} replacement bytes at {offset}, both original neighbors retained")


def inspect(reader, stream, size, start, xid):
    original = body(20, 190017)
    expected = {"source.bin": (16, original)}
    if xid >= 5:
        expected["source.bin"] = (16, original[:65535] + body(21, 65541) + original[131076:])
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
                placement(entry, start, xid)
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
    folder, size, start, digests = transcript()
    import pyfsapfs
    check(pyfsapfs.get_version() == "20261030", "Use tools/interop-requirements.txt")
    directory = helpers["SCRATCH"] / folder
    for part in (directory.parent.parent, directory.parent, directory):
        check(not part.lstat().st_file_attributes & 0x441400 and part.is_dir(), "Unexpected scratch directory")
        helpers["ordinary"](part)
    identities = []
    session = folder.startswith("large-session-")
    journal = "saved.apfs.apfswork" if session else "edits.apfswork"
    outputs = (("source.apfs", 4), (journal, 0), ("saved.apfs", 6 if session else 5))
    for (name, xid), digest in zip(outputs, digests, strict=True):
        path = directory / name
        info = path.lstat()
        check(stat.S_ISREG(info.st_mode) and not info.st_file_attributes & 0x441400 and info.st_nlink == 1 and
              (info.st_size == size and info.st_file_attributes & stat.FILE_ATTRIBUTE_SPARSE_FILE
               if xid else 0 < info.st_size < 1 << 20), "Unexpected output file")
        helpers["ordinary"](path)
        with path.open("rb") as stream:
            check(hashlib.file_digest(stream, "sha256").hexdigest().upper().encode() == digest, f"Wrong digest for {name}")
            if xid:
                identities.append(inspect(pyfsapfs, stream, size, start, xid))
    check(identities[0] == identities[1], "Changed container or volume UUID")
    print(f"PASS  {size >> 30} GiB, three digests, data at byte {start}, history bytes, IDs, lookups and hints")


if __name__ == "__main__":
    main()
