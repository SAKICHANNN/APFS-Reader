"""Check the generated existing-tags report. Never open a user-supplied image path."""
import hashlib
import io
from pathlib import Path
import plistlib
import re
import runpy
import stat
import struct
import sys

here = Path(__file__).resolve()
helpers = runpy.run_path(str(here.with_name("check-interop.py")))
check = helpers["require"]
inventory = runpy.run_path(str(here.with_name("check-existing-interop.py")))["inventory"]
history = runpy.run_path(str(here.with_name("check-large-revision.py")))
SIZE = 4 << 20
TAG = "com.apple.metadata:_kMDItemUserTags"


def transcript():
    check(len(sys.argv) == 1 and sys.flags.isolated and not sys.stdin.isatty(),
          "Pipe the existing-tags report to python -I -B -X utf8 tools/check-tagged-edit.py")
    output = sys.stdin.buffer.read(1025)
    lines = output.removeprefix(b"\xef\xbb\xbf").splitlines()
    check(len(output) <= 1024 and len(lines) == 3 and
          re.fullmatch(rb"PASS  [1-9][0-9]* retained Finder tag checks", lines[-1]), "Incomplete test")
    names, cases = set(), {}
    for line in lines[:2]:
        match = re.fullmatch(rb"TAGS  (finder-tags-[0-9a-f]{32}) (xml|binary) 2((?: [0-9A-F]{64}){4})", line)
        check(match, "Unexpected tag report")
        folder, kind, digests = match.groups()
        names.add(folder.decode("ascii"))
        cases[kind.decode("ascii")] = digests.split()
    check(len(names) == 1 and len(cases) == 2, "Repeated or mixed tag reports")
    return helpers["SCRATCH"] / names.pop(), cases


def load(directory, name, digest):
    path = directory / name
    helpers["ordinary"](path)
    info = path.lstat()
    check(stat.S_ISREG(info.st_mode) and info.st_nlink == 1 and 0 < info.st_size <= SIZE, "Invalid test file")
    with path.open("rb") as stream:
        data = stream.read(SIZE + 1)
    check(len(data) == info.st_size and hashlib.sha256(data).hexdigest().upper().encode() == digest,
          "Test file changed")
    return data


def inspect(reader, data, kind, xid, moved, written):
    check(len(data) == SIZE and data[32:36] == b"NXSB" and struct.unpack_from("<Q", data, 16)[0] == xid,
          "Unexpected APFS header")
    records = inventory(reader, data, "Windows 交换卷", 2)
    labels = {}
    for path, row in records.items():
        directory = row[0] == 16
        name = ("photos" if moved else "folder") if directory else ("film.bin" if moved else "folder/item")
        check(path == name and row[:3] == ((16, 2, 0o40755) if directory else (17, 2 if moved else 16, 0o100644)),
              "Unexpected tagged path or owner")
        check(set(row[3]) == {TAG}, "Unexpected metadata")
        raw = labels[row[0]] = row[3][TAG]
        expected = ["Folder\n5"] if directory else ["Ice\n4", "旅行\n2"]
        check(raw.startswith(b"bplist00") == ((kind == "binary") != directory) and
              plistlib.loads(raw) == expected, "Unexpected tag format or value")
        if not directory:
            body = bytes((73 * i + 41 * 31) & 255 for i in range(65539)) if written else b"\1\2\3"
            check(row[-2:] == (len(body), body), "Changed or incomplete file contents")
    check(set(labels) == {16, 17}, "Missing labels")
    return labels


def main():
    folder, cases = transcript()
    helpers["ordinary"](folder)
    import pyfsapfs
    check(pyfsapfs.get_version() == "20261030", "Use tools/interop-requirements.txt")
    for kind, digests in cases.items():
        leaves = ("-source.apfs", ".apfswork", "-saved.apfs", "-replayed.apfs")
        source, _, saved, replay = (load(folder, kind + leaf, digest)
                                    for leaf, digest in zip(leaves, digests, strict=True))
        original = inspect(pyfsapfs, source, kind, 2, False, False)
        check(inspect(pyfsapfs, saved, kind, 4, True, True) == original, "Tag bytes changed on release")
        check(inspect(pyfsapfs, replay, kind, 3, True, True) == original, "Tag bytes changed on replay")
        for xid in (2, 3):
            slot = 2 * xid
            header = saved[slot * 4096:(slot + 1) * 4096]
            check(history["checksum"](header) == int.from_bytes(header[:8], "little"), "Earlier header checksum")
            with io.BytesIO(saved) as stream, history["Earlier"](stream, header, range(slot + 1, 9)) as view:
                check(inspect(pyfsapfs, view.read(SIZE), kind, xid, False, xid == 3) == original,
                      "Changed tags in retained history")
        print(f"PASS  {kind} file tags, folder tags, five views, four hashes and exact attribute bytes")


if __name__ == "__main__":
    main()
