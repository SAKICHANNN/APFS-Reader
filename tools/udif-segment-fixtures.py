"""Validate ewfprobe's five-part and one-part hdiutil segment UDZO fixtures.

Offline by default. Only --fetch may obtain missing files. No mounts or extraction.
These synthetic GPT/HFS+ disks test the image layer only. Kept outside the product.
Source: https://github.com/abrignoni/ewfprobe (MIT, copyright 2026 Alexis Brignoni)
At REV see tools/make_fixtures.py:512-548 and tests/fixtures/manifest.json:gpt_dmg.
The manifest pins the original disk. PINS independently pin the six containers.
"""

import argparse
from hashlib import sha256
import json
import os
from pathlib import Path
import plistlib
import stat
import struct
from urllib.request import Request, urlopen
import zlib

OUT = Path(__file__).resolve().parents[1] / "artifacts" / "udif-segments"
REV = "d4d263dc060bf42424eaa5bfa376746bd4673f8b"
URL = f"https://raw.githubusercontent.com/abrignoni/ewfprobe/{REV}/tests/fixtures/"
DISK_SIZE = 2254848
DISK_SHA = "7094494ccc3edb30e8a242761e8d9048e1c3e59a0fc1a87579b7b88f352df9f8"
PINS = (
    ("dmg-gpt-segmented.dmg", 49679, "0cdb3b0b0dcf5dc95c1266db79425582894fc0a07c5a8c26f966074454bd0c01"),
    ("dmg-gpt-segmented.002.dmgpart", 41695, "fa8af4c61e13dc892332dcae462590960171e04a50d7ac4509fc49732d1be5be"),
    ("dmg-gpt-segmented.003.dmgpart", 41695, "0e89d6df8698ef5c8a2100f45667bd757e59c25a47f3f9832a57c0df8819f056"),
    ("dmg-gpt-segmented.004.dmgpart", 41695, "3615dd1f1a30fa4782b1a9598fd59811b5b65e86c86f5b4a4cbd792c5f379caf"),
    ("dmg-gpt-segmented.005.dmgpart", 29511, "4a4976e513f7657b64f2428cf980c42076aa2565aa7618d5d86462f643599f94"),
    ("dmg-gpt-segment-one.dmg", 201335, "d5186fc7f723b6acce5a9540550cd23511d90407fbbdaf95f9d82ea5228645ec"),
)


def require(ok, message):
    if not ok:
        raise ValueError(message)


def safe_path(path):
    try:
        info = path.lstat()
    except FileNotFoundError:
        return None
    redirected = getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT
    require(not redirected and path.resolve() == path, f"Redirected fixture path {path.name}")
    return info


def fixtures(fetch):
    for folder in (OUT.parent, OUT):
        info = safe_path(folder)
        if info is None and fetch:
            folder.mkdir()
            info = safe_path(folder)
        if info is not None:
            require(stat.S_ISDIR(info.st_mode), f"Unexpected directory {folder.name}")

    for name, size, digest in PINS:
        path = OUT / name
        info = safe_path(path)
        if info is None:
            require(fetch, f"Missing {name}. Run python tools/udif-segment-fixtures.py --fetch "
                           "with APFS_BUILD_OFFLINE unset to obtain the pinned fixtures.")
            req = Request(URL + name, headers={"Accept-Encoding": "identity", "User-Agent": "APFSReader-fixtures"})
            with urlopen(req, timeout=30) as reply:
                require(reply.url == req.full_url, "Unexpected fixture URL")
                data = reply.read(size + 1)
        else:
            require(stat.S_ISREG(info.st_mode) and info.st_nlink == 1 and info.st_size == size,
                    f"Unexpected fixture file {name}")
            with path.open("rb") as stream:
                data = stream.read(size + 1)
        require(len(data) == size and sha256(data).hexdigest() == digest, f"Unexpected bytes for {name}")
        if info is None:
            with path.open("xb") as stream:
                stream.write(data)
        yield data


def crc_field(data, offset):
    kind, bits, crc = struct.unpack_from(">III", data, offset)
    require((kind, bits) == (2, 32) and not any(data[offset+12:offset+136]), "Expected CRC-32")
    return crc


def segments(parts):
    """Strip each file's XML and footer before joining the stored data forks."""
    require(parts, "Missing segments")
    fork = bytearray()
    records = []
    for index, part in enumerate(parts, 1):
        tail = part[-512:]
        require(struct.unpack_from(">4sIII", tail) == (b"koly", 4, 512, 1), "Unexpected koly header")
        running, offset, size, rsrc, rlen, num, count = struct.unpack_from(">5QII", tail, 16)
        require((num, count, running) == (index, len(parts), len(fork)), "Segment sequence or offset")
        require((offset, rsrc, rlen) == (0, 0, 0) and size > 0, "Unexpected fork layout")
        xml, length = struct.unpack_from(">QQ", tail, 216)
        require(xml == offset + size and xml + length == len(part) - 512, "XML bounds")
        require(struct.unpack_from(">IQ", tail, 488) == (1, DISK_SIZE // 512), "Variant or sector count")
        require(not any(tail[232:352] + tail[500:]), "Unexpected reserved bytes")
        chunk = part[offset:xml]
        stored = crc_field(tail, 80)
        require(zlib.crc32(chunk) == stored, f"Data CRC in part {index}")
        fork.extend(chunk)
        plist = plistlib.loads(part[xml:-512], fmt=plistlib.FMT_XML)
        identity = (tail[64:80], crc_field(tail, 352))
        if index == 1:
            common = identity
            tables = plist["resource-fork"]["blkx"]
            require(any(common[0]) and len(tables) == 8, "Missing set ID or tables")
        else:
            require(identity == common, "Different segment ID or master checksum")
            require(plist == {"resource-fork": {}}, "Unexpected later segment metadata")
        records.append(dict(number=num, count=count, running=running, dataOffset=offset, dataLength=size,
                            xmlOffset=xml, xmlLength=length, dataCrc=f"{stored:08x}"))
    return fork, tables, common, records


def decode(parts):
    fork, tables, (identifier, master), records = segments(parts)
    boundaries = [part["running"] for part in records[1:]]
    disk = bytearray()
    checksums = bytearray()
    cursor = 0
    blocks = []
    crossing = []
    for number, table in enumerate(tables):
        buf = table["Data"]
        tag, version, sector, count, base = struct.unpack_from(">4sIQQQ", buf)
        runs, = struct.unpack_from(">I", buf, 200)
        require((tag, version) == (b"mish", 1) and runs >= 2 and len(buf) == 204 + 40 * runs,
                "Unexpected table")
        require(sector * 512 == len(disk) and 0 < count <= DISK_SIZE // 512 - sector, "Table bounds")
        crc = 0
        for i in range(runs):
            kind, flags, start, n, delta, size = struct.unpack_from(">IIQQQQ", buf, 204 + 40*i)
            left = base + delta
            right = left + size
            require(not flags and left == cursor and right <= len(fork), "Stored run bounds")
            require((sector + start) * 512 == len(disk) and start + n <= count, "Logical run bounds")
            if i == runs - 1:
                require((kind, start, n, size) == (0xffffffff, count, 0, 0), "Run terminator")
                break
            require(n > 0, "Empty run")
            if kind == 2:
                # Skips are zero on the logical disk but absent from the table CRC.
                require(size == 0, "Stored bytes in skip run")
                disk.extend(bytes(n * 512))
                continue
            require(kind == 0x80000005 and size > 0, "Expected zlib run")
            decoder = zlib.decompressobj()
            chunk = decoder.decompress(fork[left:right], n * 512 + 1)
            require(len(chunk) == n * 512 and decoder.eof and not decoder.unused_data
                    and not decoder.unconsumed_tail, "Unexpected zlib length")
            crc = zlib.crc32(chunk, crc)
            disk.extend(chunk)
            cursor = right
            crossed = [p for p in boundaries if left < p < right]
            if crossed:
                crossing.append(dict(table=number, run=i, start=left, end=right, boundaries=crossed))
        require(crc == crc_field(buf, 64), f"CRC in table {number}")
        checksums.extend(struct.pack(">I", crc))
        blocks.append(dict(base=base, runs=runs - 1, crc=f"{crc:08x}"))
    require(cursor == len(fork) and zlib.crc32(checksums) == master, "Fork length or master CRC")
    require(len(disk) == DISK_SIZE and sha256(disk).hexdigest() == DISK_SHA, "Original disk digest")
    report = dict(segmentID=identifier.hex(), segments=records, masterCrc=f"{master:08x}",
                  dataSha256=sha256(fork).hexdigest(), tables=blocks, crossing=crossing)
    return disk, fork, report


def check_gpt(disk):
    """Check both GPT copies and identify the sole partition without mounting it."""
    last = DISK_SIZE // 512 - 1
    copies = []
    for current, backup, first in ((1, last, 2), (last, 1, last-32)):
        header = bytearray(disk[current*512:(current+1)*512])
        size, crc = struct.unpack_from("<II", header, 12)
        header[16:20] = bytes(4)
        require(header[:8] == b"EFI PART" and size == 92 and zlib.crc32(header[:size]) == crc, "GPT header CRC")
        require(struct.unpack_from("<QQ", header, 24) == (current, backup), "GPT header location")
        start, count, width, checksum = struct.unpack_from("<QIII", header, 72)
        require((start, count, width) == (first, 128, 128), "GPT array bounds")
        rows = disk[start*512:start*512 + count*width]
        require(zlib.crc32(rows) == checksum, "GPT array CRC")
        copies.append(rows)
    require(copies[0] == copies[1] and not any(rows[128:]), "Expected a single GPT partition")
    require(rows[:16] == bytes.fromhex("005346480000aa11aa1100306543ecac"), "Expected Apple HFS GUID")
    require(struct.unpack_from("<QQ", rows, 32) == (40, 4367) and disk[42*512:42*512+4] == b"H+\x00\x04",
            "Expected HFS+ partition")


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--fetch", action="store_true", help="fetch missing fixtures from the pinned commit")
    args = parser.parse_args()
    try:
        parts = list(fixtures(args.fetch and os.environ.get("APFS_BUILD_OFFLINE") != "1"))
        disk, fork, split = decode(parts[:-1])
        other, whole, single = decode(parts[-1:])
        require(fork == whole and disk == other, "Split and single images differ")
        require([len(r["boundaries"]) for r in split["crossing"]] == [3, 1], "Unexpected split layout")
        check_gpt(disk)
        print(json.dumps(dict(revision=REV, bytes=len(disk), sha256=DISK_SHA, partition="GPT/HFS+",
                              split=split, single=single), indent=2))
    except (ValueError, OSError, zlib.error, struct.error, plistlib.InvalidFileException) as exc:
        parser.exit(1, f"{exc}\n")


if __name__ == "__main__":
    main()
