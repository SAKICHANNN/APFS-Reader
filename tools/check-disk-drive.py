"""Exercise a real Windows letter backed by one new GPT file, never a device."""
from contextlib import ExitStack
from hashlib import sha256
import importlib.util
import json
from pathlib import Path
import runpy
import sys
from uuid import UUID


def check(ok, reason):
    if not ok:
        raise RuntimeError(reason)


PAD = 1 << 20
frame = runpy.run_path(str(Path(__file__).with_name("check-gpt-interop.py")))["frame"]


class Disk:
    def __init__(self, sector, size, resume=False):
        check(sector in (512, 4096) and size in (4 * PAD, 16 * PAD, 192 * PAD), "unsupported test profile")
        self.sector, self.size = sector, size
        self.name = "native.img"
        self.names = {"first.img", "next.img"} if resume else {self.name}
        self.saved = {}
        self.options = ["--disk-image"] + (["--sector-size", str(sector)] if sector != 512 else [])

    def bind(self, row, first):
        plan = row["nativeDisk"]
        check(plan == first["nativeDisk"] and plan["sectorBytes"] == self.sector and
              plan["partitionBytes"] == self.size and plan["partitionStart"] == PAD and
              plan["diskBytes"] == self.size + 2 * PAD and row["nativeTargetName"] in self.names,
              "wrong disk geometry")
        names = ("volumeId", "containerId", "nativeVolumeId", "nativeContainerId")
        ids = {UUID(row[k]) for k in names} | {UUID(plan[k]) for k in ("diskId", "partitionId")}
        check(len(ids) == 6 and all(x.int for x in ids), "disk reused volume or source identity")
        check(row.get("nativeHistoryKey") is None, "unexpected bare-image history")
        if row.get("nativeSha256") is None:
            check(row.get("nativeDiskSha256") is None, "premature disk receipt")
        else:
            keys = ("nativeDiskSha256", "nativeSha256", "workspaceSha256")
            check(len({bytes.fromhex(row[k]) for k in keys}) == 3 and
                  all(len(row[k]) == 64 and row[k] == row[k].upper() for k in keys), "ambiguous receipt")

    def fingerprint(self, suite, path):
        check(path.name in self.names and path.parent.parent == suite.ART / "scratch" and
              path.parent.name.startswith("fresh-apfs-"), "foreign disk file")
        # A GPT fixture is neither a journal nor a flat APFS image. Pin it to
        # this run and accept only the exact independently computed disk size.
        with ExitStack() as local:
            suite.pin(local, path.parent, True)
            suite.pin(local, path)
            st = path.lstat()
            check(st.st_size == self.size + 2 * PAD, "incorrect disk file size")
            digest = sha256()
            with path.open("rb") as stream:
                for block in suite.blocks(stream, st.st_size):
                    digest.update(block)
                check(stream.tell() == st.st_size, "disk length changed")
            return st.st_ino, st.st_size, digest.hexdigest()

    def inspect(self, blob, end):
        # Parse both copies independently. Include MBR and alignment slack;
        # the entire disk outside APFS must match the chosen empty layout.
        plan = end["nativeDisk"]
        sec = self.sector
        check(len(blob) == self.size + 2 * PAD and sha256(blob).hexdigest().upper() == end["nativeDiskSha256"],
              "whole disk mismatch")
        identities = frame(blob[:PAD], blob[-PAD:], sec, self.size)
        check(identities == (UUID(plan["diskId"]), UUID(plan["partitionId"])), "unexpected GPT identities")
        data = blob[PAD:-PAD]
        check(sha256(data).hexdigest().upper() == end["nativeSha256"], "partition digest")
        return data

    def output(self, run, suite, images, parse, end, files):
        suite.pin(run.held, run.target)
        stamp = self.fingerprint(suite, run.target)
        data = self.inspect(run.target.read_bytes(), end)
        ids = parse([data], end["nativeXid"], run.label, len(files), end["nativeSha256"].lower())
        name = run.target.name
        check(name in self.names and name not in self.saved, "missing new disk file")
        record = "disk-receipt.json"
        if len(self.names) == 2:
            record = name + ".receipt.json"
            if name == "next.img":
                prior = self.saved["first.img"]
                check(end["nativePreviousSha256"] == prior["nativeDiskSha256"] and
                      end["nativeSha256"] != prior["nativeSha256"] and
                      len({row["nativeDisk"][key] for row in (prior, end)
                           for key in ("diskId", "partitionId")} |
                          {row[key] for row in (prior, end)
                           for key in ("nativeContainerId", "nativeVolumeId", "containerId", "volumeId")}) == 12,
                      "retained disk, partition, APFS or template identity")
            else:
                check(end.get("nativePreviousSha256") is None and not self.saved, "unexpected predecessor")
        self.saved[name] = end
        with (run.cwd / record).open("x", encoding="utf-8") as f:
            json.dump(end, f, ensure_ascii=False)
        run.emit("disk", sector=self.sector, partition=self.size, files=len(files), disk=stamp[2],
                 apfs=sha256(data).hexdigest(), xid=end["nativeXid"], receipt=sha256((run.cwd / record).read_bytes()).hexdigest())
        return images.Image(run.target, stamp, run.label, *ids)


def main(exe, sector, size, resume=False):
    check(sys.flags.isolated and sys.flags.dont_write_bytecode, "isolated interpreter required")
    path = Path(__file__).absolute().with_name("check-resume-drive.py" if resume else "check-new-drive.py")
    spec = importlib.util.spec_from_file_location("disk_new_drive", path)
    new = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(new)
    disk = Disk(sector, size, resume)
    if resume:
        new.main(exe, size >> 20, disk=disk)
    else:
        new.SIZE = size
        new.main(exe, disk=disk)
    check(set(disk.saved) == disk.names, "missing disk publication")


if __name__ == "__main__":
    check(len(sys.argv) in (4, 5) and sys.argv[4:] in ([], ["--resume"]) and
          sys.argv[2] in ("512", "4096") and sys.argv[3] in ("4", "16", "192"),
          "usage: python -I -B -X utf8 tools/check-disk-drive.py ABSOLUTE_APFS_EXE 512|4096 4|16|192 [--resume]")
    main(Path(sys.argv[1]), int(sys.argv[2]), int(sys.argv[3]) << 20, len(sys.argv) == 5)
