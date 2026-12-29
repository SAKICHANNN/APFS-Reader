"""Shell copy in both directions on a new test image only. Never ship this probe."""
from pathlib import Path
from uuid import UUID
from hashlib import sha256
import ctypes as ct
import importlib.util
import msvcrt
import os
import runpy
import subprocess as sp
import sys
import time

ROOT = Path(__file__).absolute().parents[1]
ALBUM = "假日 相册"
# Exact whole-second UTC file time for an independent NTFS -> APFS -> NTFS check.
TIME = 1717200966
ICON = "859c64beb44d077ff321e10a4424d9897bf7b304bc88775cc1fde3217e80bf0a"


def require(ok, why):
    if not ok:
        raise RuntimeError(why)


def inputs(suite, held):
    ico = ROOT / "artifacts" / "assets" / "Reader.ico"
    suite.pin(held, ico)
    data = ico.read_bytes()
    png = data[17573:33108]
    require(sha256(png).hexdigest() == ICON and png.startswith(b"\x89PNG\r\n\x1a\n"), "fixture icon changed")
    # An unaligned file, a real PNG, UTF-8 text and an empty file.
    return {"封面.png": png, "空文件.txt": b"",
            "周六/日记 📝.txt": "海边的周末\r\n".encode("utf-8-sig"),
            "周六/片段.bin": bytes(range(251)) * 4537 + b"end"}


def listing(values):
    return {name: {"bytes": len(data), "sha256": sha256(data).hexdigest()} for name, data in values.items()}


def ntfs_album(suite, held, base, values, *, create=False):
    def inspect(folder, relative):
        if create:
            folder.mkdir()
        suite.pin(held, folder, True)
        expected = []
        for child in (["收藏", "周六"] if not relative else []):
            expected.append(child)
            inspect(folder / child, child + "/")
        for path, content in values.items():
            if not path.startswith(relative) or "/" in path[len(relative):]:
                continue
            name = path[len(relative):]
            expected.append(name)
            file = folder / name
            if create:
                with file.open("xb") as stream:
                    require(stream.write(content) == len(content), "short fixture write")
                    stream.flush()
                    os.fsync(stream.fileno())
                    # Set only the write time, by the newly created handle.
                    stamp = ct.c_uint64((TIME + 11644473600) * 10**7)
                    api = suite.client
                    set_time = api.api(api.kernel, "SetFileTime", api.w.BOOL, api.H, api.P, api.P, api.P)
                    require(set_time(msvcrt.get_osfhandle(stream.fileno()), None, None, ct.byref(stamp)),
                            "cannot date the test input")
            suite.pin(held, file)
            info = file.lstat()
            require(info.st_size == len(content) and file.read_bytes() == content, "NTFS contents " + path)
            require(info.st_mtime_ns == TIME * 10**9, f"NTFS write time {path}: {info.st_mtime_ns}")
        require(sorted(t.name for t in folder.iterdir()) == sorted(expected), "unexpected NTFS items")
    inspect(base / ALBUM, "")
    require([f.name for f in base.iterdir()] == [ALBUM], "unexpected copy at NTFS root")


def volume_album(client, ws, home, values):
    def inspect(folder, relative):
        expected = []
        for child in (["收藏", "周六"] if not relative else []):
            expected.append(child)
            with ws.child(folder, child, folder=True) as sub:
                inspect(sub, child + "/")
        for path, content in values.items():
            if not path.startswith(relative) or "/" in path[len(relative):]:
                continue
            name = path[len(relative):]
            expected.append(name)
            with ws.child(folder, name) as handle:
                require(ws.read(handle, len(content)) == content, "mounted bytes " + path)
                info = (client.D * 13)()
                require(client.file_info(handle, info), "file timestamps")
                stamp = (info[6] << 32) | info[5]
                require(stamp == (TIME + 11644473600) * 10**7, f"mounted write time {path}: {stamp}")
        require(client.names(folder, empty_root=not expected) == sorted(expected), "unexpected APFS entries")
    require(client.names(home) == [ALBUM], "unexpected folder on volume")
    with ws.child(home, ALBUM, folder=True) as album:
        inspect(album, "")


def runner(base, suite, native):
    client = suite.client

    class RoundTrip(base):
        def copy(self, drive, outgoing):
            direction = "out" if outgoing else "in"
            host = drive.verify(self.exe, self.rows())
            require((drive.work is None) == outgoing, "wrong surface")
            name = "Shell-" + self.run_id.hex

            class Bound(client.Workspace):
                read_only = outgoing
                ready = outgoing

                def source(ws):
                    require(ws.device == drive.device and
                            client.names(ws.root, empty_root=not ws.ready) == ([name] if ws.ready else []),
                            "not our private volume")

            ws = Bound(drive.letter, host["volumeSerialNumber"])
            with ws.pin():
                with ws.child(ws.root, name, folder=True, create=not outgoing) as parent:
                    ws.ready = True
                    if outgoing:
                        volume_album(client, ws, parent, self.data)
                    else:
                        require(not client.names(parent, empty_root=True), "target not empty")
                    ws.verify()
                    drive.identity(self.exe, self.rows())
                    args = [self.probe, "--copy-" + direction, drive.letter, str(ws.serial),
                            self.run_id.hex, "synthetic-shell-test"]
                    def invoke():
                        ws.verify()
                        drive.identity(self.exe, self.rows())
                        return sp.run(args, cwd=self.cwd, capture_output=True, stdin=sp.DEVNULL,
                                      timeout=120, creationflags=sp.CREATE_NO_WINDOW)

                    result = invoke()
                    message = result.stdout.decode("ascii", "replace").strip()
                    errors = result.stderr.decode("utf8", "replace")
                    self.emit("shell", session=drive.session, direction=direction, exit=result.returncode,
                              result=message, stderr=errors[:2048])
                    require(result.returncode == 0 and not errors and
                            message == f"PASS  IFileOperation {direction} 4 files 3 directories", "Shell copy failed")
                    ws.verify()
                    volume_album(client, ws, parent, self.data)
                    if outgoing:
                        ntfs_album(suite, self.held, self.cwd / "copy-out", self.data)
                    # The probe must refuse an occupied destination before it even queues the operation.
                    occupied = invoke()
                    require(occupied.returncode == 1 and not occupied.stdout and
                            occupied.stderr.strip() == b"Shell: destination not new 0x80004005",
                            f"unexpected collision outcome {occupied.returncode}: {occupied.stderr[:512]!r}")
                    ws.verify()
                    volume_album(client, ws, parent, self.data)
                    ntfs_album(suite, self.held, self.cwd / ("copy-out" if outgoing else "copy-in"), self.data)
                    self.emit("occupied-refused", direction=direction, unchanged=True)
                drive.identity(self.exe, self.rows())
            until = time.monotonic() + 12
            while True:
                row = drive.verify(self.exe, self.rows())
                if row["activeReads"] == row["openReadHandles"] == 0:
                    break
                require(time.monotonic() < until, "still active")
                time.sleep(.15)
            total = sum(map(len, self.data.values()))
            require(row["errors"] == 0 and (row["bytesWritten"] == 0 and row["bytesRead"] >= total if outgoing
                                            else row["bytesWritten"] >= total), "copy accounting")
            self.emit("verified", direction=direction, files=listing(self.data), mtime=TIME,
                      read=row["bytesRead"], written=row["bytesWritten"])
            return row

        def exercise(self):
            self.probe = ROOT / "artifacts" / "shell-lab" / "ShellProbe.exe"
            suite.pin(self.held, self.probe.parent, True)
            suite.pin(self.held, self.probe)
            for directory in ("copy-in", "copy-out"):
                folder = self.cwd / directory
                folder.mkdir()
                suite.pin(self.held, folder, True)
            self.data = inputs(suite, self.held)
            ntfs_album(suite, self.held, self.cwd / "copy-in", self.data, create=True)
            self.emit("original", files=listing(self.data), mtime=TIME,
                      probe=sha256(self.probe.read_bytes()).hexdigest())
            self.target = self.cwd / "native.apfs"
            self.seed = self.cwd / "native.apfs.base.apfs"
            self.work = self.cwd / "native.apfs.apfswork"
            rows = self.rows()
            letter = next((x for x in suite.host.LETTERS if all(r["letter"] != x for r in rows)
                           and suite.host.mapping(x) is None), None)
            require(letter, "no free temporary letter")
            drive = self.acquire(letter)
            self.manifest(self.images["seed"], [])
            first = self.copy(drive, False)
            end = self.detach(drive)
            drive.source(end)
            saved = self.logs[self.work] = suite.fingerprint(self.work, workspace_bytes=end["workspaceBytes"])
            require(end["nativeXid"] >= first["nativeXid"] and end["nativeXid"] > 1 and
                    end["errors"] == 0 and end["nativeGeneration"] == end["workspaceGeneration"] ==
                    first["workspaceGeneration"] > 0 and saved[2] == end["workspaceSha256"].lower(),
                    "unverified journal or generation")
            native.check_published_key(end)
            prefix = "/Shell-" + self.run_id.hex + "/" + ALBUM + "/"
            files = [dict(OriginalPath=prefix+path, Size=len(data), SHA256=sha256(data).hexdigest().upper())
                     for path, data in self.data.items()]
            output = self.images["output"] = self.image_file(self.target, end["nativeXid"], files, directories=4)
            require(output.stamp[2] == end["nativeSha256"].lower() and
                    output.container == UUID(end["nativeContainerId"]) and output.volume == UUID(end["nativeVolumeId"]),
                    "detached image digest or identity changed")
            self.manifest(output, files)
            self.emit("detached", session=drive.session, nativeXid=end["nativeXid"], nativeSha256=output.stamp[2],
                      journal=saved[2], generation=end["nativeGeneration"])
            audit = self.call("workspace-check", "--image", str(self.seed), "--workspace", str(self.work))["result"]
            require(audit["sourceBytes"] == saved[1] and audit["generation"] == end["nativeGeneration"] and
                    audit["blocks"] > 0, "saved journal does not match Windows session")
            self.emit("journal-verified", bytes=saved[1], generation=audit["generation"], blocks=audit["blocks"])
            readonly = self.acquire(letter, readonly=end["nativeXid"])
            require(readonly.session != drive.session, "old session")
            self.copy(readonly, True)
            final = self.detach(readonly)
            readonly.source(final)
            require(final.get("workspaceSha256") is None and final.get("nativeSha256") is None,
                    "read-only session claimed edits")
            self.free(letter)
            ntfs_album(suite, self.held, self.cwd / "copy-in", self.data)
            ntfs_album(suite, self.held, self.cwd / "copy-out", self.data)
            self.emit("round-trip", files=listing(self.data), mtime=TIME, directories=3, independentSessions=2)
    return RoundTrip


def load(name):
    spec = importlib.util.spec_from_file_location("transfer_" + name, ROOT / "tools" / ("check-" + name + ".py"))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def main(exe):
    require(not sys.flags.optimize and sys.flags.isolated and sys.dont_write_bytecode and
            runpy.run_path(str(ROOT / "tools" / "driver-lab.py"))["allowed"](ROOT, dedicated=True) and
            exe.is_absolute() and exe.drive.upper() == ROOT.drive.upper() and ".." not in exe.parts,
            "private isolated test only")
    native, images = load("new-drive"), load("image-drive")
    native.SIZE = 16 << 20
    original = images.runner
    images.runner = lambda suite: runner(native.runner(images, original(suite), suite), suite, native)
    images.main(exe)


if __name__ == "__main__":
    require(len(sys.argv) == 2, "usage: check-shell-roundtrip.py ABSOLUTE_APFS_EXE")
    main(Path(sys.argv[1]))
