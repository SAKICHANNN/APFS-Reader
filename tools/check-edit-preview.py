"""Check the editable drive CLI using only a generated case and no drive letter."""
import hashlib
import json
import os
from pathlib import Path
import re
import runpy
import subprocess
import sys


def main(name):
    helpers = runpy.run_path(str(Path(__file__).with_name("check-interop.py")))
    root, ordinary, require = helpers["ROOT"], helpers["ordinary"], helpers["require"]
    require(re.fullmatch(r"existing-request-[a-f0-9]{32}", name), "Invalid generated case")
    cases = runpy.run_path(str(Path(__file__).with_name("check-existing-interop.py")))["CASES"]
    tool = root / "src/Cli/bin/Release/net10.0-windows/apfs.exe"
    folder = helpers["SCRATCH"] / name
    for path in (tool, tool.with_suffix(".dll"), folder):
        ordinary(path)
        require(path.exists(), "Build the CLI and run existing-request first")

    def snapshot():
        results = {}
        for path in folder.iterdir():
            ordinary(path)
            info = path.stat()
            require(path.is_file() and info.st_nlink == 1 and 0 < info.st_size <= 4 << 20, "Invalid test file")
            with path.open("rb") as stream:
                results[path.name] = hashlib.file_digest(stream, "sha256").hexdigest()
        return results

    def preview(image, target, *extra, code=0):
        run = subprocess.run([tool, "edit-drive", "--preview", "--image", image, "--to", target,
                              "--quiet", "--json", *extra], cwd=root, stdin=subprocess.DEVNULL,
                             capture_output=True, timeout=60)
        require(run.returncode == code, f"Expected {code}, got {run.returncode}")
        if code:
            require(not run.stdout and run.stderr, "A rejected preview issued a receipt")
            return None
        require(not run.stderr and len(run.stdout.splitlines()) == 1, "Expected one JSON line")
        return json.loads(run.stdout)

    before = snapshot()
    require(len(before) == 6, "Unexpected input folder")
    for profile, (label, digest) in cases.items():
        image = folder / (profile + "-source.apfs")
        copy = folder / (profile + "-copy.apfs")
        target = folder / (profile + "-next.apfs")
        require(before[image.name] == digest, "Wrong pinned original")
        info = preview(image, target)
        require(info["type"] == "copy-preview" and info["source"] == image.name and info["target"] == target.name
                and info["journal"] == target.name + ".apfswork" and info["volumeName"] == label
                and info["sourceSha256"] == digest.upper() and info["expectedMatched"] is False
                and info["volumeId"] != info["containerId"] and info["checkpoint"] == 4
                and info["usesSparseStorage"] is False and info["seedBytes"] == info["imageBytes"]
                and 0 < info["editBytes"] < info["imageBytes"] == 4 << 20
                and info["minimumFreeBytes"] > (128 << 20) + info["editBytes"] + info["imageBytes"]
                and info["warning"] and not any(key in info for key in ("drive", "sessionId", "letter"))
                and all(str(folder) not in str(value) for value in info.values()), "Incomplete or unsafe preview")
        require(preview(image, target, "--expected", digest) == dict(info, expectedMatched=True),
                "Expected source digest was not matched")
        saved = preview(copy, target, "--expected", before[copy.name])
        require(saved["volumeId"] == info["volumeId"] and saved["containerId"] == info["containerId"]
                and saved["checkpoint"] == (5 if profile == "sensitive" else 4), "Wrong copy checkpoint")
        preview(image, target, "--expected", "1" * 64, code=1)
        preview(image, copy, code=1)
        preview(image, image, code=2)
        for pair in (("--expected", "0" * 64), ("--expected", "123"), ("--preview",), ("--disk-image",),
                     ("--size-mib", "4"), ("--snapshot", "4"), ("--workspace", str(copy) + ".apfswork")):
            preview(image, target, *pair, code=2)
    require(snapshot() == before, "A preview changed its inputs or created a file")
    print("PASS  26 editable drive CLI checks with no letter and unchanged inputs")


if __name__ == "__main__":
    if os.name != "nt" or not sys.flags.isolated or len(sys.argv) != 2:
        raise SystemExit("Run python -I -B -X utf8 tools/check-edit-preview.py GENERATED_CASE")
    main(sys.argv[1])
