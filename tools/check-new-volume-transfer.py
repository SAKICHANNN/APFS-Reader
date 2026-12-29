"""One full, reproducible file through a fresh, privately owned native Windows drive.

python -I -B -X utf8 tools/check-new-volume-transfer.py --self-test
python -I -B -X utf8 tools/check-new-volume-transfer.py ABSOLUTE_APFS_EXE 192|512|1024|4096|16384
The offline test does not load Win32 helpers. Each live run retains both images,
the journal, events.jsonl and native.apfs.json for independent extraction.
"""
from hashlib import sha256, shake_256
import importlib.util
from pathlib import Path
import re
import runpy
import shutil
import sys
from time import monotonic, sleep
from uuid import UUID


PAGE, BLOCK, WINDOW = 4096, 65536, 1 << 20
PREFIX = 137
DIR, SUB, FILE = "Transfer", "Nested", "large.bin"
PATH = f"/{DIR}/{SUB}/{FILE}"
# Independent whole-file SHA-256 values from an interval-splicing oracle.
# The two directories and the file each cost exactly one 4 KiB entry.
CASES = {
    192: (8034, "87cd86c737105205594056287eeb64ede55da17877f68682c7740774672da26c",
          "267c7e055db445cece049121bdc515c7ca7f2e4cdfe067f089564fa0e231bcc0"),
    512: (21537, "28b11ef68160ab35598e197d107bcf744d441c9bec421f68b00da49dd664ac5d",
          "bd71cf13cd5609f46b33368a80149a4983ff202ddbb5f88403b09c5454a60f45"),
    1024: (43060, "4db94bfdb6d46a6374088731a1bcb6072b4fead72bf2de55306b6be1f069a2d0",
           "73bba60a941fa49ec45359ce3c41735f995a28ac3de68e29f3d4215dfe10c82b"),
    4096: (172287, "2d8fb6a86a4c582f7d0db5878042cda52c68f4753297f89e0114278be74b0f84",
           "992d591cfafb8de86b5ee84ccbae9397ffb8a78ae710b23ccba7890e6e657b47"),
    16384: (690249, "5f43dd76613a1e39daadba43f65f9aa33592cbc52c2c00b73fa3e67140400817",
            "46e07fff834840149f20c134c52df1eee1ecbf2e7c3245979a60e5fab5ed1171"),
}


def check(ok, reason):
    if not ok:
        raise RuntimeError(reason)


def ceil_div(n, divisor):
    return (n + divisor - 1) // divisor


class Vector:
    def __init__(self, mib):
        pages, self.initial, self.final = CASES[mib]
        self.mib, self.capacity = mib, pages * PAGE
        self.length = self.capacity - 3 * PAGE
        self.blocks = ceil_div(self.length, BLOCK)
        self.requests = 1 + ceil_div(self.length - PREFIX, WINDOW)
        self.seed = f"native-transfer-v1/{mib}/".encode("ascii")
        self.patches = [(edge - 1027, shake_256(self.seed + f"patch/{edge}".encode()).digest(8197))
                        for edge in (2048 * WINDOW, 1024 * WINDOW, 512 * WINDOW,
                                      256 * WINDOW, 128 * WINDOW, 64 * WINDOW,
                                      16 * WINDOW, WINDOW, BLOCK, PAGE)
                        if edge < self.length]
        # One full manifest and seal at every planned length. The three names,
        # root and file descriptors fit in one page in addition to the 52-byte
        # references. No savings are assumed for delta records or sparse bytes.
        def snapshot(blocks):
            return ceil_div(52 * blocks + PAGE, 4072) + 1

        complete = snapshot(self.blocks)
        extra = len(self.patches) + 20
        # Charge 20 extra metadata commits up front. Each unaligned call
        # can rewrite one old block in addition to its newly covered blocks.
        commits = 0
        self.prefix = [PAGE * (1 + 20 * complete)]
        for i in range(self.requests):
            blocks = ceil_div(min(self.length, PREFIX + i * WINDOW), BLOCK)
            commits += snapshot(blocks)
            self.prefix.append(self.prefix[0] + PAGE * (17 * (blocks + i + 1) + commits))
        self.planned = self.prefix[-1] + len(self.patches) * PAGE * (2 * 17 + complete)
        self.rectangular = PAGE * (1 + 17 * (self.blocks + self.requests + 2 * len(self.patches)) +
                                   (self.requests + extra) * complete)
        check(self.planned <= self.rectangular, "invalid manifest schedule")
        large_limits = {4096: 1280, 16384: 6336}
        self.limit = large_limits.get(mib, max(64, mib // 4)) * WINDOW
        check(self.planned + 20 * WINDOW <= self.limit <= large_limits.get(mib, 256) * WINDOW,
              "journal margin too small")

    def budget(self, issued, used):
        check(0 <= issued <= self.requests and used >= PAGE, "invalid progress")
        # Unexpected OS splits share the slack but may not consume bytes
        # reserved for a subsequent write. Keep checking at every probe.
        check(used + (self.planned - self.prefix[issued]) <= self.limit, "journal grew ahead of plan")

    def chunks(self):
        offset = 0
        while offset < self.length:
            n = min(WINDOW if offset else PREFIX, self.length - offset)
            yield offset, shake_256(self.seed + str(offset).encode()).digest(n)
            offset += n

    def receipt(self):
        return [dict(OriginalPath=PATH, Size=self.length, SHA256=self.final.upper())]


def readback(stream, length, expected):
    digest = sha256()
    check(stream.seek(0) == 0, "cannot rewind")
    for at in range(0, length, WINDOW):
        size = min(WINDOW, length - at)
        data = stream.read(size)
        check(len(data) == size, f"short read at {at}")
        digest.update(data)
    check(stream.read(1) == b"", "unexpected trailing bytes")
    check(digest.hexdigest() == expected, "file SHA-256 mismatch")


def self_test():
    from io import BytesIO

    for mib in CASES:
        v = Vector(mib)
        before, after = sha256(), sha256()
        records = pos = 0
        for offset, data in v.chunks():
            check(offset == pos and 0 < len(data) <= WINDOW, "non-contiguous window")
            check(not pos or pos % BLOCK == PREFIX, "lost unaligned start")
            records += 1
            before.update(data)
            chunk = bytearray(data)
            pos += len(chunk)
            for at, patch in v.patches:
                lo, hi = max(offset, at), min(pos, at + len(patch))
                if hi > lo:
                    chunk[lo-offset:hi-offset] = patch[lo-at:hi-at]
            after.update(chunk)
        check(records == v.requests and pos == v.length, "wrong write schedule")
        if mib == 16384:
            check(v.rectangular == 9372418048 and v.planned == 6333911040 and
                  v.limit - v.planned >= 9216 * WINDOW - v.rectangular, "large transfer slack reduced")
        for i, usage in enumerate(v.prefix):
            threshold = v.limit - v.planned + usage
            v.budget(i, threshold)
            try:
                v.budget(i, threshold + PAGE)
            except RuntimeError:
                continue
            raise RuntimeError("accepted premature use of a reserved page")
        check((before.hexdigest(), after.hexdigest()) == (v.initial, v.final), "unexpected vector")
        print(f"PASS {mib} MiB length={pos} writes={records} patches={len(v.patches)} "
              f"budget={v.planned}/{v.limit} SHA256={v.final}")
    good = bytes(range(251)) * 5000
    digest = sha256(good).hexdigest()
    readback(BytesIO(good), len(good), digest)
    for bad in (good[:-1], good + b"x", good[:BLOCK] + good[:BLOCK] + good[2*BLOCK:]):
        try:
            readback(BytesIO(bad), len(good), digest)
        except RuntimeError:
            continue
        raise RuntimeError("invalid readback accepted")
    print("PASS rejected short, extra and duplicated-page reads")


def runner(suite, base, v):
    host, client = suite.host, suite.client

    class Transfer(base):
        def command_timeout(self, command):
            # The offline hash command reads the entire large file twice.
            return super().command_timeout("workspace-check" if command == "hash" else command)

        def state(self, drive, *, between_hashes=False):
            row = self.current(drive, between_hashes=between_hashes)
            size = suite.counter(row, "workspaceBytes")
            check(PAGE <= size <= v.limit and size % PAGE == 0 and row["errors"] == 0 and
                  row["nativeCapacityBytes"] == v.capacity, "unexpected journal, error or capacity")
            check(row["workspaceFreeBytes"] >= v.limit - size, "insufficient journal headroom")
            return row

        def data(self, drive, ws, handle, live):
            oid, length = client.inspect(handle, ws.serial, False)
            check(length == 0 and self.state(drive)["nativeFreeBytes"] == v.length, "wrong initial file budget")

            def prove(size):
                ws.verify()
                check(client.inspect(handle, ws.serial, False) == (oid, size), "file identity or size changed")

            def full():
                prove(v.length)
                row = self.state(drive)
                check(row["nativeFreeBytes"] == 0 and row["openReadHandles"] > 0 and
                      row["nativeGeneration"] == row["workspaceGeneration"] > 0, "missing full checkpoint")
                return row

            start = monotonic()
            calls, probes = 0.0, 0.0
            digest = sha256()
            with client.stream(handle, "r+b") as out:
                for i, (offset, part) in enumerate(v.chunks()):
                    if i % 32 == 0:
                        check_started = monotonic()
                        prove(offset)
                        # Keep identity, handle, process and quota checks every
                        # 32 requests. Rehash the 16 GiB seed every 256 requests
                        # and at every lifecycle, quota and readback boundary.
                        sample = v.mib == 16384 and i % 256 != 0
                        state = self.state(drive, between_hashes=sample)
                        v.budget(i, state["workspaceBytes"])
                        if v.mib >= 4096:
                            self.emit("writing", request=i, bytes=offset, workspaceBytes=state["workspaceBytes"],
                                      fullSeedHash=not sample, freeBytes=shutil.disk_usage(self.cwd).free)
                        probes += monotonic() - check_started
                    check(out.tell() == offset, "wrong write position")
                    issued = monotonic()
                    size = out.write(part)
                    calls += monotonic() - issued
                    check(size == len(part), "short sequential write")
                    digest.update(part)
                written = monotonic()
            # The stream closes only the duplicate after fsync. All updates,
            # refusals and both full reads use the original private handle.
            flushed = monotonic()
            check(digest.hexdigest() == v.initial, "unexpected initial payload")
            first = full()
            v.budget(v.requests, first["workspaceBytes"])
            check(first["bytesWritten"] >= v.length, "incomplete write accounting")
            with client.stream(handle) as source:
                readback(source, v.length, v.initial)
            self.emit("full", session=drive.session, bytes=v.length, requests=v.requests,
                      sha256=v.initial, xid=first["nativeXid"], workspaceBytes=first["workspaceBytes"],
                      writeSeconds=written-start, writeCallsSeconds=calls, probeSeconds=probes,
                      generationAndHarnessSeconds=written-start-calls-probes, flushSeconds=flushed-written)

            with client.stream(handle, "r+b") as out:
                for offset, patch in v.patches:
                    prove(v.length)
                    check(out.seek(offset) == offset and out.write(patch) == len(patch), "short cross-page patch")
            updated = full()
            check(updated["nativeXid"] > first["nativeXid"] and
                  updated["workspaceGeneration"] > first["workspaceGeneration"], "patch checkpoint did not advance")
            self.reject(live, handle, v.length)
            check(live.flush(handle), "refused overflow poisoned FlushFileBuffers")
            current = full()
            check(all(updated[k] == current[k] for k in
                      ("workspaceGeneration", "workspaceBytes", "nativeXid", "nativeGeneration",
                       "nativeFreeBytes", "errors", "bytesWritten")), "rejection changed a commit")
            with client.stream(handle) as source:
                readback(source, v.length, v.final)
            self.emit("patched", session=drive.session, sha256=v.final, xid=current["nativeXid"],
                      patches=[(at, len(buf)) for at, buf in v.patches], refusedLength=v.length + 1,
                      eofError=112, writeError=112, workspaceBytes=current["workspaceBytes"])
            return current

        @staticmethod
        def reject(live, handle, length):
            c = live.c
            eof = c.c_int64(length + 1)
            ok = client.dispose(handle, 6, c.byref(eof), c.sizeof(eof))
            error = c.get_last_error()
            check(not ok and error == 112, f"EOF beyond quota: {ok=} {error=}")
            check(live.seek(handle, length, None, 0), "seek to EOF failed")
            written = live.base.D()
            ok = live.write(handle, b"!", 1, c.byref(written), None)
            error = c.get_last_error()
            check(not ok and error == 112 and written.value == 0, f"write beyond quota: {ok=} {error=}")

        def transfer(self, drive, live=None):
            create = live is not None
            check(self.owned.get(drive.letter) is drive and (drive.work is not None) == create,
                  "wrong session or phase")
            row = drive.verify(self.exe, self.rows())
            run = self

            class Workspace(client.Workspace):
                read_only = not create
                empty = create

                def source(ws):
                    drive.verify(run.exe, run.rows())
                    check(ws.device == drive.device and (not create or ws.root_id == 1), "unexpected root")
                    check(client.names(ws.root, empty_root=ws.empty) == ([] if ws.empty else [DIR]),
                          "unexpected initial or final root contents")

            ws = Workspace(drive.letter, row["volumeSerialNumber"])
            check(ws.device == drive.device, "unexpected mapping before root open")
            with ws.pin():
                with ws.child(ws.root, DIR, folder=True, create=create) as home:
                    with ws.child(home, SUB, folder=True, create=create) as folder:
                        with ws.child(folder, FILE, create=create, mutable=create, share=0 if create else 3) as handle:
                            if create:
                                last = self.data(drive, ws, handle, live)
                            else:
                                check(client.inspect(handle, ws.serial, False)[1] == v.length, "wrong remounted EOF")
                                with client.stream(handle) as source:
                                    readback(source, v.length, v.final)
                                last = drive.verify(self.exe, self.rows())
                                check(last["bytesRead"] > 0 and last["bytesWritten"] == last["errors"] == 0,
                                      "unexpected read-only activity")
                        check(client.names(folder) == [FILE], "unexpected file set")
                    check(client.names(home) == [SUB], "unexpected subdirectories")
                ws.empty = False
            return last

        def finish(self, drive, last):
            deadline = monotonic() + 15
            while True:
                idle = self.state(drive)
                if idle["activeReads"] == idle["openReadHandles"] == 0:
                    break
                check(monotonic() < deadline, "handles still busy")
                sleep(0.15)
            check(idle["workspaceGeneration"] >= last["workspaceGeneration"] and
                  idle["nativeXid"] >= last["nativeXid"] and idle["nativeFreeBytes"] == 0, "stale state")
            ended = self.detach(drive)
            drive.source(ended)
            length = suite.counter(ended, "workspaceBytes")
            check(ended["errors"] == ended["nativeFreeBytes"] == 0 and
                  ended["workspaceGeneration"] == ended["nativeGeneration"] == idle["workspaceGeneration"] and
                  ended["nativeXid"] >= idle["nativeXid"] and length == idle["workspaceBytes"] <= v.limit,
                  "wrong final checkpoint")
            log = self.logs[self.work] = suite.fingerprint(self.work, workspace_bytes=length)
            check(log[2] == ended["workspaceSha256"].lower(), "workspace digest differs")
            files = v.receipt()
            image = self.images["output"] = self.image_file(self.target, ended["nativeXid"], files)
            check(image.container == UUID(ended["nativeContainerId"]) and image.volume == UUID(ended["nativeVolumeId"])
                  and image.stamp[2] == ended["nativeSha256"].lower(), "wrong output identity or digest")
            self.manifest(image, files)
            audit = self.call("workspace-check", "--image", str(self.seed), "--workspace", str(self.work))["result"]
            check(audit["sourceBytes"] == length and audit["generation"] == ended["workspaceGeneration"] and
                  audit["blocks"] == v.blocks and audit["payloadBytes"] == v.length, "wrong journal replay")
            body = self.call("hash", "--image", str(self.target), "--path-mode", "original",
                             "--path", PATH, "--expected", v.final)
            check(body["type"] == "hash" and body["length"] == v.length and body["same"] is True and
                  body["expectedMatches"] is True and body["first"].lower() == body["second"].lower() == v.final,
                  "offline APFS payload mismatch")
            self.emit("detached", session=drive.session, nativeXid=ended["nativeXid"],
                      generation=ended["workspaceGeneration"], workspaceBytes=length,
                      workspaceSha256=log[2], nativeSha256=image.stamp[2], blocks=v.blocks, files=files)
            return ended["nativeXid"]

        def exercise(self):
            self.target = self.cwd / "native.apfs"
            self.seed = self.cwd / "native.apfs.base.apfs"
            self.work = self.cwd / "native.apfs.apfswork"
            for name in ("check-cycle-client.py", "check-live-client.py"):
                suite.pin(self.held, suite.ROOT / "tools" / name)
            live = suite.companion("check-live-client.py")
            seed_charge = {4096: 32, 16384: 64}
            images = v.mib + seed_charge.get(v.mib, v.mib)
            minimum = (images + (512 if v.mib in seed_charge else 160)) * WINDOW + v.limit
            check(shutil.disk_usage(self.cwd).free >= minimum, "insufficient room for images and journal")
            self.emit("expected", mib=v.mib, minimumFreeBytes=minimum, plannedLogBytes=v.planned,
                      maxLogBytes=v.limit, flatLogBound=v.rectangular, vector="native-transfer-v1", files=v.receipt())
            rows = self.rows()
            letter = next((x for x in host.LETTERS if all(r["letter"] != x for r in rows)
                           and host.mapping(x) is None), None)
            check(letter, "need one free T-Z letter")
            drive = self.acquire(letter)
            self.manifest(self.images["seed"], [])
            last = self.transfer(drive, live)
            xid = self.finish(drive, last)
            readonly = self.acquire(letter, readonly=xid)
            self.transfer(readonly)
            final = self.detach(readonly)
            readonly.source(final)
            check(final["bytesWritten"] == final["errors"] == 0 and
                  final.get("nativeSha256") is None and final.get("workspaceSha256") is None,
                  "read-only session produced changes or a save receipt")
            self.free(letter)
            self.emit("remounted", session=readonly.session, xid=xid, bytes=v.length, sha256=v.final)

    return Transfer


def main(exe, mib):
    here = Path(__file__).absolute()
    root = here.parents[1]
    # Check the selected offline checkout before handing control to the
    # host. It separately pins both the exact local CLI and the scratch tree.
    check(runpy.run_path(str(here.with_name("driver-lab.py")))["allowed"](root, dedicated=True) and
          exe.is_absolute() and exe.drive.upper() == here.drive.upper() and
          ".." not in exe.parts and ".." not in here.parts, "expected isolated project run")
    v = Vector(mib)
    spec = importlib.util.spec_from_file_location("transfer_images", here.with_name("check-image-drive.py"))
    images = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(images)
    original = images.runner

    def factory(suite):
        native = suite.companion("check-new-drive.py")
        native.SIZE = mib * WINDOW
        return runner(suite, native.runner(images, original(suite), suite), v)

    images.runner = factory
    images.main(exe)


if __name__ == "__main__":
    check(sys.flags.isolated and sys.flags.dont_write_bytecode, "use python -I -B")
    if sys.argv[1:] == ["--self-test"]:
        self_test()
    elif len(sys.argv) == 3 and sys.argv[2] in {str(m) for m in CASES}:
        main(Path(sys.argv[1]), int(sys.argv[2]))
    else:
        raise SystemExit(__doc__)
