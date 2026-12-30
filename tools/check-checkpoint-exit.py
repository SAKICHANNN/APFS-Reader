"""Read only this run's abandoned native stage with an independent parser."""
from contextlib import ExitStack
import hashlib
import os
from pathlib import Path
import re
import runpy
import stat
import subprocess
import sys


def check(ok, message):
    if not ok:
        raise ValueError(message)


def verify(stream, digest, reader):
    check(hashlib.file_digest(stream, "sha256").hexdigest().upper() == digest,
          "The interrupted stage differs from the expected open transaction")
    stream.seek(0)
    header = stream.read(4096)
    check(header[32:36] == b"NXSB" and int.from_bytes(header[16:24], "little") == 1,
          "The opening superblock was rewritten")
    stream.seek(0)
    image = reader.container()
    image.open_file_object(stream)
    try:
        check(image.size == 192 << 20 and image.number_of_volumes == 1, "Unexpected container")
        volume = image.volumes[0]
        root = volume.root_directory
        check(volume.name == "相册 Lab" and root.identifier == 2, "Wrong volume")
        children = list(root.sub_file_entries)
        check(len(children) == 2 and {e.name for e in children} == {"目录", "empty.txt"},
              "The independent reader did not find the current root")
        folder, empty = sorted(children, key=lambda e: e.identifier)
        check(folder.identifier == 16 and folder.parent_identifier == 2 and stat.S_ISDIR(folder.file_mode) and
              folder.name == "目录" and empty.identifier == 17 and empty.parent_identifier == 2 and
              stat.S_ISREG(empty.file_mode) and empty.name == "empty.txt" and empty.size == 0, "Root entries")
        # XID 10 deletes the file. XID 11 recreates it with a new ID and body.
        body, = list(folder.sub_file_entries)
        expected = bytes((at * 37 + 11) % 251 for at in range(65536 + 11))
        check(body.identifier == 20 and body.parent_identifier == 16 and body.name == "改名.raw" and
              stat.S_ISREG(body.file_mode) and body.size == len(expected) and body.read(len(expected)) == expected,
              "Missing or mixed contents after slot reuse")
    finally:
        image.close()


def main():
    if os.name != "nt" or not sys.flags.isolated or len(sys.argv) != 1:
        raise SystemExit("Run python -I -B -X utf8 tools/check-checkpoint-exit.py")
    import pyfsapfs
    check(pyfsapfs.get_version() == "20261030", "Use the pinned reader in tools/interop-requirements.txt")
    host = runpy.run_path(str(Path(__file__).with_name("check-workspace-host.py")))
    root, pin = host["ROOT"], host["pin"]
    tests = root / "tests/bin/Release/net10.0-windows/Apfs.Tests.exe"
    env = os.environ.copy()
    env.update(APFS_BUILD_OFFLINE="1", APFS_LAB_CHECKOUT=str(root))
    with ExitStack() as held:
        for path in (root, host["ART"], host["ART"] / "scratch"):
            pin(held, path, True)
        for path in (tests, tests.with_suffix(".dll")):
            pin(held, path)
        run = subprocess.run([tests, "checkpoint-exit", "--synthetic-only"], cwd=root, env=env,
                             stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, timeout=240)
        match = re.fullmatch(rb"OPEN  (fresh-apfs-[0-9a-f]{32})  (\.apfs-[0-9a-f]{32}\.partial)  "
                             rb"([A-F0-9]{64})\r?\n", run.stdout)
        check(run.returncode == 73 and match, "Missing deliberate test exit or unexpected stage identity")
        name, leaf, digest = (x.decode("ascii") for x in match.groups())
        folder = host["ART"] / "scratch" / name
        pin(held, folder, True)
        path = folder / leaf
        pin(held, path)
        check(path.stat().st_size == 192 << 20 and list(folder.iterdir()) == [path], "Unexpected publication")
        with path.open("rb") as stream:
            verify(stream, digest, pyfsapfs)
        print(f"PASS  process exit, opening XID 1, recovered XID 11, 65,547 payload bytes, {digest}")


if __name__ == "__main__":
    main()
