"""One offline APFS COW experiment, never a device or general image writer.

python -B tools/native-apfs-cow.py [--sibling-fixtures]
Reads only the exact public case_sensitive fixture from tools/fixtures.py.
Builds and checks the transaction in memory. Writes only *new* files in
artifacts/scratch/<random uuid>. The order model is not a disk flush test.

Reference: https://developer.apple.com/support/downloads/Apple-File-System-Reference.pdf
(2020-06-22), pp. 26-32, 40-45, 51-59, 128-130, 159-163. Internal pool
rotation is inferred from checkpoints 2-4 of this image. No evidence of Mac
acceptance. Do not reuse these fixture-specific assumptions for other images.
"""
import argparse
import hashlib
import json
import stat
import struct
import uuid
from pathlib import Path

ROOT = Path(__file__).absolute().parents[1]
SOURCE = "8e7ae7cb2b6d27c48f465635d000aa4a5004cbc21cf5777b681f7369c414ccc2"
BS = 4096
COUNT = 1024
INVALID = 0xffff
MASK = (1 << 60) - 1
OLD = b"\xef\xa3\xbf File System\n"
NEW = b"APFS COW lab v1\n"
# A deterministic logical clock, one second after the fixture's unmount.
STAMP = 1760639957424170081
# Old physical address -> fresh physical address. Virtual IDs never change.
# File data, catalog leaf and root, extentref, volume OMAP tree + header,
# volume superblock, container OMAP tree + header.
COW = {95: 205, 196: 206, 192: 207, 94: 208, 194: 209, 193: 210,
       202: 211, 204: 212, 203: 213}
# Only the first two groups below are data/metadata staging. Descriptor
# [1,2] wraps to the oldest slot. Block zero is refreshed last.
ORDER = (*COW.values(), 80, 79, 65, 25, 26, 24, 23, 1, 2, 0)


def require(condition, message):
    if not condition:
        raise ValueError(message)


def sha(data):
    return hashlib.sha256(data).hexdigest()


def unpack(data, off, fmt="Q"):
    return struct.unpack_from("<" + fmt, data, off)


def get(data, off, fmt="Q"):
    return unpack(data, off, fmt)[0]


def put(data, off, *values, fmt="Q"):
    struct.pack_into("<" + fmt, data, off, *values)


def page(raw, n):
    require(0 <= n < COUNT, f"invalid physical address {n}")
    return raw[n * BS:(n + 1) * BS]


def checksum(data):
    a = b = 0
    mod = 0xffffffff
    for word in unpack(data, 8, "1022I"):
        a += word
        b += a
    lo = mod - (a + b) % mod
    return lo | (mod - (a + lo) % mod) << 32


def seal(buf):
    put(buf, 0, checksum(buf))
    return bytes(buf)


def records(a):
    flags, _, n, start, size = unpack(a, 32, "HHIHH")
    fixed = flags & 4
    stride = 4 if fixed else 8
    end = BS - (40 if flags & 1 else 0)
    require(start == 0 and n * stride <= size <= end - 56, "table of contents")
    for i in range(n):
        pos = 56 + i * stride
        if fixed:
            ko, vo = unpack(a, pos, "HH")
            kl, vl = unpack(a, 4064, "II")
        else:
            ko, kl, vo, vl = unpack(a, pos, "4H")
        k = 56 + size + ko
        v = end - vo
        if vo == INVALID:
            require(get(a, 28, "I") == 9, "unexpected ghost")
            v = end
            vl = 0
        require(k + kl <= v and v + vl <= end and kl >= 8, "key/value bounds")
        yield a[k:k + kl], a[v:v + vl], k, v


def free_queue(tree):
    out = []
    for k, v, _, _ in records(tree):
        xid, base = unpack(k, 0, "QQ")
        length = get(v, 0) if v else 1
        require(length > 0 and (not v or length > 1), "free queue length")
        require(base + length <= COUNT, "free queue bounds")
        out.append((xid, base, length))
    require(out == sorted(out), "unsorted free queue")
    return out


def pack_queue(tree, entries):
    # Repack this small fixed-size root without free-list fragments.
    # One-block runs are implicit (BTOFF_INVALID).
    size = get(tree, 42, "H")
    require(size == 576 and len(entries) * 4 <= size, "free queue capacity")
    tree[56:4056] = bytes(4000)
    vo = 0
    for i, (xid, address, length) in enumerate(entries):
        ko = i * 16
        put(tree, 56 + size + ko, xid, address, fmt="QQ")
        if length > 1:
            vo += 8
            put(tree, 4056 - vo, length)
        put(tree, 56 + i * 4, ko, vo if length > 1 else INVALID, fmt="HH")
    used = len(entries) * 16
    put(tree, 36, len(entries), fmt="I")
    put(tree, 44, used, 4000 - size - used - vo, INVALID, 0, INVALID, 0, fmt="6H")
    put(tree, 4080, len(entries))


def build(raw, payload=NEW):
    require(type(raw) is bytes and sha(raw) == SOURCE, "unrecognized mother image")
    require(type(payload) is bytes and len(payload) == len(OLD) and payload != OLD,
            "only a changed equal-length payload")
    verify(raw, 4, OLD)
    result = {}

    def copy(n, target=None):
        a = bytearray(page(raw, n))
        put(a, 16, 5)
        if get(a, 24, "I") & 0x40000000:
            put(a, 8, target if target is not None else COW[n])
        return a

    require(not any(raw[205 * BS:214 * BS]), "unexpected staging contents")
    result[205] = payload.ljust(BS, b"\0")
    leaf = copy(196)
    for k, v, _, off in records(leaf):
        if get(k, 0) == (3 << 60) + 20:
            put(leaf, off + 24, STAMP, STAMP, fmt="QQ")  # mtime, ctime
            put(leaf, off + 136, get(v, 136) + len(payload))  # total_bytes_written
        if get(k, 0) == (8 << 60) + 20:
            put(leaf, off + 8, COW[95])
    result[206] = seal(leaf)
    result[207] = seal(copy(192))  # unchanged virtual child pointers

    # Move the old physical key to its new sorted position. Preserve owner,
    # reference count, extent kind, record sizes and compact original layout.
    ref = copy(94)
    rows = list(records(ref))
    moved = sorted((COW.get(get(k, 0) & MASK, get(k, 0) & MASK), v)
                   for k, v, _, _ in rows)
    for (_, _, ko, vo), (addr, val) in zip(rows, moved, strict=True):
        put(ref, ko, (2 << 60) | addr)
        ref[vo:vo + 20] = val
    result[208] = seal(ref)

    for header, tree in ((193, 194), (203, 204)):
        index = copy(tree)
        for k, v, ko, vo in records(index):
            old = get(v, 8)
            if old in COW:
                put(index, ko + 8, 5)
                put(index, vo + 8, COW[old])
        result[COW[tree]] = seal(index)
        obj = copy(header)
        put(obj, 48, COW[tree])
        result[COW[header]] = seal(obj)

    volume = copy(202)
    put(volume, 64, STAMP + 2)
    put(volume, 128, COW[193])
    put(volume, 144, COW[94])
    for field in (224, 232):
        # Six volume-owned blocks replaced. The container owns its OMAP
        # and the volume superblock. Net volume allocation stays at 98.
        put(volume, field, get(volume, field) + 6)
    put(volume, 256, STAMP)
    volume[368:704] = volume[320:656]
    put(volume, 320, b"APFSReader offline lab", STAMP + 1, 5, fmt="32sQQ")
    put(volume, 0x3e0, 5)
    # Preserve the undocumented extension past Apple's published layout.
    result[211] = seal(volume)

    # No main-pool reuse. Older active blocks remain allocated, and the
    # replaced ones are accounted for in the deferred-free queue.
    bitmap = bytearray(page(raw, 78))
    for n in COW.values():
        require(not bitmap[n // 8] & (1 << (n % 8)), "allocated target")
        bitmap[n // 8] |= 1 << (n % 8)
    result[80] = bytes(bitmap)
    cib = copy(77, 79)
    free = get(cib, 60, "I") - len(COW)
    put(cib, 40, 5)
    put(cib, 60, free, 80, fmt="IQ")
    result[79] = seal(cib)

    # Six IP blocks. At XID 4, the oldest deferred pair belongs to XID 2.
    # Reusing it retires the *space map* for 2, never those for 3 or 4.
    ipq = copy(21)
    require(free_queue(ipq) == [(3, 79, 2), (4, 81, 2)], "IP retirement")
    pack_queue(ipq, [(4, 81, 2), (5, 77, 2)])
    result[25] = seal(ipq)
    mainq = copy(22)
    pack_queue(mainq, free_queue(mainq) +
               [(5, 94, 2), (5, 192, 3), (5, 196, 1), (5, 202, 3)])
    result[26] = seal(mainq)
    sm = copy(19)
    put(sm, 72, free)
    put(sm, 216, 4)
    put(sm, 240, get(sm, 240) + len(COW))
    put(sm, 2568, 79)
    # Rotate the 16 bitmap slots: detach slot 4 from free head, append
    # old active slot 3 after old tail 2. The six IP bits remain set.
    put(sm, 320, 5, 3, fmt="HH")
    put(sm, 2520, 5, 4, fmt="QH")
    put(sm, 2536 + 2 * 2, 3, INVALID, INVALID, fmt="3H")
    result[65] = page(raw, 64)
    result[23] = seal(sm)
    result[24] = seal(copy(20))  # reaper

    mappings = copy(7, 1)
    for i in range(4):
        put(mappings, 72 + i * 40, 23 + i)
    result[1] = seal(mappings)
    nx = copy(8)
    put(nx, 96, 6)
    put(nx, 128, 2, 18, 0, 2, 14, 4, fmt="6I")
    put(nx, 160, COW[203])
    put(nx, 0x3d8, get(page(raw, 0), 0x3d8) + 15)
    result[2] = seal(nx)
    put(nx, 0x3d8, get(nx, 0x3d8) + 1)
    result[0] = seal(nx)
    require(set(ORDER) == set(result) and len(ORDER) == len(result), "write set")
    return result


def checked(raw, n, xid, kind, oid, subtype=0):
    a = page(raw, n)
    require(get(a, 0) == checksum(a), f"bad checksum at {n}")
    require(unpack(a, 8, "QQII") == (oid, xid, kind, subtype),
            f"object identity at {n}")
    return a


def select(raw):
    # Ring traversal for the interrupted-write experiment. Only models
    # NX checksum/identity selection; verify() checks its dependencies.
    base = page(raw, 0)
    require(checksum(base) == get(base, 0), "invalid block zero")
    candidates = []
    for n in range(1, 9):
        desc = page(raw, n)
        if desc[32:36] == b"NXSB" and get(desc, 0) == checksum(desc):
            candidates.append(get(desc, 16))
    return max(candidates)


def verify(raw, xid, expected):
    """Walk both object maps and reconcile the complete single-chunk bitmap."""
    require(len(raw) == COUNT * BS and xid in (2, 3, 4, 5), "layout")
    desc = 1 + (2 * xid - 2) % 8
    nx = checked(raw, desc + 1, xid, 0x80000001, 1)
    require(nx[32:36] == b"NXSB" and get(nx, 96) == xid + 1, "NX identity")
    require(unpack(nx, 104, "IIQQ") == (8, 52, 1, 9), "ring geometry")
    data = 2 + (xid - 2) * 4
    require(unpack(nx, 128, "6I") == ((desc + 1) % 8, data + 4, desc - 1, 2, data, 4),
            "ring positions")
    maps = checked(raw, desc, xid, 0x4000000c, desc)
    require(unpack(maps, 32, "II") == (1, 4), "checkpoint map")
    ephemeral = {}
    for i, (kind, sub, oid) in enumerate(((5, 0, 1024), (17, 0, 1025),
                                          (2, 9, 1027), (2, 9, 1029))):
        addr = data + 9 + i
        kind |= 0x80000000
        require(unpack(maps, 40 + 40 * i, "4I3Q") == (kind, sub, BS, 0, 0, oid, addr),
                "checkpoint mapping")
        ephemeral[oid] = checked(raw, addr, xid, kind, oid, sub)
    sm = ephemeral[get(nx, 152)]
    cib_n = get(sm, get(sm, 80, "I"))
    cib = checked(raw, cib_n, xid, 0x40000007, cib_n)
    free = get(sm, 72)
    require(unpack(cib, 32, "IIQQII") == (0, 1, xid, 0, COUNT, free), "chunk")
    bm_n = get(cib, 64)
    require(unpack(sm, 152, "QIIQQ") == (6, 1, 16, 61, 77), "IP range")
    head, tail, xoff, boff, foff = unpack(sm, 320, "HHIII")
    slot = get(sm, boff, "H")
    require(slot < 16 and get(sm, xoff) == xid, "IP active slot")
    remaining = set(range(16)) - {slot}
    while head != INVALID:
        require(head in remaining, "IP list loop/overlap")
        remaining.remove(head)
        last = head
        head = get(sm, foff + head * 2, "H")
    require(not remaining and last == tail and get(sm, foff + slot * 2, "H") == INVALID,
            "IP list incomplete")

    def queue(off):
        a = ephemeral[get(sm, off + 8)]
        entries = free_queue(a)
        require(get(a, 4080) == len(entries) and get(a, 4088) == 1, "queue totals")
        key_space, gap, _, unused_keys, _, unused_values = unpack(a, 44, "6H")
        require(len(entries) * 16 == key_space - unused_keys, "queue key space")
        value_space = sum(8 for _, _, length in entries if length > 1) + unused_values
        require(56 + get(a, 42, "H") + key_space + gap + value_space == 4056,
                "queue free space")
        require(get(sm, off + 16) == entries[0][0] and entries[-1][0] <= xid,
                "queue age")
        blocks = {n for _, base, length in entries for n in range(base, base + length)}
        require(len(blocks) == sum(e[2] for e in entries) == get(sm, off), "queue overlap")
        return blocks

    ip, deferred = queue(200), queue(240)
    require(cib_n != bm_n and not ip.intersection((cib_n, bm_n)), "IP double use")
    used_ip = ip | {cib_n, bm_n}
    require(used_ip <= set(range(77, 83)), "IP bounds")
    require(int.from_bytes(page(raw, 61 + slot), "little") ==
            sum(1 << (n - 77) for n in used_ip), "IP allocation map")

    if xid == 2:
        # The pre-file catalog is a single leaf. Only inspect the CIB and
        # its bitmap here, to make recycling observable.
        require(int.from_bytes(page(raw, bm_n), "little").bit_count() == COUNT - free,
                "retired bitmap count")
        return {"xid": 2, "checked": "space map only", "space_map": [cib_n, bm_n]}, None
    used = set(range(83))

    def claim(n, length=1):
        require(length and n + length <= COUNT, "allocation bounds")
        blocks = range(n, n + length)
        require(used.isdisjoint(blocks), f"duplicate allocation {n}")
        used.update(blocks)

    def physical(n, kind, sub=0):
        claim(n)
        version = get(page(raw, n), 16)
        require(0 < version <= xid, "future physical object")
        return checked(raw, n, version, kind | 0x40000000, n, sub)

    def omap(n):
        obj = physical(n, 11)
        a = physical(get(obj, 48), 2, 11)
        require(get(a, 16) == get(obj, 16), "OMAP root version")
        mappings = {}
        for k, v, _, _ in records(a):
            oid, version = unpack(k, 0, "QQ")
            require(0 < version <= xid and get(v, 0) == BS << 32, "OMAP value")
            require(oid not in mappings, "duplicate OMAP key")
            mappings[oid] = get(v, 8), version
        require(list(mappings) == sorted(mappings) and len(mappings) == get(a, 4080),
                "OMAP order/count")
        return mappings

    container = omap(get(nx, 160))
    require(list(container) == [get(nx, 184)] == [1026], "volume IDs")
    volume_n, version = container[1026]
    claim(volume_n)
    vol = checked(raw, volume_n, version, 13, 1026)
    require(version == xid and vol[32:36] == b"APSB" and get(vol, 216) == 0,
            "volume identity / snapshots")
    if xid == 5:
        require(unpack(vol, 224, "QQ") == (104, 15) and get(vol, 0x3e0) == xid,
                "volume counters")
        require(unpack(vol, 352, "QQ") == (STAMP + 1, xid), "writer history")
        require(vol[0x418:] == page(raw, 202)[0x418:], "undocumented extension changed")
    prior = len(used)
    catalog = omap(get(vol, 128))
    refs = physical(get(vol, 144), 2, 15)
    physical(get(vol, 152), 2, 16)

    def virtual(oid, kind):
        n, version = catalog.pop(oid)
        claim(n)
        return checked(raw, n, version, kind, oid, 14)

    root = virtual(get(vol, 136), 2)
    files = {}
    for key, pointer, _, _ in records(root):
        child = virtual(get(pointer, 0), 3)
        entries = list(records(child))
        require(key == entries[0][0], "catalog separator")
        for k, v, _, _ in entries:
            require(bytes(k) not in files, "duplicate key")
            files[bytes(k)] = bytes(v)
    require(not catalog and len(files) == get(root, 4080) == 129, "catalog rows")
    require(get(root, 4088) == 5, "catalog nodes")

    streams = {}
    owners = {}
    aliases = []
    inode = None
    for k, v in files.items():
        obj, kind = get(k, 0) & MASK, get(k, 0) >> 60
        if kind == 9 and get(v, 0) == 20:
            aliases.append((obj, k[12:-1]))
        if kind == 3 and obj == 20:
            inode = v
        if kind == 4 and get(v, 0, "H") & 1:
            # Stream-owned xattr versus the parent-owned resource forks.
            stream = get(v, 4)
            owners[stream] = stream if get(v, 0, "H") & 0x10 else obj
        if kind == 8:
            size, addr, crypto = unpack(v, 0, "QQQ")
            require(get(k, 8) == 0 and not size % BS and not crypto, "stream layout")
            require(obj not in streams, "multi-extent stream")
            streams[obj] = addr, size // BS
    require(sorted(aliases) == [(2, b"hardlink"), (19, b"file")], "aliases")
    require(inode and get(inode, 8) == 20 and get(inode, 56, "I") == 2 and
            get(inode, 80, "H") == 0o100644 and not get(inode, 68, "I"), "inode")
    require(unpack(inode, 112, "QQQ") == (16, BS, 0), "data stream")
    if xid == 5:
        require(unpack(inode, 24, "QQ") == (STAMP, STAMP) and get(inode, 136) == 32,
                "inode update")
    require(get(files[struct.pack("<Q", (6 << 60) | 20)], 0, "I") == 1, "stream refs")
    require(len(streams) == len(list(records(refs))) == get(refs, 4080) == 9, "extent count")
    expected_refs = sorted((addr, blocks, owners.get(stream, stream))
                           for stream, (addr, blocks) in streams.items())
    for (k, v, _, _), (addr, blocks, owner) in zip(records(refs), expected_refs, strict=True):
        require(get(k, 0) == (2 << 60) | addr and
                unpack(v, 0, "QQI") == ((1 << 60) | blocks, owner, 1), "extentref")
        claim(addr, blocks)
    require(len(used) - prior == get(vol, 88) == 98, "volume allocation count")
    require(not used & deferred, "active block deferred")
    used |= deferred
    require(int.from_bytes(page(raw, bm_n), "little") == sum(1 << n for n in used),
            "main allocation map")
    require(len(used) + free == COUNT, "free count")
    payload = page(raw, streams[20][0])[:16]
    require(payload == expected, "payload")
    return {"xid": xid, "catalog_records": len(files), "free": free,
            "deferred": len(deferred), "allocated": len(used), "payload_sha256": sha(payload),
            "file_block": streams[20][0], "space_map": [cib_n, bm_n]}, files


def exercise(raw):
    updates = build(raw)
    prior, directory = verify(raw, 4, OLD)
    original_space, _ = verify(raw, 2, None)
    require(original_space["space_map"] == [79, 80], "wrong retirement victim")
    old_views = [verify(raw, 3, OLD), (prior, directory)]

    # Every prefix consists of completed 4 KiB writes followed by one
    # interrupted write. This does not model reorderings or real flushes.
    image = bytearray(raw)
    cuts = []
    for n in ORDER:
        start = n * BS
        observations = []
        for end in range(512, BS + 1, 512):
            image[start:start + end] = updates[n][:end]
            candidate = bytes(image)
            if n == 0 and get(page(candidate, 0), 0) != checksum(page(candidate, 0)):
                observations.append("invalid block zero")
                verify(candidate, 5, NEW)  # ring dependency check only
                continue
            active = select(candidate)
            require(active in ((4, 5) if n == 2 else (5,) if n == 0 else (4,)),
                    f"premature switch at {n}")
            verify(candidate, active, NEW if active == 5 else OLD)
            observations.append(active)
        cuts.append({"block": n, "selected_after_each_512_bytes": observations})
    out = bytes(image)
    ring_only = raw[:BS] + out[BS:]
    require(select(ring_only) == 5 and get(ring_only, 16) == 4, "ring-only selection")
    require(verify(ring_only, 5, NEW) == verify(out, 5, NEW), "ring-only view")
    require(sum(o == "invalid block zero" for cut in cuts
                for o in cut["selected_after_each_512_bytes"]) == 1, "tear profile")
    require(select(out) == 5 and get(page(out, 0), 16) == 5, "commit incomplete")
    require({n for n in range(COUNT) if page(raw, n) != page(out, n)} == set(ORDER),
            "unexpected changed blocks")
    current, files = verify(out, 5, NEW)
    require(directory.keys() == files.keys(), "catalog keys changed")
    changed = [get(k, 0) for k in files if files[k] != directory[k]]
    require(sorted(changed) == [(3 << 60) | 20, (8 << 60) | 20], "catalog delta")
    for k, before in directory.items():
        if before == files[k]:
            continue
        # For the two modified rows, permit only mtime, ctime, total bytes
        # written, and the physical extent address to differ.
        start = (24, 32, 136) if get(k, 0) >> 60 == 3 else (8,)
        original = bytearray(files[k])
        for off in start:
            original[off:off + 8] = before[off:off + 8]
        require(original == before, "unintended row changes")
    for xid, old in zip((3, 4), old_views, strict=True):
        require(verify(out, xid, OLD) == old, f"lost XID {xid}")
        require(verify(ring_only, xid, OLD) == old, f"lost ring-only XID {xid}")

    rejections = {}

    def reject(label, test, reason):
        try:
            test()
        except ValueError as error:
            require(reason in str(error), f"unexpected rejection {label}: {error}")
            rejections[label] = str(error)
        else:
            raise ValueError(f"unexpected acceptance: {label}")

    reject("retired_xid2_space_map", lambda: verify(out, 2, None), "identity at 79")
    reject("changed_source", lambda: build(raw[:-1] + b"X"), "unrecognized")
    reject("second_transaction", lambda: build(out), "unrecognized")
    reject("length_change", lambda: build(raw, NEW + b"X"), "equal-length")
    reject("no_op", lambda: build(raw, OLD), "changed")

    def damaged(n, off, reseal):
        a = bytearray(page(out, n))
        a[off] ^= 1
        b = seal(a) if reseal else bytes(a)
        return out[:n * BS] + b + out[(n + 1) * BS:]

    for label, n, off, reseal, reason in (
        ("torn_leaf", 206, 32, False, "checksum"),
        ("data_corruption", 205, 0, False, "payload"),
        ("allocated_as_free", 80, 26, False, "main allocation"),
        ("ip_bitmap", 65, 0, False, "IP allocation"),
        ("queue_count", 23, 240, True, "queue overlap"),
        ("map_pointer", 1, 72, True, "checkpoint mapping"),
        ("extent_owner", 208, 4036 + 8, True, "extentref"),
        ("free_total", 79, 60, True, "chunk"),
    ):
        reject(label, lambda: verify(damaged(n, off, reseal), 5, NEW), reason)
    require(select(damaged(2, 40, False)) == 4, "bad NX did not fall back")
    return out, ring_only, {
        "ring_only_sha256": sha(ring_only),
        "input_sha256": sha(raw), "output_sha256": sha(out),
        "old_views_reverified": [row[0] for row in old_views],
        "new_view": current, "original_xid2": original_space,
        "aliases": ["/dir/file", "/hardlink"], "inode": 20,
        "new_payload": NEW.decode("ascii"), "fixed_logical_time_ns": STAMP,
        "catalog_delta": ["inode 20", "file extent 20 at logical 0"],
        "cow_old_to_new": COW, "ordered_interruptions": cuts,
        "corrupt_nx_fallback_xid": 4, "expected_rejections": rejections,
        "limits": [
            "One fixture only. Internal pool reuse inferred from its earlier checkpoints.",
            "XID 1 ring slots replaced. XID 2 descriptor remains with retired space map.",
            "Volume extension fields at 0x420 and 0x460 preserved, semantics unknown.",
            "Block zero can tear. No durable write, reordering, or device safety claim.",
            "No Apple fsck or macOS mount validation.",
        ],
    }


def plain(path, directory=True):
    for item in (*reversed(path.parents), path):
        info = item.lstat()
        require(not getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT
                and not stat.S_ISLNK(info.st_mode), "redirected path")
        require((stat.S_ISDIR if directory or item != path else stat.S_ISREG)(info.st_mode),
                "unexpected path type")
    return path


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--sibling-fixtures", action="store_true",
                        help="read the pinned fixture from ../development/artifacts/fixtures")
    args = parser.parse_args()
    source_root = ROOT.parent / "development" if args.sibling_fixtures else ROOT
    source = plain(source_root / "artifacts/fixtures/case_sensitive.img", False)
    require(source.stat().st_size == COUNT * BS, "fixture size")
    raw = source.read_bytes()
    out, ring_only, report = exercise(raw)
    dest = plain(ROOT)
    for name in ("artifacts", "scratch", uuid.uuid4().hex):
        dest = dest / name
        dest.mkdir(exist_ok=name in ("artifacts", "scratch"))
        plain(dest)
    for name, data in (("ring-only.img", ring_only), ("xid5.img", out)):
        target = dest / name
        with target.open("xb") as stream:
            stream.write(data)
        require(plain(target, False).read_bytes() == data, "output readback")
    require(plain(source, False).read_bytes() == raw, "source changed")
    with (dest / "experiment.json").open("x", encoding="utf-8") as stream:
        json.dump(report, stream, indent=2)
    print(dest)
    print(json.dumps(report["new_view"]))


if __name__ == "__main__":
    main()
