"""Offline CLI regression for explicit Bzip2 and XZ UDIF sets over the pinned timeline.

Run with an optional build or packaged apfs.exe. No input image argument, device
discovery, mounting or copying. Retain this run's small fixtures under scratch.
"""
import argparse
import bz2
from hashlib import sha256
import json
import lzma
from pathlib import Path
import plistlib
import runpy
from struct import pack, unpack_from
import subprocess as sp
from types import SimpleNamespace
from uuid import UUID, uuid4
from zlib import crc32

base = SimpleNamespace(**runpy.run_path(str(Path(__file__).with_name("segment-sample.py"))))
require = base.require
SCRATCH = base.ROOT / "artifacts/scratch"
OUT = SCRATCH / ("more-segments-" + uuid4().hex)
CONTAINER = "10dc214c-f376-4e71-b82f-0560800a2664"
VOLUME = "15f1069c-a7a1-4a8d-87a2-e35d22626d64"
DIARY = "旅行手记/海岸日记.txt"
NOW = "da1c6af1650118ffe4606fc3a6708d1107f7df3bf402cd1b5e9d3ee796a27577"
THEN = "04439de27bec7a9a070a76eee3814ccc22b748d50840dca06a573583a5bdc8aa"
TAGS = {"Bzip2": 0x80000006, "XZ": 0x80000008}
SPLIT = 128 * 4096  # metadata and previous edition, then current file data
LIMIT = 64 * 1024


def encode(codec, disk):
    def compress(data):
        if codec == "Bzip2":
            return bz2.compress(data, compresslevel=1)
        return lzma.compress(data, format=lzma.FORMAT_XZ, check=lzma.CHECK_CRC32, preset=1)

    first, last = compress(disk[:SPLIT]), compress(disk[SPLIT:])
    require(1024 < len(first) and len(last) > 1 and len(first)+len(last) < LIMIT, "Encoded size")
    return first, last


def wrap(codec, chunks, disk, split, bad_table=False):
    first, last = chunks
    data = first + last
    sectors = base.SIZE // 512
    pivot = SPLIT // 512
    runs = (pack(">II4Q", TAGS[codec], 0, 0, pivot, 0, len(first))
            + pack(">II4Q", TAGS[codec], 0, pivot, sectors-pivot, len(first), len(last))
            + pack(">II4Q", 0xffffffff, 0, sectors, 0, len(data), 0))
    field = bytearray(base.checksum(disk))
    if bad_table:
        field[8] ^= 1  # recalculate master below, leaving all stored payload CRCs valid
    master = base.checksum(field[8:12])
    table = pack(">4sI3QII24x", b"mish", 1, 0, sectors, 0, 8192, 0) + field + pack(">I", 3) + runs
    name = f"Synthetic APFS {codec}"
    entry = dict(Attributes="0x0050", CFName=name, Name=name, ID="-1", Data=table)
    # Same first two cuts in both sets. A swapped second file thus has the
    # correct ordinal, length, start, master and payload CRC but the wrong ID.
    cuts = [0, 512, 1024, len(first)+len(last)//2, len(data)] if split else [0, len(data)]
    identity = sha256(bytes([len(cuts)]) + data).digest()[:16]
    parts = []
    for index, (start, end) in enumerate(zip(cuts, cuts[1:])):
        payload = data[start:end]
        xml = plistlib.dumps({"resource-fork": {"blkx": [entry]} if index == 0 else {}})
        header = pack(">4sIII5QII16s", b"koly", 4, 512, 1, start, 0, len(payload),
                      0, 0, index+1, len(cuts)-1, identity)
        footer = (header + base.checksum(payload) + pack(">QQ120x", len(payload), len(xml))
                  + master + pack(">IQ12x", 1, sectors))
        parts.append(payload + xml + footer)
    return parts


def verify(codec, files):
    """Independently unpack the serialized map, reassemble and decode with bounded output."""
    fork = bytearray()
    records, cuts = [], []
    for i, part in enumerate(files, 1):
        footer = part[-512:]
        start, offset, size, _, _, number, count = unpack_from(">5QII", footer, 16)
        require((start, offset, number, count) == (len(fork), 0, i, len(files)), "Member order")
        require(0 < size < len(part)-512 and len(part) < LIMIT, "Member bounds")
        payload = part[:size]
        crc = crc32(payload)
        require(base.crc_field(footer, 80) == crc, "Data CRC")
        if i == 1:
            identity = footer[64:80]
            table, = plistlib.loads(part[size:-512])["resource-fork"]["blkx"]
            descriptor = table["Data"]
        else:
            cuts.append(start)
        require(footer[64:80] == identity and base.crc_field(footer, 352) == crc32(descriptor[72:76]),
                "Set identity and master CRC")
        fork.extend(payload)
        records.append(dict(number=i, storedBytes=len(part), dataBytes=size,
                            storedSha256=sha256(part).hexdigest(), dataCrc32=crc))

    logical = sha256()
    consumed = covered = crc = 0
    for i in range(2):
        kind, flags, sector, count, start, size = unpack_from(">II4Q", descriptor, 204+40*i)
        length = count*512
        require((kind, flags, sector*512, start) == (TAGS[codec], 0, covered, consumed)
                and 0 < length <= base.SIZE-covered and 0 < size <= len(fork)-start, "Compressed run")
        if cuts:
            require(sum(start < cut < start+size for cut in cuts) == (2 if i == 0 else 1), "Crossing")
        decoder = (bz2.BZ2Decompressor() if codec == "Bzip2" else
                   lzma.LZMADecompressor(format=lzma.FORMAT_XZ, memlimit=16 << 20))
        chunk = decoder.decompress(fork[start:start+size], max_length=length+1)
        require(decoder.eof and not decoder.unused_data and len(chunk) == length, "Compression framing")
        logical.update(chunk)
        crc = crc32(chunk, crc)
        consumed += size
        covered += length
    require(crc == base.crc_field(descriptor, 64) and consumed == len(fork), "Table CRC and coverage")
    require(covered == base.SIZE and logical.hexdigest() == base.DIGEST, "Complete APFS SHA-256")
    return identity.hex(), records


def save(label, files, written):
    paths = []
    for i, data in enumerate(files, 1):
        path = OUT / (label + (".dmg" if i == 1 else f".{i:03}.dmgpart"))
        require(base.check_path(OUT, folder=True) and len(written) < 24 and 512 < len(data) < LIMIT,
                "Fixture bounds")
        with path.open("xb") as stream:
            stream.write(data)
        require(base.read(path, len(data)) == data, "New fixture differs")
        written[path] = data
        paths.append(path)
    return paths


def call(exe, paths, command, *options, code=0, error=None):
    source = ["--image", paths[0], *(x for path in paths[1:] for x in ("--segment", path))]
    proc = sp.run([exe, command, *source, *options, "--json", "--quiet"], cwd=OUT, stdin=sp.DEVNULL,
                  capture_output=True, timeout=45, creationflags=getattr(sp, "CREATE_NO_WINDOW", 0))
    stderr = proc.stderr.decode("utf-8", "replace")[:400]
    require(proc.returncode == code, f"{paths[0].name} {command} expected {code}, got {proc.returncode}: {stderr}")
    require(len(proc.stdout) <= 256*1024 and (code not in (1, 2) or not proc.stdout), "Unexpected CLI output")
    if error:
        require(error in stderr, f"Wrong rejection: {stderr}")
    return [json.loads(line) for line in proc.stdout.splitlines()]


def image(exe, paths, files, codec=None):
    stored = b"".join(files)
    pin = sha256(stored).hexdigest()
    row, = call(exe, paths, "image-check", "--expected", pin, "--logical", base.DIGEST)
    result = row["result"]
    split = len(paths) > 1
    require(row["type"] == "image-check" and row["logicalMatches"] and row["storedMatches"]
            and row["storedScope"] == ("ordered-segments-v1" if split else "file"), "Image scopes")
    require((result["storedBytes"], result["storedSha256"]) == (len(stored), pin)
            and (result["logicalBytes"], result["logicalSha256"]) == (base.SIZE, base.DIGEST), "Image digests")
    dmg = result["dmg"]
    if codec:
        identity, records = verify(codec, files)
        require(result["storedCrcVerified"] and result["logicalBytesWithCrc"] == base.SIZE
                and result["tablesVerified"] == dmg["tablesWithCrc"] == dmg["tables"] == 1
                and dmg["masterVerified"] and dmg["ranges"] == 2 and dmg["encodings"] == [codec], "UDIF checks")
        require(dmg["segmentCount"] == len(paths) and result["segments"] == (records if split else []),
                "Per-file SHA and CRC")
        if split:
            require(dmg["segmentId"] == identity, "Segment ID")
    else:
        require(dmg is None and pin == base.DIGEST, "Raw control")
    return dmg


def view(exe, paths, dmg):
    container, volume = call(exe, paths, "inspect")
    require(container.pop("imageInfo") == dmg and container["id"] == CONTAINER and volume["uuid"] == VOLUME
            and container["selected"] == 20 and [p["xid"] for p in container["checkpoints"]] == [20, 16],
            "APFS identity and checkpoints")
    tree = call(exe, paths, "tree", "--recursive")
    require(len(tree) == 16 and tree[0]["stats"]["readableFiles"] == 11, "APFS tree")
    values = [container, volume, tree]
    # The timeline has only internal compression xattrs. Their plaintext is
    # readable but the stored representation must not become an extra fork.
    for i, name in enumerate(("内联压缩.txt", "外部压缩.txt")):
        path = "读取测试/" + name
        data = ("压缩内容能完整还原。\r\n" * (85+i)).encode("utf-8-sig")
        stat = call(exe, paths, "stat", "--path", path)
        require(stat[0]["size"] == len(data) and stat[0]["inode"]["bsdFlags"] == 32, "Compressed inode")
        digest = sha256(data).hexdigest()
        row, = call(exe, paths, "hash", "--path", path, "--expected", digest)
        require(row["first"] == row["second"] == digest and row["expectedMatches"], "Compressed plaintext")
        call(exe, paths, "hash", "--path", path, "--attribute", "com.apple.decmpfs", code=2)
        values.extend([stat, row])
    summary, pair = call(exe, paths, "diff", "--from-checkpoint", "16", "--hash-pair", DIARY,
                         "--allow-partial", code=4)
    require(summary["limited"] and summary["reference"]["historical"] and summary["differentFiles"] == 1
            and pair["item"]["hashes"] == dict(referenceSha256=THEN, currentSha256=NOW, same=False),
            "Pinned historical and current bodies")
    return values + [summary, pair]


def main(exe):
    for folder in reversed(base.SOURCE.parents):
        require(base.check_path(folder, folder=True), f"Missing directory: {folder}")
    require(exe.name.lower() == "apfs.exe" and base.check_path(exe), "Expected a local apfs.exe")
    disk = base.read(base.SOURCE, base.SIZE)
    require(base.SIZE == 4194304 and sha256(disk).hexdigest() == base.DIGEST
            and disk[32:36] == b"NXSB" and UUID(bytes=disk[72:88]) == UUID(CONTAINER), "Pinned timeline")
    if not base.check_path(SCRATCH, folder=True):
        SCRATCH.mkdir()
    require(base.check_path(SCRATCH, folder=True), "Missing scratch")
    OUT.mkdir()
    print("Fixtures:", OUT, flush=True)
    written, cases = {}, {}
    try:
        control = view(exe, [base.SOURCE], image(exe, [base.SOURCE], [disk]))
        for codec in TAGS:
            chunks = encode(codec, disk)
            single = wrap(codec, chunks, disk, False)
            files = wrap(codec, chunks, disk, True)
            paths = save(codec, files, written)
            identity, records = verify(codec, files)
            print(codec, "set", identity, "data bytes", [r["dataBytes"] for r in records], flush=True)
            whole = save(codec+"-single", single, written)
            require(view(exe, whole, image(exe, whole, single, codec)) == control, "Single image view")
            print("PASS ", codec, "single-file control", flush=True)
            cases[codec] = paths, files, chunks
        failures = []
        for codec, (paths, files, chunks) in cases.items():
            first, second, third, fourth = paths
            other = next(case[0][1] for key, case in cases.items() if key != codec)
            for invalid in ([first, third, fourth], [first, third, second, fourth], [first, other, third, fourth]):
                call(exe, invalid, "image-check", code=1)
            try:
                dmg = image(exe, paths, files, codec)
            except ValueError as exc:
                failures.append(str(exc))
                continue
            require(view(exe, paths, dmg) == control, "Segmented APFS view")
            bad = bytearray(files[1])
            bad[-512+88] ^= 1  # wrong stored CRC only, no change to compressed data
            broken, = save(codec+"-stored-crc", [bad], written)
            call(exe, [first, broken, third, fourth], "image-check", code=1, error="CRC32")
            wrong = save(codec+"-logical-crc", wrap(codec, chunks, disk, True, bad_table=True), written)
            call(exe, wrong, "image-check", code=1, error="CRC32")
            row, = call(exe, paths, "image-check", "--logical", "0"*64, code=4)
            require(row["logicalMatches"] is False and row["result"]["logicalSha256"] == base.DIGEST,
                    "Incorrect logical pin")
            print("PASS ", codec, "four segments, crossing runs, APFS views, missing/mixed sets and CRC gates")
        require(not failures, "\n".join(failures))
    finally:
        require(base.read(base.SOURCE, base.SIZE) == disk, "Timeline changed")
        for path, data in written.items():
            require(base.read(path, len(data)) == data, "Fixture changed")
        print("Retained bytes:", sum(map(len, written.values())), flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("exe", type=Path, nargs="?", default=base.ROOT/"src/Cli/bin/Release/net10.0-windows/apfs.exe")
    main(parser.parse_args().exe.absolute())
