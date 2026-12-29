"""Verify history-preserving saves using only drives owned by this private test."""
from hashlib import sha256
import importlib.util
import json
from pathlib import Path
import runpy
import re
import shutil
import sys
from uuid import UUID


def check(ok, message):
    if not ok:
        raise RuntimeError(message)


def scenario(images, base, suite, mib):
    host, client = suite.host, suite.client

    class Continue(base):
        def image_size(self, image):
            # The recovered files deliberately use a smaller fresh profile.
            if image.path in (self.cwd / "rescued.apfs", self.cwd / "second.apfs"):
                return 4 << 20
            return mib << 20

        def complete(self, drive, last, files, folders, *, start=None, unchanged=False):
            ended = self.detach(drive)
            drive.source(ended)
            xid = suite.counter(ended, "nativeXid")
            length = suite.counter(ended, "workspaceBytes")
            check(xid >= last["nativeXid"] > 1 and ended["errors"] == 0 and
                  ended["nativeGeneration"] == ended["workspaceGeneration"] == last["workspaceGeneration"] and
                  length == last["workspaceBytes"] <= 64 << 20, "unclean release")
            journal = self.logs[self.work] = suite.fingerprint(self.work, workspace_bytes=length)
            check(journal[2] == ended["workspaceSha256"].lower(), "workspace digest mismatch")
            image = self.image_file(self.target, xid, files, directories=folders)
            check(ended["nativeSha256"].lower() == image.stamp[2] and
                  UUID(ended["nativeContainerId"]) == image.container and
                  UUID(ended["nativeVolumeId"]) == image.volume, "wrong output receipt")
            if start is not None:
                old = self.images["previous"]
                check(old is drive.image and old.stamp[0] != image.stamp[0] and
                      (old.container, old.volume) == (image.container, image.volume) and
                      ended["nativePreviousSha256"].lower() == old.stamp[2] and
                      ended["nativeHistoryStartXid"] == start, "identity or history mismatch")
                suite.absent(self.seed)
                if unchanged:
                    check(xid == start and length == 4096 and ended["workspaceGeneration"] == 0 and
                          old.stamp[2] == image.stamp[2] and old.path.read_bytes() == image.path.read_bytes(),
                          "idle save changed the image")
                else:
                    check(xid > start and length > 4096 and ended["workspaceGeneration"] > 0 and
                          old.stamp[2] != image.stamp[2], "edited save did not advance")
            self.images["output"] = image
            self.manifest(image, files)
            audit = self.call("workspace-check", "--image", str(drive.image.path), "--workspace", str(self.work))["result"]
            check(audit["sourceBytes"] == journal[1] and audit["generation"] == ended["nativeGeneration"],
                  "offline journal audit")
            self.unchanged()
            self.emit("published", session=drive.session, nativeXid=xid, nativeSha256=image.stamp[2],
                      previous=drive.previous, workspaceSha256=journal[2], generation=ended["workspaceGeneration"])
            return xid, ended

        def recover(self, letter, source, xid, receipt):
            """Two independent routes from the very same immutable predecessor."""
            files = images.receipt(client, self.run_id, True)
            self.unchanged()

            def output(path, reply, log, generation):
                stamped = self.logs[log]
                check(reply["generation"] == generation and reply["workspaceSha256"].lower() == stamped[2] and
                      reply["sourceSha256"].lower() == source.stamp[2], "unbound save receipt")
                if mib == 4:
                    expected = self.image_file(path, 1, files, directories=2)
                    stamp = expected.stamp
                else:
                    suite.pin(self.held, path)
                    stamp = suite.fingerprint(path, image_bytes=4 << 20)
                    expected = None
                result = images.confirm_image(path.read_bytes(), stamp, path, self.label, reply, 4, files)
                check((expected is None or result == expected) and all(result.container != old.container and result.volume != old.volume
                                                  for old in self.images.values()), "output not independent")
                self.images[path.stem] = result
                self.manifest(result, files)
                self.unchanged()
                reader = self.mount(letter, result)
                self.application(reader, "readonly-second")
                released = self.detach(reader)
                images.check_source(released, result, None)
                self.emit("recovered", name=path.name, base=source.stamp[2], journal=stamped[2],
                          result=result.stamp[2], generation=generation)

            # The actual continuation journal includes source pages and user
            # alterations. Never substitute the just-measured hash for proof.
            log = self.work
            args = ["--image", str(source.path), "--workspace", str(log)]
            measured = self.call("workspace-check", *args, "--workspace-digest")["result"]
            digest = receipt["workspaceSha256"]
            check(measured["workspaceSha256"] == digest and digest.lower() == self.logs[log][2] and
                  measured["generation"] == receipt["workspaceGeneration"], "mismeasured committed journal")
            target = self.cwd / "rescued.apfs"
            suite.absent(target)
            bad = ("A" if digest[0] != "A" else "B") + digest[1:]
            for extra in ([], ["--expected-workspace", bad]):
                self.call("save-image", *args, "--to", str(target), *extra, reject="工作区")
                suite.absent(target)
                self.unchanged()
            answer = self.call("save-image", *args, "--to", str(target), "--expected-workspace", digest,
                               *(["--size-mib", "4"] if mib != 4 else []))
            output(target, answer["result"], log, measured["generation"])

            # Create a new workspace on the published source, edit it with
            # an independent Windows process and release via detach --save-image.
            work, path = self.cwd / "second.apfswork", self.cwd / "second.apfs"
            suite.absent(path)
            drive = self.mount(letter, source, work, published=xid)
            state = self.application(drive, "revise")
            replies = []
            self.saving = drive, path, replies
            try:
                ended = self.detach(drive)
            finally:
                self.saving = None
            images.check_source(ended, source, work, xid)
            self.logs[work] = suite.fingerprint(work, workspace_bytes=ended["workspaceBytes"])
            check(ended["workspaceSha256"].lower() == self.logs[work][2] and
                  ended["workspaceGeneration"] == state["workspaceGeneration"] > 0,
                  "lost last commit during detach")
            reply, = replies
            output(path, reply["result"], work, ended["workspaceGeneration"])
            self.free(letter)
            self.unchanged()

        def exercise(self):
            check(shutil.disk_usage(self.cwd).free > (6*mib + 776) << 20, "insufficient test space")
            rows = self.rows()
            letter = next((c for c in host.LETTERS if all(row["letter"] != c for row in rows)
                           and host.mapping(c) is None), None)
            check(letter, "need a free private letter T-Z")
            self.destination("original")
            drive = self.acquire(letter)
            self.manifest(self.images["seed"], [])
            files = images.receipt(client, self.run_id, False)
            check(len(files) == 4 and files[0]["OriginalPath"] == "/" + client.PIN, "missing ownership marker")
            self.barrier(drive)
            xid, _ = self.complete(drive, self.current(drive), files[:1], 0)
            check(2 <= xid <= 7, "test origin not replayable")
            self.images["original-seed"] = self.images.pop("seed")
            prior = self.images["previous"] = self.images.pop("output")
            self.destination("idle")
            before = set(self.cwd.iterdir())
            self.acquire(letter, previous=prior, history=xid, reject=True)
            self.unchanged()
            check(set(self.cwd.iterdir()) == before, "wrong digest created a file")
            self.emit("wrong-digest-refused", xid=xid, sha256=prior.stamp[2])
            drive = self.acquire(letter, previous=prior, history=xid)
            self.complete(drive, drive.verify(self.exe, self.rows()), files[:1], 0, start=xid, unchanged=True)
            self.emit("idle-identical", xid=xid, sha256=prior.stamp[2])
            self.images["original"] = self.images.pop("previous")
            previous = self.images["previous"] = self.images.pop("output")
            self.destination("edited")
            drive = self.acquire(letter, previous=previous, history=xid)
            last = self.application(drive, "write")
            saved_xid, receipt = self.complete(drive, last, files, 2, start=xid)
            reader = self.acquire(letter, readonly=saved_xid)
            self.application(reader, "readonly-first")
            reader.source(self.detach(reader))
            # The client deliberately crossed the first six-slot rotation.
            # Prove that a genuine detach can authenticate another real session.
            key = receipt.get("nativeHistoryKey")
            check(saved_xid >= 8 and isinstance(key, str) and re.fullmatch("[A-Za-z0-9_-]{208}", key),
                  "missing history receipt after rotation")
            # Keep the trusted release reply, distinct from the image. The
            # offscreen dialog check verifies this digest before reading it.
            reply = json.dumps(receipt, sort_keys=True, ensure_ascii=True).encode("ascii")
            with (self.cwd / "published.json").open("xb") as stream:
                stream.write(reply)
            self.emit("saved-proof", digest=sha256(reply).hexdigest(), xid=saved_xid)
            self.images["idle"] = self.images.pop("previous")
            high = self.images["previous"] = self.images.pop("output")
            self.destination("retained")
            bad = key[:80] + ("B" if key[80] != "B" else "C") + key[81:]
            for why, supplied in (("missing", None), ("changed", bad)):
                before = set(self.cwd.iterdir())
                self.acquire(letter, previous=high, history=saved_xid, history_key=supplied, reject="接续凭据")
                check(set(self.cwd.iterdir()) == before, "unverified high generation created output")
                self.unchanged()
                self.emit("history-refused", reason=why, xid=saved_xid)
            idle = self.acquire(letter, previous=high, history=saved_xid, history_key=key)
            _, proof = self.complete(idle, idle.verify(self.exe, self.rows()), files, 2,
                                     start=saved_xid, unchanged=True)
            check(proof.get("nativeHistoryKey") == key, "idle high generation lost or changed proof")
            self.images["edited"] = self.images.pop("previous")
            retained = self.images["previous"] = self.images.pop("output")
            self.destination("later")
            continued = self.acquire(letter, previous=retained, history=saved_xid, history_key=key)
            changed = self.application(continued, "revise")
            final, proof = self.complete(continued, changed, images.receipt(client, self.run_id, True),
                                         2, start=saved_xid)
            check(final > saved_xid and proof.get("nativeHistoryKey") != key and
                  re.fullmatch("[A-Za-z0-9_-]{208}", proof["nativeHistoryKey"]), "missing successor proof")
            reader = self.acquire(letter, readonly=final)
            self.application(reader, "readonly-second")
            reader.source(self.detach(reader))
            self.unchanged()
            self.free(letter)
            self.recover(letter, retained, saved_xid, proof)
            self.emit("source-retained", sha256=prior.stamp[2], result=self.images["output"].stamp[2],
                      start=xid, resumed=saved_xid, final=final)

    return Continue


def main(exe, mib):
    here = Path(__file__).absolute()
    check(runpy.run_path(str(here.with_name("driver-lab.py")))["allowed"](here.parents[1]) and
          exe.is_absolute() and exe.drive.upper() == here.drive.upper() and
          ".." not in exe.parts, "expected local isolated run")
    spec = importlib.util.spec_from_file_location("history_images", here.with_name("check-image-drive.py"))
    images = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(images)
    original = images.runner

    def factory(suite):
        native = suite.companion("check-new-drive.py")
        resume = suite.companion("check-resume-drive.py")
        check(native.SIZE == 4 << 20, "bounded history fixture")
        native.SIZE = mib << 20
        base = resume.scenario(images, native.runner(images, original(suite), suite), suite, mib)
        return scenario(images, base, suite, mib)

    images.runner = factory
    images.main(exe)


if __name__ == "__main__":
    check(sys.flags.isolated and sys.flags.dont_write_bytecode and
          (len(sys.argv) == 2 or len(sys.argv) == 3 and sys.argv[2] in ("4", "192")),
          "usage: python -I -B -X utf8 tools/check-continued-drive.py ABSOLUTE_APFS_EXE [4|192]")
    main(Path(sys.argv[1]), int(sys.argv[2]) if len(sys.argv) == 3 else 4)
