"""Compare APFS catalog and physical records of the synthetic range test."""
import io
from pathlib import Path
import re
import runpy
import sys

here = Path(__file__).resolve()
helpers = runpy.run_path(str(here.with_name("check-tagged-edit.py")))
native = runpy.run_path(str(here.with_name("native-apfs-cow.py")))
check, load, base = (helpers[k] for k in ("check", "load", "helpers"))
get, records, checked = (native[k] for k in ("get", "records", "checked"))
PAGE, MASK = 4096, (1 << 60) - 1
CASES = ("catalog", "reference", "crossed", "permuted")


def transcript():
    check(len(sys.argv) == 1 and sys.flags.isolated and not sys.stdin.isatty(),
          "Pipe an existing-ranges result to python -I -B -X utf8 tools/check-existing-ranges.py")
    output = sys.stdin.buffer.read(2049)
    lines = output.removeprefix(b"\xef\xbb\xbf").splitlines()
    check(len(output) <= 2048 and len(lines) == 5 and
          re.fullmatch(rb"PASS  [1-9][0-9]* independent extent checks", lines[-1]), "Incomplete range test")
    folders, digests = set(), []
    for line, case in zip(lines[:4], CASES, strict=True):
        match = re.fullmatch(rb"RANGE  (ranges-[0-9a-f]{32}) ([a-z]+)((?: [0-9A-F]{64}){3})", line)
        check(match and match[2].decode("ascii") == case, "Unexpected range report")
        folders.add(match[1].decode("ascii"))
        digests.append(match[3].split())
    check(len(folders) == 1, "Mixed test runs")
    return base["SCRATCH"] / folders.pop(), digests


def ownership(data, xid):
    # Resolve the one volume through its current object map. Each test
    # uses a single leaf for each tree. No scanning for orphaned roots.
    def physical(page, kind, subtype=0):
        return checked(data, page, xid, kind | 0x40000000, page, subtype)

    oid = get(data, 184)
    index = physical(get(data, 160), 11)
    root = physical(get(index, 48), 2, 11)
    mapping = list(records(root))
    check(len(mapping) == 1 and native["unpack"](mapping[0][0], 0, "QQ") == (oid, xid), "Wrong volume map")
    volume = checked(data, get(mapping[0][1], 8), xid, 13, oid)
    check(volume[32:36] == b"APSB", "Volume header")
    refs = physical(get(volume, 144), 2, 15)
    owners, lengths = {}, []
    for key, value, _, _ in records(refs):
        first, length, owner = get(key, 0) & MASK, get(value, 0) & MASK, get(value, 8)
        check(get(key, 0) >> 60 == 2 and get(value, 0) >> 60 == 1 and get(value, 16, "I") == 1 and
              0 < first <= 1024 - length and 0 < length <= 8 and owner in (16, 17), "Reference shape")
        if owner == 16:
            lengths.append(length)
        for page in range(first, first + length):
            check(page not in owners, "Duplicate owner")
            owners[page] = owner
    return owners, lengths


def contents(case, action):
    def pattern(version, length):
        return bytes((73 * i + 41 * version) & 255 for i in range(length))
    order = (5, 6, 7, 0, 1, 2, 3, 4) if case == "permuted" else range(8)
    data = bytearray().join(pattern(61 + i, PAGE) for i in order)
    if action == "-patch":
        data[2 * PAGE - 1:5 * PAGE + 1] = pattern(111, 3 * PAGE + 2)
    return bytes(data)


def inspect(reader, data, case, action):
    xid = 3 if action else 2
    check(len(data) == 4 << 20 and data[32:36] == b"NXSB" and get(data, 16) == xid and
          native["checksum"](data[:PAGE]) == get(data, 0), "Wrong range image")
    owners, lengths = ownership(data, xid)
    expected = {"neighbor.bin": (17, bytes((3, 1, 4)))}
    if action != "-remove":
        expected["file.bin"] = (16, contents(case, action))
    entries = helpers["inventory"](reader, data, "Windows 交换卷", len(expected))
    check(set(entries) == set(expected), "Directory membership")
    image = reader.container()
    mapped = {}
    with io.BytesIO(data) as stream:
        image.open_file_object(stream)
        try:
            for name, (number, want) in expected.items():
                row = entries[name]
                check(row[:4] == (number, 2, 0o100644, {}) and row[-2:] == (len(want), want),
                      "Changed bytes or identity")
                item = image.volumes[0].root_directory.get_sub_file_entry_by_name(name)
                check(item.identifier == number and 0 < item.number_of_extents <= 8, "Extent lookup")
                pages = []
                for i in range(item.number_of_extents):
                    start, size, flags = item.get_extent(i)
                    check(flags == 0 and 0 < start <= len(data) - size and 0 < size <= 8 * PAGE and
                          start % PAGE == size % PAGE == 0, "Bad extent")
                    for block in range(start // PAGE, (start + size) // PAGE):
                        check(owners.pop(block, None) == number, "No exclusive owner of this page")
                        pages.append(block)
                check(len(pages) == (len(want) + PAGE - 1) // PAGE, "Incorrect logical coverage")
                mapped[number] = pages
        finally:
            image.close()
    check(not owners, "Unmapped physical ownership")
    if not action:
        first = mapped[17][0] - 8
        order = [5, 6, 7, 0, 1, 2, 3, 4] if case == "permuted" else list(range(8))
        check(mapped[16] == [first + i for i in order] and lengths == ([8] if case == "catalog" else [3, 4, 1]),
              "Unexpected starting layout")
    return mapped


def main():
    folder, groups = transcript()
    base["ordinary"](folder)
    import pyfsapfs
    check(pyfsapfs.get_version() == "20261030", "Use tools/interop-requirements.txt")
    for case, group in zip(CASES, groups, strict=True):
        original = None
        for action, digest in zip(("", "-patch", "-remove"), group, strict=True):
            data = load(folder, case + action + ".apfs", digest)
            mapped = inspect(pyfsapfs, data, case, action)
            if not action:
                original = mapped
                continue
            check(mapped[17] == original[17], "Moved neighbor")
            if action == "-patch":
                for i, page in enumerate(mapped[16]):
                    check(page not in original[16] if 1 <= i <= 5 else page == original[16][i],
                          "Reused a live page or moved an unchanged page")
            with io.BytesIO(data) as stream:
                header = helpers["history"]["checkpoints"](stream, len(data), 3)[2]
                with helpers["history"]["Earlier"](stream, header, (5, 6)) as view:
                    check(inspect(pyfsapfs, view.read(len(data)), case, "") == original,
                          "Retained page owners changed")
    print("PASS  12 range digests, 20 views, physical references, names, bytes and neighbor identity")


if __name__ == "__main__":
    main()
