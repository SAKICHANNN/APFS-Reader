"""CLI syntax refusals for fresh, resumed and history-preserving volumes. No mounted or existing inputs.

python -I -B -X utf8 tools/check-image-options.py ABSOLUTE_APFS_EXE
"""
from pathlib import Path
import subprocess as sp
import sys
from uuid import uuid4


def invalid(folder):
    image, work, dest = (str(folder / name) for name in ("source.apfs", "edit.apfswork", "new.apfs"))
    create = ["create-image", "--size-mib", "4", "--to", dest]
    native = ["new-drive", "--size-mib", "4", "--to", dest, "--drive", "T"]
    resume = ["resume-drive", "--image", image, "--expected", "a"*64, "--to", dest, "--drive", "T"]
    disk = [*resume, "--disk-image"]
    disk[2], disk[6] = str(folder / "disk.img"), str(folder / "next.img")
    yield disk[:-1]
    yield disk[:2] + [image] + disk[3:]
    yield disk[:6] + [dest] + disk[7:]
    yield disk[:6] + [disk[2].upper()] + disk[7:]
    yield disk + ["--disk-image"]
    yield ["continue-drive", *disk[1:]]
    for key, value in (("--history-key", "A"*208), ("--sector-size", "512"), ("--size-mib", "4"),
                       ("--workspace", work), ("--device", "1"), ("--label", "changed")):
        yield disk + [key, value]
    make_disk = [*native, "--disk-image"]
    make_disk[4] = disk[6]
    for sector in ("0", "000512", "1024", "+512", "4096 ", "４０９６"):
        yield make_disk + ["--sector-size", sector]
    yield native + ["--sector-size", "4096"]
    for size in ("4095", "4097", "16383", "16385", "65535", "65537", "131072"):
        yield make_disk[:2] + [size] + make_disk[3:]
    keep = ["continue-drive", *resume[1:]]
    history = ["--history-key", "A"*208]
    save = ["save-image", "--image", image, "--workspace", work, "--to", dest]
    revision = save + ["--preserve-volume"]
    yield revision
    yield revision + ["--expected-workspace", "0" * 64]
    for extra in (["--sparse"], ["--fit"], ["--size-mib", "4"], ["--preserve-volume"]):
        yield revision + ["--expected-workspace", "a" * 64, *extra]
    yield create + ["--preserve-volume"]
    detach = ["detach", "--drive", "T", "--session", str(uuid4()), "--save-image", dest]
    yield detach[:1] + detach[3:]
    yield detach[:3] + detach[5:]
    yield detach[:5] + ["--size-mib", "4"]
    for extra in (["--save-image", dest], ["--expected-workspace", "a" * 64], ["--image", image],
                  ["--workspace", work], ["--to", dest], ["--session", str(uuid4())]):
        yield detach + extra
    for cmd in (create, save, native, resume, keep):
        for i in range(1, len(cmd), 2):
            yield cmd[:i] + cmd[i+2:]  # required option absent
            yield cmd + cmd[i:i+2]  # duplicate
        for extra in (["--demo"], ["--device", "invalid"], ["--partition", "1"], ["--volume", str(uuid4())],
                      ["--segment", image], ["--checkpoint", "1"], ["--snapshot", "1"], ["--check-space"],
                      ["--allow-partial"], ["--resource-streams"], ["--create-workspace", work],
                      ["--expected", "a" * 64], ["--to"]):
            yield cmd + extra
    for size in ("0", "-4", "+4", " 4", "4.0", "31", "4294967300", "18446744073709551616"):
        yield ["create-image", "--size-mib", size, "--to", dest]
        yield save + ["--size-mib", size]
        yield detach + ["--size-mib", size]
        yield native[:2] + [size] + native[3:]
    for size in ("32", "191", "193", "511", "513", "1023", "1025", "4095", "4097", "16383", "16385", "65535", "65537"):
        yield native[:2] + [size] + native[3:]
    for letter in ("C", "TT", "T:\\", "NUL", "T ", "１", ":", " "):
        yield native[:-1] + [letter]
        yield resume[:-1] + [letter]
        yield keep[:-1] + [letter]
    for key, value in (("--image", image), ("--workspace", work), ("--save-image", dest),
                       ("--expected-workspace", "a" * 64), ("--session", str(uuid4()))):
        yield native + [key, value]
    for label in ("", " ", " test", "test ", "a/b", "a:b", "a\\b", "a\u2066b", "a\nb", "界"*86):
        yield create + ["--label", label]
        yield native + ["--label", label]
    for digest in ("a"*63, "b"*65, "0"*63+"G", "Ｆ"*64):
        yield save + ["--expected-workspace", digest]
        yield resume[:4] + [digest] + resume[5:]
        yield keep[:4] + [digest] + keep[5:] + history
    for pair in (["--size-mib", "4"], ["--workspace", work], ["--label", "Other"],
                 ["--expected-workspace", "a"*64]):
        yield resume + pair
        yield keep + history + pair
    for cmd in (create, save, native, resume, detach):
        yield cmd + history
    for cmd in (resume, keep, keep + history):
        yield cmd[:6] + [image.upper()] + cmd[7:]
        yield cmd[:2] + [dest + ".base.apfs"] + cmd[3:]
    for cmd in (create, save, native, resume, keep, detach):
        yield cmd + ["--workspace-digest"]
    for cmd in ("workspace-recover", "workspace-compact"):
        yield [cmd, "--image", image, "--workspace", work, "--to", work+"2.apfswork", "--workspace-digest"]
    check_log = ["workspace-check", "--image", image, "--workspace", work, "--workspace-digest"]
    yield check_log + ["--workspace-digest"]
    yield check_log + ["--expected-workspace", "A"*64]
    yield check_log + ["--to", dest]
    yield keep + history + history
    yield keep + ["--history-key"]
    for value in ("", "A"*207, "A"*209, *("A"*207+c for c in "=+/ .Ａ")):
        yield keep + ["--history-key", value]
    yield save + ["--expected-workspace", "a"*64, "--expected-workspace", "b"*64]
    for command in (native, resume, keep, detach):
        yield command + ["--sparse"]
    for command in (create, native, resume, keep, detach):
        yield command + ["--fit"]
    yield save + ["--fit", "--fit"]
    yield save + ["--fit", "yes"]
    yield save + ["--fit", "--size-mib", "64"]
    yield save + ["--size-mib", "16", "--sparse", "--fit"]
    for command in (create, save):
        yield command + ["--sparse", "--sparse"]
        yield command + ["--sparse", "yes"]
    yield save + ["--label", "APFS"]
    yield create + ["--expected-workspace", "a"*64]
    yield create + ["--workspace", work]
    yield create + ["--image", image]
    yield save[:-1] + [image.upper()]
    for cmd, index, ext in ((create, 4, ".apfs"), (native, 4, ".apfs"), (save, 2, ".apfs"),
                            (save, 4, ".apfswork"), (save, 6, ".apfs"), (detach, 6, ".apfs"),
                            (resume, 2, ".apfs"), (resume, 6, ".apfs"),
                            (keep, 2, ".apfs"), (keep, 6, ".apfs")):
        for bad in ("relative"+ext, folder.drive+"relative"+ext, str(folder / "wrong.img"),
                    str(folder)+"\\..\\bad"+ext, str(folder)+"\\name:stream"+ext):
            yield cmd[:index] + [bad] + cmd[index+1:]


def main(exe):
    root = Path(__file__).absolute().parents[1]
    folder = root / "artifacts" / "scratch" / ("invalid-" + uuid4().hex)
    if not exe.is_absolute() or exe.name.lower() != "apfs.exe" or ".." in exe.parts or not exe.is_relative_to(root):
        raise ValueError("expected this project's absolute apfs.exe path")
    for number, args in enumerate(invalid(folder), 1):
        result = sp.run([exe, *args, "--json", "--quiet"], cwd=root, stdin=sp.DEVNULL,
                        stdout=sp.PIPE, stderr=sp.PIPE, timeout=20, creationflags=sp.CREATE_NO_WINDOW)
        if result.returncode != 2 or result.stdout or not result.stderr.strip():
            raise RuntimeError((args, result.returncode, result.stdout[:512], result.stderr[:512]))
    if folder.exists():
        raise RuntimeError("syntax checks created an output folder")
    print("PASS  image syntax refusals", number)


if __name__ == "__main__":
    if len(sys.argv) != 2:
        raise SystemExit("usage: python -I -B -X utf8 tools/check-image-options.py ABSOLUTE_APFS_EXE")
    main(Path(sys.argv[1]))
