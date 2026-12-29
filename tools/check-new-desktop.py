"""Packaged native-drive UI, independent application edits and read-only verification.

python -I -B -X utf8 tools/check-new-desktop.py ABSOLUTE_PACKAGED_APFS_EXE ABSOLUTE_CHECKS_EXE
"""
import importlib.util
import json
import re
from pathlib import Path
import runpy
from queue import Empty, Queue
import subprocess as sp
import sys
from threading import Thread
from uuid import UUID


def check(ok, why):
    if not ok:
        raise RuntimeError(why)


def binding(rows, letter, receipt):
    """Reject ambiguous or stale handoffs before opening the drive root."""
    identity = receipt["id"]
    matches = [r for r in rows if r["letter"] == letter or r["sessionId"] == identity["session"]
               or r["hostPid"] == identity["pid"]]
    check(len(matches) == 1, "missing or ambiguous desktop session")
    row = matches[0]
    fields = dict(session="sessionId", serial="volumeSerialNumber", pid="hostPid", started="startedUtc",
                  volume="volumeId", container="containerId", nativeVolume="nativeVolumeId",
                  nativeContainer="nativeContainerId", capacity="nativeCapacityBytes")
    check(len(letter) == 1 and letter in "TUVWXYZ" and row["letter"] == letter and
          0 < receipt["manager"] != row["hostPid"] and all(identity[k] == row[v] for k, v in fields.items()),
          "desktop session, producer or volume changed")
    return row


class Probe:
    """Keep a private pipe open while the C# child holds the original host handle."""
    def __init__(self, probe, package, cwd, run_id, letter, digest, key, disk):
        self.output = []
        self.ready = Queue()
        args = [probe, "--center-native", package, run_id.hex, letter]
        if disk:
            check(digest is None and key is None, "expected blank desktop disk")
            args.append("--disk-image")
        if digest is not None:
            args.append(digest)
        if key is not None:
            check(digest is not None and re.fullmatch("[a-zA-Z0-9_-]{208}", key), "malformed history proof")
            args.append(key)
        self.child = sp.Popen(args, cwd=cwd,
                              stdin=sp.PIPE, stdout=sp.PIPE, stderr=sp.STDOUT, creationflags=sp.CREATE_NO_WINDOW)
        self.reader = Thread(target=self.collect, daemon=True)
        self.reader.start()

    def collect(self):
        try:
            with self.child.stdout as stream:
                for line in stream:
                    self.output.append(line)
                    if line.startswith(b"MOUNTED "):
                        self.ready.put(line[8:])
        finally:
            self.ready.put(None)

    def mounted(self):
        try:
            line = self.ready.get(timeout=240)
        except Empty:
            raise RuntimeError("desktop mount timed out") from None
        check(line and self.child.poll() is None, "desktop mount failed")
        return json.loads(line)

    def finish(self):
        # EOF also unblocks the probe if editing failed. Never terminate a
        # manager, worker or probe, and never retry by drive letter.
        self.child.stdin.close()
        code = self.child.wait(timeout=240)
        self.reader.join(timeout=10)
        check(not self.reader.is_alive() and code == 0,
              f"desktop probe failed ({code}): {b''.join(self.output)[-4096:]!r}")
        saved = [line[6:] for line in self.output if line.startswith(b"SAVED ")]
        check(len(saved) == 1 and sum(line.startswith(b"MOUNTED ") for line in self.output) == 1,
              "missing or duplicate UI receipt")
        return json.loads(saved[0])


def runner(images, base, suite, probe, mode):
    history = mode == "--continue"
    resume = mode in ("--resume", "--continue")
    action = "continue-drive" if history else "resume-drive" if resume else "new-drive"
    native = suite.companion("check-new-drive.py")
    host = suite.host

    disk = suite.companion("check-disk-drive.py").Disk(512, 4 << 20) if mode == "--disk-image" else None

    class DesktopNative(native.runner(images, base, suite, disk=disk)):
        def call(self, *args, new=None, reject=False):
            if args[0] != action:
                return super().call(*args, new=new, reject=reject)
            # The only previous image allowed here is the CLI publication
            # independently checked and pinned by prepare_previous below.
            digest = None
            if resume:
                image = self.images["previous"]
                digest = image.stamp[2].upper()
                proof = ("--history-key", self.history_key) if history else ()
                expected = (action, "--image", str(image.path), "--expected", digest,
                            "--to", str(self.target), *proof, "--drive", new)
            else:
                expected = ("new-drive", "--to", str(self.target), "--size-mib", "4",
                            "--label", self.label, *(disk.options if disk else ()), "--drive", new)
            check(not reject and not self.owned and self.ui is None and args == expected,
                  "unexpected native command")
            self.ui = Probe(probe, self.exe.parent, self.cwd, self.run_id, new, digest, self.history_key, disk)
            self.start = self.ui.mounted()
            row = binding(self.rows(), new, self.start)
            drive = host.Owned(row, self.start["manager"], new, self.seen)
            self.owned[new] = drive
            verify = drive.verify

            def desktop_verify(exe, rows, *, between_hashes=False):
                # Desktop cases always use a small fixture. Keep the full
                # pinned-source digest, including the first probe after launch.
                check(exe == self.exe and between_hashes is False, "unexpected desktop verification mode")
                identity = self.start["id"]
                binding(rows, new, self.start)
                check(drive.device == identity["device"] and drive.image.stamp[2] == identity["hash"].lower(),
                      "desktop source digest or DOS mapping changed")
                return verify(self.exe.with_name("APFSReader.exe"), rows)

            drive.verify = desktop_verify
            drive.verify(self.exe, self.rows())
            self.record("desktop-created", drive)
            self.emit("producer", **self.start)

        def detach(self, drive):
            if drive.work is None or self.ui is None:
                return super().detach(drive)
            # Only the long-lived probe owns writable release and failure
            # cleanup. The parent must witness exit through its own handle.
            self.release(drive)

        def quota(self, drive, ws, pin, live, marker, active):
            return active if resume else super().quota(drive, ws, pin, live, marker, active)

        def current(self, drive):
            if history and self.ui is not None:
                check(self.owned.get(drive.letter) is drive and drive.handle and UUID(drive.session) in self.seen and
                      drive.work == self.work and drive.image is self.images["previous"], "unowned continued drive")
                return drive.verify(self.exe, self.rows())
            return super().current(drive)

        def prepare_previous(self, letter):
            self.target = self.cwd / "first.apfs"
            self.seed = self.cwd / "first.apfs.base.apfs"
            self.work = self.cwd / "first.apfs.apfswork"
            first = self.acquire(letter)
            self.barrier(first)
            last = self.application(first, "write")
            ended = self.detach(first)
            first.source(ended)
            xid = suite.counter(ended, "nativeXid")
            length = suite.counter(ended, "workspaceBytes")
            check(xid >= last["nativeXid"] > 1 and ended["errors"] == 0 and
                  ended["nativeGeneration"] == ended["workspaceGeneration"] == last["workspaceGeneration"] and
                  length == last["workspaceBytes"] <= 64 << 20, "incomplete previous version")
            stamp = self.logs[self.work] = suite.fingerprint(self.work, workspace_bytes=length)
            files = images.receipt(suite.client, self.run_id, False)
            previous = self.images["previous"] = self.image_file(self.target, xid, files)
            check(previous.stamp[2] == ended["nativeSha256"].lower() and stamp[2] == ended["workspaceSha256"].lower() and
                  previous.container == UUID(ended["nativeContainerId"]) and previous.volume == UUID(ended["nativeVolumeId"]),
                  "previous image or workspace receipt mismatch")
            if history:
                self.start_xid = xid
                self.history_key = ended.get("nativeHistoryKey")
                check(xid >= 8 and isinstance(self.history_key, str) and
                      re.fullmatch("[a-zA-Z0-9_-]{208}", self.history_key), "expected rotated predecessor")
            self.images["initial"] = self.images.pop("seed")
            self.unchanged()
            self.free(letter)
            self.emit("previous", session=first.session, xid=xid, sha256=previous.stamp[2], workspace=stamp[2])
            return previous, files

        def exercise(self):
            suite.pin(self.held, probe)
            suite.pin(self.held, self.exe.with_name("APFSReader.exe"))
            suite.pin(self.held, self.exe.parent, True)
            check(self.cwd == probe.parents[4] / "artifacts" / "scratch" / ("fresh-apfs-" + self.run_id.hex),
                  "expected project's private scratch directory")
            rows = self.rows()
            letter = next((x for x in host.LETTERS if all(r["letter"] != x for r in rows)
                           and host.mapping(x) is None), None)
            check(letter, "need a free T-Z letter")
            self.ui = self.history_key = self.start_xid = None
            previous, prior_files = self.prepare_previous(letter) if resume else (None, None)
            self.target = self.cwd / (disk.name if disk else "native.apfs")
            self.seed = self.cwd / (self.target.name + ".base.apfs")
            self.work = self.cwd / (self.target.name + ".apfswork")
            try:
                drive = self.acquire(letter, previous=previous, history=self.start_xid, history_key=self.history_key)
                if history:
                    suite.absent(self.seed)
                else:
                    self.manifest(self.images["seed"], [])
                if resume:
                    self.manifest(self.images["initial"], [])
                    self.manifest(previous, prior_files)
                    first = self.current(drive)
                    check(first["nativeFreeBytes"] == 120 * 4096 and first["nativeXid"] == (self.start_xid or 2) and
                          first["workspaceGeneration"] == int(not history), "wrong starting budget")
                else:
                    flushed = self.barrier(drive)
                    first = self.application(drive, "write")
                    check(flushed["workspaceGeneration"] < first["workspaceGeneration"] and
                          flushed["nativeXid"] < first["nativeXid"] and
                          first["nativeFreeBytes"] < flushed["nativeFreeBytes"], "missing first edit")
                last = self.application(drive, "revise")
                check(first["workspaceGeneration"] < last["workspaceGeneration"] and
                      first["nativeXid"] < last["nativeXid"], "missing durable edit checkpoints")
                idle = self.current(drive)
                check(idle["activeReads"] == idle["openReadHandles"] == idle["errors"] == 0 and
                      all(idle[k] == last[k] for k in ("workspaceGeneration", "workspaceBytes", "nativeXid", "bytesWritten")),
                      "changed or busy drive before UI release")
                stop = f"STOP {drive.session} {idle['workspaceGeneration']} {idle['workspaceBytes']} {idle['nativeXid']}\n"
                self.ui.child.stdin.write(stop.encode("ascii"))
                self.ui.child.stdin.flush()
            finally:
                if self.ui is not None:
                    try:
                        report = self.ui.finish()
                    finally:
                        self.emit("desktop-probe", exit=self.ui.child.poll(),
                                  output=b"".join(self.ui.output)[-8192:].decode("utf-8", "replace"))
            self.release(drive)
            check(report["id"] == self.start["id"] and 0 < report["secondPid"] != idle["hostPid"] and
                  report["xid"] >= idle["nativeXid"] and report["continued"] is history, "wrong UI save receipt")
            saved = self.logs[self.work] = suite.fingerprint(self.work)
            check(saved[1] == idle["workspaceBytes"] and saved[2] == report["log"].lower(),
                  "unexpected final log")
            files = images.receipt(suite.client, self.run_id, True)
            actual = sorted((f["originalPath"], f["size"], f["sha256"].upper()) for f in report["files"])
            check(actual == sorted((f["OriginalPath"], f["Size"], f["SHA256"]) for f in files),
                  "saved catalog differs from client manifest")
            if disk:
                # The manager displays the entire-file digest. The child also
                # reparses the saved file and reports the partition digest.
                check(report["disk"] == idle["nativeDisk"] and
                      report["partitionSha256"] != report["hash"], "wrong saved disk binding")
                suite.pin(self.held, self.target)
                stamp = disk.fingerprint(suite, self.target)
                data = disk.inspect(self.target.read_bytes(), dict(nativeDisk=report["disk"],
                                    nativeDiskSha256=report["hash"], nativeSha256=report["partitionSha256"]))
                ids = native.headers([data], report["xid"], self.label, len(files), report["partitionSha256"].lower())
                output = images.Image(self.target, stamp, self.label, *ids)
                self.emit("desktop-disk", disk=report["disk"], sha256=stamp[2],
                          partition=report["partitionSha256"], xid=report["xid"])
            else:
                check(report.get("disk") is None and report.get("partitionSha256") is None,
                      "unexpected disk output for flat mode")
                output = self.image_file(self.target, report["xid"], files)
            self.images["output"] = output
            check(output.stamp[2] == report["hash"].lower() and output.container == UUID(idle["nativeContainerId"]) and
                  output.volume == UUID(idle["nativeVolumeId"]), "wrong published image")
            self.manifest(output, files)
            backing = previous.path if history else self.seed
            audit = self.call("workspace-check", "--image", str(backing), "--workspace", str(self.work))["result"]
            check(audit["sourceBytes"] == saved[1] and audit["generation"] == idle["workspaceGeneration"] and
                  audit["blocks"] > 0, "offline log audit mismatch")
            self.emit("desktop-saved", session=drive.session, xid=report["xid"], sha256=output.stamp[2],
                      workspaceSha256=saved[2], generation=idle["workspaceGeneration"])
            readonly = self.acquire(letter, readonly=report["xid"])
            self.application(readonly, "readonly-second")
            ended = self.detach(readonly)
            readonly.source(ended)
            check(ended.get("nativeSha256") is None and ended.get("workspaceSha256") is None,
                  "read-only release included a write receipt")
            self.free(letter)
            self.unchanged()
            if resume:
                if history:
                    suite.absent(self.seed)
                    check((output.volume, output.container) == (previous.volume, previous.container) and
                          output.stamp[0] != previous.stamp[0] and report["xid"] > self.start_xid and
                          previous.stamp[2] != output.stamp[2], "lost lineage or modified predecessor")
                    self.emit("continued", sha256=previous.stamp[2], result=output.stamp[2],
                              start=self.start_xid, final=report["xid"])
                else:
                    check(len({uid for item in self.images.values() for uid in (item.volume, item.container)}) == 8 and
                          previous.stamp[2] != output.stamp[2], "output identities reused")
                    self.emit("retained", sha256=previous.stamp[2], result=output.stamp[2])

    return DesktopNative


def main(exe, probe, mode):
    path = Path(__file__).absolute().with_name("check-image-desktop.py")
    check(sys.flags.isolated and sys.flags.dont_write_bytecode and
          runpy.run_path(str(path.with_name("driver-lab.py")))["allowed"](path.parents[1]) and
          exe.drive.upper() == probe.drive.upper() == path.drive.upper(), "expected isolated local project run")
    spec = importlib.util.spec_from_file_location("new_desktop", path)
    desktop = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(desktop)
    original = desktop.runner
    desktop.runner = lambda images, base, suite, test: runner(images, original(images, base, suite, test), suite, test, mode)
    desktop.main(exe, probe)


if __name__ == "__main__":
    check(len(sys.argv) >= 3 and sys.argv[3:] in ([], ["--resume"], ["--continue"], ["--disk-image"]),
          "usage: check-new-desktop.py ABSOLUTE_PACKAGED_APFS_EXE ABSOLUTE_CHECKS_EXE [--resume | --continue | --disk-image]")
    main(Path(sys.argv[1]), Path(sys.argv[2]), sys.argv[3] if len(sys.argv) == 4 else None)
