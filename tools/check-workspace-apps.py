"""Windows application I/O probes, restricted to a synthetic APFS-LOCAL demo.

python -I -B tools/check-workspace-apps.py write|reopen T SERIAL UUID
Use the same first-session UUID but the current mount's serial for both runs.
"""
from contextlib import contextmanager, ExitStack
import ctypes as c
from hashlib import sha256
import json
import mmap
from pathlib import Path
import runpy
import sys
from types import SimpleNamespace
from uuid import uuid4

base = SimpleNamespace(**runpy.run_path(str(Path(__file__).with_name("check-workspace-client.py"))))
check, D, H, P = base.check, base.D, base.H, base.P

MAPPED, APPEND, STAMP = "索引 · 映射.bin", "log — 追加.txt", "只读标记.txt"
END = 3 * 65536 + 37
EDITS = [(4093, b"page edge"), (65533, b"chunk boundary"), (END - 10, b"final page")]
LINES = [b"one\r\n", "第二行\r\n".encode(), b"last line\r\n"]
CREATION, WRITTEN = 133600000000000000, 133700000000000000

flush = base.api(base.kernel, "FlushFileBuffers", base.w.BOOL, H)
read_file = base.api(base.kernel, "ReadFile", base.w.BOOL, H, P, D, c.POINTER(D), P)
write_file = base.api(base.kernel, "WriteFile", base.w.BOOL, H, P, D, c.POINTER(D), P)
seek = base.api(base.kernel, "SetFilePointerEx", base.w.BOOL, H, c.c_int64, P, D)


class BasicInfo(c.Structure):
    _fields_ = [(n, c.c_int64) for n in ("creation", "access", "write", "change")] + [("attributes", D)]


class Overlapped(c.Structure):
    _fields_ = [("internal", c.c_size_t), ("high", c.c_size_t),
                ("low_offset", D), ("high_offset", D), ("event", H)]


def win(ok):
    if not ok:
        raise c.WinError(c.get_last_error())


def close(handle):
    win(base.close(handle))


def identity(ws, handle):
    ws.verify()
    return base.inspect(handle, ws.serial, False)[0]


@contextmanager
def create(ws, parent, name, rights, *, delete_on_close=False):
    """The standard client lacks append-only, write-attributes and delete-on-close opens."""
    ws.verify()
    base.inspect(parent, ws.serial, True)
    raw = base.component(name)
    buf = c.create_string_buffer(raw)
    text = base.Unicode(len(raw), len(raw), c.addressof(buf))
    obj = base.Attributes(c.sizeof(base.Attributes), parent, c.pointer(text), 0x1040, None, None)
    # OBJ_DONT_REPARSE, OPEN_REPARSE_POINT, synchronous non-directory file.
    # FILE_CREATE is mandatory. No name can reopen, replace or truncate a file.
    handle, ios = H(), base.IoStatus()
    access = 0x100080 | rights  # SYNCHRONIZE and FILE_READ_ATTRIBUTES
    options = 0x200060
    if delete_on_close:
        access |= 0x10000
        options |= 0x1000
    base.success(base.nt_open(c.byref(handle), access, c.byref(obj), ios, None, 0, 3,
                              2, options, None, 0))
    try:
        check(ios[1] == 2, "expected FILE_CREATED")
        oid = identity(ws, handle.value)
        yield handle.value, oid
    finally:
        close(handle)


def read(ws, handle, length):
    check(base.inspect(handle, ws.serial, False)[1] == length, "wrong logical length")
    win(seek(handle, 0, None, 0))
    buf, count = c.create_string_buffer(length + 1), D()
    win(read_file(handle, buf, len(buf), c.byref(count), None))
    check(count.value == length, "short or excess ReadFile result")
    return buf.raw[:length]


def expected_map():
    data = bytearray(END)
    data[:4] = b"HEAD"
    data[-1:] = b"!"
    for at, value in EDITS:
        data[at:at + len(value)] = value
    return bytes(data)


def mapped(ws, parent):
    # Seek past EOF and leave whole 64 KiB log blocks untouched. Only the
    # logical zeroes are asserted, not a physical sparse-file allocation.
    with create(ws, parent, MAPPED, 0xc0000000) as (handle, oid):
        with base.stream(handle, "r+b") as f:
            check(f.write(b"HEAD") == 4 and f.seek(END - 1) == END - 1 and f.write(b"!") == 1,
                  "failed extension")
            win(flush(handle))
            with ws.child(parent, MAPPED, share=3) as other:
                check(identity(ws, other) == oid, "shared mapping reader changed file")
                with mmap.mmap(f.fileno(), 0, access=mmap.ACCESS_WRITE) as view:
                    check(len(view) == END and view[:4] == b"HEAD" and view[-1:] == b"!",
                          "mapping did not retain both endpoint writes")
                    check(not any(view[4:-1]), "extension did not read back as zeroes")
                    check(identity(ws, handle) == oid, "mapping target changed")
                    for at, data in EDITS:
                        view[at:at + len(data)] = data
                    # FlushViewOfFile alone does not flush the file metadata.
                    view.flush()
                    win(flush(handle))
                check(read(ws, other, END) == expected_map(), "independent reader missed mapped writes")


def append_only(ws, parent):
    # No FILE_WRITE_DATA or FILE_READ_DATA. An explicit offset of zero on
    # every WriteFile must not overwrite data already written through this handle.
    with create(ws, parent, APPEND, 4) as (handle, oid):
        with ws.child(parent, APPEND) as reader:
            check(identity(ws, reader) == oid, "wrong append reader")
            total = b""
            for line in LINES:
                check(identity(ws, handle) == oid, "wrong append destination")
                count, offset = D(), Overlapped()
                win(write_file(handle, line, len(line), c.byref(count), c.byref(offset)))
                check(count.value == len(line), "short append")
                total += line
                check(read(ws, reader, len(total)) == total, "append-only write overwrote the prefix")


def check_stamp(handle):
    info = (D * 13)()
    win(base.file_info(handle, info))
    created, written = info[1] | info[2] << 32, info[5] | info[6] << 32
    check(info[0] & 1 and (created, written) == (CREATION, WRITTEN),
          f"lost readonly flag or explicit file times: {info[0]:x} {created} {written}")


def stamp(ws, parent):
    with create(ws, parent, STAMP, 0x100) as (handle, oid):  # FILE_WRITE_ATTRIBUTES
        basic = BasicInfo(CREATION, 0, WRITTEN, 0, 0x21)
        set_info = base.dispose  # SetFileInformationByHandle, FileBasicInfo = 0
        win(set_info(handle, 0, c.byref(basic), c.sizeof(basic)))
        check(identity(ws, handle) == oid, "metadata update changed identity")
        check_stamp(handle)


def delete_cases(ws, parent):
    # Separate opens: close the writer that marked deletion before the reader.
    name = uuid4().hex + ".tmp"
    token = uuid4().bytes
    with ExitStack() as keep:
        with ws.child(parent, name, create=True, mutable=True, share=7) as writer:
            oid = identity(ws, writer)
            with base.stream(writer, "r+b") as f:
                check(f.write(token) == len(token), "short disposable write")
            reader = keep.enter_context(ws.child(parent, name, share=7))
            check(identity(ws, reader) == oid and read(ws, reader, len(token)) == token, "wrong disposable")
            ws.erase(writer)
        check(identity(ws, reader) == oid and read(ws, reader, len(token)) == token,
              "first cleanup invalidated the surviving reader")
    check(name not in base.names(parent), "pending delete survived final cleanup")

    # A duplicate shares the same file object. FILE_DELETE_ON_CLOSE must not
    # invalidate that duplicate when the creating handle is closed.
    name = uuid4().hex + ".tmp"
    with ExitStack() as keep:
        with create(ws, parent, name, 3, delete_on_close=True) as (writer, oid):
            with base.stream(writer, "r+b") as f:
                check(f.write(token) == len(token), "short delete-on-close write")
            other = H()
            win(base.duplicate(-1, writer, -1, c.byref(other), 0, False, 2))
            keep.callback(close, other)
        check(identity(ws, other.value) == oid and read(ws, other.value, len(token)) == token,
              "delete-on-close invalidated the duplicate")
    check(name not in base.names(parent), "delete-on-close file survived")


def validate(ws, home):
    expected = {MAPPED: expected_map(), APPEND: b"".join(LINES), STAMP: b""}
    check(base.names(home) == sorted(expected), "unexpected application test entries")
    result = {}
    for name, payload in expected.items():
        with ws.child(home, name) as handle:
            if name == STAMP:
                check_stamp(handle)
            data = read(ws, handle, len(payload))
            check(data == payload, "content mismatch: " + name)
            result[name] = dict(length=len(data), sha256=sha256(data).hexdigest())
    return result


def main(args):
    phase, letter, serial, _ = base.arguments(args)
    name = "AppTest-" + str(base.UUID(args[3]))
    ws = base.Workspace(letter, serial)
    with ws.pin():
        with ws.child(ws.root, name, folder=True, create=phase == "write") as home:
            if phase == "write":
                mapped(ws, home)
                append_only(ws, home)
                stamp(ws, home)
                delete_cases(ws, home)
            result = validate(ws, home)
    print(json.dumps(dict(phase=phase, directory=name, files=result,
                          checks=["mapped-bytes", "append-prefix", "readonly-times", "directory-set"])))


if __name__ == "__main__":
    main(sys.argv[1:])
