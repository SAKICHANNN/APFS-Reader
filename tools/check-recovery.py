"""Prove a workspace-recover CLI round trip on the isolated C# fixture.

Supply the exe, fixture directory token and four hashes from RECOVERY-INPUTS.
All input logs are sent to the CLI by their exact original names. Never mount.
"""
from contextlib import ExitStack
import importlib.util
import json
from pathlib import Path
import re
import subprocess as sp
import sys
from uuid import uuid4


def check(ok, reason):
    if not ok:
        raise RuntimeError(reason)


def main(exe, key, hashes):
    root = Path(__file__).absolute().parents[1]
    check(sys.flags.isolated and sys.flags.dont_write_bytecode and root.drive.upper() != "F:" and
          root.resolve() == root and exe.is_absolute() and exe.name.lower() == "apfs.exe" and
          exe.resolve() == exe and (exe.is_relative_to(root / "src" / "Cli" / "bin") or
                                    exe.is_relative_to(root / "artifacts" / "releases")) and
          re.fullmatch("recover-[a-f0-9]{32}", key) and len(hashes) == len(set(hashes)) == 4 and
          all(re.fullmatch("[A-F0-9]{64}", x) for x in hashes), "not an isolated recovery test")
    spec = importlib.util.spec_from_file_location("recovery_local", root / "tools" / "check-workspace-host.py")
    local = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(local)
    local.directory_volume()
    fixture = root / "artifacts" / "scratch" / key
    source, cut, clean, other = paths = [fixture / name for name in
                                      ("blank.apfs", "cut.apfswork", "clean.apfswork", "other.apfs")]
    target = fixture / ("recovered-" + uuid4().hex + ".apfswork")
    with ExitStack() as held:
        for folder in (root, fixture.parent.parent, fixture.parent, fixture):
            local.pin(held, folder, True)
        local.pin(held, exe)
        # The source workspace requires exclusive read access by the product.
        # Check identity again after each operation instead of blocking that open.
        initial = [local.fingerprint(p) for p in paths]
        check([x[2].upper() for x in initial] == hashes and
              initial[1][1] - initial[2][1] == 4096 + 101, "fixture binding mismatch")
        local.absent(target)

        def call(*args, code=0):
            result = sp.run([exe, *args, "--json", "--quiet"], cwd=fixture,
                            stdin=sp.DEVNULL, stdout=sp.PIPE, stderr=sp.PIPE,
                            creationflags=sp.CREATE_NO_WINDOW, timeout=50)
            check([local.fingerprint(p) for p in paths] == initial, "input changed")
            check(result.returncode == code, (args[0], result.returncode, result.stderr[:360]))
            if code:
                check(not result.stdout and result.stderr.strip(), "missing refusal")
                return
            row = json.loads(result.stdout)
            check(row["type"] == args[0] and row["requiresOriginalImage"] is True, "receipt type")
            return row

        def recover(image=source, log=cut, dest=target):
            return ["workspace-recover", "--image", str(image), "--workspace", str(log), "--to", str(dest)]

        before = set(fixture.iterdir())
        preview = call(*recover(), "--preview")
        plan = preview["result"]
        check(preview["preview"] is True and plan["sourceSha256"] == hashes[1] and
              plan["targetSha256"] == hashes[2] and plan["recoveredTailBytes"] == 4197 and
              plan["sourceBytes"] == initial[1][1] and plan["targetBytes"] == initial[2][1] and
              plan["generation"] > 0 and plan["warning"], "incorrect preview")
        call(*recover(), "--expected-workspace", hashes[2], code=1)
        call(*recover(image=other), code=1)
        call(*recover(log=clean), code=1)
        call(*recover(dest=cut), code=2)
        call(*recover(), "--preview", "--expected-workspace", hashes[1], code=2)
        call(*recover(), "--expected-workspace", "f" * 63, code=2)
        call("workspace-check", "--image", str(source), "--workspace", str(cut), code=1)
        check(set(fixture.iterdir()) == before, "preview or refusal created files")
        result = call(*recover(), "--expected-workspace", hashes[1].lower())
        check(result["preview"] is False and result["result"] == plan, "result differs from preview")
        saved = local.fingerprint(target)
        check(saved[0] not in {x[0] for x in initial} and saved[1:] == initial[2][1:], "not an independent copy")
        receipt = call("workspace-check", "--image", str(source), "--workspace", str(target))["result"]
        check(receipt["generation"] == plan["generation"] and receipt["blocks"] == plan["blocks"], "replay mismatch")
        call(*recover(), code=1)
        check(local.fingerprint(target) == saved and set(fixture.iterdir()) == before | {target}, "target changed")
        print("PASS  verified recovery preview, seven refusals, exact independent copy, replay and collision")
        print(json.dumps(plan, ensure_ascii=True))


if __name__ == "__main__":
    if len(sys.argv) != 7:
        raise SystemExit("expected EXE RECOVERY-ID BLANK-SHA CUT-SHA CLEAN-SHA OTHER-SHA")
    main(Path(sys.argv[1]), sys.argv[2], sys.argv[3:])
