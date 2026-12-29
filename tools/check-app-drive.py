"""Read-only Python client for Suite.WindowsAppDriveTests. No APFS libraries or UI."""
from base64 import b64encode
import ctypes as ct
from hashlib import sha256
from io import BytesIO
import msvcrt
import os
from pathlib import Path
from random import Random
import stat
import sys
from zipfile import ZIP_DEFLATED, ZipFile


def require(ok, message):
    if not ok:
        raise RuntimeError(message)


def check_volume(root, expected):
    serial, flags = ct.c_uint32(), ct.c_uint32()
    fs = ct.create_unicode_buffer(32)
    kernel = ct.WinDLL("kernel32", use_last_error=True)
    if not kernel.GetVolumeInformationW(str(root), None, 0, ct.byref(serial), None,
                                        ct.byref(flags), fs, len(fs)):
        raise ct.WinError(ct.get_last_error())
    require(fs.value == "APFS-RO" and flags.value & 0x80000 and serial.value == expected > 0,
            "wrong Windows filesystem, read-only flag or volume serial")


def check_file(file, oid):
    info = os.fstat(file.fileno())
    require(info.st_ino == oid and info.st_file_attributes & stat.FILE_ATTRIBUTE_READONLY,
            f"unexpected object identity or attributes: {info}")


def read_journal(file):
    kernel = ct.WinDLL("kernel32", use_last_error=True)
    handle = ct.c_void_p(msvcrt.get_osfhandle(file.fileno()))
    data, size = ct.create_string_buffer(4096), ct.c_uint32()
    if not kernel.ReadFile(handle, data, len(data), ct.byref(size), None):
        error = ct.get_last_error()
        require(size.value == 0, "failed ReadFile also returned bytes")
        raise ct.WinError(error)
    return sha256(data.raw[:size.value]).hexdigest()


def sample_ranges(file):
    # Independent oracle for the fragmented three-extent file in tools/sample.py.
    expected = bytes((i % 4096 * 17 + i // 4096) % 251 for i in range(3 * 4096 - 37))
    rng = Random(47)
    for offset in [8191, 4093, len(expected) - 3, len(expected), len(expected) + 1,
                   *(rng.randrange(len(expected)) for _ in range(64))]:
        require(file.seek(offset) == offset and file.read(337) == expected[offset:offset + 337],
                f"seek or EOF mismatch at {offset}")


def archive(root):
    output = BytesIO()
    with ZipFile(output, "w", ZIP_DEFLATED) as z:
        for path in root.rglob("*"):
            attributes = path.stat().st_file_attributes
            require(attributes & stat.FILE_ATTRIBUTE_READONLY and
                    not attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT, "unexpected attributes")
            z.write(path, path.relative_to(root).as_posix())
    return b64encode(output.getvalue()).decode("ascii")


def main():
    letter, serial = sys.argv[1:]
    require(len(letter) == 1 and letter in "TSRUVWXYZ", "unexpected test letter")
    root = Path(letter + ":\\")
    initial = int(serial)
    check_volume(root, initial)
    with (root / "读取测试" / "分段数据.BIN").open("rb", buffering=0) as stream:
        check_file(stream, 47)
        sample_ranges(stream)
        stream.seek(4093)
        msvcrt.locking(stream.fileno(), msvcrt.LK_NBLCK, 7)
        try:
            print("locked")
            require(input() == "unlock", "expected unlock")
        finally:
            stream.seek(4093)
            msvcrt.locking(stream.fileno(), msvcrt.LK_UNLCK, 7)
        print("unlocked")
        require(input() == "archive", "expected archive")

    check_volume(root, initial)
    journal = root / "旅行手记" / "海岸日记.txt"
    with journal.open("rb", buffering=0) as held:
        check_file(held, 41)
        require(read_journal(held) == sha256(journal.read_bytes()).hexdigest() and held.seek(0) == 0,
                "initial ReadFile failed its positive control")
        print(archive(root))
        # Keep this raw handle at offset zero across revocation and reuse.
        replacement = int(input())
        require(initial != replacement, "mount serial reused")
        check_volume(root, replacement)
        with journal.open("rb", buffering=0) as fresh:
            check_file(fresh, 41)
            print(read_journal(fresh))
        try:
            old = read_journal(held)
        except OSError as error:
            print(f"denied Win32 {error.winerror}")
            # Aborted I/O, invalidated file or disconnected device.
            require(error.winerror in {995, 1006, 1167}, "unexpected stale-handle failure")
        else:
            # Windows may still have the previous file cached. Report it distinctly.
            print("cached " + old)


if __name__ == "__main__":
    main()
