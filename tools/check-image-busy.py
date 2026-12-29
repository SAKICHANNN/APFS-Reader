"""Real Windows busy refusals for detach --save-image, on one new APFS workspace.

python -I -B -X utf8 tools/check-image-busy.py ABSOLUTE_APFS_EXE
Keeps images, the untouched final log and events.jsonl under artifacts/scratch.
"""
from contextlib import ExitStack
import ctypes as ct
from hashlib import sha256
import importlib.util
import os
from pathlib import Path
import sys
from uuid import UUID, uuid4


def runner(images, base, suite):
    check, host, client, apps = images.check, suite.host, suite.client, suite.apps
    busy = suite.companion("check-workspace-busy.py")
    probes = busy.probe(suite)

    class BusyImages(base):
        # These probes call our current() and busy(). In particular the mapping
        # test holds just the view, with the file and section handles closed.
        idle = probes.idle
        writer = probes.writer
        mapping = probes.mapping

        def current(self, drive):
            check(self.owned.get(drive.letter) is drive and drive.handle and
                  len(drive.letter) == 1 and drive.letter in host.LETTERS and
                  UUID(drive.session) in self.seen and drive.row["sessionId"].lower() == drive.session and
                  drive.image is self.images["seed" if drive.work else "saved"] and
                  (drive.work is None or drive.work == self.cwd / "first.apfswork"), "unowned session")
            row = drive.verify(self.exe, self.rows())
            check("workspaceSha256" not in row, "active query returned a final receipt")
            if drive.work:
                suite.exclusive(drive.work)
            return {k: suite.counter(row, k) for k in ("openReadHandles", "activeReads", "bytesWritten",
                                                      "workspaceGeneration", "workspaceBytes", "errors")}

        def busy(self, drive, ws, reason, baseline, dirty=None):
            check(drive.work and not ws.read_only and ws.device == drive.device and
                  ws.serial == drive.row["volumeSerialNumber"] and reason in
                  ("write-only", "mapped-view-only", "duplicate-only", "append-only"), "wrong busy target")
            ws.verify()
            target = self.cwd / ("busy-" + reason + ".apfs")
            suite.absent(target)
            existing = {p.name for p in self.cwd.iterdir()}
            args = ["detach", "--drive", drive.letter, "--session", drive.session, "--save-image", str(target)]
            if reason in ("mapped-view-only", "append-only"):
                args.extend(["--size-mib", "16"])
            row = self.current(drive)
            self.emit("save-probe", probe=reason, target=target.name, session=drive.session,
                      pid=drive.row["hostPid"], before=baseline, atRequest=row)
            try:
                if dirty:
                    dirty()  # dirty the mapping just before spawning the CLI
                self.call(*args, reject=host.BUSY)
                suite.absent(target)
                check({p.name for p in self.cwd.iterdir()} == existing, "save left a stage or altered a test file set")
                after = self.current(drive)
                ws.verify()
                for state in (row, after):
                    check(state["openReadHandles"] == 1 and state["activeReads"] == state["errors"] == 0,
                          "not exactly one outstanding application file")
            except Exception as error:
                self.emit("probe-failed", probe=reason, session=drive.session, error=str(error))
                raise
            self.emit("save-busy-rejected", probe=reason, session=drive.session, state=after)
            return after

        def duplicate(self, drive, ws, parent, name):
            import msvcrt
            first, last = os.urandom(4097), os.urandom(211)
            baseline = self.idle(drive)
            with ExitStack() as held:
                with apps.create(ws, parent, name, 0xc0000000) as (file, oid):
                    busy.write(apps, file, first)
                    stream = held.enter_context(client.stream(file, "r+b"))
                # DuplicateHandle preserves the original file object and offset.
                duplicate = msvcrt.get_osfhandle(stream.fileno())
                check(apps.identity(ws, duplicate) == oid, "duplicate lost its identity")
                self.busy(drive, ws, "duplicate-only", baseline)
                check(apps.identity(ws, duplicate) == oid and stream.tell() == len(first) and
                      stream.write(last) == len(last), "surviving duplicate could not continue writing")
            return oid, first + last

        def append(self, drive, ws, parent, name):
            baseline = self.idle(drive)
            first, last = os.urandom(817), os.urandom(71)
            with apps.create(ws, parent, name, 4) as (file, oid):  # FILE_APPEND_DATA only
                def at_zero(data):
                    check(apps.identity(ws, file) == oid, "append target changed")
                    count, offset = apps.D(), apps.Overlapped()
                    apps.win(apps.write_file(file, data, len(data), ct.byref(count), ct.byref(offset)))
                    check(count.value == len(data), "short append")

                at_zero(first)
                self.busy(drive, ws, "append-only", baseline)
                at_zero(last)
            return oid, first + last

        def files(self, drive, expected=None):
            creating = expected is None
            check(creating == (drive.work is not None), "wrong application phase")
            home, marker, _ = images.expected(client, self.run_id, False)
            self.current(drive)
            ws = client.FreshWorkspace(drive.letter, drive.row["volumeSerialNumber"], home,
                                       "write" if creating else "readonly-first")
            check(ws.device == drive.device, "DOS target changed before open")
            with ws.pin():
                self.current(drive)
                if creating:
                    # Release tracked creation handles. During a probe the root
                    # and parents are pinned only for read/list/traverse.
                    with ws.child(ws.root, home, folder=True, create=True) as directory:
                        with ws.child(directory, client.FOLDER, folder=True, create=True) as folder:
                            check(not client.names(folder), "new folder not empty")
                with ws.child(ws.root, home, folder=True) as directory:
                    check(client.names(directory) == [client.FOLDER], "unexpected directory set")
                    with ws.child(directory, client.FOLDER, folder=True) as parent:
                        if creating:
                            expected = {}
                            for operation in (self.writer, self.mapping, self.duplicate, self.append):
                                name = uuid4().hex + ".bin"
                                expected[name] = operation(drive, ws, parent, name)
                        check(client.names(parent) == sorted(expected), "wrong busy file set")
                        for name, (oid, data) in expected.items():
                            with ws.child(parent, name) as handle:
                                # Native export reallocates file IDs. Compare
                                # those IDs only on the original live volume.
                                if creating:
                                    check(apps.identity(ws, handle) == oid, "file was replaced during probe")
                                check(apps.read(ws, handle, len(data)) == data, "incorrect data for " + name)
            row = self.idle(drive)
            contents = {"/" + client.PIN: marker}
            prefix = "/" + home + "/" + client.FOLDER + "/"
            contents.update({prefix + name: data for name, (_, data) in expected.items()})
            receipt = [dict(OriginalPath=name, Size=len(data), SHA256=sha256(data).hexdigest().upper())
                       for name, data in contents.items()]
            self.emit("files-verified", session=drive.session, readOnly=not creating, state=row, files=receipt)
            return expected, receipt, row

        def exercise(self):
            # mount() independently rechecks availability, the new session,
            # host process, DOS mapping, image hash, native UUIDs and serial.
            letter = next((x for x in host.LETTERS if host.mapping(x) is None), None)
            check(letter, "need a free test letter in T-Z")
            seed = self.image("seed", ["create-image", "--size-mib", "4", "--label", self.label], 4, [])
            work = self.cwd / "first.apfswork"
            drive = self.mount(letter, seed, work)
            self.bootstrap(drive)
            before = {p.name for p in self.cwd.iterdir()}
            expected, receipt, state = self.files(drive)
            ended = self.detach(drive)
            images.check_source(ended, seed, work)
            check({p.name for p in self.cwd.iterdir()} == before, "late output from a refused save")
            stamp = suite.fingerprint(work)
            self.logs[work] = stamp
            check(ended["errors"] == ended["openReadHandles"] == ended["activeReads"] == 0 and
                  ended["workspaceGeneration"] == state["workspaceGeneration"] > 0 and
                  ended["workspaceBytes"] == state["workspaceBytes"] == stamp[1] and
                  ended["workspaceSha256"].lower() == stamp[2] and state["bytesWritten"] > 0,
                  "wrong final closed-log receipt")
            self.emit("bound", generation=ended["workspaceGeneration"], sha256=stamp[2], bytes=stamp[1])
            command = ["save-image", "--image", str(seed.path), "--workspace", str(work),
                       "--expected-workspace", ended["workspaceSha256"]]
            saved = self.image("saved", command, 4, receipt)
            native = self.mount(letter, saved)
            _, proof, row = self.files(native, expected)
            check(proof == receipt and row["bytesWritten"] == row["workspaceGeneration"] == 0,
                  "saved volume was not an independent read-only result")
            check("workspaceSha256" not in self.detach(native), "read-only workspace digest")
            self.free(letter)

    return BusyImages


def main(exe):
    # Specialize only this private instance. Its main() owns the project CLI
    # allowlist, directory/file pins, GUID scratch, exact cleanup and rehash.
    path = Path(__file__).absolute().with_name("check-image-drive.py")
    spec = importlib.util.spec_from_file_location("busy_image_host", path)
    images = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(images)
    base = images.runner
    images.runner = lambda suite: runner(images, base(suite), suite)
    images.main(exe)


if __name__ == "__main__":
    if len(sys.argv) != 2:
        raise SystemExit("usage: python -I -B -X utf8 tools/check-image-busy.py ABSOLUTE_APFS_EXE")
    main(Path(sys.argv[1]))
