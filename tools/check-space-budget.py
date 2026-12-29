"""Build fresh, fixed synthetic sparsebundles through the Release test assembly.

Run with --fixtures-only for API checks and a single JSON object with both paths.
Otherwise also exercise the Release CLI. Never run image-check on these bundles.
"""
import argparse
import json
import os
from pathlib import Path
import subprocess as sp


if os.name != "nt" or not __debug__:
    raise RuntimeError("Requires Windows and enabled test assertions")

ROOT = Path(__file__).absolute().parents[1]
SCRATCH = ROOT / "artifacts/scratch"
TESTS = ROOT / "tests/bin/Release/net10.0-windows/Apfs.Tests.dll"
CLI = ROOT / "src/Cli/bin/Release/net10.0-windows/apfs.exe"
DEMO = ROOT / "artifacts/sample/DemoReader.apfs"
ENV = dict(os.environ, TEMP=str(SCRATCH), TMP=str(SCRATCH), APFS_BUILD_TEMP=str(SCRATCH),
           DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_GCHeapHardLimit="18000000")


def local(path):
    if path.resolve(strict=True) != path:
        raise ValueError(f"Unexpected redirect {path}")
    return path


def invoke(args, expected):
    run = sp.run(args, cwd=ROOT, env=ENV, stdin=sp.DEVNULL, capture_output=True,
                 timeout=60, creationflags=sp.CREATE_NO_WINDOW)
    assert run.returncode == expected, (args, run.returncode, run.stderr.decode("utf-8", "replace")[:1500])
    lines = run.stdout.splitlines()
    assert len(lines) == 1, (args, run.stdout[:500])
    return json.loads(lines[0])


def generate():
    for path in (SCRATCH, TESTS, DEMO):
        local(path)
    # The test entry pins the input by length and SHA-256, creates a unique
    # folder under the project scratch path and checks both bundles via Session.
    pair = invoke(["dotnet", TESTS, "space-budget-image"], 0)
    folder = Path(pair["sparse"]).parent
    assert folder.parent == SCRATCH and folder.name.startswith("space-budget-")
    assert Path(pair["demo"]) == DEMO
    for key in ("sparse", "over"):
        assert Path(pair[key]) == local(folder / f"{key}.sparsebundle")
    assert 0 < pair["storedBytes"] < 32 << 20
    return pair


def check(pair):
    def space(name, trial, code):
        args = [local(CLI), "space", "--image", pair[name]]
        if trial:
            args.append("--within-budget")
        row = invoke([*args, "--json", "--quiet"], code)
        assert row["type"] == "space" and row["supported"] is (code == 0), row
        if trial:
            assert row["withinBudget"] is True, row
        if name != "demo":
            plan = row["plan"]
            assert plan["supported"] is False and plan["canTryWithinBudget"] is True, row
            assert plan["chunks"] == 178814 and plan["maximumBytes"] == 738324480, row
        if code == 4:
            assert row.get("result") is None, row
        return row

    for name in ("sparse", "over"):
        space(name, False, 4)
    result = space("sparse", True, 0)["result"]
    assert result["complete"] is True and result["consistent"] is True, result
    assert result["metadataBytes"] == 5976064 and result["maps"] == 18 and result["chunks"] == 178814
    assert result["reportedFreeBytes"] == result["countedFreeBytes"] and result["blockedStreams"] == 0
    refused = space("over", True, 4)
    assert refused["budgetExceeded"] is True
    assert refused["metadataBytes"] == result["metadataBytes"] - 18 * 4096
    assert refused["requiredBytes"] == result["metadataBytes"] + 130_000 * 4096
    assert refused["budgetBytes"] == 512 << 20
    assert space("demo", True, 4)["plan"]["canTryWithinBudget"] is False
    assert space("demo", False, 0)["result"]["consistent"] is True
    for command in (["tree", "--within-budget"], ["inspect", "--within-budget"],
                    ["space", "--within-budget", "--check-space"],
                    ["space", "--within-budget", "--within-budget"]):
        result=sp.run([str(CLI), *command, "--demo", "--quiet", "--json"], cwd=ROOT, env=ENV,
                      stdin=sp.DEVNULL, capture_output=True, timeout=10, creationflags=sp.CREATE_NO_WINDOW)
        assert result.returncode == 2 and not result.stdout, (command, result.returncode, result.stdout[:200])


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--fixtures-only", action="store_true")
    options = parser.parse_args()
    if not options.fixtures_only:
        local(CLI)
    images = generate()
    print(json.dumps(images), flush=True)
    if not options.fixtures_only:
        check(images)
        print("PASS  default refusal, explicit sparse success, excess and inapplicable trial, regular default")
