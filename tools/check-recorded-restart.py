"""Stop the last Windows save at ten points and reopen the generated files read-only."""
import os
from pathlib import Path
import re
import runpy
import stat
import subprocess
import sys
import uuid

chain = runpy.run_path(str(Path(__file__).resolve().with_name("check-recorded-chain.py")))
base, check, digest, load, recorded = (chain[k] for k in ("base", "check", "digest", "load", "recorded"))
SIZE = chain["SIZE"]


def observation(folder):
    path = folder / "live.apfs"
    base["ordinary"](path)
    info = path.lstat()
    check(stat.S_ISREG(info.st_mode) and info.st_nlink == 1 and info.st_size == SIZE, "Invalid live file")
    with path.open("rb") as stream:
        data = stream.read(SIZE + 1)
    check(len(data) == SIZE, "Short live file")
    return data


def verify(reader, folder, observed, report, stop, anchor):
    lines = report.splitlines()
    check(len(report) <= 4096 and len(lines) == 9, "Short recovery report")
    match = re.fullmatch(rb"RESTART  (recorded-[0-9a-f]{32}) ((?:[0-9A-F]{64} ){4})(True|False) (True|False)", lines[0])
    check(match and match[1].decode("ascii") == folder.name, "Wrong recovery folder")
    opening, proposed, head, actual = match[2].split()
    check(head == anchor and actual == digest(observed), "Mismatched observation or intent")
    steps = chain["parse_steps"](lines[1:], opening, proposed, b"PLAN")
    _, _, _, count, seal, before, after = steps[10]
    check(count == 20 and after == proposed, "Wrong latest transfer")
    transaction = load(folder, "10.changes", seal)
    old, new = recorded["rebuild"](transaction, observed, stop, count)
    check(digest(old) == before and digest(new) == after, "Incorrect endpoints")
    check((match[3] == b"True") == (old == observed) == (stop == "Ready") and
          (match[4] == b"True") == (new == observed) == (stop == "Clean"), "Wrong observed state")
    chain["verify"](reader, folder, opening, steps, head, new)
    check(observation(folder) == observed, "Reader changed the interrupted image")
    return opening, proposed


def main():
    check(not sys.argv[1:] and sys.flags.isolated, "Use python -I -B -X utf8 tools/check-recorded-restart.py")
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
    leaves = {"live.apfs", "changes.apfswork"} | {
        f"{xid}.{suffix}" for xid in range(3, 11) for suffix in ("changes", "pin", "intent")}
    for stop in recorded["STOPS"]:
        writer = child("existing-chain-exit", stop)
        match = re.fullmatch(rb"CHAINEXIT  " + stop.encode("ascii") +
                             rb" (recorded-[0-9a-f]{32}) ([0-9A-F]{64})\r?\n", writer.stdout)
        check(writer.returncode == 73 and match and not writer.stderr, "Writer did not reach " + stop)
        name, anchor = match.groups()
        check(name not in names, "Duplicate test folder")
        names.add(name)
        folder = scratch / name.decode("ascii")
        base["ordinary"](folder)
        check({p.name for p in folder.iterdir()} == leaves, "Unexpected exit files")
        observed = observation(folder)
        request = uuid.UUID(hex=name[9:].decode("ascii")).bytes_le + bytes.fromhex(anchor.decode("ascii"))
        bad = child("existing-chain-read", request=request[:-1] + bytes([request[-1] ^ 1]))
        check(bad.returncode == 1 and not bad.stdout and b"unbound or noncanonical intent" in bad.stderr,
              "Wrong terminal intent accepted")
        check(observation(folder) == observed, "Failed read changed the observation")
        read = child("existing-chain-read", request=request)
        check(read.returncode == 0 and not read.stderr, "Independent reader failed at " + stop)
        first, last = verify(pyfsapfs, folder, observed, read.stdout, stop, anchor)
        check({p.name for p in folder.iterdir()} == leaves, "Reader created extra files")
        print("RESTART", stop, folder.name, anchor.decode(), first.decode(), last.decode(),
              digest(observed).decode(), flush=True)
    print("PASS  10 process exits during save eight, 10 rejected anchors, 80 checked transactions and 250 APFS views")


if __name__ == "__main__":
    main()
