"""Create a private drive, then continue its last publication on a separate new one."""
import importlib.util
from pathlib import Path
import runpy
import shutil
import sys
from uuid import UUID


def check(ok, message):
    if not ok:
        raise RuntimeError(message)


def scenario(images, base, suite, mib, *, disk=None):
    host, client = suite.host, suite.client

    class Resume(base):
        # Capacity and overflow are tested independently. Here keep the file
        # proving the client's ownership and leave it in the previous image.
        def quota(self, drive, ws, pin, live, marker, active):
            return active

        def destination(self, name):
            self.target = self.cwd / (name + (".img" if disk else ".apfs"))
            self.seed = self.cwd / (self.target.name + ".base.apfs")
            self.work = self.cwd / (self.target.name + ".apfswork")
            for path in (self.target, self.seed, self.work):
                suite.absent(path)

        def finish(self, drive, last, revised):
            ended = self.detach(drive)
            drive.source(ended)
            xid = suite.counter(ended, "nativeXid")
            length = suite.counter(ended, "workspaceBytes")
            check(xid >= last["nativeXid"] > (2 if revised else 1) and ended["errors"] == 0 and
                  ended["nativeGeneration"] == ended["workspaceGeneration"] == last["workspaceGeneration"] and
                  length == last["workspaceBytes"] <= 64 << 20, "not a clean save")
            saved = self.logs[self.work] = suite.fingerprint(self.work, workspace_bytes=length)
            check(saved[2] == ended["workspaceSha256"].lower(), "unexpected journal")
            files = images.receipt(client, self.run_id, revised)
            result = self.saved_file(ended, files)
            check(ended["nativeDiskSha256" if disk else "nativeSha256"].lower() == result.stamp[2] and
                  UUID(ended["nativeContainerId"]) == result.container and
                  UUID(ended["nativeVolumeId"]) == result.volume, "missing publication")
            self.images["output"] = result
            self.manifest(result, files)
            self.unchanged()
            self.emit("published", session=drive.session, nativeXid=xid, nativeSha256=ended["nativeSha256"].lower(),
                      **({"nativeDiskSha256": result.stamp[2]} if disk else {}),
                      previous=drive.previous, workspaceSha256=saved[2], files=files)
            return xid

        def exercise(self):
            check(shutil.disk_usage(self.cwd).free > (4*mib + 768) << 20, "insufficient test space")
            rows = self.rows()
            letter = next((c for c in host.LETTERS if all(row["letter"] != c for row in rows)
                           and host.mapping(c) is None), None)
            check(letter, "need one free letter T-Z")
            self.destination("first")
            first = self.acquire(letter)
            self.manifest(self.images["seed"], [])
            self.barrier(first)
            last = self.application(first, "write")
            xid = self.finish(first, last, False)
            reader = self.acquire(letter, readonly=xid)
            self.application(reader, "readonly-first")
            reader.source(self.detach(reader))
            self.images["initial"] = self.images.pop("seed")
            previous = self.images["previous"] = self.images.pop("output")
            self.destination("next")
            before = {p.name for p in self.cwd.iterdir()}
            self.acquire(letter, previous=previous, reject=True)
            self.unchanged()
            check({p.name for p in self.cwd.iterdir()} == before, "wrong digest created output")
            self.emit("wrong-digest-refused", sha256=previous.stamp[2])
            continued = self.acquire(letter, previous=previous)
            self.manifest(self.images["seed"], [])
            self.emit("imported", previous=continued.previous, session=continued.session)
            current = self.application(continued, "revise")
            new_xid = self.finish(continued, current, True)
            check(self.images["output"].stamp[2] != previous.stamp[2] and
                  len({uid for image in self.images.values() for uid in (image.container, image.volume)}) == 8,
                  "reused identifiers or unchanged digest")
            reader = self.acquire(letter, readonly=new_xid)
            self.application(reader, "readonly-second")
            reader.source(self.detach(reader))
            # Reopen the retained first publication after editing the copy.
            self.images["second"] = self.images.pop("output")
            self.images["output"] = self.images.pop("previous")
            self.target = previous.path
            reader = self.acquire(letter, readonly=xid)
            self.application(reader, "readonly-first")
            reader.source(self.detach(reader))
            self.unchanged()
            self.free(letter)
            self.emit("source-retained", sha256=previous.stamp[2], result=self.images["second"].stamp[2])

    return Resume


def main(exe, mib, *, disk=None):
    here = Path(__file__).absolute()
    check(runpy.run_path(str(here.with_name("driver-lab.py")))["allowed"](here.parents[1]) and
          exe.is_absolute() and exe.drive.upper() == here.drive.upper() and
          ".." not in exe.parts, "expected local isolated run")
    spec = importlib.util.spec_from_file_location("previous_images", here.with_name("check-image-drive.py"))
    images = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(images)
    original = images.runner

    def factory(suite):
        native = suite.companion("check-new-drive.py")
        native.SIZE = mib << 20
        return scenario(images, native.runner(images, original(suite), suite, disk=disk), suite, mib, disk=disk)

    images.runner = factory
    images.main(exe)


if __name__ == "__main__":
    check(sys.flags.isolated and sys.flags.dont_write_bytecode and len(sys.argv) == 3 and
          sys.argv[2] in ("4", "16", "64", "128", "192", "512", "1024"),
          "usage: python -I -B -X utf8 tools/check-resume-drive.py ABSOLUTE_APFS_EXE MIB")
    main(Path(sys.argv[1]), int(sys.argv[2]))
