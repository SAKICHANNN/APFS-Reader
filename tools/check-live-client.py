"""Private child of the live checkpoint test. One pinned workspace, no arguments."""
from contextlib import contextmanager
import ctypes as c
import json
from pathlib import Path
import runpy
import sys
from types import SimpleNamespace


cycle = SimpleNamespace(**runpy.run_path(str(Path(__file__).with_name("check-cycle-client.py"))))
base, check = cycle.base, cycle.check
seek = base.api(base.kernel, "SetFilePointerEx", base.w.BOOL, base.H, c.c_int64, base.P, base.D)
write = base.api(base.kernel, "WriteFile", base.w.BOOL, base.H, base.P, base.D, base.w.LPDWORD, base.P)
flush = base.api(base.kernel, "FlushFileBuffers", base.w.BOOL, base.H)


def unique(pairs):
    values = dict(pairs)
    check(len(values) == len(pairs), "duplicate binding field")
    return values


def binding():
    line = sys.stdin.readline(16384)
    check(line.endswith("\n"), "incomplete binding")
    values = json.loads(line, object_pairs_hook=unique)
    check(set(values) == {"pid", "host", "started", "exe", "nonce", "run", "readOnly", "phase", "xid",
                          "letter", "serial", "device", "ids", "container", "volume", "image"} and
          all(type(values[k]) is int for k in ("pid", "host", "started", "serial", "xid")),
          "wrong live binding")
    req = SimpleNamespace(**values)
    home = cycle.validate(req)
    check(req.phase == 2 and req.xid == 1 and req.readOnly is False and req.ids == {} and
          req.image == cycle.BLANK, "only the 4 MiB blank fixture is allowed")
    return req, home


def expect(text):
    check(sys.stdin.readline(80) in (text + "\n", text + "\r\n"), "unexpected live test handshake")


class Live(cycle.Cycle):
    @contextmanager
    def report(self, home, data):
        # Cycle.existing is limited to ordinary edits in phases 3 and 4.
        # This extra open accepts only the already verified REPORT. The same
        # exclusive handle must prove its full contents before any write.
        check(not self.read_only and self.req.phase == self.xid and 2 <= self.xid <= 5,
              "not an edited workspace phase")
        self.verify()
        self.match(home, self.home, None)
        raw = base.component(cycle.REPORT)
        buf = c.create_string_buffer(raw)
        text = base.Unicode(len(raw), len(raw), c.addressof(buf))
        obj = base.Attributes(c.sizeof(base.Attributes), home, c.pointer(text), 0x1040, None, None)
        handle, ios = base.H(), base.IoStatus()
        # FILE_OPEN, no sharing, no reparse traversal, no delete or truncate.
        base.success(base.nt_open(c.byref(handle), 0x100087, c.byref(obj), ios, None, 0, 0, 1, 0x200060, None, 0))
        try:
            check(ios[1] == 1, "REPORT was not opened as an existing file")
            self.match(handle.value, cycle.REPORT, data)
            self.verify()
            yield handle.value
        finally:
            base.close(handle)

    def barrier(self, phase):
        self.verify()
        self.source()
        files = cycle.expected(self.home, phase)
        data = files[cycle.REPORT]
        nonce = self.req.nonce
        ready = f"READY {phase} {nonce}"
        with self.child(self.root, cycle.PIN, share=1) as marker, \
                self.child(self.root, self.home, folder=True) as home:
            self.match(marker, cycle.PIN, files[cycle.PIN])
            with self.report(home, data) as handle:
                # base.stream in edit() may already have called fsync. Send one
                # more same-value write at offset zero, without a writable CRT
                # stream, an intervening close, or an implicit stream flush.
                written = base.D()
                if not seek(handle, 0, None, 0) or not write(handle, data, len(data), c.byref(written), None):
                    raise c.WinError(c.get_last_error())
                check(written.value == len(data), "short REPORT overwrite")
                self.observed[cycle.REPORT] = self.match(handle, cycle.REPORT, data)
                self.verify()
                result = json.dumps(dict(phase=phase, nonce=nonce, ids=self.ids, files=self.observed, flushed=True))
                print(ready, flush=True)
                expect(ready)
                if not flush(handle):
                    raise c.WinError(c.get_last_error())
                print(result, flush=True)
                expect(f"NEXT {phase} {nonce}")
                self.verify()


def main():
    req, home = binding()
    with cycle.owner(req) as alive:
        # Keep the original request and source XID fixed. Only the edit phase
        # advances on the client's private copy, with the same live object IDs.
        client = Live(SimpleNamespace(**vars(req)), home, alive)
        with client.pin():
            print(req.nonce, flush=True)
            expect(req.nonce)
            retired = None
            for phase in range(2, 6):
                client.req.phase = phase
                client.edit()
                ids = client.ids
                check(set(ids) == set(cycle.expected(home, phase)) | {home} and
                      len(set(ids.values())) == len(ids) and all(2**63 <= n < 2**64 for n in ids.values()),
                      "unexpected live workspace IDs")
                if phase == 3:
                    retired = ids[cycle.AGAIN]
                if phase == 5:
                    check(ids[cycle.AGAIN] != retired, "recreated file reused its old ID")
                client.barrier(phase)
        check(alive(), "lost host")


if __name__ == "__main__":
    main()
