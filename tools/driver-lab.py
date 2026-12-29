"""Validate the explicit offline checkout before any optional driver lab run."""
import ctypes as ct
from ctypes import wintypes as w
import os
from pathlib import Path
import stat
import sys


def local_checkout(project):
    if os.name != "nt" or not sys.flags.isolated or not sys.flags.dont_write_bytecode:
        return False
    if (not project.is_absolute() or len(project.drive) != 2 or not project.drive[0].isascii()
            or not project.drive[0].isalpha() or project.drive[1] != ":" or len(project.parts) < 2
            or any(":" in name or name.endswith((".", " ")) for name in project.parts[1:])
            or project != Path(__file__).absolute().parents[1]
            or os.environ.get("APFS_LAB_CHECKOUT") != str(project)
            or os.environ.get("APFS_BUILD_OFFLINE") != "1"):
        return False
    # The working folder of a copy helper can be a fresh private child.
    # Its parent separately binds the nonce, drive letter and serial.
    for path in reversed((project, *project.parents)):
        info = path.lstat()
        if not stat.S_ISDIR(info.st_mode) or info.st_file_attributes & 0x441400:
            return False
    if project.resolve(strict=True) != project:
        return False
    for name in ("ApfsReader.slnx", "Directory.Build.props"):
        info = (project / name).lstat()
        if not stat.S_ISREG(info.st_mode) or info.st_file_attributes & 0x441400:
            return False
    kernel = ct.WinDLL("kernel32", use_last_error=True)
    fixed = kernel.GetDriveTypeW
    fixed.argtypes, fixed.restype = [w.LPCWSTR], w.UINT
    volume = kernel.GetVolumeInformationW
    volume.argtypes = [w.LPCWSTR, w.LPWSTR, w.DWORD, w.LPDWORD, w.LPDWORD, w.LPDWORD, w.LPWSTR, w.DWORD]
    volume.restype = w.BOOL
    name = ct.create_unicode_buffer(32)
    return (fixed(project.anchor) == 3 and
            bool(volume(project.anchor, None, 0, None, None, None, name, len(name))) and
            name.value == "NTFS")


def allowed(project, dedicated=False):
    try:
        return (not dedicated or project == Path.cwd()) and local_checkout(project)
    except (OSError, ValueError):
        return False


if __name__ == "__main__":
    project = Path(__file__).absolute().parents[1]
    if (len(sys.argv) != 1 or not allowed(project, dedicated=True) or
            allowed(project / "child") or allowed(Path(project.anchor)) or allowed(project / "tests" / "..")):
        raise RuntimeError("Use this checkout on fixed NTFS with APFS_LAB_CHECKOUT and APFS_BUILD_OFFLINE=1.")
    # Standalone test child. No parent environment changes.
    del os.environ["APFS_LAB_CHECKOUT"]
    if allowed(project):
        raise RuntimeError("Missing checkout accepted")
    os.environ["APFS_LAB_CHECKOUT"] = str(project / "other")
    if allowed(project):
        raise RuntimeError("Foreign checkout accepted")
    os.environ["APFS_LAB_CHECKOUT"] = str(project)
    os.environ["APFS_BUILD_OFFLINE"] = "0"
    if allowed(project):
        raise RuntimeError("Online checkout accepted")
    print("PASS driver test checkout")
