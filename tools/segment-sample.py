"""Build and check a synthetic, five-part UDZO and single from DemoTimeline.apfs.

Offline. Only the wrapping layout follows the hdiutil samples checked by
udif-segment-fixtures.py. No Mac-created APFS image or writable disk is involved.
Reproduction requires the pinned input and compatible zlib/plistlib output.
"""

import argparse
from hashlib import sha256
import json
from pathlib import Path
import plistlib
import stat
from struct import pack, unpack_from
import zlib

ROOT = Path(__file__).absolute().parents[1]
SOURCE = ROOT / "artifacts" / "sample" / "DemoTimeline.apfs"
OUT = ROOT / "artifacts" / "segment-tests"
SIZE = 4194304
DIGEST = "f66c3127dc608c90241feaf477c80bb14ba52d1668c42ede1a6e1c2adabb26d7"
SPLIT = ("Timeline.dmg", *(f"Timeline.{i:03}.dmgpart" for i in range(2, 6)))
SINGLE = ("Timeline-single.dmg",)
MANIFEST = "manifest.json"


def require(ok, message):
    if not ok:
        raise ValueError(message)


def check_path(path, folder=False):
    try:
        info = path.lstat()
    except FileNotFoundError:
        return None
    redirect = getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT
    require(not redirect and path.resolve(strict=True) == path, f"Redirected path: {path}")
    if folder:
        require(stat.S_ISDIR(info.st_mode), f"Expected directory: {path}")
    else:
        require(stat.S_ISREG(info.st_mode) and info.st_nlink == 1, f"Unexpected file: {path}")
    return info


def read(path, length):
    info = check_path(path)
    require(info and info.st_size == length, f"Missing or wrong length: {path}")
    with path.open("rb") as stream:
        data = stream.read(length + 1)
    require(len(data) == length, f"Length changed: {path}")
    return data


def checksum(data):
    return pack(">III124x", 2, 32, zlib.crc32(data))


def build(disk):
    # Each pair gives an exclusive 4 KiB block end and a skip flag.
    # A middle skip in table 1 tests the resumed CRC, not just trailing padding.
    layout = (((10, False), (20, True)),
              ((105, False), (130, True), (136, False)),
              ((140, True), (161, False), (1024, True)))
    start = 0
    tables = []
    fork = bytearray()
    checksums = bytearray()
    for index, spans in enumerate(layout):
        first, base = start, len(fork)
        runs = bytearray()
        covered = bytearray()
        for stop, skip in spans:
            block = disk[start*4096:stop*4096]
            if skip:
                require(not any(block), "Cannot skip nonzero bytes")
                encoded = b""
            else:
                covered.extend(block)
                encoded = zlib.compress(block, 9)
            runs.extend(pack(">II4Q", 2 if skip else 0x80000005, 0, (start-first)*8,
                             (stop-start)*8, len(fork)-base, len(encoded)))
            fork.extend(encoded)
            start = stop
        sectors = (start-first)*8
        runs.extend(pack(">II4Q", 0xffffffff, 0, sectors, 0, len(fork)-base, 0))
        field = checksum(covered)
        checksums.extend(field[8:12])
        header = pack(">4sI3QII24x", b"mish", 1, first*8, sectors, base, 2056, index)
        name = f"Synthetic APFS extent {index}"
        tables.append(dict(Attributes="0x0050", CFName=name, Name=name, ID=str(index-1),
                           Data=header + field + pack(">I", len(spans)+1) + runs))

    outputs = {}
    for names, stride in ((SPLIT, 1024), (SINGLE, len(fork))):
        # Give the two sets distinct reproducible IDs even with identical forks.
        identifier = sha256(names[0].encode("ascii") + fork).digest()[:16]
        require((len(names)-1)*stride < len(fork) <= len(names)*stride, "Unexpected zlib size")
        for i, name in enumerate(names):
            running = stride*i
            payload = fork[running:running+stride]
            xml = plistlib.dumps({"resource-fork": {"blkx": tables} if i == 0 else {}})
            header = pack(">4sIII5QII16s", b"koly", 4, 512, 1, running, 0, len(payload),
                          0, 0, i+1, len(names), identifier)
            tail = (header + checksum(payload) + pack(">QQ120x", len(payload), len(xml))
                    + checksum(checksums) + pack(">IQ12x", 1, len(disk)//512))
            outputs[name] = bytes(payload) + xml + tail
    return outputs


def crc_field(buf, pos):
    kind, bits, crc = unpack_from(">III", buf, pos)
    require((kind, bits) == (2, 32) and not any(buf[pos+12:pos+136]), "Invalid CRC field")
    return crc


def decode(files, names, original):
    """Read only serialized bytes. Use the recorded offsets, never the builder's layout."""
    fork = bytearray()
    records = []
    for number, name in enumerate(names, 1):
        data = files[name]
        t = data[-512:]
        require(unpack_from(">4sIII", t) == (b"koly", 4, 512, 1), f"Header: {name}")
        running, offset, size, res, rlen, num, count = unpack_from(">5QII", t, 16)
        require((running, num, count) == (len(fork), number, len(names)), f"Sequence: {name}")
        xml, length = unpack_from(">QQ", t, 216)
        require((offset, res, rlen) == (0, 0, 0) and size == xml > 0
                and length > 0 and xml+length == len(data)-512, f"Fork bounds: {name}")
        require(unpack_from(">IQ", t, 488) == (1, SIZE//512)
                and not any(t[232:352] + t[500:]), f"Geometry: {name}")
        stored = crc_field(t, 80)
        require(zlib.crc32(data[:xml]) == stored, f"Data CRC: {name}")
        fork.extend(data[:xml])
        doc = plistlib.loads(data[xml:-512], fmt=plistlib.FMT_XML)
        identity = (t[64:80], crc_field(t, 352))
        if number == 1:
            identifier, master = identity
            tables = doc["resource-fork"]["blkx"]
            require(any(identifier) and len(tables) == 3, "Set ID or blkx count")
        else:
            require(identity == (identifier, master), f"Segment ID or master CRC: {name}")
            require(doc == {"resource-fork": {}}, f"Extra metadata: {name}")
        records.append(dict(name=name, number=num, count=count, running=running, dataOffset=offset,
                            dataLength=size, xmlOffset=xml, xmlLength=length, dataCrc=f"{stored:08x}",
                            storedBytes=len(data), storedSha256=sha256(data).hexdigest()))

    boundaries = [entry["running"] for entry in records[1:]]
    disk = bytearray()
    blocks, crossing = [], []
    cursor = covered = master_crc = 0
    for index, entry in enumerate(tables):
        b = entry["Data"]
        magic, version, first, sectors, base = unpack_from(">4sIQQQ", b)
        runs, = unpack_from(">I", b, 200)
        require((magic, version) == (b"mish", 1) and runs >= 2
                and len(b) == 204+40*runs, "Table format")
        require(first*512 == len(disk) and 0 < sectors <= SIZE//512-first
                and base == cursor, "Table bounds")
        crc = 0
        for i in range(runs):
            kind, flags, start, n, delta, length = unpack_from(">IIQQQQ", b, 204+40*i)
            left = base + delta
            right = left + length
            require(not flags and left == cursor and right <= len(fork), "Stored range")
            require((first+start)*512 == len(disk) and start+n <= sectors, "Sector range")
            if i == runs-1:
                require((kind, start, n, length) == (0xffffffff, sectors, 0, 0), "Terminator")
                break
            require(n > 0, "Empty extent")
            if kind == 2:
                require(length == 0, "Skip with payload")
                disk.extend(bytes(n*512))
                continue
            require(kind == 0x80000005 and length > 0, "Expected zlib")
            decoder = zlib.decompressobj()
            chunk = decoder.decompress(fork[left:right], n*512+1)
            require(len(chunk) == n*512 and decoder.eof and not decoder.unused_data
                    and not decoder.unconsumed_tail, "Zlib length or framing")
            crc = zlib.crc32(chunk, crc)
            covered += len(chunk)
            disk.extend(chunk)
            cursor = right
            cuts = [p for p in boundaries if left < p < right]
            if cuts:
                crossing.append(dict(table=index, run=i, start=left, end=right, boundaries=cuts))
        require(crc == crc_field(b, 64), f"Table CRC: {index}")
        master_crc = zlib.crc32(crc.to_bytes(4, "big"), master_crc)
        blocks.append(dict(firstSector=first, sectors=sectors, base=base, runs=runs-1, crc=f"{crc:08x}"))
    require(cursor == len(fork) and master_crc == master, "Fork length or master CRC")
    require(disk == original and sha256(disk).hexdigest() == DIGEST, "Logical bytes differ")
    require(covered == 122*4096, "Unexpected CRC coverage")
    if len(names) > 1:
        require(any(len(row["boundaries"]) >= 2 for row in crossing), "No three-part zlib run")
    raw = b"".join(files[name] for name in names)
    report = dict(segmentID=identifier.hex(), storedBytes=len(raw), storedSha256=sha256(raw).hexdigest(),
                  dataBytes=len(fork), dataSha256=sha256(fork).hexdigest(), masterCrc=f"{master:08x}",
                  logicalBytesWithCrc=covered, logicalSha256=sha256(disk).hexdigest(),
                  segments=records, tables=blocks, crossing=crossing)
    return fork, tables, report


def manifest(files, original):
    chunks, tables, split = decode(files, SPLIT, original)
    whole, other, single = decode(files, SINGLE, original)
    require(chunks == whole and tables == other, "Split and single differ")
    require(split["segmentID"] != single["segmentID"], "Reused segment ID")
    report = dict(bytes=SIZE, sha256=DIGEST, split=split, single=single)
    return (json.dumps(report, indent=2) + "\n").encode("ascii")


def run(verify):
    for folder in reversed(SOURCE.parents):
        require(check_path(folder, folder=True), f"Missing directory: {folder}")
    original = read(SOURCE, SIZE)
    require(sha256(original).hexdigest() == DIGEST, "Unexpected DemoTimeline.apfs")
    expected = build(original)
    expected[MANIFEST] = manifest(expected, original)
    if not check_path(OUT, folder=True):
        require(not verify, f"Missing directory: {OUT}")
        OUT.mkdir()
        check_path(OUT, folder=True)

    if not verify:
        # Validate every existing destination before creating even one missing file.
        missing = []
        for name, data in expected.items():
            path = OUT / name
            if check_path(path) is None:
                missing.append(path)
            else:
                require(read(path, len(data)) == data, f"Refusing to replace {name}")
        for path in missing:
            check_path(OUT, folder=True)
            with path.open("xb") as stream:
                stream.write(expected[path.name])

    actual = {name: read(OUT / name, len(data)) for name, data in expected.items()}
    # Check identity before handing any existing XML to plistlib.
    for name in (*SPLIT, *SINGLE):
        require(actual[name] == expected[name], f"Unexpected fixture bytes: {name}")
    require(manifest(actual, original) == actual[MANIFEST], "Manifest mismatch")
    print(actual[MANIFEST].decode("ascii"), end="")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--verify", action="store_true", help="check existing files without writing")
    args = parser.parse_args()
    try:
        run(args.verify)
    except (ValueError, OSError, zlib.error, plistlib.InvalidFileException) as exc:
        parser.exit(1, f"{exc}\n")
