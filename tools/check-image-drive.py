"""Two generations of synthetic APFS images through the Windows CLI and application client.

python -I -B -X utf8 tools/check-image-drive.py ABSOLUTE_APFS_EXE
Every image, workspace and receipt belongs to one new artifacts/scratch/fresh-apfs-* directory.
"""
from contextlib import ExitStack
from hashlib import sha256
import importlib.util
from io import BytesIO
import json
import os
from pathlib import Path
from struct import unpack_from
import subprocess as sp
import sys
import time
from typing import NamedTuple
from uuid import UUID, uuid4


def check(ok, why):
    if not ok:
        raise RuntimeError(why)


class Image(NamedTuple):
    path: Path
    stamp: tuple
    label: str
    container: UUID
    volume: UUID


def confirm_image(raw, stamp, path, label, result, mib, files):
    # This is the fixed flat, single-volume test format. Do not use it to
    # discover partitions or to examine arbitrary images supplied to the CLI.
    check(type(result["bytes"]) is int and result["bytes"] == stamp[1] == len(raw) == mib << 20 and
          type(result["files"]) is int and result["files"] == len(files) and result["label"] == label and
          result["sha256"].lower() == stamp[2] == sha256(raw).hexdigest(), "incorrect image receipt")
    check(raw[32:36] == b"NXSB" and unpack_from("<IQ", raw, 36) == (4096, len(raw) // 4096) and
          unpack_from("<Q", raw, 16)[0] == 1, "unexpected container geometry or checkpoint")
    container = UUID(bytes=raw[72:88])
    oid, = unpack_from("<Q", raw, 184)
    heads = [i for i in range(0, len(raw), 4096) if raw[i+32:i+36] == b"APSB"
             and unpack_from("<QQI", raw, i+8) == (oid, 1, 13)]
    check(len(heads) == 1 and oid, "ambiguous fresh volume header")
    at = heads[0]
    volume = UUID(bytes=raw[at+240:at+256])
    check(container.int and volume.int and volume != container and
          UUID(result["containerId"]) == container and UUID(result["volumeId"]) == volume and
          Path(result["path"]) == path and result["folders"] == (2 if files else 0) and
          result["dataBytes"] == sum(f["Size"] for f in files) and
          raw[at+704:at+960].split(b"\0", 1)[0] == label.encode() and
          unpack_from("<QQ", raw, at+184) == (len(files), 2 if files else 0), "unexpected native volume")
    return Image(path, stamp, label, container, volume)


def expected(client, run_id, revised):
    z = BytesIO()
    client.make_zip(z)
    home = "DriveTest-" + str(run_id)
    content = {client.DOC: client.REVISED if revised else client.TEXT,
               client.DATA: client.data_bytes(), client.ARCHIVE: z.getvalue()}
    marker = ("APFSReader fresh workspace\n" + home + "\n").encode("ascii")
    return home, marker, content


def receipt(client, run_id, revised):
    home, marker, content = expected(client, run_id, revised)
    prefix = "/" + home + "/" + client.FOLDER + "/"
    files = {"/" + client.PIN: marker, **{prefix + k: v for k, v in content.items()}}
    return [dict(OriginalPath=k, Size=len(v), SHA256=sha256(v).hexdigest().upper()) for k, v in files.items()]


def check_source(row, image, work, published=None):
    check(row["sourceKind"] == "image" and row["sourceName"] == image.path.name and
          row["volumeName"] == image.label and UUID(row["volumeId"]) == image.volume and
          UUID(row["containerId"]) == image.container and row["capacity"] == image.stamp[1] and
          row["partition"] == 1 and row["snapshot"] is None and
          row["volumeXid"] == row["checkpoint"] == (published or 1) and
          row.get("publishedWorkspace", False) is (published is not None) and
          row.get("nativeTargetName") is None and row.get("deviceWorkspace") is None and
          row["resourceStreams"] is False and row["needsAttention"] is False and
          row["readOnly"] is (work is None) and row["workspaceName"] == (work.name if work else None) and
          row["recoveredTailBytes"] == 0, "not the owned fresh image and workspace")


def runner(suite):
    host, client = suite.host, suite.client

    class Owned:
        def __init__(self, row, manager, letter, seen, image, work, published=None):
            self.published = published
            check_source(row, image, work, published)
            sid = UUID(row["sessionId"])
            check(len(letter) == 1 and letter in host.LETTERS and row["letter"] == letter and
                  row["root"] == letter + ":\\" and sid.int and sid not in seen and
                  0 < suite.counter(row, "volumeSerialNumber") <= 0xffffffff and
                  0 < suite.counter(row, "hostPid") <= 0xffffffff and row["hostPid"] != manager,
                  "unverified owner")
            self.image, self.work = image, work
            self.row, self.letter, self.session = row, letter, str(sid)
            self.device = client.mapping(letter)
            self.handle = host.open_process(0x101000, False, row["hostPid"])
            check(self.handle, "cannot pin host process")
            seen.add(sid)

        def verify(self, exe, rows):
            matches = [row for row in rows if row["letter"] == self.letter]
            check(len(matches) == 1 and host.same(matches[0], self.row), "session changed")
            check_source(matches[0], self.image, self.work, self.published)
            host.verify_host(self.handle, exe)
            check(suite.fingerprint(self.image.path, image_bytes=self.image.stamp[1]) == self.image.stamp and
                  client.mapping(self.letter) == self.device, "pinned source or DOS mapping changed")
            client.check_volume(client.volume, self.row["root"], self.row["volumeSerialNumber"], self.work is None)
            return matches[0]

        # The native test harness reuses this authority for cleanup, with
        # the same process, mount, input hash and volume identity checks.
        identity = verify

    class Run(suite.Run):
        def __init__(self, exe, cwd, events, held, run_id):
            super().__init__(exe, cwd, events)
            self.held, self.run_id = held, run_id
            self.label = "Fresh-" + run_id.hex[:20]
            self.images, self.logs = {}, {}
            self.serials = set()
            self.saving = None

        def image(self, name, command, mib, files, result=None):
            path = self.cwd / (name + ".apfs")
            args = [*command, "--to", str(path)]
            if result is None:
                suite.absent(path)
                result = self.call(*args)["result"]
            before = suite.fingerprint(path)
            if "--expected-workspace" in command:
                check(result["workspaceSha256"].lower() == command[command.index("--expected-workspace") + 1].lower(),
                      "save did not bind the expected workspace")
            # Keep the standalone no-overwrite test even for the combined
            # command. Pin the output only afterwards to avoid a sharing error.
            self.call(*args, reject=True)
            suite.pin(self.held, path)
            check(suite.fingerprint(path) == before, "overwrite attempt changed target")
            image = confirm_image(path.read_bytes(), before, path, self.label, result, mib, files)
            check(all(image.container != old.container and image.volume != old.volume
                      for old in self.images.values()), "reused image UUID")
            self.images[name] = image
            digest = before[2].upper()
            with (self.cwd / (path.name + ".json")).open("x", encoding="utf-8") as out:
                json.dump(dict(Image=path.name, SHA256=digest, Files=files), out)
            print(path.name + "  " + digest, flush=True)
            self.emit("image", name=path.name, sha256=digest, label=self.label,
                      volume=str(image.volume), container=str(image.container), files=len(files), bytes=before[1])
            return image

        def mount(self, letter, image, work=None, *, published=None):
            self.free(letter)
            if published is not None:
                check(type(published) is int and 8 <= published < 0x7fffffff and
                      work == self.cwd / "second.apfswork" and image is self.images["previous"] and
                      image.path == self.cwd / "retained.apfs" and image.stamp[1] in (4 << 20, 192 << 20),
                      "not the pinned published source")
            check(image in self.images.values() and suite.fingerprint(image.path, image_bytes=image.stamp[1]) == image.stamp,
                  "unrecognized input")
            args = ["attach", "--image", str(image.path), "--drive", letter, "--volume", str(image.volume),
                    "--check-space"]
            if work is not None:
                check(work.parent == self.cwd and work.name in ("first.apfswork", "second.apfswork"), "foreign log")
                suite.absent(work)
                args.extend(["--create-workspace", str(work)])
            # host is this runner's private module. Keep the common stdout,
            # PID, exact-session detach, exit, and failure cleanup protocol.
            original = host.Owned
            try:
                host.Owned = lambda *fields: Owned(*fields, image, work, published)
                self.call(*args, new=letter)
            finally:
                host.Owned = original
            drive = self.owned[letter]
            row = drive.verify(self.exe, self.rows())
            check(row["volumeSerialNumber"] not in self.serials and row["workspaceGeneration"] == 0 and
                  row["bytesWritten"] == 0, "unexpected initial state")
            self.serials.add(row["volumeSerialNumber"])
            if work is not None:
                suite.exclusive(work)
            return drive

        def bootstrap(self, drive):
            # A freshly formatted image has no marker. Only after proving the
            # producer, two native UUIDs, the exact session, empty pinned root,
            # and untouched exclusive workspace, CREATE a marker for the client.
            check(drive.image is self.images["seed"] and self.owned.get(drive.letter) is drive and
                  drive.work == self.cwd / "first.apfswork", "not the new blank workspace")
            _, token, _ = expected(client, self.run_id, False)

            class Blank(client.Workspace):
                initialized = False

                def source(ws):
                    row = drive.verify(self.exe, self.rows())
                    suite.exclusive(drive.work)
                    check(ws.root_id == 1 and ws.device == drive.device, "wrong root")
                    if not ws.initialized:
                        check(row["workspaceGeneration"] == row["bytesWritten"] == 0 and
                              not client.names(ws.root, empty_root=True), "seed was not empty")
                    else:
                        check(client.names(ws.root) == [client.PIN], "unexpected initial files")
                        with ws.child(ws.root, client.PIN) as marker:
                            check(ws.read(marker, len(token)) == token, "wrong marker")

            drive.verify(self.exe, self.rows())
            ws = Blank(drive.letter, drive.row["volumeSerialNumber"])
            check(ws.device == drive.device, "remapped before bootstrap")
            with ws.pin():
                with ws.child(ws.root, client.PIN, create=True, mutable=True) as marker:
                    with client.stream(marker, "r+b") as output:
                        check(output.write(token) == len(token), "short marker write")
                ws.initialized = True

        def application(self, drive, phase):
            check(self.owned.get(drive.letter) is drive and
                  (drive.work is None) == phase.startswith("readonly-"), "wrong application mode")
            row = drive.verify(self.exe, self.rows())
            if drive.work:
                suite.exclusive(drive.work)
            args = [sys.executable, "-I", "-B", "-X", "utf8", str(suite.CLIENT), phase, drive.letter,
                    str(row["volumeSerialNumber"]), str(self.run_id), "--fresh-volume"]
            with sp.Popen(args, cwd=self.cwd, stdin=sp.DEVNULL, stdout=sp.PIPE, stderr=sp.PIPE,
                          creationflags=sp.CREATE_NO_WINDOW) as child:
                out, err = child.communicate(timeout=120)
            check(child.returncode == 0, f"{phase} failed: {err[-2048:]!r}")
            home, _, content = expected(client, self.run_id, phase in ("revise", "readonly-second"))
            files = {k: dict(length=len(v), sha256=sha256(v).hexdigest()) for k, v in content.items()}
            check(json.loads(out) == dict(phase=phase, directory=home, folder=client.FOLDER, files=files),
                  "unexpected application result")
            # Windows may issue delayed cleanup after the client exits. Sample
            # a settled generation before testing the active-log refusal.
            until = time.monotonic() + 10
            while True:
                status = drive.verify(self.exe, self.rows())
                if status["activeReads"] == status["openReadHandles"] == 0:
                    break
                check(time.monotonic() < until, "application handles still active")
                time.sleep(0.15)
            check(status["bytesRead"] > 0 and status["errors"] == 0 and
                  (status["bytesWritten"] > 0 if drive.work else status["bytesWritten"] == 0),
                  "wrong application accounting")
            self.emit(phase, files=files, session=drive.session, generation=status["workspaceGeneration"])
            return status

        def refuse_save(self, drive, reason, *, stale=None, existing=None):
            check(self.owned.get(drive.letter) is drive and drive.handle and UUID(drive.session) in self.seen,
                  "unowned preflight")
            if stale:
                check(not stale.handle and stale.letter == drive.letter and stale.session != drive.session and
                      UUID(stale.session) in self.seen, "not an owned retired session")
            if existing:
                # A separate pinned output from this run. Require the exact
                # preflight error, not a later sharing or publication failure.
                check(existing is self.images["seed"] and existing is not drive.image and
                      suite.fingerprint(existing.path) == existing.stamp, "unsafe existing target")
                target = existing.path
            else:
                target = self.cwd / ("stale.apfs" if stale else "readonly.apfs")
                suite.absent(target)
            before = drive.verify(self.exe, self.rows())
            self.call("detach", "--drive", drive.letter, "--session", (stale or drive).session,
                      "--save-image", str(target), reject=reason)
            after = drive.verify(self.exe, self.rows())
            check(before["workspaceGeneration"] == after["workspaceGeneration"] and
                  before["workspaceBytes"] == after["workspaceBytes"] and
                  "workspaceSha256" not in after, "preflight changed workspace")
            if drive.work:
                suite.exclusive(drive.work)
            if existing:
                check(suite.fingerprint(target) == existing.stamp, "existing target changed")
            else:
                suite.absent(target)
            self.emit("preflight-refused", session=drive.session, reason=reason, target=target.name)

        def call(self, *args, new=None, reject=False):
            # Scope the extra arguments to a single verified detach. The common
            # host runner still waits for idle, verifies the exact session and
            # retains its process handle until exit and drive removal.
            if self.saving is None or args[0] != "detach":
                return super().call(*args, new=new, reject=reject)
            drive, target, replies = self.saving
            check(new is None and not reject and not replies and self.owned.get(drive.letter) is drive and
                  args == ("detach", "--drive", drive.letter, "--session", drive.session) and
                  drive.work == self.cwd / "second.apfswork" and target == self.cwd / "second.apfs",
                  "unexpected combined detach")
            suite.absent(target)
            suite.exclusive(drive.work)
            size = "4" if getattr(drive, "published", None) is not None else "16"
            reply = super().call(*args, "--save-image", str(target), "--size-mib", size)
            replies.append(reply)
            return reply

        def edit(self, letter, source, name, stale=None):
            first = name == "first"
            work = self.cwd / (name + ".apfswork")
            command = ["save-image", "--image", str(source.path), "--workspace", str(work)]
            if not first:
                command.extend(["--size-mib", "16"])
            drive = self.mount(letter, source, work)
            if first:
                self.bootstrap(drive)
            state = self.application(drive, "write" if first else "revise")
            target = self.cwd / (name + ".apfs")
            suite.absent(target)
            self.call(*command, "--to", str(target), reject=True)
            suite.absent(target)
            suite.exclusive(work)
            row = drive.verify(self.exe, self.rows())
            check(row["workspaceGeneration"] == state["workspaceGeneration"] > 0, "active save changed workspace")
            check("workspaceSha256" not in row, "active query reported a final digest")
            combined = None
            if first:
                ended = self.detach(drive)
            else:
                check(stale is not None, "missing prior session")
                self.refuse_save(drive, "盘符与挂载会话不匹配", stale=stale)
                self.refuse_save(drive, "目标镜像已经存在", existing=self.images["seed"])
                replies = []
                self.saving = drive, target, replies
                try:
                    ended = self.detach(drive)
                finally:
                    # Failure cleanup must never attempt to save or retry a save.
                    self.saving = None
                reply, = replies
                combined = reply["result"]
                check(isinstance(combined, dict) and combined["generation"] == ended["workspaceGeneration"] and
                      combined["workspaceSha256"].lower() == ended["workspaceSha256"].lower() and
                      combined["sourceSha256"].lower() == source.stamp[2], "wrong combined save receipt")
            check_source(ended, source, work)
            saved = suite.fingerprint(work)
            check(ended["workspaceGeneration"] == row["workspaceGeneration"] and
                  ended["workspaceBytes"] == saved[1] and ended["workspaceSha256"].lower() == saved[2].lower(),
                  "final detached workspace fingerprint differs from the independently reopened file")
            self.emit("bound", sha256=ended["workspaceSha256"], generation=ended["workspaceGeneration"])
            bad = ("0" if saved[2][0] != "0" else "1") + saved[2][1:]
            unused = self.cwd / ("wrong-hash-" + name + ".apfs")
            suite.absent(unused)
            self.call(*command, "--expected-workspace", bad, "--to", str(unused), reject=True)
            suite.absent(unused)
            command.extend(["--expected-workspace", ended["workspaceSha256"]])
            self.logs[work] = saved
            audit = self.call("workspace-check", "--image", str(source.path), "--workspace", str(work))["result"]
            check(saved[1] == row["workspaceBytes"] == audit["sourceBytes"] and
                  audit["generation"] == row["workspaceGeneration"] and audit["blocks"] > 0,
                  "unexpected offline log generation or size")
            output = self.image(name, command, 4 if first else 16, receipt(client, self.run_id, not first), combined)
            if combined:
                self.emit("detach-save", session=drive.session, generation=combined["generation"],
                          workspaceBytes=saved[1], workspaceSha256=saved[2], sourceSha256=source.stamp[2],
                          bytes=output.stamp[1], sha256=output.stamp[2])
            wrong = self.cwd / ("mismatch-" + name + ".apfs")
            suite.absent(wrong)
            self.call("save-image", "--image", str(output.path), "--workspace", str(work),
                      "--to", str(wrong), reject=True)
            suite.absent(wrong)
            check(suite.fingerprint(work) == saved, "save or mismatch modified the log")
            self.emit("refused", name=name, tests=["active-log", "existing-target", "different-source", "wrong-workspace-hash"])
            native = self.mount(letter, output)
            if first:
                self.refuse_save(native, "只读盘符没有可另存的工作区")
            self.application(native, "readonly-" + name)
            check("workspaceSha256" not in self.detach(native), "read-only mount emitted a workspace digest")
            return output, native

        def exercise(self):
            rows = self.rows()
            free = [x for x in host.LETTERS if all(r["letter"] != x for r in rows) and host.mapping(x) is None]
            check(free, "need one free T-Z letter")
            letter = free[0]
            seed = self.image("seed", ["create-image", "--size-mib", "4", "--label", self.label], 4, [])
            first, retired = self.edit(letter, seed, "first")
            self.edit(letter, first, "second", retired)
            self.free(letter)

        def unchanged(self):
            for image in self.images.values():
                check(suite.fingerprint(image.path) == image.stamp, "source image changed")
            for path, stamp in self.logs.items():
                check(suite.fingerprint(path) == stamp, "workspace file changed")

    return Run


def main(exe):
    root = Path(__file__).absolute().parents[1]
    art = root / "artifacts"
    scratch = art / "scratch"
    check(os.name == "nt" and len(root.drive) == 2 and root.drive.upper() != "F:" and
          exe.is_absolute() and exe.name.lower() == "apfs.exe" and
          any(exe.is_relative_to(base) for base in (root / "src" / "Cli" / "bin", scratch, art / "releases")) and
          not any(":" in s or s.endswith((".", " ")) for s in exe.parts[1:]), "expected project CLI")
    spec = importlib.util.spec_from_file_location("image_drive_host", root / "tools" / "check-workspace-host.py")
    suite = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(suite)
    suite.directory_volume()
    with ExitStack() as held:
        for parent in (root, art):
            suite.pin(held, parent, True)
        try:
            scratch.mkdir()
        except FileExistsError:
            pass
        suite.pin(held, scratch, True)
        suite.pin(held, exe)
        suite.pin(held, suite.CLIENT)
        run_id = uuid4()
        cwd = scratch / ("fresh-apfs-" + run_id.hex)
        cwd.mkdir()
        suite.pin(held, cwd, True)
        events = held.enter_context((cwd / "events.jsonl").open("x", encoding="utf-8"))
        print("FRESH  " + cwd.name, flush=True)
        run = runner(suite)(exe, cwd, events, held, run_id)
        try:
            try:
                run.exercise()
            finally:
                run.cleanup()
        finally:
            run.unchanged()
        run.emit("passed", images=len(run.images), workspaces=len(run.logs))


if __name__ == "__main__":
    check(len(sys.argv) == 2, "usage: python -I -B -X utf8 tools/check-image-drive.py ABSOLUTE_APFS_EXE")
    main(Path(sys.argv[1]))
