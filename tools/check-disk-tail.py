"""Verify synthetic GPT edits and their journals. No drive or mount is needed."""
from hashlib import sha256
from pathlib import Path
import re
import runpy
import stat
from struct import unpack_from
import sys


gpt = runpy.run_path(str(Path(__file__).with_name("check-gpt-interop.py")))
large = runpy.run_path(str(Path(__file__).with_name("check-large-revision.py")))
helpers = large["helpers"]
check, checksum = helpers["require"], large["checksum"]
PAD = gpt["PAD"]
TAIL = 1020 * PAD + 4096
FIRST = bytes((i * 73 + 31) & 255 for i in range(131089))
EDITED = FIRST[:65534] + b"done" + FIRST[65538:]


def transcript():
    check(not sys.stdin.isatty(), "Pipe the complete synthetic test report into this tool")
    data = sys.stdin.buffer.read(4097)
    lines = data.removeprefix(b"\xef\xbb\xbf").splitlines()
    check(len(data) <= 4096 and len(lines) == 3 and
          re.fullmatch(rb"PASS  [1-9][0-9]* partial copy band checks", lines[2]), "Incomplete test output")
    seen, sectors = set(), set()
    cases = []
    for row, marker in zip(lines[:2], (0, 199), strict=True):
        parsed = re.fullmatch(rb"FORMATTED-DISK  (disk-tail-[a-f0-9]{32}) (512|4096) ([0-9]{10})"
                              rb"((?: [0-9A-F]{64}){7})", row)
        check(parsed and int(parsed[3]) == TAIL, "Unexpected disk test or geometry")
        folder, sector, _, hashes = parsed.groups()
        check(folder not in seen and len(set(hashes.split())) == 7, "Repeated control or digest")
        seen.add(folder)
        sectors.add(sector)
        cases.append((folder.decode("ascii"), int(sector), TAIL, hashes.split(), marker))
    check(len(sectors) == 1, "Mixed sector sizes")
    return cases


def inspect(reader, stream, size, name, xid, label):
    stream.seek(0)
    header = stream.read(4096)
    check(len(header) == 4096 and header[32:36] == b"NXSB" and unpack_from("<Q", header, 16)[0] == xid and
          unpack_from("<IQ", header, 36) == (4096, size // 4096), "Checkpoint or capacity mismatch")
    stream.seek(0)
    image = reader.container()
    image.open_file_object(stream)
    try:
        check(image.size == size and image.number_of_volumes == 1, "Unexpected container")
        volume = image.volumes[0]
        root = volume.root_directory
        check(volume.name == label and root.identifier == 2 and
              root.number_of_sub_file_entries == int(xid > 1), "Unexpected volume or root")
        if xid > 1:
            active = name == "saved.img" and xid < 4
            path = "draft.bin" if active else "result.bin"
            expected = FIRST if active and xid == 2 else EDITED
            entry = next(iter(root.sub_file_entries))
            check(entry.name == path and entry.parent_identifier == 2 and entry.size == len(expected) and
                  entry.read(len(expected)) == expected, "Wrong name, size or content")
            direct = root.get_sub_file_entry_by_name(path)
            check(direct and direct.identifier == entry.identifier and
                  direct.read(len(expected)) == expected, "Lookup disagrees with the directory")
        return header[72:88], volume.identifier
    finally:
        image.close()


def history(reader, stream, size, name, versions, label):
    current = inspect(reader, stream, size, name, versions[-1], label)
    stream.seek(0)
    primary = stream.read(4096)
    count, base = unpack_from("<I4xQ", primary, 104)
    check(8 <= count <= 512 and base == 1 and checksum(primary) == int.from_bytes(primary[:8], "little"),
          "Unexpected descriptor ring")
    pages = [primary] + [stream.read(4096) for _ in range(count)]
    slots = [i for i in range(1, count + 1) if pages[i][32:36] == b"NXSB"]
    check(slots == [2 * v for v in versions], "Unexpected retained checkpoints")
    for slot, xid in zip(slots, versions, strict=True):
        header = pages[slot]
        for page in (pages[slot - 1], header):
            check(len(page) == 4096 and checksum(page) == int.from_bytes(page[:8], "little") and
                  unpack_from("<Q", page, 16)[0] == xid, "Bad checkpoint pair")
        if xid < versions[-1]:
            hidden = [i for n in slots if n > slot for i in (n - 1, n)]
            with large["Earlier"](stream, header, hidden) as old:
                check(inspect(reader, old, size, name, xid, label) == current, "Historical identity changed")
    return current


def digest(value):
    return value.hexdigest().upper().encode("ascii")


def verify(reader, folder, sector, size, hashes, marker):
    root = helpers["SCRATCH"] / folder
    helpers["ordinary"](root)
    check(root.is_dir(), "Missing test directory")
    paths = (("source.img", (1,), 0), ("saved.img", (2, 3, 4), 3), ("replay.img", (1, 2), 5))
    identities, guids = set(), set()
    journal = root / "saved.img.apfswork"
    helpers["ordinary"](journal)
    meta = journal.lstat()
    check(stat.S_ISREG(meta.st_mode) and meta.st_nlink == 1 and 4096 < meta.st_size < PAD and
          sha256(journal.read_bytes()).hexdigest().upper().encode() == hashes[2], "Wrong journal digest")
    for name, versions, index in paths:
        path = root / name
        helpers["ordinary"](path)
        meta = path.lstat()
        check(stat.S_ISREG(meta.st_mode) and meta.st_nlink == 1 and meta.st_size == size + 2 * PAD and
              meta.st_file_attributes & stat.FILE_ATTRIBUTE_SPARSE_FILE, "Expected sparse test image")
        with path.open("rb") as stream:
            front = stream.read(PAD)
            whole, part = sha256(front), sha256()
            for offset in range(0, size, PAD):
                count = min(PAD, size - offset)
                block = stream.read(count)
                check(len(block) == count, "Short partition read")
                whole.update(block)
                part.update(block)
            check(block[-4096:] == bytes(4095) + bytes([marker]), "Last APFS page changed")
            back = stream.read(PAD)
            whole.update(back)
            check(not stream.read(1) and [digest(whole), digest(part)] == hashes[index:index+2],
                  "Whole image or partition digest mismatch")
            guids.update(gpt["frame"](front, back, sector, size))
            gpt["reject_changes"](front, back, sector, size)
            view = gpt["Partition"](stream, size)
            identities.add(history(reader, view, size, name, versions, "Generated"))
    check(len(identities) == 1 and len(guids) == 6, "APFS identity changed or GPT IDs were reused")
    print(f"PASS  {sector} byte sectors, {size} APFS bytes, seven digests, three frames and six views")


def main():
    check(len(sys.argv) == 1 and sys.flags.isolated, "Run python -I -B -X utf8 tools/check-disk-tail.py")
    cases = transcript()
    import pyfsapfs
    check(pyfsapfs.get_version() == "20261030", "Use tools/interop-requirements.txt")
    for case in cases:
        verify(pyfsapfs, *case)


if __name__ == "__main__":
    main()
