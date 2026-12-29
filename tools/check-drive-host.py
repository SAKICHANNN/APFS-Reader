"""Windows CLI host acceptance. Uses only the pinned, bundled --demo volume."""
from concurrent.futures import ThreadPoolExecutor
import ctypes as ct
from ctypes import wintypes as w
from hashlib import sha256
import json
import msvcrt
import os
from pathlib import Path
import stat
import subprocess as sp
import sys
from threading import Thread
import time
from uuid import UUID, uuid4

DEMO = "f66c3127dc608c90241feaf477c80bb14ba52d1668c42ede1a6e1c2adabb26d7"
VOLUME = UUID("15f1069c-a7a1-4a8d-87a2-e35d22626d64")
JOURNAL = {
    20: "da1c6af1650118ffe4606fc3a6708d1107f7df3bf402cd1b5e9d3ee796a27577",
    16: "04439de27bec7a9a070a76eee3814ccc22b748d50840dca06a573583a5bdc8aa",
}
LETTERS = "TUVWXYZ"
IDENTITY = ("sessionId", "hostPid", "letter", "root", "volumeId", "volumeXid",
            "volumeSerialNumber", "sourceKind", "resourceStreams", "readOnly", "startedUtc")
BUSY = "仍有文件正在读取或尚未关闭"

kernel = ct.WinDLL("kernel32", use_last_error=True)


def api(name, result, *parameters):
    fn = getattr(kernel, name)
    fn.argtypes = parameters
    fn.restype = result
    return fn


query = api("QueryDosDeviceW", w.DWORD, w.LPCWSTR, w.LPWSTR, w.DWORD)
volume = api("GetVolumeInformationW", w.BOOL, w.LPCWSTR, w.LPWSTR, w.DWORD,
             w.LPDWORD, w.LPDWORD, w.LPDWORD, w.LPWSTR, w.DWORD)
open_file = api("CreateFileW", w.HANDLE, w.LPCWSTR, w.DWORD, w.DWORD, w.LPVOID,
                w.DWORD, w.DWORD, w.HANDLE)
file_info = api("GetFileInformationByHandle", w.BOOL, w.HANDLE, w.LPDWORD)
open_process = api("OpenProcess", w.HANDLE, w.DWORD, w.BOOL, w.DWORD)
image_name = api("QueryFullProcessImageNameW", w.BOOL, w.HANDLE, w.DWORD, w.LPWSTR, w.LPDWORD)
wait = api("WaitForSingleObject", w.DWORD, w.HANDLE, w.DWORD)
close = api("CloseHandle", w.BOOL, w.HANDLE)


def check(ok, reason):
    if not ok:
        raise RuntimeError(reason)


def local(path):
    path = Path(os.path.abspath(path))
    check(len(path.drive) == 2 and path.drive.upper() != "F:", "expected local project path")
    for part in (*reversed(path.parents), path):
        entry = part.lstat()
        check(not entry.st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT, "redirected path")
    return path


def mapping(letter):
    check(len(letter) == 1 and letter in LETTERS, "outside test letter range")
    buf = ct.create_unicode_buffer(32768)
    if query(letter + ":", buf, len(buf)):
        return buf.value
    error = ct.get_last_error()
    if error != 2:
        raise ct.WinError(error)
    return None


def same(a, b):
    return all(a[key] == b[key] for key in IDENTITY)


def verify_host(handle, exe):
    check(wait(handle, 0) == 258, "host process not running")
    path = ct.create_unicode_buffer(32768)
    size = w.DWORD(len(path))
    if not image_name(handle, 0, path, ct.byref(size)):
        raise ct.WinError(ct.get_last_error())
    check(Path(path.value) == exe, "host image does not match CLI")


class Owned:
    def __init__(self, row, manager, letter, seen):
        sid = UUID(row["sessionId"])
        check(sid.int and sid not in seen and row["sourceKind"] == "demo" and
              row["letter"] == letter and row["root"] == letter + ":\\" and
              UUID(row["volumeId"]) == VOLUME and row["volumeXid"] in JOURNAL and
              row["readOnly"] is True and 0 < row["volumeSerialNumber"] <= 0xffffffff and
              row["hostPid"] > 0 and row["hostPid"] != manager, "unverified demo response")
        self.row = row
        self.letter = letter
        self.session = str(sid)
        self.path = Path(row["root"]) / "旅行手记" / "海岸日记.txt"
        self.device = mapping(letter)
        check(self.device, "demo mapping missing")
        # Keep this process object open so recycling the numeric PID cannot satisfy exit checks.
        self.handle = open_process(0x100000 | 0x1000, False, row["hostPid"])
        if not self.handle:
            raise ct.WinError(ct.get_last_error())
        seen.add(sid)

    def verify(self, exe, rows):
        current = [r for r in rows if r["letter"] == self.letter]
        check(len(current) == 1 and same(current[0], self.row), "session identity changed")
        verify_host(self.handle, exe)
        check(mapping(self.letter) == self.device, "DOS mapping changed")
        fs, serial, flags = ct.create_unicode_buffer(64), w.DWORD(), w.DWORD()
        if not volume(self.row["root"], None, 0, ct.byref(serial), None, ct.byref(flags), fs, len(fs)):
            raise ct.WinError(ct.get_last_error())
        check(fs.value == "APFS-RO" and serial.value == self.row["volumeSerialNumber"] and
              flags.value & 0x80000 and bool(flags.value & 0x40000) is self.row["resourceStreams"],
              "Win32 volume identity, read-only or stream flags changed")
        return current[0]

    def read(self, stream):
        # BY_HANDLE_FILE_INFORMATION is thirteen DWORDs, including the three FILETIMEs.
        info = (w.DWORD * 13)()
        if not file_info(msvcrt.get_osfhandle(stream.fileno()), info):
            raise ct.WinError(ct.get_last_error())
        check(info[7] == self.row["volumeSerialNumber"] and info[11] == 0 and info[12] == 41 and
              info[0] & 1 and not info[0] & 0x410, "journal handle identity")
        stream.seek(0)
        check(sha256(stream.read(4096)).hexdigest() == JOURNAL[self.row["volumeXid"]], "journal mismatch")

    def reject_write(self):
        # OPEN_EXISTING only. No data, creation or truncation, even on regression.
        probe = open_file(str(self.path), 0xc0000000, 7, None, 3, 0x00200000, None)
        if probe != w.HANDLE(-1).value:
            close(probe)
            raise RuntimeError("read/write access granted")
        check(ct.get_last_error() in (5, 19), "unexpected write rejection")


class Run:
    def __init__(self, exe, cwd):
        self.exe, self.cwd = exe, cwd
        self.owned = {}
        self.cleaning = None
        self.seen = set()

    def record(self, action, drive):
        event = dict(action=action, letter=drive.letter, session=drive.session,
                     pid=drive.row["hostPid"], serial=drive.row["volumeSerialNumber"],
                     xid=drive.row["volumeXid"])
        print(json.dumps(event), flush=True)
        with (self.cwd / "events.jsonl").open("a", encoding="utf-8") as output:
            output.write(json.dumps(event) + "\n")

    def new_owner(self, row, manager, letter):
        return Owned(row, manager, letter, self.seen)

    def command_timeout(self, command):
        return 45

    def delayed(self, command, client, letter, phase):
        # An expired deadline is a failed check, never proof of cancellation.
        # Record the exact manager for diagnosis even without a valid receipt.
        data = dict(action=phase, command=command, pid=client.pid, letter=letter)
        print(json.dumps(data), flush=True)
        try:
            name = f"command-{client.pid}-{uuid4().hex}.json"
            with (self.cwd / name).open("x", encoding="utf-8") as f:
                json.dump(data, f)
        except OSError as e:
            print(f"could not retain delayed command evidence: {e}", file=sys.stderr, flush=True)

    def inventory_for_cleanup(self, data):
        # The CLI can return exit 3 with valid peers alongside failures on
        # unrelated letters. Never treat an unresolved target as absent.
        drive = self.cleaning
        check(drive is not None and self.owned.get(drive.letter) is drive and
              data.get("type") == "drives" and isinstance(data.get("drives"), list) and
              isinstance(data.get("issues"), list) and data["issues"], "incomplete cleanup inventory")
        letters = [row["letter"] for row in data["drives"]]
        issues = [issue["letter"] for issue in data["issues"]]
        check(all(type(x) is str and len(x) == 1 and "D" <= x <= "Z" for x in letters + issues) and
              len(set(letters + issues)) == len(letters) + len(issues) and drive.letter not in issues,
              "unresolved or ambiguous cleanup peer")
        return data

    def call(self, *args, new=None, reject=False):
        # Drain both pipes independently. A worker inheriting either pipe must fail
        # acceptance, but keep a complete attach receipt for exact cleanup first.
        client = sp.Popen([self.exe, *args, "--json", "--quiet"], cwd=self.cwd,
                          stdin=sp.DEVNULL, stdout=sp.PIPE, stderr=sp.PIPE,
                          creationflags=sp.CREATE_NO_WINDOW)
        out, err = [], []

        def collect(pipe, dest):
            with pipe:
                dest.extend(pipe)

        readers = [Thread(target=collect, args=(pipe, dest), daemon=True)
                   for pipe, dest in ((client.stdout, out), (client.stderr, err))]
        for reader in readers:
            reader.start()
        # Popen.wait raises on timeout without terminating any process.
        delayed = None
        try:
            code = client.wait(timeout=self.command_timeout(args[0]))
        except sp.TimeoutExpired as timeout:
            if not new and args[0] != "detach":
                raise
            delayed = timeout
            letter = new or args[args.index("--drive") + 1]
            self.delayed(args[0], client, letter, "deadline exceeded")
            # Keep reading a late receipt. Never kill a manager or give a
            # timeout a passing result, even if registration later succeeds.
            try:
                code = client.wait(timeout=max(180, self.command_timeout(args[0])))
            except sp.TimeoutExpired:
                self.delayed(args[0], client, letter, "manager unresolved")
                code = None
        for reader in readers:
            reader.join(timeout=4)
        if new and out:
            try:
                first = json.loads(out[0])
                check(first["type"] == "drive" and new not in self.owned, "ambiguous attach receipt")
                drive = self.new_owner(first["drive"], client.pid, new)
                self.owned[new] = drive
            except Exception:
                self.delayed(args[0], client, new, "receipt unconfirmed")
                raise
            self.record("attach", drive)
        if delayed is not None:
            raise delayed
        check(all(not r.is_alive() for r in readers), f"{args[0]} inherited stdio after client exit")
        if reject:
            check(code in (1, 2) and not out and err, f"{args[0]} did not fail cleanly (exit {code})")
            if isinstance(reject, str):
                check(code == 1 and reject in b"".join(err).decode("utf-8", "replace"),
                      f"expected {args[0]} refusal containing {reject!r}")
            return
        if code == 3 and args == ("drives",) and self.cleaning is not None and len(out) == 1:
            return self.inventory_for_cleanup(json.loads(out[0]))
        if code or len(out) != 1:
            raise RuntimeError((args[0], code, b"".join(err).decode("utf-8", "replace")[:1024]))
        return json.loads(out[0])

    def rows(self):
        reply = self.call("drives")
        check(reply["type"] == "drives" and isinstance(reply["drives"], list), "invalid inventory")
        return reply["drives"]

    def attach(self, letter, xid=20, streams=False, refuse=False):
        check(mapping(letter) is None, "letter no longer free")
        args = ["attach", "--demo", "--drive", letter]
        if xid == 16:
            args += ["--checkpoint", "16"]
            if not refuse:
                args.append("--allow-partial")
        if streams:
            args.append("--resource-streams")
        self.call(*args, new=letter, reject=refuse)
        if refuse:
            check(mapping(letter) is None and not any(r["letter"] == letter for r in self.rows()),
                  "failed startup left a published session")
            return
        drive = self.owned[letter]
        status = drive.verify(self.exe, self.rows())
        check(status["volumeXid"] == xid and status["resourceStreams"] is streams, "wrong demo view")
        self.read(drive)
        return drive

    def read(self, drive):
        drive.verify(self.exe, self.rows())
        with drive.path.open("rb", buffering=0) as stream:
            drive.read(stream)

    def detach(self, drive, stale=None, busy=False):
        check(self.owned.get(drive.letter) is drive, "unowned detach")
        until = time.monotonic() + 8
        while True:
            # Source bytes can fail independent verification after the
            # manager has already activated our test letter. Cleanup must
            # still validate the live host, exact mount identity and idleness.
            proof = getattr(drive, "cleanup_identity", None) if self.cleaning is drive else None
            status = (proof or drive.verify)(self.exe, self.rows())
            check(all(type(status[k]) is int and 0 <= status[k] < 1 << 63
                      for k in ("activeReads", "openReadHandles")), "invalid activity counters")
            if busy or stale or not (status["activeReads"] or status["openReadHandles"]):
                break
            check(time.monotonic() < until, "still in use, refusing cleanup")
            time.sleep(0.15)
        if busy:
            check(status["openReadHandles"] > 0, "held file invisible to host")
        if stale:
            check(stale.letter == drive.letter and stale.session != drive.session and
                  UUID(stale.session) in self.seen and not stale.handle, "not an owned, retired session")
        refused = BUSY if busy else "盘符与挂载会话不匹配" if stale else False
        reply = self.call("detach", "--drive", drive.letter, "--session", (stale or drive).session,
                          reject=refused)
        if refused:
            drive.verify(self.exe, self.rows())
            self.record("busy rejected" if busy else "stale rejected", drive)
            return
        check(reply["type"] == "detached" and same(reply["drive"], drive.row), "wrong detach receipt")
        check(wait(drive.handle, 5000) == 0 and mapping(drive.letter) is None, "host or letter not released")
        check(not any(r["sessionId"] == drive.session for r in self.rows()), "session still published")
        self.owned.pop(drive.letter)
        close(drive.handle)
        drive.handle = None
        self.record("released", drive)
        return reply["drive"]

    def exercise(self):
        rows = self.rows()
        self.seen.update(UUID(row["sessionId"]) for row in rows)
        available = [x for x in LETTERS if mapping(x) is None and all(r["letter"] != x for r in rows)]
        check(len(available) >= 2, "need two free letters in T-Z")
        a, b = available[:2]
        self.attach(a, 16, refuse=True)
        print("PASS  historical startup refused, no published session or mapping", flush=True)
        first = self.attach(a)
        first.verify(self.exe, self.rows())
        first.reject_write()
        with first.path.open("rb", buffering=0) as held:
            first.read(held)
            self.detach(first, busy=True)
            first.read(held)
        first.verify(self.exe, self.rows())
        self.call("attach", "--demo", "--drive", a, reject=True)
        self.read(first)
        other = self.attach(b, 16, streams=True)
        check(first.row["hostPid"] != other.row["hostPid"] and
              first.row["volumeSerialNumber"] != other.row["volumeSerialNumber"], "shared identity")
        with ThreadPoolExecutor(3) as pool:
            for result in pool.map(lambda _: self.rows(), range(3)):
                for drive in (first, other):
                    current = drive.verify(self.exe, result)
                    check(current["bytesRead"] > 0 and current["errors"] == 0, "host read counters")
        print("PASS  manager exit and EOF, separate hosts, independent reads, write refusal, contention, concurrent queries", flush=True)
        self.detach(first)
        self.read(other)
        again = self.attach(a)
        self.detach(again, stale=first)
        self.read(again)
        self.detach(other)
        self.read(again)
        self.detach(again)
        print("PASS  surviving sibling, stale session rejection, process and drive release", flush=True)

    def cleanup(self):
        failures = []
        for drive in reversed(list(self.owned.values())):
            try:
                self.cleaning = drive
                self.detach(drive)
            except Exception as error:
                failures.append((drive.letter, drive.session, str(error)))
                if drive.handle:
                    close(drive.handle)
                try:
                    self.record("cleanup unconfirmed", drive)
                except OSError as io_error:
                    failures.append((drive.letter, drive.session, str(io_error)))
            finally:
                self.cleaning = None
        check(not failures, f"cleanup not confirmed, no unverified fallback: {failures}")


def main(exe):
    exe = local(exe)
    check(exe.name.lower() == "apfs.exe" and exe.is_file(), "expected apfs.exe")
    demo = exe.parent / "Demo.apfs"
    if not demo.exists():
        demo = exe.parent / "runtime" / "Demo.apfs"
    demo = local(demo)
    check(demo.stat().st_size == 4194304 and sha256(demo.read_bytes()).hexdigest() == DEMO,
          "bundled fixture mismatch")
    artifacts = local(Path(__file__).absolute().parents[1] / "artifacts")
    cwd = artifacts / ("drive-host-" + uuid4().hex)
    cwd.mkdir()
    print("Host test receipts", cwd.name, flush=True)
    run = Run(exe, local(cwd))
    try:
        run.exercise()
    finally:
        run.cleanup()
    check(sha256(demo.read_bytes()).hexdigest() == DEMO, "bundled image changed")


if __name__ == "__main__":
    check(len(sys.argv) == 2, "usage: python tools/check-drive-host.py PATH_TO_APFS.EXE")
    main(sys.argv[1])
