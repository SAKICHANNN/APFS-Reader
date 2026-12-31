"""Verify the recorded transfer lab. Accept only a complete synthetic test report."""
import hashlib
import io
from pathlib import Path
import re
import runpy
import stat
import struct
import sys
import uuid

helpers = runpy.run_path(str(Path(__file__).resolve().with_name("check-tagged-edit.py")))
history, load, check = (helpers[key] for key in ("history", "load", "check"))
base = helpers["helpers"]
SIZE, PAGE, ROW = 4 << 20, 4096, 8200
MODES = ("complete", "checkpoint", "torn")


def transcript():
    check(not sys.argv[1:] and sys.flags.isolated and not sys.stdin.isatty(),
          "Pipe the recorded file report to python -I -B -X utf8 tools/check-existing-record.py")
    data = sys.stdin.buffer.read(1025)
    lines = data.removeprefix(b"\xef\xbb\xbf").splitlines()
    check(len(data) <= 1024 and len(lines) == 2 and
          re.fullmatch(rb"PASS  [1-9][0-9]* recorded file checks", lines[1]), "Incomplete transfer test")
    match = re.fullmatch(rb"RECORDFILE  (recorded-[0-9a-f]{32})((?: [0-9A-F]{64}){11})", lines[0])
    check(match, "Unexpected transfer report")
    return base["SCRATCH"] / match[1].decode("ascii"), match[2].split()


def payload(version, length):
    page = bytes((73 * i + 41 * version) & 255 for i in range(256))
    return (page * ((length + 255) // 256))[:length]


def inspect(reader, data, xid):
    entries = helpers["inventory"](reader, data, "Windows 交换卷", int(xid != 1))
    if xid == 1:
        check(not entries, "Expected an empty initial catalog")
        return
    if xid == 2:
        body = bytes(17 * PAGE) + payload(23, PAGE) + bytes(19 * PAGE - 13)
    elif xid == 3:
        body = payload(51, 7 * PAGE + 243)
    else:
        check(xid == 4, "Unexpected version")
        body = payload(52, 141 * PAGE + 37)
    check(set(entries) == {"holes.bin"}, "Changed file name")
    entry = entries["holes.bin"]
    check(entry[:4] == (16, 2, 0o100644, {}) and entry[-2:] == (len(body), body), "Changed file or identity")


def views(reader, data, last):
    with io.BytesIO(data) as stream:
        pairs = history["descriptor_pairs"](stream, SIZE, last)
        inspect(reader, data, last)
        for xid in range(last - 2, last):
            hide = [n for t, (slot, _) in pairs.items() if t > xid for n in (slot - 1, slot)]
            with history["Earlier"](stream, pairs[xid][1], hide) as view:
                inspect(reader, view.read(SIZE), xid)


def digest(data):
    return hashlib.sha256(data).digest()


def transaction(record, pin, old, new):
    check(len(old) == len(new) == SIZE and len(record) == PAGE + 160 * ROW and pin == digest(record),
          "Unbound change record")
    check(record[:8] == b"APFSRW01" and struct.unpack_from("<QQ", record, 8) == (SIZE, 3) and
          record[56:120] == digest(old) + digest(new) and struct.unpack_from("<II", record, 120) == (160, PAGE)
          and not any(record[128:PAGE]), "Unexpected record header")
    for image, xid in ((old, 3), (new, 4)):
        apsb = [at for at in range(0, SIZE, PAGE) if image[at + 32:at + 36] == b"APSB" and
                struct.unpack_from("<Q", image, at + 16)[0] == xid]
        check(len(apsb) == 1, "Volume header missing")
        volume_id = image[apsb[0] + 240:apsb[0] + 256]
        check(uuid.UUID(bytes=image[72:88]).bytes_le + uuid.UUID(bytes=volume_id).bytes_le == record[24:56],
              "Changed image identity")
    stages = [1] + [2] * 142 + [3] * 7 + [4] * 7 + [5, 6, 7]
    rebuilt, restored = bytearray(old), bytearray(new)
    seen, body = set(), bytearray()
    for i, stage in enumerate(stages):
        pos = PAGE + i * ROW
        step, page = struct.unpack_from("<II", record, pos)
        check(step == stage and 0 <= page < SIZE // PAGE and page not in seen, "Wrong transfer order or address")
        seen.add(page)
        at = page * PAGE
        before = record[pos + 8:pos + 8 + PAGE]
        after = record[pos + 8 + PAGE:pos + ROW]
        check(before == old[at:at + PAGE] and after == new[at:at + PAGE], "Wrong page pair")
        if stage in (1, 5, 6, 7):
            check(page == {1: 2, 5: 7, 6: 8, 7: 0}[stage] and (stage != 1 or not any(after)), "Descriptor order")
        if stage == 2:
            body.extend(after)
        rebuilt[at:at + PAGE] = after
        restored[at:at + PAGE] = before
    check(body == payload(52, 141 * PAGE + 37) + bytes(PAGE - 37), "Unordered payload or nonzero slack")
    check(rebuilt == new and restored == old, "Unrecorded bytes")


STOPS = ("Ready", "Retired", "PayloadSector", "Payload", "Objects", "Space", "Map", "Checkpoint",
         "PrimarySector", "Clean")


def hex_digest(data):
    return digest(data).hex().upper().encode("ascii")


def rebuild(record, observed, stop, pages=160):
    check(pages in (20, 160) and len(record) == PAGE + pages * ROW and len(observed) == SIZE, "Incomplete persisted transfer")
    old, new = bytearray(observed), bytearray(observed)
    changes = []
    for pos in range(PAGE, len(record), ROW):
        stage, page = struct.unpack_from("<II", record, pos)
        at = page * PAGE
        check(at <= SIZE - PAGE, "Page outside file")
        old[at:at + PAGE] = record[pos + 8:pos + 8 + PAGE]
        new[at:at + PAGE] = record[pos + 8 + PAGE:pos + ROW]
        changes.append((stage, at))
    # The expected observation is computed separately from the endpoints.
    # An incomplete transfer affects only the first sector of its first page.
    expected = bytearray(old)
    last = ("Ready", "Retired", "Payload", "Objects", "Space", "Map", "Checkpoint", "Clean")
    partial = {"PayloadSector": 2, "PrimarySector": 7}.get(stop)
    full = last.index(stop) if partial is None else partial - 1
    for stage, at in changes:
        if stage <= full:
            expected[at:at + PAGE] = new[at:at + PAGE]
        elif stage == partial:
            expected[at:at + 512] = new[at:at + 512]
            break
    check(expected == observed, "Unexpected exit point")
    return bytes(old), bytes(new)


def exits():
    check(sys.flags.isolated, "Run the exit test with python -I")
    import os
    import subprocess
    import pyfsapfs
    check(pyfsapfs.get_version() == "20261030", "Use tools/interop-requirements.txt")
    root, scratch, exe = base["ROOT"], base["SCRATCH"], base["TESTS"]
    for path in (scratch, exe, exe.with_suffix(".dll")):
        base["ordinary"](path)
        check(path.exists(), "Build the Release tests first")
    env = dict(os.environ, APFS_LAB_CHECKOUT=str(root), APFS_BUILD_OFFLINE="1")

    def child(command, *args, request=b""):
        return subprocess.run([exe, command, "--synthetic-only", *args], input=request, cwd=root, env=env,
                              stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=180)

    names = set()
    for stop in STOPS:
        run = child("existing-recorded-exit", stop)
        match = re.fullmatch(rb"RECORDEXIT  " + stop.encode("ascii") + rb" (recorded-[0-9a-f]{32}) "
                             rb"([0-9A-F]{64}) ([0-9A-F]{64}) ([0-9A-F]{64})\r?\n", run.stdout)
        check(run.returncode == 73 and match and not run.stderr, "Missing deliberate exit at " + stop)
        name, anchor, before, after = match.groups()
        check(name not in names, "Reused test folder")
        names.add(name)
        folder = scratch / name.decode("ascii")
        base["ordinary"](folder)
        leaves = {"complete." + suffix for suffix in ("pin", "changes", "bin")}
        check({p.name for p in folder.iterdir()} == leaves, "Unexpected files after exit")
        receipt = bytes.fromhex(anchor.decode("ascii"))
        pin = load(folder, "complete.pin", hex_digest(receipt))
        record = load(folder, "complete.changes", anchor)
        check(pin == receipt, "Missing independent digest")
        path = folder / "complete.bin"
        base["ordinary"](path)
        info = path.lstat()
        check(stat.S_ISREG(info.st_mode) and info.st_nlink == 1 and info.st_size == SIZE, "Invalid observation")
        with path.open("rb") as stream:
            snapshot = stream.read(SIZE + 1)
        check(len(snapshot) == SIZE, "Unexpected observation length")
        request = uuid.UUID(hex=name[9:].decode("ascii")).bytes_le + receipt
        bad = child("existing-recorded-read", request=request[:-1] + bytes([request[-1] ^ 1]))
        check(bad.returncode == 1 and not bad.stdout and b"independent digest mismatch" in bad.stderr,
              "Invalid restart anchor accepted")
        read = child("existing-recorded-read", request=request)
        status = re.fullmatch(rb"REOPENED  ([0-9A-F]{64}) ([0-9A-F]{64}) ([0-9A-F]{64}) "
                              rb"(True|False) (True|False)\r?\n", read.stdout)
        check(read.returncode == 0 and status and not read.stderr, "Fresh reader failed at " + stop)
        actual, prior, revised, first, last = status.groups()
        observed = load(folder, "complete.bin", actual)
        check(observed == snapshot, "Observation changed during recovery")
        old, new = rebuild(record, observed, stop)
        check(prior == before == hex_digest(old) and revised == after == hex_digest(new), "Wrong recovery hashes")
        check((first == b"True") == (observed == old) == (stop == "Ready") and
              (last == b"True") == (observed == new) == (stop == "Clean"), "Wrong restart state")
        transaction(record, pin, old, new)
        views(pyfsapfs, old, 3)
        views(pyfsapfs, new, 4)
        check(load(folder, "complete.pin", hex_digest(pin)) == pin and
              load(folder, "complete.changes", anchor) == record and {p.name for p in folder.iterdir()} == leaves,
              "Changed recovery inputs")
        print("EXIT", stop, name.decode("ascii"), actual.decode("ascii"), anchor.decode("ascii"), flush=True)
    print("PASS  10 process exits, 10 rejected anchors, 20 reconstructed images and 60 independent views")


def main():
    if sys.argv[1:] == ["--exits"]:
        return exits()
    folder, digests = transcript()
    base["ordinary"](folder)
    import pyfsapfs
    check(pyfsapfs.get_version() == "20261030", "Use tools/interop-requirements.txt")
    old = load(folder, "original.apfs", digests[-2])
    new = load(folder, "revised.apfs", digests[-1])
    check(new[:512] != old[:512] and new[512:PAGE] != old[512:PAGE], "Indistinguishable header sectors")
    for i, mode in enumerate(MODES):
        observed, record, pin = (load(folder, mode + suffix, digests[3 * i + j])
                                 for j, suffix in enumerate((".bin", ".changes", ".pin")))
        transaction(record, pin, old, new)
        size = {"complete": PAGE, "checkpoint": 0, "torn": 512}[mode]
        check(observed == new[:size] + old[size:PAGE] + new[PAGE:], "Unexpected interrupted file")
        check(digests[3 * i + 1:3 * i + 3] == digests[1:3], "Different transaction across cuts")
    views(pyfsapfs, old, 3)
    views(pyfsapfs, new, 4)
    print("PASS  11 hashes, 160 page pairs at 3 cuts, 6 APFS views and exact primary sectors")


if __name__ == "__main__":
    main()
