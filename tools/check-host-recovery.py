"""Offline failure injection for the CLI test manager. No subprocess, volume or device."""
from contextlib import redirect_stdout
from io import BytesIO, StringIO
from pathlib import Path
from types import SimpleNamespace as Bag
import importlib.util
import json
import subprocess
from uuid import uuid4

spec = importlib.util.spec_from_file_location("isolated", Path(__file__).with_name("check-workspace-host.py"))
suite = importlib.util.module_from_spec(spec)
spec.loader.exec_module(suite)
native = suite.companion("check-new-drive.py")
images = suite.companion("check-image-drive.py")
host, client, check = suite.host, suite.client, suite.check
native.SIZE = 512 << 20
Runner = native.runner(images, images.runner(suite), suite)


def refuse(operation, error, text):
    try:
        operation()
    except error as exc:
        check(text in str(exc), repr(exc))
        return
    raise RuntimeError(f"missing refusal: {text}")


def exercise(fault):
    # No test below may start a process, ask Win32 for a volume or even
    # attempt to open the seed. Vary one item of evidence between calls.
    run = Runner(Path("apfs.exe"), Path("mock"), StringIO(), None, uuid4())
    run.target, run.seed, run.work = (run.cwd / part for part in ("output", "base", "log"))
    guid = lambda: str(uuid4())
    row = dict(sessionId=guid(), letter="T", root="T:\\", sourceKind="image", sourceName="base",
               volumeName=run.label, containerId=guid(), volumeId=guid(), volumeSerialNumber=71,
               volumeXid=1, checkpoint=1, partition=1, hostPid=12, capacity=native.SIZE,
               readOnly=False, resourceStreams=False, startedUtc="mock", snapshot=None,
               workspaceName="log", nativeTargetName="output", nativeContainerId=guid(),
               nativeVolumeId=guid(), nativeCapacityBytes=88182784, nativeFreeBytes=88182784,
               needsAttention=False, recoveredTailBytes=0, nativeXid=1, nativeGeneration=0,
               workspaceGeneration=0, openReadHandles=0, activeReads=0)
    state = Bag(live=False, cleanup=False, read=0, events=[], detach=0, late=False, pinned=False)
    mapping = "\\Device\\TestOnly"

    def respond(args):
        cmd = args[1]
        if cmd == "new-drive":
            check(not state.live and not state.pinned, "unexpected acquisition")
            state.live = True
            return 0, dict(type="drive", drive=row)
        if cmd == "detach":
            check(state.pinned and state.cleanup and state.live and
                  args[2:] == ["--drive", "T", "--session", row["sessionId"], "--json", "--quiet"],
                  "cleanup did not use the owned receipt")
            state.live = False
            state.detach += 1
            return 0, dict(type="detached", drive=row)
        check(cmd == "drives", "unexpected command")
        current = dict(row)
        if state.live:
            check(run.owned.get("T") and state.pinned, "rechecked inventory before registration")
        issues = []
        if state.live and fault == "other":
            issues = [dict(letter="V")]
        if state.cleanup:
            if fault in ("target", "duplicate"):
                issues = [dict(letter="T")] if fault == "target" else [dict(letter="U")] * 2
            if fault in ("sessionId", "nativeContainerId", "volumeId"):
                current[fault] = guid()
            if fault in ("hostPid", "volumeSerialNumber", "openReadHandles", "activeReads"):
                current[fault] += 1
            if fault == "unknown":
                current["activeReads"] = False
            if fault == "workspace":
                current["workspaceName"] = "another"
        return 3 if issues else 0, dict(type="drives", drives=[current] if state.live else [], issues=issues)

    class Child:
        def __init__(self, args, **kw):
            self.pid = 11
            self.command = args[1]
            self.code, data = respond(args)
            self.stdout = BytesIO(json.dumps(data).encode() + b"\n")
            self.stderr = BytesIO(b"peer\n" if self.code else b"")

        def wait(self, timeout):
            if fault == "late" and self.command == "new-drive" and not state.late:
                state.late = True
                raise subprocess.TimeoutExpired(self.command, timeout)
            return self.code

    def pin(access, inherit, pid):
        check(pid == 12 and not inherit and not state.pinned, "bad pin")
        state.pinned = True
        return 37

    def verify(handle, exe):
        check(handle == 37 and state.pinned and state.live and exe == run.exe and
              not (state.cleanup and fault == "process"), "lost original host")

    def probe(fn, root, serial, readonly):
        check(state.live and root == "T:\\" and serial == 71 and not readonly and
              not (state.cleanup and fault == "win32"), "volume changed")

    def seed(*args):
        state.read += 1
        check(state.live and state.pinned and run.owned["T"].handle == 37, "late seed check")
        raise RuntimeError("injected content exception")

    host.sp = Bag(Popen=Child, TimeoutExpired=subprocess.TimeoutExpired, DEVNULL=-3, PIPE=-1, CREATE_NO_WINDOW=0)
    host.time = Bag(monotonic=lambda: next(times), sleep=lambda *_: check(False, "unexpected pause"))
    times = iter([0, 30, 60])
    host.open_process, host.verify_host = pin, verify
    host.mapping = lambda letter: mapping if state.live else None
    host.wait = lambda handle, ms: 0 if handle == 37 and not state.live and state.pinned else 258
    host.close = lambda handle: setattr(state, "pinned", False)
    client.mapping = lambda letter: "other" if state.cleanup and fault == "mapping" else mapping
    client.check_volume = probe
    suite.absent = lambda path: check(path in (run.target, run.seed, run.work), "wrong test path")
    run.image_file = seed
    run.delayed = lambda cmd, proc, letter, phase: state.events.append((cmd, proc.pid, letter, phase))
    if fault == "late":
        refuse(lambda: run.acquire("T"), subprocess.TimeoutExpired, "timed out")
        check(state.events == [("new-drive", 11, "T", "deadline exceeded")], "lost slow manager")
    else:
        refuse(lambda: run.acquire("T"), RuntimeError, "drives" if fault == "other" else "injected content")
    check(state.live and state.pinned and state.read == int(fault not in ("late", "other")),
          "unexpected seed access or lost process handle")
    state.cleanup = True
    if fault in ("seed", "other", "late"):
        run.cleanup()
        check(not state.live and state.detach == 1 and not run.owned, "owned cleanup failed")
    else:
        refuse(run.cleanup, RuntimeError, "cleanup not confirmed")
        check(state.live and not state.detach and "cleanup unconfirmed" in run.events.getvalue(),
              "unconfirmed peer detached or not recorded")
    check(not state.pinned and run.cleaning is None and state.read <= 1, "leaked state or repeated failing check")


if __name__ == "__main__":
    cases = ("seed", "other", "late", "mapping", "win32", "process", "target", "duplicate",
             "sessionId", "hostPid", "volumeId", "volumeSerialNumber", "nativeContainerId",
             "workspace", "openReadHandles", "activeReads", "unknown")
    for case in cases:
        with redirect_stdout(StringIO()):
            exercise(case)
    print(f"PASS {len(cases)} offline acquisition and identity-bound release scenarios")
