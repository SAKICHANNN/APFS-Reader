"""Check generated sparse APFS revisions. No image or device path arguments."""
import io
from pathlib import Path
import re
import runpy
import struct
import sys

helpers = runpy.run_path(str(Path(__file__).resolve().with_name("check-tagged-edit.py")))
history, load, check = (helpers[key] for key in ("history", "load", "check"))
base = helpers["helpers"]
SIZE, PAGE = 4 << 20, 4096
TAGS = ("source", "patch", "zero", "span", "dense", "trim", "empty", "moved", "deleted")
NAME = "holes.bin"


def transcript():
    check(sys.argv[1:] in ([], ["--session"], ["--growth"], ["--capacity"]) and sys.flags.isolated and not sys.stdin.isatty(),
          "Pipe a hole test result to python -I -B -X utf8 tools/check-existing-holes.py [--session|--growth|--capacity]")
    if sys.argv[1:] == ["--session"]:
        pattern = rb"HOLESESSION  (hole-session-[0-9a-f]{32})((?: [0-9A-F]{64}){7})"
        ending = b"sparse callback checks"
    elif sys.argv[1:] == ["--capacity"]:
        pattern = rb"HOLECAP  (hole-capacity-[0-9a-f]{32})((?: [0-9A-F]{64}){4})"
        ending = b"sparse growth checks"
    elif sys.argv[1:] == ["--growth"]:
        pattern = rb"HOLEGROW  (hole-growth-[0-9a-f]{32})((?: [0-9A-F]{64}){4})"
        ending = b"sparse growth checks"
    else:
        pattern = rb"HOLES  (holes-[0-9a-f]{32})((?: [0-9A-F]{64}){9})"
        ending = b"native hole checks"
    data = sys.stdin.buffer.read(1025)
    lines = data.removeprefix(b"\xef\xbb\xbf").splitlines()
    check(len(data) <= 1024 and len(lines) == 2 and
          re.fullmatch(rb"PASS  [1-9][0-9]* " + ending, lines[1]), "Incomplete test")
    match = re.fullmatch(pattern, lines[0])
    check(match, "Unexpected sparse file report")
    return base["SCRATCH"] / match[1].decode("ascii"), match[2].split()


def expected(tag):
    def pattern(version, length):
        return bytes((73 * i + 41 * version) & 255 for i in range(length))
    if tag in ("large", "first", "last"):
        body = bytearray(SIZE - 13)
        body[17 * PAGE:18 * PAGE] = pattern(23, PAGE)
        backed = {17}
        if tag != "large":
            body[3 * PAGE + 1] = 91
            backed.add(3)
        if tag == "last":
            body[-1] = 77
            backed.add(1023)
        return bytes(body), backed
    if tag == "inherited":
        return pattern(11, 20 * PAGE + 29), set(range(21))
    if tag in ("prefix", "gap"):
        body = bytearray(48 * PAGE + 123)
        if tag == "gap":
            return bytes(body), set()
        body[:PAGE + 7] = pattern(11, PAGE + 7)
        body[32 * PAGE:32 * PAGE + 2] = b"IJ"
        return bytes(body), {0, 1, 16, 32}
    body = bytearray(37 * PAGE - 13)
    body[17 * PAGE:18 * PAGE] = pattern(23, PAGE)
    backed = {17}
    if tag == "patch":
        body[5 * PAGE - 1:5 * PAGE + 2] = b"IJK"
        backed.update((4, 5))
    elif tag == "span":
        body[17 * PAGE - 1:18 * PAGE + 1] = pattern(47, PAGE + 2)
        backed.update((16, 18))
    elif tag == "dense":
        return pattern(51, len(body)), set(range(37))
    elif tag in ("crossed", "grown"):
        body[65535:65538] = b"GHI"
        backed.update((15, 16))
        if tag == "grown":
            cut = 17 * PAGE + 5
            body[cut:] = bytes(len(body) - cut)
            body[131071:131073] = b"QR"
            body[-1] = 68
            backed.update((31, 32, 36))
    elif tag in ("trim", "all-hole"):
        return bytes(2 * PAGE + 31), set()
    elif tag == "empty":
        return b"", set()
    return bytes(body), backed


def inspect(reader, data, tag, xid, prior):
    check(len(data) == SIZE and data[32:36] == b"NXSB" and struct.unpack_from("<Q", data, 16)[0] == xid,
          "Unexpected sparse image header")
    name = "a.bin" if tag in ("moved", "grown", "all-hole", "last") else NAME
    missing = tag in ("deleted", "blank")
    entries = helpers["inventory"](reader, data, "Windows 交换卷", int(not missing))
    if missing:
        return {}
    body, backed = expected(tag)
    check(set(entries) == {name} and entries[name][:4] == (16, 2, 0o100644, {}) and
          entries[name][-2:] == (len(body), body), "Sparse file identity or bytes")
    physical = {}
    image = reader.container()
    with io.BytesIO(data) as stream:
        image.open_file_object(stream)
        try:
            item = image.volumes[0].root_directory.get_sub_file_entry_by_name(name)
            page = 0
            pages = (len(body) + PAGE - 1) // PAGE
            check(item.identifier == 16 and item.number_of_extents <= pages, "Sparse file lookup")
            for i in range(item.number_of_extents):
                offset, length, flags = item.get_extent(i)
                check(0 <= offset <= SIZE - length and 0 < length <= (pages - page) * PAGE and
                      offset % PAGE == length % PAGE == 0 and flags == 0, "Invalid extent")
                for j in range(0, length, PAGE):
                    if offset:
                        physical[page] = offset + j
                    page += 1
        finally:
            image.close()
    check(page == (len(body) + PAGE - 1) // PAGE and set(physical) == backed and
          len(set(physical.values())) == len(physical), "Unexpected data or hole allocation")
    if prior:
        for page, offset in physical.items():
            if page == 17 and tag not in ("dense", "span", "grown"):
                check(offset == prior[17], "Unchanged page moved")
            else:
                check(offset != prior[17], "Original page reused too early")
    return physical


def session(reader, folder, digests):
    names = ("source.apfs", "first.apfswork", "saved.apfs", "replay.apfs",
             "second.apfswork", "removed.apfs", "dropped.apfs")
    source, _, saved, replay, _, removed, dropped = (
        load(folder, name, digest) for name, digest in zip(names, digests, strict=True))
    original = inspect(reader, source, "source", 2, {})
    stored = {}
    for data, last, tags in (
        (saved, 4, ("source", "crossed", "grown")),
        (replay, 3, ("blank", "source", "grown")),
        (removed, 6, ("grown", "all-hole", "deleted")),
        (dropped, 5, ("crossed", "grown", "deleted")),
    ):
        with io.BytesIO(data) as stream:
            pairs = history["descriptor_pairs"](stream, SIZE, last)
            for xid, tag in zip(range(last - 2, last + 1), tags, strict=True):
                if xid == last:
                    mapping = inspect(reader, data, tag, xid, original)
                else:
                    hide = [n for t, (slot, _) in pairs.items() if t > xid for n in (slot - 1, slot)]
                    with history["Earlier"](stream, pairs[xid][1], hide) as view:
                        mapping = inspect(reader, view.read(SIZE), tag, xid, original)
                if tag == "source":
                    check(mapping == original, "Retained original mapping changed")
                if data is saved:
                    stored[tag] = mapping
                if data is removed or data is dropped:
                    check(tag not in stored or mapping == stored[tag], "Changed retained session pages")
    check(all(stored["grown"][n] == stored["crossed"][n] for n in (15, 16)),
          "Second flush moved unchanged pages")
    print("PASS  7 session hashes, 13 sparse file views, extent maps and contents")


def growth(reader, folder, digests, capacity):
    source, _, saved, replay = (load(folder, name, digest) for name, digest in zip(
        ("source.apfs", "saved.apfswork", "saved.apfs", "replay.apfs"), digests, strict=True))
    seed, one, two = ("large", "first", "last") if capacity else ("inherited", "prefix", "gap")
    original = inspect(reader, source, seed, 2, {})
    for image, latest in ((saved, 4), (replay, 3)):
        current = inspect(reader, image, two, latest, original if capacity else {})
        with io.BytesIO(image) as stream:
            pairs = history["descriptor_pairs"](stream, SIZE, latest)
            for xid in range(2, latest):
                hide = [n for t, (slot, _) in pairs.items() if t > xid for n in (slot - 1, slot)]
                with history["Earlier"](stream, pairs[xid][1], hide) as view:
                    result = inspect(reader, view.read(SIZE), seed if xid == 2 else one, xid, {})
                if xid == 2:
                    check(result == original, "Older file mapping changed")
                elif capacity:
                    check(all(current[n] == result[n] for n in (3, 17)), "Second flush moved a retained page")
                else:
                    check(result[0] == original[0] and set(result.values()) & set(original.values()) == {original[0]},
                          "Incorrect reuse of dense file pages")
    detail = "sparse capacity and retained pages" if capacity else "explicit zeros and implicit holes"
    print(f"PASS  4 growth hashes, 6 file views, {detail}")


def main():
    folder, digests = transcript()
    base["ordinary"](folder)
    import pyfsapfs
    check(pyfsapfs.get_version() == "20261030", "Use tools/interop-requirements.txt")
    if sys.argv[1:] in (["--growth"], ["--capacity"]):
        return growth(pyfsapfs, folder, digests, sys.argv[1] == "--capacity")
    if sys.argv[1:]:
        return session(pyfsapfs, folder, digests)
    original = {}
    for tag, digest in zip(TAGS, digests, strict=True):
        data = load(folder, tag + ".apfs", digest)
        if tag == "source":
            original = inspect(pyfsapfs, data, tag, 2, {})
            continue
        inspect(pyfsapfs, data, tag, 3, original)
        header = data[4 * PAGE:5 * PAGE]
        check(history["checksum"](header) == int.from_bytes(header[:8], "little"), "Earlier header checksum")
        with io.BytesIO(data) as stream, history["Earlier"](stream, header, (5, 6)) as view:
            check(inspect(pyfsapfs, view.read(SIZE), "source", 2, {}) == original,
                  "Earlier extent mapping changed")
    print("PASS  9 image hashes, 17 sparse file views, extent maps and contents")


if __name__ == "__main__":
    main()
