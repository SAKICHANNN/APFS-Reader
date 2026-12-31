"""Read only the existing-disk test's fixed files. No mounts or disk devices."""
from hashlib import sha256
import os
from pathlib import Path
import re
import runpy
import stat
import sys


HERE = Path(__file__).parent
GPT = runpy.run_path(str(HERE / "check-gpt-interop.py"))
APFS = runpy.run_path(str(HERE / "check-existing-interop.py"))
FILES = runpy.run_path(str(HERE / "check-interop.py"))
PAD, SIZE, check = GPT["PAD"], APFS["SIZE"], GPT["check"]
DISK = SIZE + 2 * PAD
DIGEST = r" ([A-F0-9]{64})"


def parse(report):
    check(len(report) <= 4096, "Long test transcript")
    lines = report.decode("utf-8-sig").splitlines()
    check(len(lines) == 5 and re.fullmatch(r"PASS  [1-9][0-9]* closed GPT revision checks", lines[-1]),
          "Expected the complete existing-disk transcript")
    for line, pair in zip(lines[:4], ("exact-512", "fold-512", "exact-4096", "fold-4096"), strict=True):
        row = re.fullmatch(r"DISK-INPUT  (existing-disk-[0-9a-f]{32}) " + pair + DIGEST * 7, line)
        check(row, "Invalid test row")
        yield row[1], pair, row.groups()[1:]


def read(path, digest, limit):
    FILES["ordinary"](path)
    info = path.lstat()
    check(stat.S_ISREG(info.st_mode) and info.st_nlink == 1 and 0 < info.st_size <= limit,
          "Unexpected test file")
    with path.open("rb") as stream:
        data = stream.read(limit + 1)
    check(len(data) == info.st_size and sha256(data).hexdigest() == digest.lower(), "File changed")
    return data


def prior(saved, original):
    # On just these pinned fixtures the fourth NXSB is in block eight.
    # Present it to the external reader using only bytes of the result.
    # Hide the fifth descriptor in RAM so a newest-version reader sees XID 4.
    old = saved[32768:36864]
    check(old == original[32768:36864] and old[32:36] == b"NXSB" and
          int.from_bytes(old[16:24], "little") == 4 and saved[8224:8228] == b"NXSB" and
          int.from_bytes(saved[8208:8216], "little") == 5, "Expected both retained descriptors")
    view = bytearray(saved)
    view[:4096] = old
    view[8192:12288] = bytes(4096)
    return bytes(view)


def contents(reader, label, original, saved):
    inventory = APFS["inventory"]
    before = inventory(reader, original, label, 44)
    check(inventory(reader, prior(saved, original), label, 44) == before, "Prior view changed")
    after = inventory(reader, saved, label, 45)
    note, renamed = after.pop("note"), after.pop("renamed")
    empty = before.pop("empty")
    check(renamed[:7] == empty[:7] and renamed[8:] == empty[8:] and empty[0] == 18, "Rename")
    payload = bytes((73 * i + 41 * 17) & 255 for i in range(65539))
    check(note[:4] == (66, 2, stat.S_IFREG | 0o644, {}) and note[8:] == (len(payload), payload), "New file")
    check(after["dir/file"] == after["hardlink"], "Hard link aliases disagree")
    for path in APFS["LINKS"]:
        old, new = before.pop(path), after.pop(path)
        body = bytearray(old[-1])
        body[5:8] = b"\x03\x02\x01"
        check(old[0] == 20 and new[:6] == old[:6] and new[8:] == (len(body), body), "Shared stream edit")
    check(after == before, "Unrelated catalog changes")
    check(APFS["fixture_inodes"](saved, 5)[66][2] == stat.S_IFREG | 0o644, "New native inode")
    return before[APFS["LZFSE"]][-1] is None


def verify(reader, report):
    rows = list(parse(report))
    check(len({row[0] for row in rows}) == 1, "Mixed test runs")
    root = FILES["SCRATCH"] / rows[0][0]
    for folder in (root.parent.parent, root.parent, root):
        FILES["ordinary"](folder)
        check(folder.is_dir(), "Expected test folder")
    ids = set()
    limited = False
    for _, pair, (source, inner, journal, edited, result, review, recovered) in rows:
        sector = int(pair.split("-")[1])
        label, baseline = APFS["CASES"]["folded" if pair.startswith("fold") else "sensitive"]
        check(inner.lower() == baseline, "Unknown APFS fixture")
        read(root / (pair + ".apfswork"), journal, SIZE)
        views = []
        material = f"APFS Reader disk recovery v1\n{source}\n{journal}\n{edited}\n".encode("ascii")
        check(sha256(material).hexdigest().upper() == review, "Wrong review ID")
        for suffix, whole, partition in ((".img", source, inner), ("-saved.img", result, edited),
                                         ("-review.img", recovered, edited)):
            raw = read(root / (pair + suffix), whole, DISK)
            check(len(raw) == DISK, "Wrong disk size")
            ids.update(GPT["frame"](raw[:PAD], raw[-PAD:], sector, SIZE))
            data = raw[PAD:-PAD]
            check(sha256(data).hexdigest() == partition.lower(), "Wrong APFS digest")
            views.append(data)
        check(views[0][72:88] == views[1][72:88], "APFS container UUID changed")
        check(views[1] == views[2] and result != recovered, "Reviewed partition or GPT identity changed")
        limited |= contents(reader, label, views[0], views[1])
    check(len(ids) == 24, "Repeated disk or partition ID")
    if limited:
        print("LIMIT  libfmos cannot decode the original LZFSE fork. Compared both stored attributes.")
    print("PASS  12 GPT images, 24 distinct GPT IDs, 4 journals, 4 review IDs, 12 APFS views and 4 native inode maps")


if __name__ == "__main__":
    if os.name != "nt" or not sys.flags.isolated or len(sys.argv) != 1 or sys.stdin.isatty():
        raise SystemExit("Pipe the existing-disk test output to python -I -B -X utf8 tools/check-existing-disk.py")
    import pyfsapfs
    check(pyfsapfs.get_version() == "20261030", "Use tools/interop-requirements.txt")
    verify(pyfsapfs, sys.stdin.buffer.read(4097))
