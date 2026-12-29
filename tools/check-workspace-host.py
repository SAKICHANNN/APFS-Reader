r"""CLI workspace acceptance. Use only the bundled demo and two free T-Z letters.

python -I -B tools/check-workspace-host.py D:\...\apfs.exe
Keeps the new change log and test receipts under this checkout's artifacts.
"""
from contextlib import ExitStack
import ctypes as ct
from ctypes import wintypes as w
from hashlib import sha256
from io import BytesIO
import importlib.util
import json
import os
from pathlib import Path
import re
import stat
import subprocess as sp
import sys
from uuid import UUID, uuid4


def check(ok, reason):
    if not ok:
        raise RuntimeError(reason)


PROJECT_DRIVE = Path(__file__).absolute().drive.upper()


def local(path, folder=False):
    """Reject redirections before descending into each successive component."""
    check(path.is_absolute() and re.fullmatch("[A-Z]:", PROJECT_DRIVE) and path.drive.upper() == PROJECT_DRIVE and
          not any(":" in s or s.endswith((" ", ".")) for s in path.parts[1:]), "non-project path")
    for part in (*reversed(path.parents), path):
        entry = part.lstat()
        check(not entry.st_file_attributes & (stat.FILE_ATTRIBUTE_REPARSE_POINT | 0x441000),
              f"redirected or offline: {part.name}")
        if part != path or folder:
            check(stat.S_ISDIR(entry.st_mode), "expected local directory")
        else:
            check(stat.S_ISREG(entry.st_mode) and entry.st_nlink == 1, "expected single ordinary file")
    return path


ROOT = local(Path(__file__).absolute()).parents[1]
ART = ROOT / "artifacts"
CLIENT = local(ROOT / "tools" / "check-workspace-client.py")
APPS = local(ROOT / "tools" / "check-workspace-apps.py")


def companion(filename):
    spec = importlib.util.spec_from_file_location("workspace_" + filename, local(ROOT / "tools" / filename))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


# Private module instance: reuse the read-only test's pipe deadlines, process
# handles, inventory, session-specific release and fail-closed cleanup.
host = companion("check-drive-host.py")
ReadOnly = host.Owned
client = companion("check-workspace-client.py")
apps = companion("check-workspace-apps.py")


def directory_volume():
    buf = ct.create_unicode_buffer(32768)
    fixed = host.api("GetDriveTypeW", w.UINT, w.LPCWSTR)
    root = PROJECT_DRIVE + "\\"
    check(fixed(root) == 3 and host.query(PROJECT_DRIVE, buf, len(buf)) and
          re.fullmatch(r"\\Device\\HarddiskVolume[0-9]+", buf.value), "source checkout must be local and direct")
    flags, fs = w.DWORD(), ct.create_unicode_buffer(64)
    check(host.volume(root, None, 0, None, None, ct.byref(flags), fs, len(fs)) and
          fs.value == "NTFS" and not flags.value & 0x80000, "expected writable local NTFS")


def pin(stack, path, folder=False):
    # Keep ordinary project inputs read-only and parent directories non-renamable.
    local(path, folder)
    handle = host.open_file(str(path), 0xA1 if folder else 0x80000000, 3 if folder else 1,
                            None, 3, 0x02200000, None)
    if handle == w.HANDLE(-1).value:
        raise ct.WinError(ct.get_last_error())
    stack.callback(host.close, handle)
    info = (w.DWORD * 13)()
    check(host.file_info(handle, info) and not info[0] & 0x441400 and
          bool(info[0] & 16) == folder and (folder or info[10] == 1), "unexpected pinned object")


def absent(path):
    local(path.parent, True)
    try:
        path.lstat()
    except FileNotFoundError:
        return
    raise RuntimeError("expected an unused name under the new test directory")


IMAGE_BYTES = frozenset(m << 20 for m in (4, 16, 64, 128, 192, 512, 1024, 4096, 16384))


def blocks(stream, length):
    while length:
        size = min(length, 1 << 20)
        block = stream.read(size)
        check(len(block) == size, "short test file read")
        yield block
        length -= size
    check(not stream.read(1), "test file grew")


def fingerprint(path, *, image_bytes=None, workspace_bytes=None):
    with ExitStack() as held:
        pin(held, path)
        entry = path.lstat()
        if image_bytes is not None:
            check(workspace_bytes is None and path.suffix == ".apfs" and type(image_bytes) is int and
                  image_bytes in IMAGE_BYTES and
                  entry.st_size == image_bytes, "unexpected native test image size")
        elif workspace_bytes is not None:
            log_limit = 1280 if path.name == "native.apfs.apfswork" else 256
            if log_limit == 1280 and type(workspace_bytes) is int and workspace_bytes > 1280 << 20:
                # Only a private large transfer can produce this much journal.
                # Bind it to the same run's seed and final image under pins.
                check(path.parent.parent == ART / "scratch" and
                      re.fullmatch(r"fresh-apfs-[0-9a-f]{32}", path.parent.name), "foreign transfer")
                pin(held, path.parent, True)
                for name in ("native.apfs.base.apfs", "native.apfs"):
                    image = path.with_name(name)
                    pin(held, image)
                    check(image.lstat().st_size == 16384 << 20, "large transfer needs a matching image pair")
                log_limit = 6336
            check(path.suffix == ".apfswork" and type(workspace_bytes) is int and
                  0 < workspace_bytes <= log_limit << 20 and workspace_bytes % 4096 == 0 and
                  entry.st_size == workspace_bytes, "unexpected native test workspace size")
        else:
            check(0 < entry.st_size <= 64 * 1024 * 1024, "unexpected test file size")
        digest = sha256()
        with path.open("rb") as stream:
            for block in blocks(stream, entry.st_size):
                digest.update(block)
            check(stream.tell() == entry.st_size, "test file length changed")
        return entry.st_ino, entry.st_size, digest.hexdigest()


def exclusive(path):
    # Read access and OPEN_EXISTING only, with every sharing flag enabled.
    h = host.open_file(str(path), 0x80000000, 7, None, 3, 0x00200000, None)
    if h != w.HANDLE(-1).value:
        host.close(h)
        raise RuntimeError("workspace readable during exclusive use")
    check(ct.get_last_error() == 32, "expected ERROR_SHARING_VIOLATION")


def other_header():
    # A valid v1 log for a different source. A bad checksum tests a different branch.
    page = bytearray(4096)
    page[:8] = page[-8:] = b"APFSLOG1"
    page[8:40] = os.urandom(32)
    page[-40:-8] = sha256(page[:-40]).digest()
    return page


def counter(row, key):
    n = row[key]
    check(type(n) is int and 0 <= n < 1 << 63, f"invalid {key}")
    return n


class Writable:
    def __init__(self, row, manager, letter, seen):
        sid = UUID(row["sessionId"])
        check(letter in host.LETTERS and len(letter) == 1 and row["letter"] == letter and
              row["root"] == letter + ":\\" and sid.int and sid not in seen and
              row["sourceKind"] == "demo" and UUID(row["volumeId"]) == host.VOLUME and
              row["volumeXid"] == 20 and row["readOnly"] is False and row["resourceStreams"] is False and
              0 < counter(row, "volumeSerialNumber") <= 0xffffffff and
              0 < counter(row, "hostPid") <= 0xffffffff and row["hostPid"] != manager,
              "unverified writable demo receipt")
        self.row, self.letter, self.session = row, letter, str(sid)
        self.device = host.mapping(letter)
        check(self.device and self.device.startswith("\\Device\\") and self.device.count("\\") == 2,
              "not a direct DOS mapping")
        self.handle = host.open_process(0x100000 | 0x1000, False, row["hostPid"])
        if not self.handle:
            raise ct.WinError(ct.get_last_error())
        seen.add(sid)

    def verify(self, exe, rows):
        matching = [r for r in rows if r["letter"] == self.letter]
        check(len(matching) == 1 and host.same(matching[0], self.row) and
              matching[0]["workspaceName"] == self.row["workspaceName"], "workspace identity changed")
        host.verify_host(self.handle, exe)
        check(host.mapping(self.letter) == self.device, "DOS mapping changed")
        client.check_volume(client.volume, self.row["root"], self.row["volumeSerialNumber"])
        return matching[0]


def ownership(row, manager, letter, seen):
    # Register even an unexpected successful attach for verified cleanup.
    kind = ReadOnly if row["readOnly"] is True else Writable
    return kind(row, manager, letter, seen)


host.Owned = ownership


class Run(host.Run):
    def __init__(self, exe, cwd, events):
        super().__init__(exe, cwd)
        self.events = events
        self.workspace = cwd / "saved.apfswork"

    def emit(self, action, **fields):
        line = json.dumps(dict(action=action, **fields))
        print(line, flush=True)
        print(line, file=self.events, flush=True)

    def record(self, action, drive):
        self.emit(action, letter=drive.letter, session=drive.session, pid=drive.row["hostPid"],
                  serial=drive.row["volumeSerialNumber"], readOnly=drive.row["readOnly"])

    def free(self, letter):
        check(len(letter) == 1 and letter in host.LETTERS, "outside test range")
        rows = self.rows()
        self.seen.update(UUID(r["sessionId"]) for r in rows)
        check(all(r["letter"] != letter for r in rows) and host.mapping(letter) is None,
              "letter unavailable or already published")

    def attach_demo(self, letter, *, path=None, create=False, refusal=False):
        self.free(letter)
        local(self.cwd, True)
        args = ["attach", "--demo", "--drive", letter]
        if path:
            check(path in (self.workspace, self.cwd / "different.apfswork"), "outside test files")
            args.extend(["--create-workspace" if create else "--workspace", str(path)])
        self.call(*args, new=letter, reject=refusal)
        if refusal:
            self.free(letter)
            self.emit("refused", mode=args[4], workspace=path.name, reason=refusal)
            return
        drive = self.owned[letter]
        row = drive.verify(self.exe, self.rows())
        if not path:
            check(isinstance(drive, ReadOnly) and row["volumeXid"] == 20, "expected original read-only view")
            return drive
        check(isinstance(drive, Writable) and row["workspaceName"] == path.name, "wrong workspace")
        for status in (drive.row, row):
            counter(status, "workspaceGeneration")
            counter(status, "bytesWritten")
            check(counter(status, "recoveredTailBytes") == 0, "unexpected recovery on clean log")
        exclusive(path)
        return drive

    def detach(self, drive):
        # Only a live owner retained from this run. Never retry by letter.
        check(self.owned.get(drive.letter) is drive and UUID(drive.session) in self.seen and
              drive.handle and drive.row["sessionId"].lower() == drive.session, "unowned detach")
        return super().detach(drive)

    def phase(self, drive, phase, first):
        check(self.owned.get(drive.letter) is drive and isinstance(drive, Writable) and
              phase in ("write", "reopen") and (drive.session == first) == (phase == "write") and
              UUID(first) in self.seen, "wrong client session")
        row = drive.verify(self.exe, self.rows())
        check(row["workspaceName"] == self.workspace.name, "unexpected active workspace")
        exclusive(self.workspace)
        args = [sys.executable, "-I", "-B", str(CLIENT), phase, drive.letter,
                str(row["volumeSerialNumber"]), first]
        result = sp.run(args, cwd=self.cwd, stdin=sp.DEVNULL, stdout=sp.PIPE, stderr=sp.PIPE,
                        timeout=120, creationflags=sp.CREATE_NO_WINDOW)
        check(result.returncode == 0, f"client {phase} failed: {result.stderr[-2048:]!r}")
        receipt = json.loads(result.stdout)
        archive = BytesIO()
        client.make_zip(archive)
        files = {client.DOC: client.TEXT, client.DATA: client.data_bytes(), client.ARCHIVE: archive.getvalue()}
        expected = {name: dict(length=len(b), sha256=sha256(b).hexdigest()) for name, b in files.items()}
        check(receipt == dict(phase=phase, directory="DriveTest-" + first, folder=client.FOLDER,
                              files=expected), "wrong client receipt")
        drive.verify(self.exe, self.rows())
        args[3] = str(APPS)
        detail = sp.run(args, cwd=self.cwd, stdin=sp.DEVNULL, stdout=sp.PIPE, stderr=sp.PIPE,
                        timeout=120, creationflags=sp.CREATE_NO_WINDOW)
        check(detail.returncode == 0, f"apps {phase} failed: {detail.stderr[-2048:]!r}")
        actual = json.loads(detail.stdout)
        payloads = {apps.MAPPED: apps.expected_map(), apps.APPEND: b"".join(apps.LINES), apps.STAMP: b""}
        checks = ["mapped-bytes", "append-prefix", "readonly-times", "directory-set"]
        values = {k: dict(length=len(v), sha256=sha256(v).hexdigest()) for k, v in payloads.items()}
        check(actual == dict(phase=phase, directory="AppTest-" + first, files=values, checks=checks),
              "unexpected application I/O results")
        self.emit("application", session=drive.session, **actual)
        status = drive.verify(self.exe, self.rows())
        check(counter(status, "bytesRead") > 0 and status["errors"] == 0, "unexpected host counters")
        generation = counter(status, "workspaceGeneration")
        written = counter(status, "bytesWritten")
        self.emit("client", session=drive.session, generation=generation, bytesWritten=written,
                  workspaceBytes=status["workspaceBytes"], **receipt)
        check(generation > 0 and (written > 0 if phase == "write" else written == 0),
              "wrong generation or write accounting")
        return generation, counter(status, "workspaceBytes")

    def source_check(self, original, first):
        self.read(original)
        original.verify(self.exe, self.rows())
        original.reject_write()  # nontruncating OPEN_EXISTING, no writes
        original.verify(self.exe, self.rows())
        for name in ("DriveTest-", "AppTest-"):
            path = Path(original.row["root"]) / (name + first)
            try:
                path.lstat()
            except FileNotFoundError:
                pass
            else:
                raise RuntimeError("workspace directory appeared on the read-only source")
        self.read(original)
        self.emit("original", session=original.session, journal=host.JOURNAL[20])

    def exercise(self):
        rows = self.rows()
        self.seen.update(UUID(r["sessionId"]) for r in rows)
        available = [x for x in host.LETTERS if all(r["letter"] != x for r in rows) and host.mapping(x) is None]
        check(len(available) >= 2, "need two free letters T-Z")
        a, b = available[:2]
        work = self.workspace
        absent(work)
        self.attach_demo(a, path=work, refusal=True)
        absent(work)
        wrong = self.cwd / "different.apfswork"
        with wrong.open("xb") as output:
            output.write(other_header())
        before = fingerprint(wrong)
        self.attach_demo(a, path=wrong, refusal="与当前源卷不匹配")
        check(fingerprint(wrong) == before, "rejected log changed")

        absent(work)
        first = self.attach_demo(a, path=work, create=True)
        check(first.row["workspaceGeneration"] == first.row["bytesWritten"] == 0, "nonempty new workspace")
        self.attach_demo(b, path=work, refusal=True)
        self.call("workspace-check", "--demo", "--workspace", str(work), reject=True)
        held_target = self.cwd / "held.apfswork"
        self.call("workspace-compact", "--demo", "--workspace", str(work), "--to", str(held_target), reject=True)
        absent(held_target)
        generation, size = self.phase(first, "write", first.session)
        self.detach(first)
        saved = fingerprint(work)
        check(saved[1] == size and size > 4096 and saved[1] % 4096 == 0, "missing committed workspace pages")
        self.emit("saved", length=saved[1], sha256=saved[2], generation=generation)
        self.attach_demo(a, path=work, create=True, refusal="已有文件不会被覆盖")
        check(fingerprint(work) == saved, "duplicate create replaced or truncated the saved file")

        again = self.attach_demo(a, path=work)
        check(again.row["volumeSerialNumber"] != first.row["volumeSerialNumber"] and
              again.row["workspaceGeneration"] == generation and again.row["bytesWritten"] == 0,
              "remount lost state or reused serial")
        check(self.phase(again, "reopen", first.session) == (generation, size), "reopen changed log")
        self.detach(again)
        check(fingerprint(work) == saved, "read-only validation modified the change log")

        # Offline verification must replay the exact state. No edits may be
        # applied to the original log, even after a target already exists.
        verify = self.call("workspace-check", "--demo", "--workspace", str(work))
        r = verify["result"]
        check(verify["type"] == "workspace-check" and verify["requiresOriginalImage"] is True and
              r["generation"] == generation and r["sourceBytes"] == size and r["targetBytes"] is None and
              r["blocks"] > 0 and r["payloadBytes"] > 0 and 4096 < r["packedBytes"] < size,
              "incorrect workspace accounting")
        target = self.cwd / "compacted.apfswork"
        absent(target)
        args = ("workspace-compact", "--demo", "--workspace", str(work), "--to", str(target))
        actual = self.call(*args)
        check(actual["type"] == "workspace-compact" and actual["requiresOriginalImage"] is True and
              actual["result"] == dict(r, targetBytes=r["packedBytes"], targetGeneration=1),
              "unexpected compact result")
        compacted = fingerprint(target)
        check(compacted[1] == r["packedBytes"], "wrong compacted length")
        self.call(*args, reject=True)
        self.call("workspace-compact", "--demo", "--workspace", str(work), "--to", str(work), reject=True)
        check(fingerprint(work) == saved and fingerprint(target) == compacted, "maintenance changed existing file")
        self.emit("compacted", generation=generation, sourceBytes=size, packedBytes=r["packedBytes"],
                  blocks=r["blocks"], compactedSha256=compacted[2])
        self.workspace = target
        compact = self.attach_demo(a, path=target)
        check(self.phase(compact, "reopen", first.session) == (1, compacted[1]),
              "compacted workspace lost client content")
        self.detach(compact)
        check(fingerprint(target) == compacted and fingerprint(work) == saved, "reopen changed either log")
        self.workspace = work
        original = self.attach_demo(a)
        self.source_check(original, first.session)
        self.detach(original)
        self.free(a)
        self.free(b)


def main(exe):
    directory_volume()
    check(exe.is_absolute() and exe.name.lower() == "apfs.exe" and
          any(exe.is_relative_to(p) for p in (ROOT / "src" / "Cli" / "bin", ART / "scratch")),
          "expected this checkout's absolute CLI build or scratch package")
    with ExitStack() as held:
        for path in (ROOT, ART):
            pin(held, path, True)
        pin(held, CLIENT)
        pin(held, APPS)
        pin(held, exe)
        demo = exe.parent / "Demo.apfs"
        try:
            demo.lstat()
        except FileNotFoundError:
            demo = exe.parent / "runtime" / "Demo.apfs"
        pin(held, demo)
        before = fingerprint(demo)
        check(before[1:] == (4194304, host.DEMO), "bundled demo mismatch")
        cwd = ART / ("workspace-host-" + uuid4().hex)
        cwd.mkdir()
        pin(held, cwd, True)
        events = held.enter_context((cwd / "events.jsonl").open("x", encoding="utf-8"))
        run = Run(exe, cwd, events)
        run.emit("start", directory=cwd.name, demo=before[2])
        try:
            try:
                run.exercise()
            finally:
                run.cleanup()
        finally:
            check(fingerprint(demo) == before, "bundled demo changed")
        run.emit("passed", demo=before[2])


if __name__ == "__main__":
    check(len(sys.argv) == 2, "usage: python -I -B tools/check-workspace-host.py ABSOLUTE_APFS_EXE")
    main(Path(sys.argv[1]))
