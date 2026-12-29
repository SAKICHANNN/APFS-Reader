"""Windows busy-detach acceptance for one newly created bundled-demo workspace.

python -I -B -X utf8 tools/check-workspace-busy.py ABSOLUTE_APFS_EXE
Retains the private workspace and JSONL receipts under this checkout's artifacts.
"""
from contextlib import contextmanager, ExitStack
import ctypes as ct
from ctypes import wintypes as w
from hashlib import sha256
import importlib.util
import os
from pathlib import Path
import sys
import time
from uuid import UUID, uuid4


def check(ok, why):
    if not ok:
        raise RuntimeError(why)


def write(apps, handle, data):
    count = w.DWORD()
    apps.win(apps.write_file(handle, data, len(data), ct.byref(count), None))
    check(count.value == len(data), "short synchronous WriteFile")


@contextmanager
def mapped_view(suite, ws, parent, name, seed):
    """Retain only a mapped view, never a Python mmap's duplicate file handle."""
    apps, api = suite.apps, suite.host.api
    create = api("CreateFileMappingW", w.HANDLE, w.HANDLE, w.LPVOID, w.DWORD, w.DWORD, w.DWORD, w.LPCWSTR)
    view = api("MapViewOfFile", w.LPVOID, w.HANDLE, w.DWORD, w.DWORD, w.DWORD, ct.c_size_t)
    unmap = api("UnmapViewOfFile", w.BOOL, w.LPVOID)
    flush = api("FlushViewOfFile", w.BOOL, w.LPVOID, ct.c_size_t)
    with ExitStack() as held:
        with apps.create(ws, parent, name, 0xc0000000) as (file, oid):
            write(apps, file, seed)
            apps.win(apps.flush(file))
            check(apps.identity(ws, file) == oid, "mapped file changed")
            section = create(file, None, 4, 0, 0, None)  # PAGE_READWRITE, current length
            apps.win(section)
            try:
                address = view(section, 2, 0, 0, len(seed))  # FILE_MAP_WRITE, not COPY
                apps.win(address)
                held.callback(lambda: apps.win(unmap(address)))
            finally:
                apps.close(section)
        # Both the FILE_CREATE handle and section handle have been closed.
        # Only the OS reference held by the view can keep this file busy.
        def change(offset, data):
            ws.verify()
            check(0 <= offset <= len(seed) - len(data), "patch outside view")
            ct.memmove(address + offset, data, len(data))

        yield oid, change
        # No writable reopen. Flush the whole view, unmap and verify actual
        # committed bytes via a fresh host, not merely a coherent cache read.
        ws.verify()
        apps.win(flush(address, len(seed)))


def probe(suite):
    client, apps, host = suite.client, suite.apps, suite.host

    class BusyRun(suite.Run):
        def current(self, drive):
            check(isinstance(drive, suite.Writable) and drive.handle and
                  self.owned.get(drive.letter) is drive and UUID(drive.session) in self.seen and
                  drive.row["sessionId"].lower() == drive.session and
                  drive.row["workspaceName"] == self.workspace.name, "unowned workspace")
            # Held process object, exact exe, CLI receipt, DOS target, serial
            # and APFS-LOCAL flags, even when called from failure cleanup.
            row = drive.verify(self.exe, self.rows())
            return {k: suite.counter(row, k) for k in ("openReadHandles", "activeReads", "bytesWritten",
                                                      "workspaceGeneration", "workspaceBytes", "errors")}

        def detach(self, drive):
            self.current(drive)
            super().detach(drive)

        def idle(self, drive):
            end = time.monotonic() + 8
            while True:
                row = self.current(drive)
                check(not row["errors"], "host reported an I/O error")
                if not (row["openReadHandles"] or row["activeReads"]):
                    return row
                check(time.monotonic() < end, "outstanding file after Close or unmap")
                time.sleep(0.15)

        def busy(self, drive, ws, reason, baseline, dirty=None):
            ws.verify()
            row = self.current(drive)
            self.emit("detach-probe", probe=reason, session=drive.session, pid=drive.row["hostPid"],
                      letter=drive.letter, before=baseline, atRequest=row)
            try:
                # Issue a real request even if the sampling counter regressed.
                # No successful or ambiguous response permits further writes.
                if dirty:
                    dirty()  # after the last CLI inventory, just before detach
                self.call("detach", "--drive", drive.letter, "--session", drive.session, reject=host.BUSY)
                after = self.current(drive)
                ws.verify()
                for sample in (row, after):
                    check(sample["openReadHandles"] == 1 and sample["activeReads"] == sample["errors"] == 0,
                          "busy protection missing or another reader confounded the probe")
            except Exception as error:
                self.emit("probe-failed", probe=reason, session=drive.session, error=str(error))
                raise
            self.emit("busy-rejected", probe=reason, session=drive.session, after=after)
            return after

        def writer(self, drive, ws, parent, name):
            before = self.idle(drive)
            first, last = os.urandom(8192), os.urandom(157)
            # No FILE_READ_DATA, no second open and no duplicate during detach.
            with apps.create(ws, parent, name, 0x40000000) as (file, oid):
                write(apps, file, first)
                self.busy(drive, ws, "write-only", before)
                check(apps.identity(ws, file) == oid, "original writer lost its identity")
                write(apps, file, last)
                apps.win(apps.flush(file))
                with ws.child(parent, name) as reader:
                    check(apps.identity(ws, reader) == oid and
                          apps.read(ws, reader, len(first + last)) == first + last, "writer stopped after refusal")
            return oid, first + last

        def mapping(self, drive, ws, parent, name):
            self.idle(drive)
            data = bytearray(os.urandom(131072))
            with mapped_view(suite, ws, parent, name, bytes(data)) as (oid, change):
                before = self.current(drive)
                # Dirty two pages across a workspace block boundary after
                # closing the writer. Windows can start lazy writeback even
                # before we request a flush, so record observed byte deltas.
                def dirty():
                    data[65530:65562] = os.urandom(32)
                    change(65530, bytes(data[65530:65562]))

                after = self.busy(drive, ws, "mapped-view-only", before, dirty)
                data[-32:] = os.urandom(32)
                change(len(data) - 32, bytes(data[-32:]))
            flushed = self.idle(drive)
            self.emit("unmapped", session=drive.session, flushed=flushed,
                      bytesWrittenByNextSample=after["bytesWritten"] - before["bytesWritten"])
            check(flushed["bytesWritten"] > before["bytesWritten"] and
                  flushed["workspaceGeneration"] > before["workspaceGeneration"], "mapped writes not committed")
            return oid, bytes(data)

        def files(self, drive, directory, expected=None):
            self.current(drive)
            ws = client.Workspace(drive.letter, drive.row["volumeSerialNumber"])
            check(ws.device == drive.device, "wrong DOS target before pin")
            with ws.pin():
                self.current(drive)
                if expected is None:
                    # Close the tracked creation handle before either probe.
                    with ws.child(ws.root, directory, folder=True, create=True) as new:
                        check(not client.names(new), "fresh directory not empty")
                with ws.child(ws.root, directory, folder=True) as parent:
                    if expected is None:
                        expected = {}
                        for operation in (self.writer, self.mapping):
                            name = str(uuid4()) + ".bin"
                            expected[name] = operation(drive, ws, parent, name)
                    check(client.names(parent) == sorted(expected), "wrong directory contents")
                    for name, (oid, content) in expected.items():
                        with ws.child(parent, name) as file:
                            check(client.inspect(file, ws.serial, False) == (oid, len(content)) and
                                  apps.read(ws, file, len(content)) == content, "file ID, EOF or bytes changed")
            row = self.idle(drive)
            self.emit("verified", session=drive.session, directory=directory, state=row,
                      files={n: dict(oid=oid, length=len(b), sha256=sha256(b).hexdigest())
                             for n, (oid, b) in expected.items()})
            return expected, row

        def exercise(self):
            inventory = self.rows()
            self.seen.update(UUID(row["sessionId"]) for row in inventory)
            free = [x for x in host.LETTERS if all(row["letter"] != x for row in inventory)
                    and host.mapping(x) is None]
            check(free, "no available T-Z test letter")
            letter = free[0]
            suite.absent(self.workspace)
            first = self.attach_demo(letter, path=self.workspace, create=True)
            check(first.row["workspaceGeneration"] == first.row["bytesWritten"] == 0, "nonempty fresh workspace")
            directory = "Busy-" + str(uuid4())
            expected, state = self.files(first, directory)
            self.detach(first)
            saved = suite.fingerprint(self.workspace)
            check(saved[1] == state["workspaceBytes"] and saved[1] > 4096 and not saved[1] % 4096,
                  "unexpected saved log size")
            self.emit("saved", length=saved[1], sha256=saved[2])
            again = self.attach_demo(letter, path=self.workspace)
            check(first.session != again.session and
                  first.row["volumeSerialNumber"] != again.row["volumeSerialNumber"], "reused session or serial")
            _, final = self.files(again, directory, expected)
            check(final["workspaceGeneration"] == state["workspaceGeneration"] and final["bytesWritten"] == 0,
                  "remount changed the saved revision")
            self.detach(again)
            self.free(letter)
            check(suite.fingerprint(self.workspace) == saved, "validation modified the workspace")

    return BusyRun


def main(exe):
    root = Path(__file__).absolute().parents[1]
    check(os.name == "nt" and len(root.drive) == 2 and root.drive.upper() != "F:" and
          exe.is_absolute() and exe.name.lower() == "apfs.exe" and
          any(exe.is_relative_to(p) for p in (root / "src" / "Cli" / "bin", root / "artifacts" / "scratch")) and
          not any(":" in s or s.endswith((".", " ")) for s in exe.parts[1:]), "expected project CLI")
    # A private module instance. Reuse its input pins, verified demo SHA-256,
    # exclusive scratch creation, JSONL writer, session cleanup and final hash.
    spec = importlib.util.spec_from_file_location("busy_host", root / "tools" / "check-workspace-host.py")
    suite = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(suite)
    suite.Run = probe(suite)
    suite.main(exe)


if __name__ == "__main__":
    check(len(sys.argv) == 2, "usage: python -I -B -X utf8 tools/check-workspace-busy.py ABSOLUTE_APFS_EXE")
    main(Path(sys.argv[1]))
