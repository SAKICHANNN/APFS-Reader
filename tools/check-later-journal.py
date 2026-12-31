"""Inspect the synthetic exit before the last recorded native write."""
import io
import os
from pathlib import Path
import re
import runpy
import struct
import subprocess
import sys
import uuid

restart = runpy.run_path(str(Path(__file__).resolve().with_name("check-recorded-restart.py")))
base, chain, check = (restart[k] for k in ("base", "chain", "check"))
digest, load, history = (chain[k] for k in ("digest", "load", "history"))
SIZE = chain["SIZE"]


def planned(folder, anchor):
    steps = {}
    expected = anchor
    for xid in range(9, 2, -1):
        data = load(folder, f"{xid}.intent", expected)
        check(len(data) == 256, "Wrong intent length")
        tag, saved, generation, length, count, page = struct.unpack_from("<8sQQQII", data, 0)
        check((tag, saved, page) == (b"APFSINT1", xid, 4096), "Unexpected transaction or block size")
        before, after, journal, record, expected = (
            data[i:i + 32].hex().upper().encode("ascii") for i in range(40, 169, 32))
        if xid < 9:
            check(after == steps[xid + 1][5] and generation < steps[xid + 1][0], "Discontinuous intent")
        steps[xid] = generation, length, journal, count, record, before, after
    check(expected == b"0" * 64 and steps[9][0] == 10, "Incomplete intent chain")
    return dict(sorted(steps.items()))


def verify(reader, folder, anchor, journal_hash, observed, candidate):
    steps = planned(folder, anchor)
    check(steps[9][-1] == digest(observed) and candidate != observed and len(candidate) == SIZE,
          "Candidate and observed image not separated")
    chain["verify"](reader, folder, steps[3][5], steps, anchor, observed, later=journal_hash)
    with io.BytesIO(candidate) as stream:
        pairs = history["descriptor_pairs"](stream, SIZE, 10)
        chain["inspect"](reader, candidate, 10)
        for version in (8, 9):
            slot, header = pairs[version]
            check(header == observed[slot * 4096:(slot + 1) * 4096], "Changed retained checkpoint")
            hide = [n for t, (index, _) in pairs.items() if t > version for n in (index - 1, index)]
            with history["Earlier"](stream, header, hide) as view:
                chain["inspect"](reader, view.read(SIZE), version)


def main():
    check(not sys.argv[1:] and sys.flags.isolated, "Use python -I -B -X utf8 tools/check-later-journal.py")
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

    result = child("existing-chain-exit", "BeforeIntent")
    match = re.fullmatch(rb"CHAINEXIT  BeforeIntent (recorded-[0-9a-f]{32}) ([0-9A-F]{64})\r?\n", result.stdout)
    check(result.returncode == 73 and match and not result.stderr, "Missing exit before the last intent")
    name, anchor = match.groups()
    folder = scratch / name.decode("ascii")
    base["ordinary"](folder)
    leaves = {"live.apfs", "changes.apfswork"} | {
        f"{xid}.{suffix}" for xid in range(3, 10) for suffix in ("changes", "pin", "intent")}
    check({p.name for p in folder.iterdir()} == leaves, "Unexpected files before the last intent")
    observed = restart["observation"](folder)
    path = folder / "changes.apfswork"
    base["ordinary"](path)
    info = path.lstat()
    check(path.is_file() and info.st_nlink == 1 and 0 < info.st_size <= SIZE, "Unexpected journal")
    with path.open("rb") as stream:
        journal = stream.read(SIZE + 1)
    check(len(journal) == info.st_size, "Journal changed during measurement")
    journal_hash = digest(journal)
    request = uuid.UUID(hex=name[9:].decode("ascii")).bytes_le + bytes.fromhex((anchor + journal_hash).decode("ascii"))
    for offset, reason in ((16, b"unbound or noncanonical intent"), (48, b"recorded workspace digest")):
        damaged = bytearray(request)
        damaged[offset] ^= 1
        bad = child("existing-chain-review", request=bytes(damaged))
        check(bad.returncode == 1 and not bad.stdout and reason in bad.stderr, "Bad review anchor accepted")
    one = child("existing-chain-review", request=request)
    two = child("existing-chain-review", request=request)
    check(not (one.returncode or two.returncode or one.stderr or two.stderr) and one.stdout == two.stdout,
          "Inconsistent read-only projection")
    verify(pyfsapfs, folder, anchor, journal_hash, observed, one.stdout)
    check({p.name for p in folder.iterdir()} == leaves and restart["observation"](folder) == observed and
          load(folder, "changes.apfswork", journal_hash) == journal, "Review changed a source")
    print("LATER", name.decode(), anchor.decode(), journal_hash.decode(), digest(observed).decode(), digest(one.stdout).decode())
    print("PASS  7 native edits, 11 journal seals, 2 rejected hashes, 2 equal projections and 25 APFS views")


if __name__ == "__main__":
    main()
