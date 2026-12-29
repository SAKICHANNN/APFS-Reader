"""Offline CLI regression for explicit UDIF segments. Run segment-sample.py first.

Only the pinned synthetic timeline and new local copies under artifacts are used.
No devices, discovery, mounting or elevation. Keep the audit receipts on disk.
"""
from hashlib import sha256
import json
from pathlib import Path
import stat
import struct
import subprocess as sp
import sys
from uuid import uuid4
import zlib

if not __debug__:
    raise ValueError("Tests require assertions")
ROOT = Path(__file__).resolve().parents[1]
BIN = Path(sys.argv[1]).resolve() if len(sys.argv)>1 else ROOT/"src/Cli/bin/Release/net10.0-windows/apfs.exe"
ART = ROOT/"artifacts"
SAMPLES = ART/"segment-tests"
RAW = ART/"sample/DemoTimeline.apfs"
SINGLE = SAMPLES/"Timeline-single.dmg"
PARTS = [SAMPLES/"Timeline.dmg", *(SAMPLES/f"Timeline.{i:03}.dmgpart" for i in range(2, 6))]
OUTPUT = ART/("segment-check-"+uuid4().hex)
LOGICAL = "f66c3127dc608c90241feaf477c80bb14ba52d1668c42ede1a6e1c2adabb26d7"
CONTENTS = "1fcb61514cd5acff6275911f7c0e245cacfbbf7dddcf0ca8c6559b3300a75f02"
DIARY = "da1c6af1650118ffe4606fc3a6708d1107f7df3bf402cd1b5e9d3ee796a27577"


def call(*args, code=0):
    p = sp.run([BIN, *args, "--json", "--quiet"], cwd=OUTPUT, stdin=sp.DEVNULL,
               capture_output=True, timeout=90, creationflags=sp.CREATE_NO_WINDOW)
    assert p.returncode == code, (args, code, p.returncode, p.stderr.decode("utf-8", "replace")[:300])
    if code in (1, 2):
        assert not p.stdout, (args, "rejected input produced output")
    return [json.loads(line) for line in p.stdout.splitlines()]


def source(head, *rest):
    return ["--image", head, *(item for path in rest for item in ("--segment", path))]


def snapshot():
    paths = [SAMPLES/"manifest.json", RAW, SINGLE, *PARTS]
    return {p: (p.stat().st_mtime_ns, sha256(p.read_bytes()).hexdigest()) for p in paths}


def check_image(paths, ref=None):
    stored = b"".join(path.read_bytes() for path in paths)
    digest = sha256(stored).hexdigest()
    row, = call("image-check", *source(*paths), "--expected", digest.upper(), "--logical", LOGICAL)
    assert row["type"] == "image-check" and row["storedMatches"] and row["logicalMatches"]
    result = row["result"]
    assert result["storedBytes"] == len(stored) and result["storedSha256"] == digest
    assert result["logicalBytes"] == 4194304 and result["logicalSha256"] == LOGICAL
    assert row["storedScope"] == ("ordered-segments-v1" if len(paths)>1 else "file")
    dmg = result["dmg"]
    if ref is None:
        assert dmg is None and digest == LOGICAL
    else:
        assert digest == ref["storedSha256"] and len(stored) == ref["storedBytes"]
        assert result["storedCrcVerified"] and result["tablesVerified"] == 3
        assert result["logicalBytesWithCrc"] == ref["logicalBytesWithCrc"] == 499712
        assert dmg["masterVerified"] and dmg["hasStoredCrc"] and dmg["tablesWithCrc"] == 3
        assert (dmg["tables"], dmg["ranges"], dmg["storedBytes"]) == (3, 8, len(stored))
    if len(paths) == 1:
        assert not result.get("segments")
    else:
        assert dmg["segmentCount"] == len(paths) and dmg["segmentId"] == ref["segmentID"]
        expected = []
        for i, path in enumerate(paths, 1):
            part = path.read_bytes()
            n, = struct.unpack_from(">Q", part, -512+32)
            record = ref["segments"][i-1]
            crc = zlib.crc32(part[:n])
            assert (path.name, n, crc) == (record["name"], record["dataLength"], int(record["dataCrc"], 16))
            expected.append(dict(number=i, storedBytes=len(part), dataBytes=n,
                                 storedSha256=sha256(part).hexdigest(), dataCrc32=crc))
        assert result["segments"] == expected
    return dmg


def view(paths, dmg):
    args = source(*paths)
    container, volume = call("inspect", *args)
    assert container["type"] == "container" and container.pop("imageInfo") == dmg
    assert container["selected"] == 20 and [x["xid"] for x in container["checkpoints"]] == [20, 16]
    assert volume["uuid"] == "15f1069c-a7a1-4a8d-87a2-e35d22626d64" and volume["fileCount"] == 11
    tree = call("tree", *args, "--recursive")
    stats = tree[0]["stats"]
    assert len(tree) == 16 and (stats["readableFiles"], stats["visibleBytes"]) == (11, 30659)
    row, = call("hash", *args, "--path", "旅行手记/海岸日记.txt", "--expected", DIARY)
    assert row["same"] and row["expectedMatches"] and row["first"] == row["second"] == DIARY
    return container, volume, tree, row


def local(path):
    # Never follow a redirected receipt or a path supplied outside this test run.
    assert path.is_relative_to(OUTPUT) and ".." not in path.parts and path.resolve(strict=True) == path
    assert not path.lstat().st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT
    return path


def copy_audit(paths, tree):
    row, = call("copy", *source(*paths), "--path", "\\", "--to", OUTPUT)
    saved = row["result"]
    assert row["type"] == "copy" and saved["complete"] and saved["stable"]
    assert (saved["verifiedFiles"], saved["verifiedBytes"], saved["failed"], saved["skipped"]) == (11, 30659, 0, 0)
    batch = Path(saved["folder"])
    assert batch.parent == OUTPUT
    receipt = local(batch)/"核对记录.jsonl"
    raw = local(receipt).read_bytes()
    pin = sha256(raw).hexdigest()
    assert pin == saved["manifestSha256"]
    lines = [json.loads(line) for line in raw.splitlines()]
    verified = [r for r in lines if r["type"] == "verified"]
    assert len(verified) == 11 and lines[0]["files"] == 11 and lines[-1]["Complete"]
    names = {r["objectId"]: r["path"][1:] for r in tree[1:] if r["readable"]}
    assert len(names) == 11 and {r["id"] for r in verified} == names.keys()
    # Reproduce the known SelfTest.cs fingerprint from the exported bytes.
    fingerprint = sha256()
    for r in sorted(verified, key=lambda x: x["id"]):
        assert r["relative"] == names[r["id"]]
        file = local(batch/"文件"/r["relative"])
        data = file.read_bytes()
        digest = sha256(data)
        assert len(data) == r["size"] and digest.hexdigest() == r["first"] == r["second"] == r["readback"]
        fingerprint.update(struct.pack("<Qq", r["id"], len(data)) + digest.digest())
    assert fingerprint.hexdigest() == CONTENTS
    audit, = call("audit", "--folder", batch, "--expected", pin)
    result = audit["result"]
    assert result["complete"] and result["pinned"] and result["matches"] and result["manifestSha256"] == pin
    assert (result["verifiedFiles"], result["verifiedBytes"], result["problems"]) == (11, 30659, 0)
    assert receipt.read_bytes() == raw


def reject_bad_inputs(ref):
    first, second, third, fourth, fifth = PARTS
    duplicate = OUTPUT/"duplicate.dmgpart"
    with duplicate.open("xb") as stream:
        stream.write(second.read_bytes())
    damaged = OUTPUT/"damaged.dmgpart"
    part = bytearray(third.read_bytes())
    part[51] ^= 1
    with damaged.open("xb") as stream:
        stream.write(part)
    for paths in ([first], PARTS[:-1], [first, second, fourth, fifth],
                  [first, second, damaged, fourth, fifth],
                  [first, third, second, fourth, fifth], [first, second, duplicate, fourth, fifth],
                  [SINGLE, *PARTS[1:]], [RAW, *PARTS[1:]]):
        call("image-check", *source(*paths), code=1)
    for args in (["--segment", second, *source(first, third, fourth, fifth)], ["--demo", "--segment", second],
                 ["--demo", *source(*PARTS)], source(first, second, second, fourth, fifth),
                 source(first, second, str(second).upper(), fourth, fifth),
                 source(first, *(OUTPUT/f"absent-{i}.dmgpart" for i in range(64)))):
        call("image-check", *args, code=2)
    # The two digests cover different bytes. An incorrect pin must fail independently.
    for packed, logical, matches in ((ref["dataSha256"], LOGICAL, (False, True)),
                                     (ref["storedSha256"], ref["storedSha256"], (True, False))):
        row, = call("image-check", *source(*PARTS), "--expected", packed, "--logical", logical, code=4)
        assert (row["storedMatches"], row["logicalMatches"]) == matches
        assert row["result"]["storedSha256"] == ref["storedSha256"]
        assert row["result"]["logicalSha256"] == LOGICAL


def main():
    # Verify fixed filenames, pins, bounds, compressed content and all CRC layers
    # before using the local reference. Never take an input path from JSON.
    check = sp.run([sys.executable, "-B", ROOT/"tools/segment-sample.py", "--verify"],
                   cwd=ROOT, capture_output=True, timeout=30, check=True)
    manifest = json.loads(check.stdout)
    assert manifest == json.loads((SAMPLES/"manifest.json").read_bytes())
    before = snapshot()
    assert before[RAW][1] == manifest["sha256"] == LOGICAL
    OUTPUT.mkdir()
    local(OUTPUT)
    print("Receipts:", OUTPUT, flush=True)
    try:
        baseline = view([RAW], check_image([RAW]))
        assert view([SINGLE], check_image([SINGLE], manifest["single"])) == baseline
        copy_audit([SINGLE], baseline[2])
        print("PASS  raw and single UDZO controls, 11 exported files, known fingerprint and pinned audit", flush=True)
        split = manifest["split"]
        assert view(PARTS, check_image(PARTS, split)) == baseline
        copy_audit(PARTS, baseline[2])
        reject_bad_inputs(split)
    finally:
        assert before == snapshot(), "A source or receipt changed"
    print("PASS  five ordered segments, per-file CRC and SHA, image scopes, APFS views, copy and audit")
    print("PASS  missing, reordered, repeated, wrong source, option order, count and digest rejection")


if __name__ == "__main__":
    main()
