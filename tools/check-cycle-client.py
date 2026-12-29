"""Child of LabCycleMountTests only. No target paths or drive arguments."""
from contextlib import contextmanager
import ctypes as c
from hashlib import sha256
import json
import os
from pathlib import Path
import re
import runpy
import sys
from types import SimpleNamespace
from uuid import UUID

base = SimpleNamespace(**runpy.run_path(str(Path(__file__).with_name("check-workspace-client.py"))))
check = base.check
PIN, REPORT, DATA = "identity.txt", "report.txt", "slice.bin"
INITIAL, RENAMED, AGAIN = "initial.txt", "改名 📝.txt", "again.txt"
BLANK = "8956EE60F9465C172E70F6005E13CBE3B00AE574372477E34620FB45285351FB"


def expected(home, xid):
    if xid == 1:
        return {}
    files = {
        PIN: f"APFS cycle\n{home}\n".encode(),
        REPORT: f"revision {min(xid - 1, 3)}\n{home}\n".encode(),
        DATA: bytes((i * 17 + 9) % 251 for i in range(65573 if xid == 2 else 4093)),
        INITIAL if xid == 2 else RENAMED: b"same\n",
    }
    if xid != 4:
        files[AGAIN] = b"rebuilt\n" if xid == 5 else b"old\n"
    return files


def validate(req):
    uid = UUID(req.run)
    check(uid.version == 4 and str(uid) == req.run and
          str(UUID(req.nonce)) == req.nonce and UUID(req.nonce).version == 4 and
          req.nonce != req.run, "invalid challenge")
    project = Path(__file__).absolute().parents[1]
    check(sys.flags.isolated and sys.flags.dont_write_bytecode and len(sys.argv) == 1 and
          runpy.run_path(str(Path(__file__).absolute().with_name("driver-lab.py")))["allowed"](project) and
          Path.cwd() == project / "artifacts" / "scratch" / ("fresh-apfs-" + uid.hex), "wrong test folder")
    check(req.pid == os.getpid() and req.host == os.getppid() and req.host != req.pid and
          Path(req.exe).name.lower() in ("dotnet.exe", "apfs.tests.exe"), "not the test child")
    check(type(req.readOnly) is bool and type(req.phase) is int and 2 <= req.phase <= 5 and
          req.xid == (req.phase if req.readOnly else req.phase - 1) and
          len(req.letter) == 1 and req.letter in "TUVWXYZ" and 0 < req.serial <= 0xffffffff and
          re.fullmatch(r"\\Device\\[^\\]+", req.device), "bad mount binding")
    check(req.volume == "51fda764-883d-4e07-8d48-c58482cc29f1" and
          req.container == "486ae0b0-b2d4-48aa-8af0-d0ee84286d7b" and
          re.fullmatch("[0-9A-F]{64}", req.image) and (req.image == BLANK) == (req.xid == 1),
          "bad source binding")
    home = "Cycle-" + req.run
    check(set(req.ids) == set(expected(home, req.xid)) | ({home} if req.xid > 1 else set()) and
          len(set(req.ids.values())) == len(req.ids) and
          all(type(n) is int and 1 < n < 2**63 for n in req.ids.values()), "bad file IDs")
    return home


@contextmanager
def owner(req):
    k, h, d, p, b = base.kernel, base.H, base.D, base.P, base.w.BOOL
    process = base.api(k, "OpenProcess", h, d, b, d)(0x101000, False, req.host)
    if not process:
        raise c.WinError(c.get_last_error())
    try:
        times = base.api(k, "GetProcessTimes", b, h, p, p, p, p)
        query = base.api(k, "QueryFullProcessImageNameW", b, h, d, base.w.LPWSTR, p)
        wait = base.api(k, "WaitForSingleObject", d, h, d)
        path, size = c.create_unicode_buffer(32768), d(32768)
        stamps = [c.c_ulonglong() for _ in range(4)]
        check(times(process, *(c.byref(t) for t in stamps)) and stamps[0].value == req.started and
              query(process, 0, path, c.byref(size)) and Path(path.value) == Path(req.exe), "different host")
        yield lambda: wait(process, 0) == 258
    finally:
        base.close(process)


class Cycle(base.Workspace):
    def __init__(self, req, home, alive):
        self.req, self.home, self.alive = req, home, alive
        self.read_only = req.readOnly
        self.xid = req.xid
        self.ids = dict(req.ids)
        super().__init__(req.letter, req.serial)
        check(self.device == req.device and alive(), "unowned device")

    def verify(self):
        check(self.alive() and self.root_id == (2 if self.read_only else 1), "wrong process or root")
        super().verify()

    def match(self, handle, name, data):
        oid = base.inspect(handle, self.serial, data is None)[0]
        check(self.ids[name] == oid, "unexpected ID " + name)
        if data is not None:
            actual = self.read(handle, len(data))
            check(actual == data, "unexpected bytes " + name)
            return sha256(actual).hexdigest().upper()

    def source(self):
        files = expected(self.home, self.xid)
        self.observed = {}
        names = base.names(self.root, empty_root=True)
        check(names == (sorted([PIN, self.home]) if files else []), "unexpected root")
        if not files:
            return
        with self.child(self.root, PIN, share=1) as marker, self.child(self.root, self.home, folder=True) as home:
            self.observed[PIN] = self.match(marker, PIN, files.pop(PIN))
            self.match(home, self.home, None)
            check(base.names(home) == sorted(files), "unexpected directory listing")
            for name, payload in files.items():
                with self.child(home, name, share=1) as handle:
                    self.observed[name] = self.match(handle, name, payload)

    @contextmanager
    def existing(self, parent, name, before):
        # FILE_OPEN only. No truncation or deletion until the same exclusive
        # handle has proved its ID, parent, serial and complete old contents.
        phase = self.req.phase
        check(not self.read_only and ((phase == 3 and name in (REPORT, DATA, INITIAL)) or
                                      (phase == 4 and name in (REPORT, AGAIN))), "not a planned edit")
        self.verify()
        self.match(parent, self.home, None)
        raw = base.component(name)
        buf = c.create_string_buffer(raw)
        text = base.Unicode(len(raw), len(raw), c.addressof(buf))
        obj = base.Attributes(c.sizeof(base.Attributes), parent, c.pointer(text), 0x1040, None, None)
        access = 0x100081 | (6 if name in (REPORT, DATA) else 0x10000)
        handle, ios = base.H(), base.IoStatus()
        base.success(base.nt_open(c.byref(handle), access, c.byref(obj), ios, None, 0, 0, 1, 0x200060, None, 0))
        try:
            check(ios[1] == 1, "not an existing object")
            self.match(handle.value, name, before[name])
            self.verify()
            yield handle.value
        finally:
            base.close(handle)

    def create_file(self, parent, name, data):
        temporary = "draft.tmp" if name == REPORT else name
        with self.child(parent, temporary, create=True, mutable=True, share=0) as handle:
            oid, size = base.inspect(handle, self.serial, False)
            check(oid >= 2**63 and oid not in self.ids.values() and not size, "not a fresh file")
            self.ids[name] = oid
            with base.stream(handle, "r+b") as out:
                check(out.write(data) == len(data), "short write")
            if name != temporary:
                self.rename(parent, handle, name)

    def edit(self):
        phase = self.req.phase
        check(not self.read_only and self.xid == phase - 1, "not a workspace transition")
        self.verify()
        self.source()
        before, after = expected(self.home, self.xid), expected(self.home, phase)
        if phase == 2:
            self.create_file(self.root, PIN, after[PIN])
        with self.child(self.root, PIN, share=1) as marker:
            self.match(marker, PIN, after[PIN])
            with self.child(self.root, self.home, folder=True, create=phase == 2) as home:
                if phase == 2:
                    self.ids[self.home] = base.inspect(home, self.serial, True)[0]
                    check(self.ids[self.home] >= 2**63 and not base.names(home, empty_root=True), "not new")
                    for name in (REPORT, DATA, INITIAL, AGAIN):
                        self.create_file(home, name, after[name])
                else:
                    self.match(home, self.home, None)
                    if phase == 5:
                        self.create_file(home, AGAIN, after[AGAIN])
                    else:
                        with self.existing(home, REPORT, before) as report, base.stream(report, "r+b") as out:
                            out.seek(0)
                            check(out.write(after[REPORT]) == len(after[REPORT]), "short overwrite")
                        if phase == 3:
                            with self.existing(home, DATA, before) as data, base.stream(data, "r+b") as out:
                                out.truncate(len(after[DATA]))
                            with self.existing(home, INITIAL, before) as item:
                                self.rename(home, item, RENAMED)
                                self.ids[RENAMED] = self.ids.pop(INITIAL)
                        else:
                            with self.existing(home, AGAIN, before) as item:
                                self.erase(item)
                                del self.ids[AGAIN]
        self.xid = phase


def main():
    req = SimpleNamespace(**json.loads(sys.stdin.readline(16384)))
    home = validate(req)
    with owner(req) as alive:
        client = Cycle(req, home, alive)
        with client.pin():
            # Before this handshake, the host rejects mutating opens.
            print(req.nonce, flush=True)
            check(sys.stdin.readline(80).rstrip("\r\n") == req.nonce, "host did not authorize this phase")
            if not req.readOnly:
                client.edit()
        check(alive(), "lost host")
    print(json.dumps(dict(binding=vars(req), ids=client.ids, files=client.observed)), flush=True)


if __name__ == "__main__":
    main()
