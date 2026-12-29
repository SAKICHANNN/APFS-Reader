"""Use the ordinary drive command on two roots of a fixed synthetic image."""
from contextlib import ExitStack
from hashlib import sha256
from pathlib import Path
from uuid import UUID, uuid4
import importlib.util
import msvcrt
import runpy
import sys


def main(exe):
    here = Path(__file__).absolute()
    project = here.parents[1]
    if sys.flags.optimize or not runpy.run_path(str(here.with_name("driver-lab.py")))["allowed"](project, dedicated=True):
        raise RuntimeError("expected offline local driver laboratory")
    spec = importlib.util.spec_from_file_location("drive_suite", here.with_name("check-workspace-host.py"))
    suite = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(suite)
    host, check = suite.host, suite.check
    suite.directory_volume()
    executable = suite.local(Path(exe))
    check(executable == project/"src/Cli/bin/Release/net10.0-windows/apfs.exe", "expected local CLI")
    sample = suite.local(project/"artifacts/sample/MultipleVolumes.apfs")
    one = suite.local(project/"artifacts/sample/DemoTimeline.apfs")
    digest = "5610e479b71948444bdf2f7264a574b18952dae73375df358b021d0fa03bf2c9"
    container = UUID("10dc214c-f376-4e71-b82f-0560800a2664")
    second = UUID("f99c84ca-8c53-40ff-b0ec-f6f820f10812")
    views = {
        host.VOLUME: ("拾光档案", "欢迎使用.txt", 40, "8b97abf8d9ecf229907c66e083eb6c596a9a3850d51c62ac2b5e30f8c8ebf042"),
        second: ("海边相册", "海边.txt", 88, sha256("这份文件只在第二个卷中。\r\n".encode("utf-8-sig")).hexdigest()),
    }

    class Chosen(suite.ReadOnly):
        def __init__(self, row, manager, letter, seen):
            volume, session = UUID(row["volumeId"]), UUID(row["sessionId"])
            check(volume in views and session.int and session not in seen and row["sourceKind"] == "image" and
                  row["sourceName"] in (sample.name, one.name) and row["volumeName"] == views[volume][0] and
                  row["letter"] == letter and row["root"] == letter + ":\\" and row["partition"] == 1 and
                  row["readOnly"] is True and row["resourceStreams"] is False and row["needsAttention"] is False and
                  row["volumeXid"] == row["checkpoint"] == 20 and UUID(row["containerId"]) == container and
                  row["capacity"] == 4194304 and 0 < row["volumeSerialNumber"] <= 0xffffffff and
                  row["hostPid"] > 0 and row["hostPid"] != manager, "unexpected synthetic host")
            self.row, self.letter, self.session = row, letter, str(session)
            self.device = host.mapping(letter)
            self.handle = host.open_process(0x101000, False, row["hostPid"])
            check(self.handle and self.device, "unconfirmed host or mapping")
            seen.add(session)

    class Run(host.Run):
        def new_owner(self, row, manager, letter):
            return Chosen(row, manager, letter, self.seen)

        def exercise(self):
            check(not self.rows() and all(not host.mapping(c) for c in host.LETTERS), "lab is busy")
            letter = host.LETTERS[0]
            for disk, args in ((sample, []), (sample, ["--volume-name", "无此相册"]),
                               (one, ["--volume-name", "海边相册"]),
                               (sample, ["--volume-name", "海边相册", "--allow-partial"]),
                               (sample, ["--volume-name", "海边相册", "--volume", str(host.VOLUME)])):
                check(not host.mapping(letter), "occupied letter")
                self.call("attach", "--image", str(disk), "--drive", letter, *args, new=letter, reject=True)
                check(not host.mapping(letter) and not self.rows(), "rejection left a published host")
            print("PASS  five refusals before mount", flush=True)
            for image, volume in ((sample, second), (sample, host.VOLUME), (one, host.VOLUME)):
                name, file, ino, expected = views[volume]
                check(not host.mapping(letter), "occupied letter")
                self.call("attach", "--image", str(image), "--drive", letter, "--volume-name", name, new=letter)
                owned = self.owned[letter]
                current = owned.verify(executable, self.rows())
                check(UUID(current["volumeId"]) == volume and current["sourceName"] == image.name,
                      "wrong source or selected volume")
                root = Path(current["root"])
                with (root/file).open("rb", buffering=0) as reader:
                    info = (host.w.DWORD * 13)()
                    check(host.file_info(msvcrt.get_osfhandle(reader.fileno()), info) and
                          info[7] == current["volumeSerialNumber"] and info[0] & 0x1451 == 1 and
                          info[11] == 0 and info[12] == ino, "unexpected Windows file identity")
                    data = reader.read(1024)
                    check(sha256(data).hexdigest() == expected, "unexpected Windows payload")
                other = views[host.VOLUME if volume == second else second][1]
                owned.verify(executable, self.rows())
                try:
                    (root/other).stat()
                except FileNotFoundError:
                    pass
                else:
                    raise AssertionError("other volume leaked into this drive")
                print("NAMED", image.name, name, file, len(data), expected, flush=True)
                self.detach(owned)

    with ExitStack() as held:
        for p in (project, project/"artifacts", sample.parent, executable.parent):
            suite.pin(held, p, folder=True)
        for p in (sample, one, executable):
            suite.pin(held, p)
        def verify():
            check(sha256(sample.read_bytes()).hexdigest() == digest and
                  sha256(one.read_bytes()).hexdigest() == host.DEMO, "changed source")
        verify()
        folder = project/"artifacts"/("volume-choice-" + uuid4().hex)
        folder.mkdir()
        job = Run(executable, suite.local(folder, True))
        print("VOLUME CHOICE", folder.name, flush=True)
        try:
            job.exercise()
        finally:
            job.cleanup()
            verify()
        print("PASS  separate read-only roots, single volume, original inputs and release")


if __name__ == "__main__":
    main(sys.argv[1])
