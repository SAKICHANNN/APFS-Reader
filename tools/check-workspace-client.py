"""Independent Windows client for the APFS-LOCAL synthetic workspace tests.

Usage: python -I -B tools/check-workspace-client.py write|reopen T SERIAL UUID [--public-vector]
Fresh test only: write|revise|readonly-first|readonly-second T SERIAL UUID --fresh-volume
Keep the same UUID between phases. Supply the new volume serial after remount.
"""
from contextlib import contextmanager
import ctypes as c
from ctypes import wintypes as w
from hashlib import sha256
from io import BytesIO
import json
import msvcrt
import os
import struct
import sys
from uuid import UUID, uuid4
from zipfile import ZipFile, ZipInfo

FOLDER = "资料 · 保存"
DOC, DATA, ARCHIVE = "日记 📝.txt", "随机访问.bin", "归档.zip"
WELCOME = "8b97abf8d9ecf229907c66e083eb6c596a9a3850d51c62ac2b5e30f8c8ebf042"
JOURNAL = "da1c6af1650118ffe4606fc3a6708d1107f7df3bf402cd1b5e9d3ee796a27577"
TEXT = "沿着运河向北走。\r\n第二次保存 · 北海道 📝\r\n".encode("utf-8-sig")
REVISED = TEXT + "新卷上的第三次保存。\r\n".encode()
PIN = "identity.txt"
INITIAL = bytes((i * 37 + 7) % 251 for i in range(12288))
PATCHES = [(8190, b"second"), (17, b"first"), (4093, b"third")]
APPEND = b"\r\nappended\r\n"


def check(ok, reason):
    if not ok:
        raise RuntimeError(reason)


def arguments(args, *, fresh=False):
    phase, letter, number, guid = args
    phases = ("write", "revise", "readonly-first", "readonly-second") if fresh else ("write", "reopen")
    check(phase in phases and len(letter) == 1 and letter in "TUVWXYZ", "invalid phase or letter")
    check(number.isascii() and number.isdecimal() and 0 < int(number) <= 0xffffffff, "invalid serial")
    session = UUID(guid)
    check(session.int and guid.lower() in (str(session), session.hex), "invalid session")
    return phase, letter, int(number), "DriveTest-" + str(session)


kernel, nt = c.WinDLL("kernel32", use_last_error=True), c.WinDLL("ntdll")
P, H, D = w.LPVOID, w.HANDLE, w.DWORD


def api(lib, name, result, *args):
    fn = getattr(lib, name)
    fn.restype, fn.argtypes = result, args
    return fn


query = api(kernel, "QueryDosDeviceW", D, w.LPCWSTR, w.LPWSTR, D)
volume_args = (w.LPWSTR, D, w.LPDWORD, w.LPDWORD, w.LPDWORD, w.LPWSTR, D)
volume = api(kernel, "GetVolumeInformationW", w.BOOL, w.LPCWSTR, *volume_args)
volume_handle = api(kernel, "GetVolumeInformationByHandleW", w.BOOL, H, *volume_args)
root_open = api(kernel, "CreateFileW", H, w.LPCWSTR, D, D, P, D, D, H)
file_info = api(kernel, "GetFileInformationByHandle", w.BOOL, H, w.LPDWORD)
dispose = api(kernel, "SetFileInformationByHandle", w.BOOL, H, D, P, D)
duplicate = api(kernel, "DuplicateHandle", w.BOOL, H, H, H, c.POINTER(H), D, w.BOOL, D)
close = api(kernel, "CloseHandle", w.BOOL, H)
nt_open = api(nt, "NtCreateFile", D, c.POINTER(H), D, P, P, P, D, D, D, D, P, D)
nt_set = api(nt, "NtSetInformationFile", D, H, P, P, D, D)
nt_list = api(nt, "NtQueryDirectoryFile", D, H, H, P, P, P, P, D, D, c.c_ubyte, P, c.c_ubyte)
to_error = api(nt, "RtlNtStatusToDosError", D, D)
IoStatus = c.c_size_t * 2


class Unicode(c.Structure):
    _fields_ = [("length", w.USHORT), ("maximum", w.USHORT), ("buffer", P)]


class Attributes(c.Structure):
    _fields_ = [("length", D), ("root", H), ("name", c.POINTER(Unicode)),
                ("flags", D), ("security", P), ("quality", P)]


class Rename(c.Structure):
    _fields_ = [("replace", D), ("root", H), ("length", D), ("name", w.WCHAR * 256)]


def success(status):
    if status != 0:
        raise c.WinError(to_error(status))


def component(name):
    raw = name.encode("utf-16-le")
    check(0 < len(raw) <= 510 and not any(ch in name for ch in "\\/:\0") and
          not name.endswith((".", " ")), "not a single literal name")
    return raw


def inspect(handle, serial, folder):
    # BY_HANDLE_FILE_INFORMATION, including three 2-DWORD timestamps.
    info = (D * 13)()
    if not file_info(handle, info):
        raise c.WinError(c.get_last_error())
    oid = info[11] << 32 | info[12]
    check(info[7] == serial and oid and not info[0] & 0x1440 and bool(info[0] & 16) == folder,
          "wrong volume, reparse point, device, offline or wrong type")
    return oid, info[8] << 32 | info[9]


def check_volume(fn, target, expected, read_only=False):
    serial, flags, fs = D(), D(), c.create_unicode_buffer(64)
    if not fn(target, None, 0, c.byref(serial), None, c.byref(flags), fs, len(fs)):
        raise c.WinError(c.get_last_error())
    check(fs.value == ("APFS-RO" if read_only else "APFS-LOCAL") and serial.value == expected and
          bool(flags.value & 0x80000) == read_only,
          "unexpected workspace volume")


def mapping(letter):
    buf = c.create_unicode_buffer(32768)
    if not query(letter + ":", buf, len(buf)):
        raise c.WinError(c.get_last_error())
    check(buf.value.startswith("\\Device\\") and buf.value.count("\\") == 2, "not a direct local volume")
    return buf.value


@contextmanager
def stream(handle, mode="rb"):
    # fdopen owns only the duplicate. The original file and parent stay pinned.
    other = H()
    if not duplicate(-1, handle, -1, c.byref(other), 0, False, 2):
        raise c.WinError(c.get_last_error())
    try:
        flags = {"rb": os.O_RDONLY, "r+b": os.O_RDWR, "ab": os.O_WRONLY | os.O_APPEND}
        fd = msvcrt.open_osfhandle(other.value, flags[mode] | os.O_BINARY | os.O_NOINHERIT)
    except BaseException:
        close(other)
        raise
    with os.fdopen(fd, mode, buffering=0) as f:
        yield f
        if mode != "rb":
            os.fsync(fd)


def names(folder, *, empty_root=False):
    result = []
    for page in range(8):
        buf, ios = c.create_string_buffer(4096), IoStatus()
        code = nt_list(folder, None, None, None, ios, buf, len(buf), 12, False, None, page == 0)
        # An initial, unfiltered query on the pinned, newly created root
        # can return STATUS_NO_SUCH_FILE without producing a single entry.
        if empty_root and page == 0 and code == 0xc000000f and ios[1] == 0:
            return []
        if code == 0x80000006:  # STATUS_NO_MORE_FILES
            return sorted(result)
        success(code)
        offset = 0
        while True:
            step, _, length = struct.unpack_from("<III", buf, offset)
            end = offset + 12 + length
            check(length and end <= ios[1] <= len(buf), "invalid names buffer")
            name = buf.raw[offset + 12:end].decode("utf-16-le")
            if name not in (".", ".."):
                result.append(name)
            if not step:
                break
            check(step >= 12 + length and step % 4 == 0, "invalid directory step")
            offset += step
    raise RuntimeError("unexpectedly large test directory")


class Workspace:
    read_only = False

    def __init__(self, letter, serial):
        self.letter, self.serial = letter, serial
        self.path = letter + ":\\"
        self.device = mapping(letter)

    def verify(self):
        check(mapping(self.letter) == self.device, "letter remapped")
        check_volume(volume, self.path, self.serial, self.read_only)
        check_volume(volume_handle, self.root, self.serial, self.read_only)
        check(inspect(self.root, self.serial, True)[0] == self.root_id, "root identity changed")

    @contextmanager
    def pin(self):
        check_volume(volume, self.path, self.serial, self.read_only)
        # The only path-based open. Request read/list/traverse only, with no delete sharing.
        self.root = root_open(self.path, 0xa1, 3, None, 3, 0x02200000, None)
        if self.root == H(-1).value:
            raise c.WinError(c.get_last_error())
        try:
            self.root_id = inspect(self.root, self.serial, True)[0]
            self.verify()
            self.source()
            yield
            self.verify()
            self.source()
        finally:
            close(self.root)

    @contextmanager
    def child(self, parent, name, *, folder=False, create=False, mutable=False, share=3):
        self.verify()
        inspect(parent, self.serial, True)
        raw = component(name)
        buf = c.create_string_buffer(raw)
        text = Unicode(len(raw), len(raw), c.addressof(buf))
        # OBJ_DONT_REPARSE | OBJ_CASE_INSENSITIVE and FILE_OPEN_REPARSE_POINT.
        obj = Attributes(c.sizeof(Attributes), parent, c.pointer(text), 0x1040, None, None)
        check(not mutable or create, "no writable reopen")
        check(not create or not self.read_only, "read-only phase cannot create")
        access = 0x100081 | (0x20 if folder else 0)  # synchronous, read attributes, list/read
        if mutable:
            access |= 0x10000 if folder else 0x10006  # DELETE, plus file write and append
        opts = 0x200020 | (1 if folder else 0x40)
        handle, ios = H(), IoStatus()
        success(nt_open(c.byref(handle), access, c.byref(obj), ios, None, 0, share,
                        2 if create else 1, opts, None, 0))  # FILE_CREATE or FILE_OPEN
        try:
            check(ios[1] == (2 if create else 1), "unexpected open disposition")
            inspect(handle.value, self.serial, folder)
            yield handle.value
        finally:
            close(handle)

    def source(self):
        with self.child(self.root, "欢迎使用.txt") as welcome:
            check(sha256(self.read(welcome, 269)).hexdigest() == WELCOME, "welcome fingerprint")
        with self.child(self.root, "旅行手记", folder=True) as folder:
            with self.child(folder, "海岸日记.txt") as journal:
                check(sha256(self.read(journal, 80)).hexdigest() == JOURNAL, "wrong demo edition")

    def read(self, handle, size):
        check(inspect(handle, self.serial, False)[1] == size, "unexpected size")
        with stream(handle) as f:
            f.seek(0)
            data = f.read(size + 1)
            check(len(data) == size, "short read or extra data")
            return data

    def rename(self, parent, handle, dest, *, folder=False, replace=False):
        self.verify()
        inspect(parent, self.serial, True)
        before = inspect(handle, self.serial, folder)[0]
        raw = component(dest)
        info = Rename(replace, parent, len(raw))
        c.memmove(c.addressof(info) + Rename.name.offset, raw, len(raw))
        success(nt_set(handle, IoStatus(), c.byref(info), Rename.name.offset + len(raw), 10))
        check(inspect(handle, self.serial, folder)[0] == before, "rename changed identity")

    def erase(self, handle, *, folder=False, nonempty=False):
        self.verify()
        inspect(handle, self.serial, folder)
        remove = w.BOOL(True)
        ok = dispose(handle, 4, c.byref(remove), c.sizeof(remove))
        error = c.get_last_error()
        if nonempty:
            check(not ok and error == 145, f"expected ERROR_DIR_NOT_EMPTY, got {ok=} {error=}")
        elif not ok:
            raise c.WinError(error)


def data_bytes():
    result = bytearray(INITIAL[:9000])
    for offset, chunk in PATCHES:
        result[offset:offset + len(chunk)] = chunk
    return bytes(result) + bytes(14336 - len(result)) + b"end" + APPEND


def make_zip(f):
    with ZipFile(f, "w") as z:
        for name, payload in [(DOC, TEXT), (DATA, data_bytes())]:
            z.writestr(ZipInfo(name, (2026, 1, 1, 0, 0, 0)), payload)


def save_document(ws, folder):
    # Only replace an independently random name freshly created here. Pin and
    # verify its ID and contents right before Windows requires its handle closed.
    target = uuid4().hex + ".tmp"
    token = uuid4().bytes
    with ws.child(folder, target, create=True, mutable=True) as original:
        with stream(original, "r+b") as f:
            f.write(token)
        original_id = inspect(original, ws.serial, False)[0]
    with ws.child(folder, "~WRD0001.tmp", create=True, mutable=True) as temp:
        with stream(temp, "r+b") as f:
            f.write(TEXT)
        with ws.child(folder, target) as old:
            check(inspect(old, ws.serial, False)[0] == original_id and ws.read(old, len(token)) == token,
                  "replacement target changed")
        ws.rename(folder, temp, target, replace=True)
        ws.rename(folder, temp, DOC)
    with ws.child(folder, "~$日记.tmp", create=True, mutable=True) as lock:
        with stream(lock, "r+b") as f:
            f.write(b"locked")
        ws.erase(lock)


def random_file(ws, folder):
    with ws.child(folder, DATA, create=True, mutable=True) as handle:
        with stream(handle, "r+b") as f:
            f.write(INITIAL)
            for offset, chunk in PATCHES:
                f.seek(offset)
                f.write(chunk)
            f.truncate(9000)
            check(f.seek(0, os.SEEK_END) == 9000, "truncation")
            f.truncate(13117)
            f.seek(9000)
            check(f.read(5000) == bytes(4117), "zero extension")
            f.seek(14336)
            f.write(b"end")
        with stream(handle, "ab") as app:
            app.write(APPEND)
        check(ws.read(handle, len(data_bytes())) == data_bytes(), "random changes or append")
    with ws.child(folder, DATA) as first:
        with ws.child(folder, DATA) as second:
            check(inspect(first, ws.serial, False) == inspect(second, ws.serial, False), "shared handle")
        try:
            with ws.child(folder, DATA, share=0):
                raise RuntimeError("exclusive open bypassed an outstanding reader")
        except OSError as error:
            if error.winerror != 32:
                raise
    with ws.child(folder, DATA, share=0) as exclusive:
        check(ws.read(exclusive, len(data_bytes())) == data_bytes(), "exclusive reopen")


def write(ws, home):
    with ws.child(home, "草稿", create=True, folder=True, mutable=True) as folder:
        save_document(ws, folder)
        random_file(ws, folder)
        with ws.child(folder, ARCHIVE, create=True, mutable=True) as target:
            with stream(target, "r+b") as output:
                make_zip(output)
        ws.erase(folder, folder=True, nonempty=True)
        ws.rename(home, folder, FOLDER, folder=True)
    with ws.child(home, "待删除", folder=True, create=True, mutable=True) as empty:
        ws.erase(empty, folder=True)


def validate(ws, home, *, revised=False):
    ws.verify()
    check(names(home) == [FOLDER], "renamed/deleted directory set")
    z = BytesIO()
    make_zip(z)
    expected = {DOC: REVISED if revised else TEXT, DATA: data_bytes(), ARCHIVE: z.getvalue()}
    with ws.child(home, FOLDER, folder=True) as folder:
        check(names(folder) == sorted(expected), "unexpected, missing or undeleted file")
        for name, content in expected.items():
            with ws.child(folder, name) as handle:
                check(ws.read(handle, len(content)) == content, "content mismatch: " + name)
                if name == ARCHIVE:
                    with stream(handle) as f, ZipFile(f, "r") as archive:
                        # The original archive remains unchanged after revising the live document.
                        check(archive.namelist() == [DOC, DATA] and archive.read(DOC) == TEXT and
                              archive.read(DATA) == expected[DATA], "ZIP contents")
    return {name: dict(length=len(value), sha256=sha256(value).hexdigest()) for name, value in expected.items()}


class PublicWorkspace(Workspace):
    def source(self):
        expected = "59277d20be495ed2436c1198cb3ffb91af45d645d5cbac80b136ad3b32bfd5cb"
        with self.child(self.root, "hardlink") as link, self.child(self.root, "dir", folder=True) as folder:
            with self.child(folder, "file") as regular:
                check(inspect(link, self.serial, False)[0] == inspect(regular, self.serial, False)[0],
                      "hard link identity mismatch")
                for handle in (link, regular):
                    check(sha256(self.read(handle, 16)).hexdigest() == expected, "public vector fingerprint")


class FreshWorkspace(Workspace):
    def __init__(self, letter, serial, name, phase):
        super().__init__(letter, serial)
        self.name = name
        self.phase = phase
        self.read_only = phase in ("readonly-first", "readonly-second")
        self.pin_id = None

    def source(self):
        expected = ("APFSReader fresh workspace\n" + self.name + "\n").encode("ascii")
        with self.child(self.root, PIN) as handle:
            oid = inspect(handle, self.serial, False)[0]
            check(self.read(handle, len(expected)) == expected and self.pin_id in (None, oid), "wrong fresh volume")
        initial = self.phase == "write" and self.pin_id is None
        check(names(self.root) == ([PIN] if initial else sorted([PIN, self.name])), "unexpected fresh root")
        self.pin_id = oid

    def revise(self, home):
        check(self.phase == "revise" and not self.read_only, "revision phase required")
        validate(self, home)
        with self.child(home, FOLDER, folder=True) as folder:
            with self.child(folder, DOC) as prior:
                before = inspect(prior, self.serial, False)[0]
            with self.child(folder, uuid4().hex + ".tmp", create=True, mutable=True) as temp:
                with stream(temp, "r+b") as out:
                    check(out.write(REVISED) == len(REVISED), "short save")
                self.source()
                with self.child(folder, DOC) as prior:
                    check(inspect(prior, self.serial, False)[0] == before and
                          self.read(prior, len(TEXT)) == TEXT, "first-generation document changed")
                self.rename(folder, temp, DOC, replace=True)


def main(args):
    public = len(args) == 5 and args[-1] == "--public-vector"
    fresh = len(args) == 5 and args[-1] == "--fresh-volume"
    late = len(args) == 5 and args[-1] == "--final-read-demo"
    indexed = late or (len(args) == 5 and args[-1] == "--indexed-demo")
    phase, letter, serial, name = arguments(args[:-1] if public or fresh or indexed else args, fresh=fresh)
    if fresh:
        ws = FreshWorkspace(letter, serial, name, phase)
    else:
        ws = (PublicWorkspace if public else Workspace)(letter, serial)
    if late:
        check(phase == "reopen" and not fresh and not public, "read-only probe only")
        ws.read_only = True
    observed = []
    with ws.pin():
        if indexed:
            # Only the private pinned timeline. Exercise the ordinary Windows
            # read path for disjoint runs and a file with a complete hole.
            with ws.child(ws.root, "读取测试", folder=True) as tests:
                for file, size, expected in [
                    ("分段数据.bin", 3*4096-37, "aadbc1232133e274c56601fae738e34b97e099b46ff512105d47df86d02adcb7"),
                    ("稀疏数据.bin", 3*4096, "9128f768d60ed298de587c3eec74ed3a368d43e585f8b452779b64df41b7e25c")]:
                    with ws.child(tests, file) as handle:
                        actual = sha256(ws.read(handle, size)).hexdigest()
                        check(actual == expected, "verified extent payload differs")
                        observed.append(actual)
        if late:
            response = dict(phase="late-read", indexedRead=observed)
        else:
            with ws.child(ws.root, name, folder=True, create=phase == "write") as home:
                if phase == "write":
                    write(ws, home)
                elif phase == "revise":
                    ws.revise(home)
                result = validate(ws, home, revised=phase in ("revise", "readonly-second"))
            response = dict(phase=phase, directory=name, folder=FOLDER, files=result)
    if indexed and not late:
        response["indexedRead"] = observed
    print(json.dumps(response))


if __name__ == "__main__":
    main(sys.argv[1:])
