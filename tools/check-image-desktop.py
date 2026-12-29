"""Exercise only this package's new writable fixture and its owned WPF windows.

python -I -B -X utf8 tools/check-image-desktop.py ABSOLUTE_PACKAGED_APFS_EXE ABSOLUTE_CHECKS_EXE
"""
import importlib.util
import json
from pathlib import Path
import subprocess as sp
import sys
from uuid import UUID


def runner(images, base, suite, probe):
    check, host = images.check, suite.host

    class DesktopImages(base):
        def release(self, drive):
            # Only retire an externally detached host after confirmation through
            # the original process handle. Otherwise leave exact-session cleanup
            # to the shared runner, never retry by drive letter.
            check(self.owned.get(drive.letter) is drive and drive.handle and
                  UUID(drive.session) in self.seen, "unverified external release")
            check(host.wait(drive.handle, 5000) == 0 and host.mapping(drive.letter) is None and
                  all(r["sessionId"] != drive.session and r["letter"] != drive.letter for r in self.rows()),
                  "host, letter or session not released")
            self.owned.pop(drive.letter)
            host.close(drive.handle)
            drive.handle = None
            self.record("desktop-released", drive)

        def inspect(self, drive, row):
            seed = self.images["seed"]
            check(self.owned.get(drive.letter) is drive and drive.handle and drive.image is seed and
                  drive.work == self.cwd / "first.apfswork" and UUID(drive.session) in self.seen and
                  row["sessionId"].lower() == drive.session, "not this run's workspace")
            suite.absent(self.cwd / "first.apfs")
            check(self.cwd == probe.parents[4] / "artifacts" / "scratch" / ("fresh-apfs-" + self.run_id.hex),
                  "unexpected scratch location")
            args = [probe, "--center-image", self.exe.parent, self.run_id.hex, drive.letter, drive.session,
                    str(row["hostPid"]), str(row["volumeSerialNumber"]), str(seed.volume), str(seed.container),
                    seed.stamp[2].upper(), str(row["workspaceGeneration"]), str(row["workspaceBytes"])]
            status = drive.verify(self.exe, self.rows())
            check(all(status[k] == row[k] for k in ("workspaceGeneration", "workspaceBytes", "bytesWritten")) and
                  status["workspaceGeneration"] > 0 and status["workspaceBytes"] > 4096 and
                  status["errors"] == status["openReadHandles"] == status["activeReads"] == 0 and
                  "workspaceSha256" not in status, "workspace changed or is busy")
            suite.exclusive(drive.work)
            self.record("desktop-start", drive)
            child = sp.Popen(args, cwd=self.cwd, stdin=sp.DEVNULL, stdout=sp.PIPE, stderr=sp.PIPE,
                             creationflags=sp.CREATE_NO_WINDOW)
            # No process termination on timeout. The C# probe only closes its
            # own UI windows and checks both the host and manager exit codes.
            out, err = child.communicate(timeout=240)
            if child.returncode:
                self.emit("probe-failed", session=drive.session, exit=child.returncode,
                          output=out[-2048:].decode("utf-8", "replace"), error=err[-4096:].decode("utf-8", "replace"))
                if host.wait(drive.handle, 0) == 0:
                    self.release(drive)
                raise RuntimeError(f"desktop check failed: {err[-2048:]!r}")
            self.release(drive)
            lines = [line[6:] for line in out.splitlines() if line.startswith(b"IMAGE ")]
            check(len(lines) == 1, "missing or duplicate desktop receipt")
            report = json.loads(lines[0])
            check(report["session"] == drive.session and report["pid"] == row["hostPid"] and
                  report["serial"] == row["volumeSerialNumber"] and report["hash"].lower() == seed.stamp[2] and
                  report["generation"] == row["workspaceGeneration"] and report["bytes"] == row["workspaceBytes"] and
                  0 < report["manager"] != row["hostPid"], "unverified desktop session")
            self.emit("desktop-result", **report)
            return report

        def exercise(self):
            # Pin the exact test runner and the packaged WPF launcher before
            # acquiring any session. The shared main already pins apfs.exe.
            suite.pin(self.held, probe)
            suite.pin(self.held, self.exe.with_name("APFSReader.exe"))
            suite.pin(self.held, self.exe.parent, True)
            rows = self.rows()
            letter = next((x for x in host.LETTERS if all(r["letter"] != x for r in rows)
                           and host.mapping(x) is None), None)
            check(letter, "need one free test letter in T-Z")
            seed = self.image("seed", ["create-image", "--size-mib", "4", "--label", self.label], 4, [])
            work = self.cwd / "first.apfswork"
            drive = self.mount(letter, seed, work)
            self.bootstrap(drive)
            state = self.application(drive, "write")
            before = {p.name for p in self.cwd.iterdir()}
            report = self.inspect(drive, state)
            check({p.name for p in self.cwd.iterdir()} == before | {"first.apfs"},
                  "unexpected staged output or changed test file set")
            saved = self.logs[work] = suite.fingerprint(work)
            audit = self.call("workspace-check", "--image", str(seed.path), "--workspace", str(work))["result"]
            check(suite.fingerprint(seed.path) == seed.stamp and saved == suite.fingerprint(work) and
                  saved[1] == report["bytes"] == audit["sourceBytes"] and audit["blocks"] > 0 and
                  audit["generation"] == report["generation"] and report["result"]["workspaceSha256"].lower() == saved[2],
                  "source or exclusive workspace audit mismatch")
            files = images.receipt(suite.client, self.run_id, False)
            actual = sorted((f["originalPath"], f["size"], f["sha256"].upper()) for f in report["files"])
            check(actual == sorted((f["OriginalPath"], f["Size"], f["SHA256"]) for f in files),
                  "desktop output differs from the independent client manifest")
            command = ["save-image", "--image", str(seed.path), "--workspace", str(work),
                       "--expected-workspace", saved[2]]
            # A supplied result invokes only the existing-target refusal in the
            # common image checker. Only WPF can have produced first.apfs.
            output = self.image("first", command, 4, files, report["result"])
            native = self.mount(letter, output)
            self.application(native, "readonly-first")
            check("workspaceSha256" not in self.detach(native), "unexpected read-only receipt")
            self.free(letter)

    return DesktopImages


def main(exe, probe):
    root = Path(__file__).absolute().parents[1]
    if (not exe.is_absolute() or exe.parent.parent.parent != root / "artifacts" / "releases" or
            not exe.parent.name.startswith("APFS Reader ") or exe.name.lower() != "apfs.exe" or
            any(s in (".", "..") or s.endswith((" ", ".")) or ":" in s for s in exe.parts[1:]) or
            probe not in {root / "checks" / "bin" / mode / "net10.0-windows" / "Apfs.DesktopTests.exe"
                          for mode in ("Release", "Debug")}):
        raise ValueError("expected the packaged CLI and desktop test runner from this project")
    path = root / "tools" / "check-image-drive.py"
    spec = importlib.util.spec_from_file_location("desktop_image_host", path)
    images = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(images)
    original = images.runner
    images.runner = lambda suite: runner(images, original(suite), suite, probe)
    images.main(exe)


if __name__ == "__main__":
    if len(sys.argv) != 3:
        raise SystemExit("usage: check-image-desktop.py ABSOLUTE_PACKAGED_APFS_EXE ABSOLUTE_CHECKS_EXE")
    main(Path(sys.argv[1]), Path(sys.argv[2]))
