r"""Isolated Windows APFS-LOCAL demo transfer; JSONL on stdout and in a new run directory.

python -I -B tools/check-workspace-transfer.py D:\...\apfs.exe [--mib 8|24|64|128]
MiB is the rounded-up size. The last 64 KiB page is short by 137 bytes.
Read timings include SHA-256 and byte comparison. Write timings include flush
and fsync. Mount timings include the CLI, process and volume identity checks.
"""
import argparse
from contextlib import contextmanager, ExitStack
import ctypes as ct
from hashlib import sha256, shake_256
from io import BufferedRandom
from pathlib import Path
import runpy
import shutil
from time import perf_counter_ns
from types import SimpleNamespace
from uuid import uuid4

HERE = Path(__file__).absolute()
if not runpy.run_path(str(HERE.with_name("driver-lab.py")))["allowed"](HERE.parents[1]):
    raise RuntimeError("expected the driver test checkout")
host = SimpleNamespace(**runpy.run_path(str(HERE.with_name("check-workspace-host.py"))))
client, check = host.client, host.check
MIB, PAGE = 1 << 20, 65536
# SHA-256 before and after both patches, from a separate streaming generator.
VECTORS = {
    8: ("33581fb10347ce15f232ab0c8a4756b21e3f61b959d839fe9162981095f380f1",
        "3c85910e46f78970563e285f47d9340109db53df472770f640a2555a45f1f26b"),
    24: ("bf2d9dddd02258a8d72897866c115f55ee50e7186dbc6d3e4387dcbc7748ec17",
         "5e1e7656d6c5e9de5758e1ff06e16469ae62ac672d05255c99a54749ff2256e4"),
    64: ("ede3d55b6b5c189657ae81fe7b9401bacbe86cf4a070f11c4f45e224c6e5d35a",
         "077fcc620534bb51700a4cf1d1cefb9ec93d838ce38296694e1536ca2202e1e5"),
    128: ("19ab7ed380f0732e89cb79f8096dca4b2255b9ca67843fa487297e1b8e232d12",
          "cfb6f22bd40ab10a7d9029c946251911eb9cf50df98290c1d2928e8c64ab199d"),
}
SIZES = tuple(VECTORS)
FILE = "transfer.bin"
SEED = b"APFS-LOCAL transfer v1/"


def budget(mib):
    check(type(mib) is int and mib in SIZES, "unsupported transfer size")
    pages = mib * (MIB // PAGE)
    # One folder and one file. Budget a full manifest (52 bytes per logical
    # page plus 4 KiB of metadata) and a seal even when a delta would suffice.
    # Allow two callbacks per page plus 32 operations and eight extra data
    # pages for patches. This is a planning envelope, not a filesystem quota.
    snapshot = (52 * pages + 4096 + 4071) // 4072 + 1
    limit = 4096 * (1 + (pages + 8) * 17 + (2 * pages + 32) * snapshot)
    check(limit <= 640 * MIB, "unexpected change log budget")
    return limit


def payload(mib):
    check(mib in SIZES, "unsupported payload size")
    # Independent deterministic 1 MiB chunks. Never stage a second file.
    result = bytearray(mib * MIB - 137)
    for i in range(mib):
        n = min(MIB, len(result) - i * MIB)
        result[i*MIB:i*MIB+n] = shake_256(SEED + b"data/" + bytes([i])).digest(n)
    return result


def patches(mib):
    # Visit the higher address first, then a different 64 KiB boundary.
    start, slot = shake_256(SEED + b"positions/" + bytes([mib])).digest(2)
    boundaries = [(mib//2 + start % (mib//2 - 1)) * MIB, (1 + slot % 15) * PAGE]
    for i, (edge, back, n) in enumerate(zip(boundaries, (4117, 1009), (16387, 8171))):
        yield edge - back, shake_256(SEED + b"patch/" + bytes([i])).digest(n)


def match(ws, handle, identity):
    ws.verify()
    check(client.inspect(handle, ws.serial, False) == identity, "transfer file changed")


@contextmanager
def patch_handle(ws, home, anchor, identity):
    # A read handle held continuously since creation denies rename/deletion.
    # Open precisely that one child, nontruncating and without delete access.
    match(ws, anchor, identity)
    client.inspect(home, ws.serial, True)
    name = client.component(FILE)
    buf = ct.create_string_buffer(name)
    text = client.Unicode(len(name), len(name), ct.addressof(buf))
    attrs = client.Attributes(ct.sizeof(client.Attributes), home, ct.pointer(text), 0x1040, None, None)
    handle, ios = client.H(), client.IoStatus()
    # OBJ_DONT_REPARSE | OBJ_CASE_INSENSITIVE. Synchronous, OPEN_REPARSE_POINT,
    # non-directory, FILE_OPEN, share read only. No creation fallback.
    client.success(client.nt_open(ct.byref(handle), 0x100083, ct.byref(attrs), ios, None, 0,
                                  1, 1, 0x200060, None, 0))
    try:
        check(ios[1] == 1, "unexpected file disposition")
        match(ws, handle.value, identity)
        match(ws, anchor, identity)
        yield handle.value
    finally:
        client.close(handle)


def write(handle, offset, data):
    start = perf_counter_ns()
    with client.stream(handle, "r+b") as raw:
        output = BufferedRandom(raw, buffer_size=MIB)
        try:
            check(output.seek(offset) == offset, "unexpected write position")
            buf = memoryview(data)
            for pos in range(0, len(buf), MIB):
                part = buf[pos:pos+MIB]
                check(output.write(part) == len(part), "short application write")
            output.flush()
        finally:
            output.detach()  # client.stream fsyncs the duplicate before closing it
    return perf_counter_ns() - start


def read(handle, expected):
    digest = sha256()
    start = perf_counter_ns()
    with client.stream(handle) as source:
        source.seek(0)
        for pos in range(0, len(expected), MIB):
            piece = source.read(MIB)
            check(piece == expected[pos:pos+MIB], f"read mismatch near {pos}")
            digest.update(piece)
        check(source.read(1) == b"", "trailing transfer data")
    return perf_counter_ns() - start, digest.hexdigest()


def log_fingerprint(path, size, limit):
    # The small-fixture helper has a 64 MiB cap. Stream larger transfer logs
    # only after validating the host's final size and obtaining a read pin.
    with ExitStack() as held:
        host.pin(held, path)
        info = path.lstat()
        check(4096 < info.st_size == size <= limit and size % 4096 == 0, "change log size mismatch")
        digest = sha256()
        with path.open("rb") as data:
            for chunk in iter(lambda: data.read(MIB), b""):
                digest.update(chunk)
            check(data.tell() == size, "short log read")
        return info.st_ino, size, digest.hexdigest()


class Transfer(host.Run):
    def __init__(self, exe, cwd, events, mib):
        super().__init__(exe, cwd, events)
        self.mib, self.limit = mib, budget(mib)

    def state(self, drive):
        check(self.owned.get(drive.letter) is drive and isinstance(drive, host.Writable), "not our session")
        row = drive.verify(self.exe, self.rows())
        check(row["workspaceName"] == self.workspace.name and row["errors"] == 0 and
              row["recoveredTailBytes"] == 0, "workspace state changed")
        status = {key: host.counter(row, key) for key in ("workspaceGeneration", "workspaceBytes",
                                                          "workspaceFreeBytes", "bytesRead", "bytesWritten")}
        check(4096 <= status["workspaceBytes"] <= self.limit, "transfer exceeded log budget")
        check(status["workspaceFreeBytes"] >= self.limit - status["workspaceBytes"], "insufficient local space")
        return status

    def report(self, drive, action, elapsed, size, digest, **detail):
        state = self.state(drive)
        self.emit(action, session=drive.session, elapsedNs=elapsed, bytes=size, sha256=digest,
                  mibPerSecond=size*1e9/(MIB*elapsed) if elapsed else None, **detail, **state)
        return state

    def verify_read(self, drive, ws, handle, identity, expected, action):
        match(ws, handle, identity)
        elapsed, digest = read(handle, expected)
        known = VECTORS[self.mib][0 if action == "read-reopened" else 1]
        check(digest == known, "unexpected transfer SHA-256")
        match(ws, handle, identity)
        self.report(drive, action, elapsed, len(expected), digest)

    def populate(self, drive, ws, home, data):
        # Keep the file pinned across independent opens. Only FILE_CREATE on
        # this fresh directory can supply the identity used by patch_handle.
        with ExitStack() as handles:
            with host.apps.create(ws, home, FILE, 0xc0000000) as (writer, oid):
                identity = oid, len(data)
                match(ws, writer, (oid, 0))
                elapsed = write(writer, 0, data)
                match(ws, writer, identity)
                reader = handles.enter_context(ws.child(home, FILE))
                match(ws, reader, identity)
            status = self.report(drive, "write-flush", elapsed, len(data), sha256(data).hexdigest())
            check(status["bytesWritten"] > 0 and status["workspaceGeneration"] > 0, "no recorded write")
            self.verify_read(drive, ws, reader, identity, data, "read-reopened")
            with patch_handle(ws, home, reader, identity) as patch:
                for offset, change in patches(self.mib):
                    check(0 < offset < offset + len(change) <= len(data) and
                          offset//PAGE != (offset + len(change) - 1)//PAGE, "invalid patch range")
                    match(ws, patch, identity)
                    elapsed = write(patch, offset, change)
                    match(ws, patch, identity)
                    data[offset:offset+len(change)] = change
                    self.report(drive, "patch-flush", elapsed, len(change), sha256(change).hexdigest(),
                                offset=offset, fileSha256=sha256(data).hexdigest())
        return identity

    def phase(self, drive, first, data, prior=None):
        create = prior is None
        check((drive.session == first) == create, "unexpected session reuse")
        self.state(drive)
        host.exclusive(self.workspace)
        ws = client.Workspace(drive.letter, drive.row["volumeSerialNumber"])
        with ws.pin():
            with ws.child(ws.root, "Transfer-" + first, folder=True, create=create) as home:
                identity = self.populate(drive, ws, home, data) if create else prior
                check(client.names(home) == [FILE], "unexpected workspace directory contents")
                with ws.child(home, FILE) as opened:
                    self.verify_read(drive, ws, opened, identity, data,
                                     "read-patched" if create else "read-remounted")
        return identity

    def exercise(self):
        rows = self.rows()
        letter = next((x for x in host.host.LETTERS if all(r["letter"] != x for r in rows)
                       and host.host.mapping(x) is None), None)
        check(letter, "need one free T-Z letter")
        host.absent(self.workspace)
        data = payload(self.mib)
        check(sha256(data).hexdigest() == VECTORS[self.mib][0], "initial transfer vector changed")
        start = perf_counter_ns()
        first = self.attach_demo(letter, path=self.workspace, create=True)
        state = self.state(first)
        check(state["workspaceGeneration"] == state["bytesWritten"] == 0 and state["workspaceBytes"] == 4096,
              "not a new workspace")
        self.emit("created", session=first.session, elapsedNs=perf_counter_ns()-start, **state)
        identity = self.phase(first, first.session, data)
        saved = self.state(first)
        self.detach(first)
        log = log_fingerprint(self.workspace, saved["workspaceBytes"], self.limit)
        self.emit("saved", fileSha256=sha256(data).hexdigest(), logSha256=log[2], **saved)

        start = perf_counter_ns()
        again = self.attach_demo(letter, path=self.workspace)
        mounted = self.state(again)
        check(again.session != first.session and
              again.row["volumeSerialNumber"] != first.row["volumeSerialNumber"], "reused volume identity")
        self.emit("remounted", session=again.session, elapsedNs=perf_counter_ns()-start, **mounted)
        self.unchanged(saved, mounted)
        self.phase(again, first.session, data, identity)
        self.unchanged(saved, self.state(again))
        self.detach(again)
        check(log_fingerprint(self.workspace, saved["workspaceBytes"], self.limit) == log,
              "read-only remount changed log identity, size or digest")
        self.free(letter)
        self.emit("verified", bytes=len(data), sha256=sha256(data).hexdigest(), logSha256=log[2],
                  workspaceGeneration=saved["workspaceGeneration"], workspaceBytes=log[1])

    @staticmethod
    def unchanged(saved, current):
        check(current["bytesWritten"] == 0 and current["workspaceGeneration"] == saved["workspaceGeneration"]
              and current["workspaceBytes"] == saved["workspaceBytes"], "unexpected remount changes")


def main(exe, mib):
    limit = budget(mib)
    host.directory_volume()
    check(exe.is_absolute() and exe.name.lower() == "apfs.exe" and
          any(exe.is_relative_to(p) for p in (host.ROOT / "src" / "Cli" / "bin", host.ART / "scratch")),
          "expected this checkout's absolute CLI build or scratch package")
    with ExitStack() as held:
        for path in (host.ROOT, host.ART):
            host.pin(held, path, True)
        for path in (host.CLIENT, host.APPS, exe):
            host.pin(held, path)
        demo = exe.parent / "Demo.apfs"
        try:
            demo.lstat()
        except FileNotFoundError:
            demo = exe.parent / "runtime" / "Demo.apfs"
        host.pin(held, demo)
        before = host.fingerprint(demo)
        check(before[1:] == (4194304, host.host.DEMO), "bundled demo mismatch")
        check(shutil.disk_usage(host.ART).free >= limit + 256*MIB, "insufficient storage for transfer")
        cwd = host.ART / ("workspace-transfer-" + uuid4().hex)
        cwd.mkdir()
        host.pin(held, cwd, True)
        events = held.enter_context((cwd / "events.jsonl").open("x", encoding="utf-8"))
        run = Transfer(exe, cwd, events, mib)
        run.emit("start", directory=cwd.name, demo=before[2], mib=mib, logBudget=limit, bufferBytes=MIB)
        try:
            try:
                run.exercise()
            finally:
                run.cleanup()
        finally:
            check(host.fingerprint(demo) == before, "bundled demo changed")
        run.emit("passed", demo=before[2])


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("exe", type=Path)
    parser.add_argument("--mib", type=int, choices=SIZES, default=24)
    options = parser.parse_args()
    main(options.exe, options.mib)
