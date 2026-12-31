"""Rebuild the closed Windows callback chain in memory. No input file arguments."""
import hashlib
import io
from pathlib import Path
import re
import runpy
import struct
import sys
import uuid

recorded = runpy.run_path(str(Path(__file__).resolve().with_name("check-existing-record.py")))
base, history, helpers = (recorded[k] for k in ("base", "history", "helpers"))
check, load, payload, digest = (recorded[k] for k in ("check", "load", "payload", "hex_digest"))
SIZE, PAGE, ROW = 4 << 20, 4096, 8200


def transcript():
    check(not sys.argv[1:] and sys.flags.isolated and not sys.stdin.isatty(),
          "Pipe a recorded chain report to python -I -B -X utf8 tools/check-recorded-chain.py")
    data = sys.stdin.buffer.read(4097)
    lines = data.removeprefix(b"\xef\xbb\xbf").splitlines()
    check(len(data) <= 4096 and len(lines) == 10 and
          re.fullmatch(rb"PASS  [1-9][0-9]* recorded chain checks", lines[-1]), "Incomplete chain")
    match = re.fullmatch(rb"CHAIN  (recorded-[0-9a-f]{32}) ([0-9A-F]{64}) ([0-9A-F]{64}) ([0-9A-F]{64})", lines[0])
    check(match, "Unexpected chain header")
    folder, opening, final, anchor = match.groups()
    steps = parse_steps(lines[1:-1], opening, final, b"STEP")
    return base["SCRATCH"] / folder.decode("ascii"), opening, final, steps, anchor


def parse_steps(lines, opening, final, kind):
    check(len(lines) == 8 and kind in (b"STEP", b"PLAN"), "Incomplete transaction list")
    steps = {}
    previous_generation = previous_size = 0
    before = opening
    for xid, line in enumerate(lines, 3):
        row = re.fullmatch(kind + rb"  ([0-9]{1,2}) ([1-9][0-9]{0,5}) ([1-9][0-9]{0,6}) ([0-9A-F]{64}) "
                           rb"([1-9][0-9]{0,2}) ([0-9A-F]{64}) ([0-9A-F]{64})", line)
        check(row and int(row[1]) == xid, "Unexpected transaction position")
        generation, length = int(row[2]), int(row[3])
        check(generation > previous_generation and previous_size < length <= SIZE and before != row[7],
              "Regressed receipt")
        steps[xid] = generation, length, row[4], int(row[5]), row[6], before, row[7]
        before, previous_generation, previous_size = row[7], generation, length
    check(before == final, "Wrong last receipt")
    return steps


def restore(transaction, current, xid, count, before, after):
    check(len(transaction) == PAGE + count * ROW and len(current) == SIZE and digest(current) == after,
          "Changed checkpoint")
    check(transaction[:8] == b"APFSRW01" and struct.unpack_from("<QQ", transaction, 8) == (SIZE, xid - 1) and
          transaction[56:120].hex().upper().encode("ascii") == before + after and
          struct.unpack_from("<II", transaction, 120) == (count, PAGE) and not any(transaction[128:PAGE]),
          "Unexpected change header")
    check(uuid.UUID(bytes=current[72:88]).bytes_le == transaction[24:40], "Changed container")
    headers = [at for at in range(0, SIZE, PAGE) if current[at + 32:at + 36] == b"APSB" and
               struct.unpack_from("<Q", current, at + 16)[0] == xid]
    check(len(headers) == 1 and uuid.UUID(bytes=current[headers[0] + 240:headers[0] + 256]).bytes_le ==
          transaction[40:56], "Changed volume")
    previous = bytearray(current)
    stages, changes = [], {}
    for offset in range(PAGE, len(transaction), ROW):
        stage, block = struct.unpack_from("<II", transaction, offset)
        check(1 <= stage <= 7 and block < SIZE // PAGE and (stage == 7) == (block == 0), "Wrong recorded block")
        first = transaction[offset + 8:offset + 8 + PAGE]
        last = transaction[offset + 8 + PAGE:offset + ROW]
        if block in changes:
            prior, data = changes[block]
            check(prior == 1 and stage != 1 and data == first, "Unexplained repeated target")
        if stage == 1:
            check(not any(last), "Incomplete retirement")
        stages.append(stage)
        changes[block] = stage, first
        previous[block * PAGE:(block + 1) * PAGE] = first
    check(stages == sorted(stages) and stages[-3:] == [5, 6, 7] and digest(previous) == before,
          "Changed ordering or previous checkpoint")
    replay = previous.copy()
    for offset in range(PAGE, len(transaction), ROW):
        block = struct.unpack_from("<I", transaction, offset + 4)[0]
        replay[block * PAGE:(block + 1) * PAGE] = transaction[offset + 8 + PAGE:offset + ROW]
    check(replay == current, "Changed or unrecorded bytes")
    return bytes(previous)


def expected(xid):
    if xid == 1:
        return {}
    if xid <= 5:
        old = bytearray(17 * PAGE) + payload(23, PAGE) + bytes(19 * PAGE - 13)
        if xid >= 3:
            old[65535:65538] = b")*+"
        if xid <= 3:
            return {"holes.bin": (16, bytes(old))}
        result = {"work.bin": (16, bytes(old[:65537]))}
        if xid == 5:
            result["draft.bin"] = (17, payload(5, 8193))
        return result
    if xid in (6, 7):
        return {"work.bin": (17, payload(5, 8193) + (b"\xa1\xb2\xc3" if xid == 7 else b""))}
    if xid == 8:
        return {}
    new = bytearray(payload(9, 8205))
    if xid == 10:
        new[4095:4097] = b"7B"
    return {"result.bin": (18, bytes(new))}


def inspect(reader, image, xid):
    want = expected(xid)
    actual = helpers["inventory"](reader, image, "Windows 交换卷", len(want))
    check(set(actual) == set(want), f"Wrong paths at {xid}")
    for name, (key, body) in want.items():
        item = actual[name]
        check(item[:4] == (key, 2, 0o100644, {}) and item[-2:] == (len(body), body),
              f"Changed file or owner at {xid}")


def journal_seals(data):
    check(len(data) % PAGE == 0, "Short journal")
    seals = {}
    offset, number = len(data) - PAGE, 11
    while number >= 0:
        block = data[offset:offset + PAGE]
        tag = b"COMMIT01" if number else b"APFSLOG1"
        check(len(block) == PAGE and block[:8] == block[-8:] == tag and
              hashlib.sha256(block[:-40]).digest() == block[-40:-8], "Invalid journal seal")
        seals[number] = offset + PAGE
        if not number:
            check(offset == 0, "Unexpected opening seal")
            break
        at, generation, previous = struct.unpack_from("<QQQ", block, 8)
        check((at, generation) == (offset, number) and previous < at and previous % PAGE == 0 and
              block[32:64] == data[previous + PAGE - 40:previous + PAGE - 8], "Broken journal linkage")
        offset, number = previous, number - 1
    return seals


def intents(folder, steps, head):
    previous = bytes(32)
    for xid, (generation, length, journal, pages, record, before, after) in steps.items():
        header = struct.pack("<8sQQQII", b"APFSINT1", xid, generation, length, pages, PAGE)
        hashes = bytes.fromhex((before + after + journal + record).decode("ascii"))
        expected = header + hashes + previous + bytes(56)
        actual = load(folder, f"{xid}.intent", digest(expected))
        check(actual == expected, "Inconsistent prepared transaction")
        previous = hashlib.sha256(actual).digest()
    check(previous.hex().upper().encode("ascii") == head, "Wrong terminal intent anchor")


def verify(pyfsapfs, folder, opening, steps, head, image, later=None):
    intents(folder, steps, head)
    if later is None:
        check(list(steps) == list(range(3, 11)), "Missing completed native step")
        journal = load(folder, "changes.apfswork", steps[10][2])
        check(len(journal) == steps[10][1], "Unexpected journal length")
    else:
        check(list(steps) == list(range(3, 10)), "Missing earlier native step")
        journal = load(folder, "changes.apfswork", later)
        check(len(journal) > steps[9][1], "Missing newer workspace")
    seals = journal_seals(journal)
    for xid in reversed(steps):
        generation, length, journal_hash, count, anchor, before, after = steps[xid]
        check(seals.get(generation) == length and digest(journal[:length]) == journal_hash, "Wrong journal prefix")
        seal = bytes.fromhex(anchor.decode("ascii"))
        check(load(folder, f"{xid}.pin", digest(seal)) == seal, "Wrong recovery pin")
        record = load(folder, f"{xid}.changes", anchor)
        previous = restore(record, image, xid, count, before, after)
        with io.BytesIO(image) as stream:
            pairs = history["descriptor_pairs"](stream, SIZE, xid)
            inspect(pyfsapfs, image, xid)
            for version in (xid - 2, xid - 1):
                hide = [n for t, (slot, _) in pairs.items() if t > version for n in (slot - 1, slot)]
                with history["Earlier"](stream, pairs[version][1], hide) as view:
                    inspect(pyfsapfs, view.read(SIZE), version)
        image = previous
    check(digest(image) == opening, "Original image mismatch")
    inspect(pyfsapfs, image, 2)


def main():
    folder, opening, final, steps, head = transcript()
    base["ordinary"](folder)
    import pyfsapfs
    check(pyfsapfs.get_version() == "20261030", "Use tools/interop-requirements.txt")
    verify(pyfsapfs, folder, opening, steps, head, load(folder, "live.apfs", final))
    print("PASS  26 file hashes, 8 linked intents, 8 journal prefixes, 8 reverse and forward transfers, 25 independent APFS views")


if __name__ == "__main__":
    main()
