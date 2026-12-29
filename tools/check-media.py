"""Optional Windows thumbnail/property test for the pinned media-sample.py set.

Default or --local-only runs the four reference probes. Only --mount starts
the CLI, on one free letter for Blue, Orange, Blue. JSON lines on stdout.
An observed thumbnail may come from a cache. The default does not refresh it.
With --fresh, and only for the four identified synthetic files on a confirmed
test drive, observe cache-only, "do not add", cache-only again, forced fresh
extraction and finally the normal API. Only the forced extraction and final
normal result are freshness gates. All returned values are saved.
This can update the cache entries for these specific fixture paths.
"""
import argparse
from concurrent.futures import ThreadPoolExecutor
import ctypes
from datetime import datetime, timezone
from hashlib import sha256
import json
from pathlib import Path
import stat
import subprocess as sp
import sys
import time

ROOT = Path(__file__).resolve().parents[1]
BASE = ROOT/"artifacts/media-sample"
# Generated twice with the same FFmpeg 9.0.1 build. Review a new set before
# changing this pin. No user-specified image, media path or drive is accepted.
PIN = "712b031118fb778309eb0c7579217b0491987c6f9ce4802aa38f0de409f93b22"
QUIET = dict(cwd=ROOT, creationflags=sp.CREATE_NO_WINDOW)
SEQUENCE = ("Blue", "Orange", "Blue")


def emit(event, **fields):
    print(json.dumps(dict(event=event, **fields), ensure_ascii=True), flush=True)


def require(condition, detail):
    if not condition:
        raise RuntimeError(detail)


def regular(path, folder=False):
    info = path.lstat()
    denied = stat.FILE_ATTRIBUTE_REPARSE_POINT | stat.FILE_ATTRIBUTE_OFFLINE | 0x40000 | 0x400000
    require(not info.st_file_attributes & denied, f"Redirected or offline item: {path.name}")
    require(stat.S_ISDIR(info.st_mode) if folder else stat.S_ISREG(info.st_mode), f"Unexpected item: {path.name}")
    return info


def program(path, filename):
    path = path.absolute()
    require(path.name.lower() == filename.lower() and len(path.drive) == 2 and path.resolve(strict=True) == path,
            f"Expected local {filename}")
    regular(path)
    return path


def identity(path, row):
    info = regular(path)
    require(info.st_size == row["bytes"], f"Length mismatch: {path.name}")
    with path.open("rb") as stream:
        data = stream.read(info.st_size+1)
    stamp = datetime.fromtimestamp(info.st_mtime_ns//10**9, timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
    actual = dict(bytes=len(data), sha256=sha256(data).hexdigest(), modifiedUtc=stamp)
    if "modifiedUtc" in row:
        require(stamp == row["modifiedUtc"] and info.st_mtime_ns % 10**9 == 0, f"mtime mismatch: {path.name}")
    require(actual["sha256"] == row["sha256"], f"SHA-256 mismatch: {path.name} {actual['sha256']}")
    return actual


def fixtures():
    for folder in (BASE.parent, BASE):
        regular(folder, True)
    manifest = BASE/"manifest.json"
    require(regular(manifest).st_size < 16384, "Oversize manifest")
    raw = manifest.read_bytes()
    require(sha256(raw).hexdigest() == PIN, "Unreviewed media sample manifest")
    images = {i["name"]: i for i in json.loads(raw)["images"]}
    for name, image in images.items():
        for folder in (BASE/name, BASE/name/"DCIM"):
            regular(folder, True)
        identity(BASE/image["image"], image)
        for row in image["files"]:
            identity(BASE/row["reference"], row)
    return images


def run(*cmd):
    return sp.run(cmd, stdin=sp.DEVNULL, capture_output=True, timeout=45, **QUIET)


def problems(kind, row, probe, code, control):
    status = probe["status"]
    codes = {"ok": 0, "failed": 1, "no_decoder": 2, "missing": 3}
    require(codes.get(status) == code, "Probe exit/status mismatch")
    issues = []
    if status != "ok":
        issues.append(status + ":" + probe["stage"])
    if "kind" not in probe and status == "failed":
        return issues
    require(probe["kind"] == kind and probe["bytes"] == row["bytes"], "Probe input mismatch")
    for condition in ("widthStatus", "heightStatus", "propertyStatus", "thumbnailStatus"):
        if probe[condition] != "ok":
            issues.append(condition + ":" + probe[condition])
    if (probe["width"], probe["height"]) != (row["width"], row["height"]):
        issues.append("dimensions")
    if probe["propertyStatus"] == "ok":
        if kind == "jpeg":
            # The EXIF wall clock has no timezone. Record both Windows views
            # and require exactly the same FILETIME on local and mounted paths.
            date = datetime.strptime(row["dateTaken"], "%Y:%m:%d %H:%M:%S").isoformat()
            if date not in (probe["dateTakenLocal"], probe["dateTakenUtc"]) or not probe["dateTakenFileTime"]:
                issues.append("exif_date")
            if control and probe["dateTakenFileTime"] != control["dateTakenFileTime"]:
                issues.append("date_control_mismatch")
        elif probe["duration100ns"] != row["durationMs"]*10000:
            issues.append("duration")
    if probe["thumbnailStatus"] == "ok":
        rgb = probe["meanRgb"]
        require(len(rgb) == 3 and all(type(v) is int and 0 <= v <= 255 for v in rgb), "Invalid thumbnail RGB")
        require(min(probe["thumbnailWidth"], probe["thumbnailHeight"]) >= 2, "Invalid thumbnail size")
        contrast = rgb[2] - rgb[0]
        if (contrast if row["dominant"] == "blue" else -contrast) < 50:
            issues.append("wrong_thumbnail_color")
        if control and max(abs(x-y) for x, y in zip(rgb, control["meanRgb"])) > 16:
            issues.append("thumbnail_control_mismatch")
    return issues


def observe(probe, image, cycle, controls, guard=None, fresh=False, serial=None):
    results, failures = {}, []
    for row in image["files"]:
        name = image["name"]
        kind = "jpeg" if "dateTaken" in row else "mp4"
        if guard:
            root = guard()
            regular(root/"DCIM", True)
            path = root/row["path"].lstrip("/")
        else:
            path = BASE/row["reference"]
        actual = identity(path, row)
        if guard:
            guard()
        child = run(probe, kind, path, *(["--fresh"] if fresh else []))
        if not child.stdout:
            emit("probe_error", cycle=cycle, name=name, kind=kind, exitCode=child.returncode,
                 stderr=child.stderr.decode("utf-8", "replace")[:400])
            raise RuntimeError("No JSON from MediaProbe")
        data = json.loads(child.stdout)
        issues = problems(kind, row, data, child.returncode, controls.get(kind))
        if fresh:
            require(guard is not None and serial, "Fresh probe requires pinned mount")
            audit = data.get("audit") or {}
            for key in ("before", "isolated", "afterIsolated"):
                require(isinstance(audit.get(key), dict) and "hr" in audit[key], "Missing cache observation: " + key)
            extracted = audit.get("forced") or {}
            rgb = extracted.get("meanRgb")
            if (audit.get("sha256") != row["sha256"] or audit.get("serial") != serial
                    or audit.get("cacheHr") != "0x00000000"
                    or extracted.get("status") != "ok" or extracted.get("hr") != "0x00000000"
                    or not rgb or len(rgb) != 3
                    or max(abs(x-y) for x, y in zip(rgb, controls[kind]["meanRgb"])) > 16):
                issues.append("fresh_extraction_mismatch")
        emit("media", cycle=cycle, name=name, kind=kind, file=actual, probe=data,
             exitCode=child.returncode, issues=issues)
        if guard:
            guard()
        require(identity(path, row) == actual, "Media changed during probe")
        results[kind] = data
        failures.extend(f"{cycle}/{name}/{kind}/{issue}" for issue in issues)
    return results, failures


class Windows:
    def __init__(self):
        kernel = ctypes.WinDLL("kernel32", use_last_error=True)
        word, string = ctypes.c_uint32, ctypes.c_wchar_p
        self.query = kernel.QueryDosDeviceW
        self.query.argtypes = [string, string, word]
        self.query.restype = word
        self.volume = kernel.GetVolumeInformationW
        self.volume.argtypes = [string, string, word, ctypes.POINTER(word), ctypes.POINTER(word),
                                ctypes.POINTER(word), string, word]
        self.volume.restype = ctypes.c_int

    def free(self, letter):
        buf = ctypes.create_unicode_buffer(32768)
        return not self.query(letter+":", buf, len(buf)) and ctypes.get_last_error() == 2

    def check(self, root):
        label, fs = ctypes.create_unicode_buffer(96), ctypes.create_unicode_buffer(96)
        serial, flags = ctypes.c_uint32(), ctypes.c_uint32()
        if not self.volume(str(root), label, len(label), ctypes.byref(serial), None,
                           ctypes.byref(flags), fs, len(fs)):
            raise ctypes.WinError(ctypes.get_last_error())
        require(fs.value == "APFS-RO" and label.value in ("只读 · Media sample", "Read-only · Media sample") and serial.value
                and flags.value & 0xc0000 == 0x80000, "Unexpected filesystem, volume label or flags")
        return dict(label=label.value, fs=fs.value, serial=serial.value, flags=flags.value)

    def released(self, letter):
        until = time.monotonic()+8
        while time.monotonic() < until:
            if self.free(letter):
                return True
            time.sleep(0.05)
        return False


def stop(client, win, letter, cycle):
    # Only the Popen handle created by this test is ever signalled.
    forced = False
    try:
        try:
            client.stdin.close()
        except BrokenPipeError:
            pass
        client.wait(timeout=25)
    except sp.TimeoutExpired:
        forced = True
        client.kill()
        client.wait(timeout=10)
    finally:
        released = win.released(letter)
        emit("release", cycle=cycle, released=released, forced=forced, exitCode=client.returncode)
    err = client.stderr.read().decode("utf-8", "replace")[:400]
    require(released and not forced and client.returncode == 0, f"Mount process or release failed: {err}")
    final = json.loads(client.stdout.read())
    emit("stop", cycle=cycle, result=final)
    require(final["type"] == "unmounted" and final["lost"] is False and final["errors"] == 0,
            "Unexpected mount loss or read errors")


def mounted(win, letter, exe, probe, image, cycle, controls, fresh=False):
    path = BASE/image["image"]
    identity(path, image)
    result = run(exe, "inspect", "--image", path, "--json", "--quiet")
    require(not result.returncode, "Cannot inspect fixture")
    container, volume = map(json.loads, result.stdout.splitlines())
    require(container["id"] == image["containerId"] and volume["uuid"] == image["volumeId"]
            and container["selected"] == 20 and volume["fileCount"] == 2, "Unexpected fixture identity")
    root = Path(letter+":\\")
    cmd = [exe, "mount", "--image", path, "--volume", image["volumeId"], "--drive", letter, "--json", "--quiet"]
    require(win.free(letter), "Selected letter no longer free")
    with ThreadPoolExecutor(1) as reader, sp.Popen(cmd, stdin=sp.PIPE, stdout=sp.PIPE, stderr=sp.PIPE, **QUIET) as client:
        try:
            line = reader.submit(client.stdout.readline).result(timeout=60)
            msg = json.loads(line)
            require(msg["type"] == "mounted" and msg["root"] == str(root) and msg["readOnly"] is True
                    and msg["resourceStreams"] is False and client.poll() is None, "Mount confirmation failed")
            initial = win.check(root)
            emit("mount", cycle=cycle, pid=client.pid, root=str(root), name=image["name"],
                 container=container["id"], volume=volume["uuid"], windows=initial)

            def guard():
                require(client.poll() is None and win.check(root) == initial, "Mounted source changed")
                return root

            return observe(probe, image, cycle, controls, guard, fresh, initial["serial"])
        finally:
            stop(client, win, letter, cycle)


def check_switch(runs):
    issues = []
    for kind in ("jpeg", "mp4"):
        a, b, again = (run[kind] for run in runs)
        for field in ("meanRgb", "thumbnailWidth", "thumbnailHeight", "dateTakenFileTime", "duration100ns"):
            if a.get(field) != again.get(field):
                issues.append(f"First volume repeat/{kind}/{field}")
        # A repeated observation is evidence of a mismatch, not proof of its cause.
        for field in (("meanRgb", "dateTakenFileTime") if kind == "jpeg" else ("meanRgb",)):
            if b.get(field) is not None and b[field] in (a.get(field), again.get(field)):
                issues.append(f"Blue/Orange same result/{kind}/{field}")
    return issues


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("exe", type=Path, nargs="?", default=ROOT/"src/Cli/bin/Release/net10.0-windows/apfs.exe")
    parser.add_argument("--probe", type=Path, default=ROOT/"artifacts/shell-lab/MediaProbe.exe")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--local-only", action="store_true", help="only probe the four reference files (default)")
    mode.add_argument("--mount", action="store_true", help="also mount Blue, Orange and Blue on one free letter")
    parser.add_argument("--alternate", action="store_true", help="use another free letter for the second mount")
    parser.add_argument("--reverse", action="store_true", help="mount Orange, Blue, Orange")
    parser.add_argument("--fresh", action="store_true", help="refresh only the four verified synthetic media entries")
    args = parser.parse_args()
    if (args.alternate or args.reverse or args.fresh) and not args.mount:
        parser.error("Drive diagnostics require --mount")
    images = fixtures()
    probe = program(args.probe, "MediaProbe.exe")
    emit("start", manifestSha256=PIN, mount=args.mount, probeSha256=sha256(probe.read_bytes()).hexdigest())
    controls, failures, runs = {}, [], []
    for name in ("Blue", "Orange"):
        controls[name], issues = observe(probe, images[name], 0, {})
        failures.extend(issues)
    if args.mount and not failures:
        exe = program(args.exe, "apfs.exe")
        emit("cli", exeSha256=sha256(exe.read_bytes()).hexdigest())
        win = Windows()
        letters = [c for c in "RSTUVWXYZQPONMLKJIHGFED" if win.free(c)]
        require(len(letters) >= (2 if args.alternate else 1), "Not enough free drive letters")
        sequence = ("Orange", "Blue", "Orange") if args.reverse else SEQUENCE
        emit("parameters", sequence=sequence, alternate=args.alternate, fresh=args.fresh)
        for cycle, name in enumerate(sequence, 1):
            letter = letters[1 if args.alternate and cycle == 2 else 0]
            data, issues = mounted(win, letter, exe, probe, images[name], cycle, controls[name], args.fresh)
            runs.append(data)
            failures.extend(issues)
        failures.extend(check_switch(runs))
    fixtures()
    emit("summary", ok=not failures, mode="mount" if args.mount else "local-only",
         mountedCycles=len(runs), issues=failures)
    return int(bool(failures))


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (RuntimeError, ValueError, OSError, TimeoutError, sp.SubprocessError, KeyError, TypeError) as exc:
        emit("error", reason=str(exc), exception=type(exc).__name__)
        sys.exit(1)
