"""Exercise the shipping CLI. All folders are new and beneath artifacts."""
from pathlib import Path
import hashlib
import json
import subprocess as sp
import sys
import uuid

if not __debug__:
    raise ValueError("Tests require assertions")
ROOT=Path(__file__).resolve().parents[1]
BIN=Path(sys.argv[1]).resolve() if len(sys.argv)>1 else ROOT/"src/Cli/bin/Release/net10.0-windows/apfs.exe"
OUTPUT=ROOT/"artifacts/batch-check"/uuid.uuid4().hex
if OUTPUT.resolve()!=OUTPUT:
    raise ValueError("Unexpected redirect")
OUTPUT.mkdir(parents=True)
def call(*args,code=0):
    result=sp.run([BIN,*args,"--json","--quiet"],cwd=OUTPUT,stdin=sp.DEVNULL,
                  capture_output=True,timeout=90,creationflags=sp.CREATE_NO_WINDOW)
    assert result.returncode==code,(args,code,result.returncode,result.stderr.decode("utf-8","replace")[:256])
    if code in (1,2):assert not result.stdout
    return [json.loads(row) for row in result.stdout.splitlines()]

def record(batch):
    raw=(Path(batch["folder"])/"核对记录.jsonl").read_bytes()
    assert hashlib.sha256(raw).hexdigest()==batch["manifestSha256"]
    return [json.loads(row) for row in raw.splitlines()]

def saved(path):
    return call("copy","--demo","--path",path,"--to",OUTPUT)[0]["result"]
def against(batch):
    return ["--against",batch["folder"],"--expected",batch["manifestSha256"]]

a=saved("欢迎使用.txt")
b=saved("旅行手记")
ab=against(a)+against(b)
cmp=["compare","--demo","--path","\\"]
resume=["copy","--demo","--path","\\","--to",OUTPUT]
review=call(*cmp,*ab,code=3)[0]
assert review["review"]["matchedFiles"]==4 and review["remaining"]["files"]==7
assert review["review"]["pinned"] and len(review["review"]["batches"])==2
assert review["review"]["previousReceipt"] is None and review["review"]["warnings"]==0
assert [i["files"] for i in review["review"]["batches"]]==[1,3]
patch=call(*resume,*ab)[-1]["result"]
assert patch["verifiedFiles"]==7 and patch["complete"]
assert sum(x["verifiedBytes"] for x in [a,b,patch])==30659
fingerprints=[a["manifestSha256"],b["manifestSha256"]]
rows=record(patch)
assert rows[0]["format"]==6 and rows[0]["previousReceipts"]==fingerprints
assert rows[0]["previousReceipt"] is None and not any("folder" in x for x in rows)
verify=call("audit","--folder",patch["folder"],"--expected",patch["manifestSha256"])[0]["result"]
assert verify["complete"] and verify["previousReceipts"]==fingerprints and verify["verifiedFiles"]==7
all_batches=ab+against(patch)
names=list(OUTPUT.iterdir())
result=call(*resume,*all_batches)
assert len(result)==1 and result[0]["review"]["matchedFiles"]==11 and result[0]["remaining"]["bytes"]==0
assert set(names)==set(OUTPUT.iterdir())
reverse=call(*cmp,*against(patch),"--against",b["folder"],*against(a))[0]["review"]
assert [i["pinned"] for i in reverse["batches"]]==[True,False,True]
assert not reverse["pinned"] and reverse["alreadyMatched"]==11
call(*cmp,"--expected",a["manifestSha256"],"--against",a["folder"],code=3)
call(*cmp,"--expected",a["manifestSha256"],"--against",a["folder"],*against(b),code=2)
call(*cmp,*ab,"--expected",b["manifestSha256"],code=2)
call(*cmp,*against(a),"--against",b["folder"],"--expected","0"*64,code=1)
call(*cmp,*ab,*against(b),code=2)
call(*cmp,*(against(b)*17),code=2)
assert set(names)==set(OUTPUT.iterdir())
for part in (a,b,patch):record(part)
print("PASS  two explicit receipts, only 7 of 11 copied, aggregate 30659 bytes, all covered without a fourth batch")
print("PASS  per-batch fingerprint order, legacy grammar, missing and repeated inputs, v6 receipt and independent audit")

identity=ROOT/"artifacts/sample/IdentityWarnings.apfs"
base=["copy","--image",identity,"--path","待核对.txt","--to",OUTPUT,"--allow-partial"]
first=call(*base,code=3)[0]["result"]
assert first["complete"] and first["verifiedBytes"]==29 and first["identityWarnings"]==2
rows=record(first)
assert rows[-1]["IdentityWarnings"]==2 and all(row["identityNotice"] for row in rows if row["type"]=="verified")
def audit(batch):
    return call("audit","--folder",batch["folder"],"--expected",batch["manifestSha256"],code=3)[0]["result"]

review,patch=call(*base,"--path","正常/可读.txt",*against(first),code=3)
more=patch["result"]
assert review["review"]["identityWarnings"]==2 and review["review"]["checkNames"]
assert more["complete"] and more["verifiedBytes"]==15 and more["identityWarnings"]==0
assert audit(first)["identityWarnings"]==2 and audit(more)["priorIdentityWarnings"]==2
assert all(not row["identityNotice"] for row in record(more) if row["type"]=="verified")
assert record(first)==rows
print("PASS  named warnings survive CLI copy, matching and supplement audits without affecting independent files")

# Reproduce a missing previous file by putting only the test receipt into a
# fresh folder. Never remove or edit any previous batch.
def materialize(test_name, receipt, body=None):
    folder=OUTPUT/test_name
    folder.mkdir()
    files=folder/"文件"
    files.mkdir()
    if body is not None:
        with (files/"欢迎使用.txt").open("xb") as f:
            f.write(body)
    with (folder/"核对记录.jsonl").open("xb") as f:
        f.write(receipt)
    return dict(folder=str(folder), manifestSha256=hashlib.sha256(receipt).hexdigest())

def serialize(lines):
    return b"".join((json.dumps(row, ensure_ascii=False)+"\n").encode() for row in lines)

welcome="欢迎使用.txt"
original=Path(a["folder"])
body=(original/"文件"/welcome).read_bytes()
missing=materialize("missing-one",(original/"核对记录.jsonl").read_bytes())
again=call("copy","--demo","--path",welcome,"--to",OUTPUT,*against(missing),code=3)
result=again[-1]["result"]
assert result["complete"] and result["verifiedFiles"]==1 and result["previousDifferences"]==0
assert result["comparison"]["warnings"]==1 and result["comparison"]["archiveIssues"]==1
latest=record(result)
assert latest[0]["format"]==7 and latest[0]["priorWarnings"]==latest[-1]["PriorWarnings"]==1
assert (Path(result["folder"])/"文件"/welcome).read_bytes()==body
audit7=audit(result)
assert audit7["complete"] and audit7["problems"]==0 and audit7["priorWarnings"]==1 and not audit7["priorWarningsUnknown"]
latest[0]["format"]=4
del latest[0]["priorWarnings"],latest[-1]["PriorWarnings"]
legacy=materialize("legacy-four",serialize(latest),body)
audit4=audit(legacy)
assert audit4["complete"] and audit4["priorWarnings"] is None and audit4["priorWarningsUnknown"]
for batch,expected in ((legacy,None),(result,1)):
    args=("--demo","--path",welcome,*against(batch))
    notes=call("compare",*args,code=3)[-1]["review"]
    assert notes["warnings"]==0 and notes["historyNeedsReview"] and notes["alreadyMatched"]==1
    assert notes["batches"][0]["priorWarnings"]==expected
    prior=set(OUTPUT.iterdir())
    assert len(call("copy",*args,"--to",OUTPUT,code=3))==1 and set(OUTPUT.iterdir())==prior

def inherited(batch,version,files):
    assert batch["complete"] and batch["verifiedFiles"]==files
    review=batch["comparison"]
    assert review["historyNeedsReview"] and review["warnings"]==review["priorIdentityWarnings"]==0
    head,*_,tail=record(batch)
    assert head["format"]==version and head["inheritedHistoryNeedsReview"] is True
    assert tail["InheritedHistoryNeedsReview"] is True and head["priorWarnings"]==tail["PriorWarnings"]==0
    checked=audit(batch)
    assert checked["complete"] and checked["inheritedHistoryNeedsReview"] and not checked["priorWarningsUnknown"]
    assert checked["problems"]==checked["priorWarnings"]==checked["previousDifferences"]==0
    covered=call("coverage",*against(batch),"--read",code=3)[-1]
    assert covered["allListedCovered"] and covered["hasWarnings"] and covered["batches"][0]["inheritedHistoryNeedsReview"]

for previous in (legacy,result):
    _,new=call("copy","--demo","--path",welcome,"--path","旅行手记","--to",OUTPUT,*against(previous),code=3)
    third=new["result"]
    inherited(third,8,3)
    assert record(third)[0]["previousReceipt"]==previous["manifestSha256"]
    for one,two in ((a,third),(third,a)):
        _,new=call(*resume,*against(one),*against(two),code=3)
        fourth=new["result"]
        inherited(fourth,9,7)
        assert record(fourth)[0]["previousReceipts"]==[one["manifestSha256"],two["manifestSha256"]]
        args=("--demo","--path","项目资料",*against(fourth))
        notes=call("compare",*args,code=3)[-1]["review"]
        assert notes["historyNeedsReview"] and notes["warnings"]==0 and notes["alreadyMatched"]>0
        assert notes["batches"][0]["inheritedHistoryNeedsReview"]
        prior=set(OUTPUT.iterdir())
        assert len(call("copy",*args,"--to",OUTPUT,code=3))==1 and set(OUTPUT.iterdir())==prior
print("PASS  v4 unknown or v7 prior warning -> single v8 -> grouped v9 in both orders, no new warnings")

# Keep both self-consistent records. The length conflict cannot disappear
# depending on which one was selected first.
wrong=record(a)
longer=body+b"!"
wrong[0]["bytes"]=wrong[-1]["VerifiedBytes"]=len(longer)
part,=[r for r in wrong if r["type"]=="verified"]
part["size"]=len(longer)
part["first"]=part["second"]=part["readback"]=hashlib.sha256(longer).hexdigest()
other=materialize("other-size",serialize(wrong),longer)
for first,second in ((a,other),(other,a)):
    notes=call("compare","--demo","--path",welcome,*against(first),*against(second),code=4)[-1]["review"]
    assert notes["lengthConflicts"]==notes["conflictingRecords"]==notes["warnings"]==1
    assert notes["unusedDuplicates"]==0 and notes["alreadyMatched"]==1
for one,two,retained in ((missing,other,0),(other,missing,1)):
    copy=call("copy","--demo","--path",welcome,"--to",OUTPUT,*against(one),*against(two),code=3)[-1]["result"]
    assert copy["complete"] and copy["comparison"]["warnings"]==2
    checked=audit(copy)
    assert record(copy)[0]["format"]==6 and checked["previousDifferences"]==retained
    assert record(copy)[1]["previous"]==record(one)[1]["first"]
    assert checked["priorWarnings"]==2 and not checked["inheritedHistoryNeedsReview"]
for batch in (a,legacy,result,other,missing):
    record(batch)
assert (original/"文件"/welcome).read_bytes()==body and not list((Path(missing["folder"])/"文件").iterdir())
print("PASS  missing old copy -> v7 prior warning, v4 unknown, no double-counting, length conflict in either order")
