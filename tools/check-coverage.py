"""Exercise offline coverage via the shipped CLI. All inputs are new synthetic fixtures.

--no-save omits successful report publication, whose normal destination safety
checks include device discovery. It still checks rejection inside an input batch.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import subprocess as sp
import uuid

if not __debug__:
    raise RuntimeError("Tests require assertions")

ROOT = Path(__file__).resolve().parents[1]
parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("exe", type=Path, nargs="?", default=ROOT/"src/Cli/bin/Release/net10.0-windows/apfs.exe")
parser.add_argument("--no-save", action="store_true")
opt = parser.parse_args()
BIN = opt.exe.resolve(strict=True)
ART = ROOT/"artifacts"
SCRATCH = ART/"scratch"
OUT = ART/"coverage-check"/uuid.uuid4().hex
DEMO = ART/"sample/Demo.apfs"
for path in (SCRATCH, OUT, DEMO):
    if path.resolve() != path:
        raise ValueError("Unexpected redirect")
SCRATCH.mkdir(exist_ok=True)
OUT.mkdir(parents=True)
ENV = dict(os.environ, TEMP=str(SCRATCH), TMP=str(SCRATCH))


def sha(data):
    return hashlib.sha256(data).hexdigest()


def write(path, data):
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("xb") as f:
        f.write(data)


def call(*args, code=0, text=False, command="coverage"):
    assert command in ("coverage", "audit", "compare", "copy")
    if command == "copy":
        assert args[args.index("--to")+1] == args[args.index("--against")+1]
    cmd = [BIN, command, *args, "--quiet"]
    if not text:
        cmd.append("--json")
    result = sp.run(cmd, cwd=OUT, env=ENV, stdin=sp.DEVNULL, capture_output=True,
                    creationflags=sp.CREATE_NO_WINDOW, timeout=90)
    assert result.returncode == code, (args, code, result.returncode, result.stderr.decode("utf-8", "replace")[:300])
    if text:
        return result.stdout.decode("utf-8")
    rows = [json.loads(line) for line in result.stdout.splitlines()]
    if code == 2:
        assert not rows
    if command == "coverage" and code not in (1, 2):
        assert rows[0]["type"] == "coveragePlan" and rows[-1]["type"] in ("coverageResult", "coverageReport")
        assert rows[0]["listedOnly"] and not rows[0]["sourceChecked"] and not rows[0]["localExtrasChecked"]
    return rows


demo = DEMO.read_bytes()
assert sha(demo) == "38cc626f9ba930c3f5609b228ae6dccd7edbf317608b65c00aa0d863ce8aa679"
welcome = demo[130*4096:130*4096+269]
coast = demo[131*4096:131*4096+80]
assert sha(welcome) == "8b97abf8d9ecf229907c66e083eb6c596a9a3850d51c62ac2b5e30f8c8ebf042"
assert sha(coast) == "da1c6af1650118ffe4606fc3a6708d1107f7df3bf402cd1b5e9d3ee796a27577"
A = ("欢迎使用.txt", 40, welcome)
B = ("旅行手记\\海岸日记.txt", 41, coast)
changed = bytes([welcome[0] ^ 1]) + welcome[1:]
JOURNAL = "核对记录.jsonl"


def make(name, items, *, version=3, parent=None, damaged=False, absent=False, torn=False,
         unnamed=0, bad_count=False, failed=False, fork=None):
    folder = OUT/name
    planned = len(items)+unnamed
    head = dict(type="begin", format=version, algorithm="SHA-256",
                volume="15f1069c-a7a1-4a8d-87a2-e35d22626d64", xid=20, historical=False,
                partial=False, snapshot=None, files=planned, folders=0, unavailable=0,
                attributes=0, bytes=sum(len(body) for _, _, body in items), fixture=name)
    tail = dict(type="end", Planned=planned, Verified=0 if failed else planned, Failed=planned if failed else 0,
                Skipped=0, VerifiedBytes=0 if failed else head["bytes"], Cancelled=False,
                Stable=True, Error=None, Complete=not failed, VerifiedAttributes=0, IdentityWarnings=0)
    if version in (4, 7):
        head.update(previousReceipt=parent[-1], alreadyMatched=0, matchedFolders=0, priorIdentityWarnings=0)
        tail.update(PreviousDifferences=0)
        if version == 7:
            head["priorWarnings"] = 1
            tail["PriorWarnings"] = 0 if bad_count else 1
    if version in (8, 9):
        head.update(previousReceipt=parent[0][-1] if version == 8 else None, alreadyMatched=0,
                    matchedFolders=0, priorWarnings=0, priorIdentityWarnings=0, inheritedHistoryNeedsReview=True)
        if version == 9:
            head["previousReceipts"] = [job[-1] for job in parent]
        tail.update(PreviousDifferences=0, PriorWarnings=0, InheritedHistoryNeedsReview=not bad_count)
    lines = [head]
    if fork is not None:
        assert len(items) == 1 and not failed
        head.update(attributes=1, files=0)
        tail.update(VerifiedAttributes=1)
    for relative, oid, data in items:
        digest = sha(data)
        lines.append(dict(type="failed" if failed else "verified", source="/"+relative.replace("\\", "/"),
                          relative=relative, id=oid, size=len(data), first=digest, second=digest,
                          readback=digest, previous=digest if version in (4, 7) else None))
        if fork is not None:
            lines[-1].update(source=fork, attribute="com.apple.ResourceFork")
        if not absent and not failed:
            write(folder/("附加数据" if fork else "文件")/relative, changed if damaged else data)
    if not torn:
        lines.append(tail)
    raw = b"".join((json.dumps(line, ensure_ascii=False)+"\n").encode() for line in lines)
    if torn:
        raw += b'{"type":"en'
    write(folder/JOURNAL, raw)
    return ["--against", folder, "--expected", sha(raw)]


a = make("a", [A])
b = make("b", [B])
ab = make("ab", [A, B])
missing = make("missing", [A], absent=True)
broken = make("broken", [A], damaged=True)
different = make("different", [(A[0], A[1], changed)])
failed = make("failed", [A], failed=True)
history = make("history", [A], version=7, parent=missing)
legacy = make("legacy", [A], version=4, parent=missing)
single = make("single-history", [B], version=8, parent=[history])
grouped = make("group-history", [B], version=9, parent=[history, legacy])
bad_history = make("bad-history", [B], version=9, parent=[history, legacy], bad_count=True)
invalid = make("invalid", [A], version=7, parent=missing, bad_count=True)
empty = make("empty", [], torn=True, unnamed=3)
duplicate = OUT/"duplicate"
write(duplicate/JOURNAL, (a[1]/JOURNAL).read_bytes())
link = make("link", [("second-name.txt", 40, welcome)])
other_link = make("other-link", [("third-name.txt", 40, changed)])
resource = make("resource", [(r"0000000000000028\ResourceFork.bin", 40, coast)], fork="/欢迎使用.txt")
wrong_owner = make("wrong-owner", [(r"0000000000000029\ResourceFork.bin", 41, coast)], fork="/欢迎使用.txt")
inputs = list(OUT.iterdir())


def observe():
    return {p: sha(p.read_bytes()) for folder in inputs for p in folder.rglob("*") if p.is_file()}


before = observe()
start, end = call(*a, *b, code=3)
assert start["baseline"] is None and not start["read"] and end["state"] == "Preview"
assert end["totals"]["pending"] == 2 and not end["allListedCovered"]
assert start["totals"]["pendingChecks"] == end["totals"]["pendingChecks"] == 2
assert end["totals"]["awaitingRecheck"] == 0 and not end["hasWarnings"]
assert not start["recheckMayRead"] and not end["recheckMayRead"]
assert end["totals"]["rechecked"] == end["totals"]["recheckBytes"] == 0
assert start["totals"]["recheckBytesUpperBound"] == 349
start, first, second, end = call(*a, *b, "--read", "--repeat", "--rows", "all")
assert end["allListedCovered"] and not end["hasWarnings"] and end["totals"]["coveredBytes"] == 349
assert [first["chosenBatch"], second["chosenBatch"]] == [1, 2]
assert start["recheckMayRead"] and end["recheckMayRead"] and not start["atomicSnapshot"] and not end["atomicSnapshot"]
assert end["totals"]["rechecked"] == 2 and end["totals"]["rehashed"] <= 2
assert end["totals"]["pendingChecks"] == end["totals"]["awaitingRecheck"] == 0
assert not first["hasUnfinishedChecks"] and not second["hasUnfinishedChecks"]
assert 0 <= end["totals"]["recheckBytes"] <= end["totals"]["recheckBytesUpperBound"] == 349
assert end["totals"]["recheckBytes"] == sum(row["candidates"][0]["recheckBytes"] for row in (first, second))
assert "非原子快照" in call(*a, *b, code=3, text=True)
assert "尚未完成初检 2 项" in call(*a, *b, code=3, text=True)
assert "收尾确认" in call(*a, *b, "--read", text=True)
for row, (_, _, data) in zip((first, second), (A, B)):
    candidate, = row["candidates"]
    assert candidate["rechecked"] and candidate["recheckBytes"] == (len(data) if candidate["rehashed"] else 0)
    assert row["type"] == "coverageItem" and candidate["first"] == candidate["second"] == sha(data)
start, only, end = call(*a, *b, "--baseline", "2", "--rows", "all", "--read")
assert start["baseline"] == 2 and end["totals"]["count"] == 1 and only["source"] == "/旅行手记/海岸日记.txt"
assert only["candidates"][0]["second"] is None
assert not call(*a[:2], "--read", code=3)[-1]["batches"][0]["pinned"]
assert call(*empty, "--read", code=3)[-1]["batches"][0]["unlisted"] == 3
assert "范围为空" in call(*empty, "--read", code=3, text=True)
print("PASS  pinned union, baseline, distinct reads, preview, unpinned input and empty unfinished scope")

_, fallback, result = call(*missing, *a, "--read", code=3)
assert result["allListedCovered"] and result["hasWarnings"] and fallback["chosenBatch"] == 2
assert [x["check"] for x in fallback["candidates"]] == ["Missing", "Match"]
assert result["totals"]["fallbacks"] == result["totals"]["missingChecks"] == 1
assert result["totals"]["firstReads"] == 1 and result["totals"]["secondReads"] == 0
_, repaired, result = call(*broken, *a, "--read", "--repeat", code=4)
assert repaired["chosenBatch"] == 2 and repaired["candidates"][0]["second"] == sha(changed)
assert result["totals"]["failedChecks"] == 1 and result["totals"]["covered"] == 1
assert result["totals"]["fallbacks"] == result["totals"]["differentChecks"] == 1
assert result["totals"]["firstReads"] == result["totals"]["secondReads"] == 2
_, just_summary = call(*broken, *a, "--read", "--repeat", "--rows", "summary", code=4)
assert just_summary == result
_, skipped, result = call(*a, *ab, "--read", "--baseline", "1", "--rows", "all", code=3)
assert not skipped["issue"] and result["hasWarnings"] and skipped["candidates"][1]["check"] == "NotRead"
_, both, result = call(*a, *ab, "--read", "--all-copies", "--repeat", "--baseline", "1", "--rows", "all")
assert result["allCopies"] and both["chosenBatch"] == 1 and result["totals"]["unused"] == 0
assert result["totals"]["rechecked"] == 2 and all(c["rechecked"] for c in both["candidates"])
assert [c["second"] for c in both["candidates"]] == [sha(welcome), sha(welcome)]
_, later, result = call(*a, *broken, "--all-copies", "--read", code=4)
assert later["chosenBatch"] == 1 and later["candidates"][1]["check"] == "Different"
assert result["totals"]["differentChecks"] == 1 and result["totals"]["fallbacks"] == 0
_, conflict, result = call(*a, *different, "--read", "--all-copies", code=4)
assert conflict["status"] == "Conflict" and conflict["chosenBatch"] is None
assert all(c["first"] is None for c in conflict["candidates"])
_, earlier, result = call(*failed, *a, "--read", code=3)
assert earlier["candidates"][0]["record"] == "failed" and earlier["chosenBatch"] == 2
assert result["totals"]["unverifiedRecords"] == 1 and result["batches"][0]["failed"] == 1
for job, previous in ((legacy, None), (history, 1)):
    result = call(*job, "--read", code=3)[-1]
    batch, = result["batches"]
    assert batch["priorWarnings"] == previous and batch["priorWarningsUnknown"] == (previous is None)
    assert result["allListedCovered"] and batch["unselectedReceipts"] == 1 and not result["totals"]["failedChecks"]
assert "补拷前的异常数未记录" in call(*legacy, "--read", text=True, code=3)
message = call(*broken, *a, "--read", text=True, code=4)
assert "采用第 2 批" in message and "第 1 批  不同" in message
print("PASS  fallback, duplicate selection, full duplicate reads, conflicts and independent v4/v7 history")

for version, job in ((8, single), (9, grouped)):
    start, result = call(*job, "--read", code=3)
    batch, = start["batches"]
    assert batch == result["batches"][0] and result["allListedCovered"] and result["hasWarnings"]
    assert batch["receiptFormat"] == version and batch["inheritedHistoryNeedsReview"]
    assert batch["priorWarnings"] == batch["previousDifferences"] == result["totals"]["failedChecks"] == 0
    assert "更早批次" in call(*job, "--read", code=3, text=True)
    audit_args = ("--folder", job[1], "--expected", job[-1])
    audited = call(*audit_args, command="audit", code=3)[0]["result"]
    assert audited["inheritedHistoryNeedsReview"] and audited["complete"] and audited["problems"] == 0
    assert "更早批次" in call(*audit_args, command="audit", code=3, text=True)
    compare_args = ("--image", DEMO, "--path", B[0], *job)
    compared = call(*compare_args, command="compare", code=3)[0]["review"]
    assert compared["alreadyMatched"] == 1 and compared["warnings"] == 0 and compared["historyNeedsReview"]
    assert compared["batches"][0]["inheritedHistoryNeedsReview"]
    assert "更早批次" in call(*compare_args, command="compare", code=3, text=True)
    # The match leaves nothing to save. The batch itself is also an invalid
    # destination, rejected before device discovery if the match regresses.
    matched, = call(*compare_args, "--to", job[1], command="copy", code=3)
    assert matched["type"] == "comparison" and matched["review"] == compared
assert not call(*bad_history, code=1)
print("PASS  inherited history across v8/v9 audit, compare, no-op copy and coverage without new issues")

_, body, alias, stream, result = call(*a, *link, *resource, "--read", "--rows", "all")
assert result["totals"]["covered"] == 3 and result["totals"]["attributes"] == 1
assert [row["chosenBatch"] for row in (body, alias, stream)] == [1, 2, 3]
assert body["digest"] == alias["digest"] != stream["digest"]
for other in (other_link, wrong_owner):
    _, left, right, summary = call(*a, *other, "--read", "--all-copies", "--repeat", code=4)
    assert summary["totals"]["conflicts"] == 2 and summary["totals"]["candidateBytes"] == 0
    assert summary["totals"]["firstReads"] == 0 and not summary["allListedCovered"]
    assert all(r["status"] == "Conflict" and r["chosenBatch"] is None and r["conflictReason"] for r in (left, right))
    for n in (1, 2):
        _, one, summary = call(*a, *other, "--baseline", str(n), "--read", "--rows", "all")
        assert one["chosenBatch"] == n and summary["totals"]["covered"] == 1 and not summary["hasWarnings"]
_, *conflicts, summary = call(*a, *link, *other_link, "--read", code=4)
assert len(conflicts) == summary["totals"]["conflicts"] == 3
print("PASS  cross-path object/stream conflicts, valid aliases, separate resource fork and scoped baselines")

for extra in (("--image", DEMO), ("--demo",), ("--device", "invalid"), ("--allow-partial",),
              ("--check-space",), ("--resource-streams",), ("--path", "\\"), ("--save", "missing"),
              ("--repeat",), ("--all-copies",), ("--baseline", "0"), ("--baseline", "2"),
              ("--baseline", "-1"), ("--baseline", "1", "--baseline", "1"), ("--read", "--read"),
              ("--rows", "unknown"), ("--expected", a[-1])):
    call(*a, *extra, code=2)
call(code=2)
call("--expected", a[-1], *a[:2], code=2)
call(*a[:2], "--expected", "bad", code=2)
call(*a, *a, code=2)
call(*(a*17), code=2)
assert not call(*a, "--against", duplicate, code=1)
assert not call(*invalid, code=1)
assert not call(*a, *b[:2], "--expected", "0"*64, "--read", code=1)
call(*a, "--read", "--report", a[1]/"文件", code=1)
print("PASS  grammar, source exclusion, receipt binding and nested report rejection")

if not opt.no_save:
    reports = OUT/"reports"
    reports.mkdir()
    options = [*broken, *ab, "--read", "--repeat", "--all-copies"]
    _, summary, saved = call(*options, "--rows", "summary", "--report", reports, code=4)
    assert saved["type"] == "coverageReport"
    receipt = saved["saved"]
    path = Path(receipt["path"]).resolve(strict=True)
    assert path.parent == reports and path.is_file() and receipt["items"] == 2
    data = path.read_bytes()
    assert sha(data) == receipt["sha256"] and len(data) == receipt["length"]
    header, *records, footer = [json.loads(line) for line in data.splitlines()]
    assert header["type"] == "coverageBegin" and header["items"] == 2 and header["allCopies"]
    assert header["recheckMayRead"] and not header["atomicSnapshot"]
    assert footer == summary and str(OUT) not in json.dumps(records, ensure_ascii=False).replace("\\\\", "\\")
    assert [r["chosenBatch"] for r in records] == [2, 2]
    _, *replayed, final = call(*options, "--rows", "all", code=4)
    assert final == footer and records == replayed
    assert not call("--against", reports, "--read", code=1)
    print("PASS  protected report publication, independent hash, full row replay and no reuse as a copy receipt")
else:
    print("SKIP  successful report publication (--no-save)")
assert observe() == before and DEMO.read_bytes() == demo
print("PASS  original data and selected folders unchanged", OUT)
