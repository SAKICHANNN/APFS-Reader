"""End-to-end offline listing with an independent reader. Only generated fixtures."""
import hashlib
import json
from pathlib import Path
import subprocess as sp
import sys
import uuid

ROOT=Path(__file__).resolve().parents[1]
BIN=Path(sys.argv[1]).resolve() if len(sys.argv)>1 else ROOT/"src/Cli/bin/Release/net10.0-windows/apfs.exe"
BASE=ROOT/"artifacts"/"index-check"/uuid.uuid4().hex
BASE.mkdir(parents=True,exist_ok=False)
if BASE.resolve()!=BASE:
    raise ValueError("Expected an ordinary directory")

def call(*args,code=0,plain=False):
    proc=sp.run([BIN,*args,*([] if plain else ["--json"]),"--quiet"],cwd=BASE,capture_output=True,stdin=sp.DEVNULL,
        timeout=60,creationflags=sp.CREATE_NO_WINDOW)
    if proc.returncode!=code:
        raise RuntimeError(f"{args[0]} unexpected exit {proc.returncode}, stderr: {proc.stderr[:180]}")
    if code in (1,2) and proc.stdout:raise ValueError("Rejected input must not create rows")
    if plain:return proc.stdout.decode("utf-8")
    return [json.loads(line) for line in proc.stdout.splitlines()]

def check(item,version=1):
    p=Path(item["path"])
    if not p.is_relative_to(BASE) or p.suffix!=".apfsindex":raise ValueError("Wrong index directory")
    raw=p.read_bytes()
    assert item["length"]==len(raw) and item["sha256"]==hashlib.sha256(raw).hexdigest()
    lines=raw.splitlines(keepends=True)
    assert all(x.endswith(b"\n") for x in lines)
    doc=[json.loads(line) for line in lines]
    assert doc[0]["format"]==doc[-1]["endOf"]=="APFS Reader directory"
    assert doc[0]["version"]==version
    assert doc[-1]["bodySha256"]==hashlib.sha256(b"".join(lines[:-1])).hexdigest()
    assert doc[0]==item["origin"] and item["totals"]==doc[-1]["totals"]
    assert item["totals"]["entries"]==len(doc)-3
    for i,row in enumerate(doc[1:-1]):
        assert row["number"]==i and row["parent"]<i
        if version==1:assert "identityNotice" not in row
        if i>0:assert doc[1+row["parent"]]["kind"]=="Folder"
    return p,doc

def identity_checks():
    sample=ROOT/"artifacts/sample/IdentityWarnings.apfs"
    digest="51395429e282de3553735f0c9b3129300012a6e47080a1941d560defeeaef4b8"
    assert hashlib.sha256(sample.read_bytes()).hexdigest()==digest
    saved,=call("index","--image",sample,"--to",BASE,code=3)
    item=saved["saved"]
    path,doc=check(item,2)
    assert saved["metadataOnly"] and item["origin"]["partial"]
    assert [item["totals"][k] for k in ("entries","files","withLayout","layoutBytes","issues")]==[9,4,4,54,4]
    warnings={r"\待核对.txt":(63,12,True),r"\受影响\导入\单向警告.txt":(64,14,False)}
    blocked={r"\冲突甲.txt",r"\受影响\冲突乙.txt"}
    assert [row["objectId"] for row in doc[1:-1] if "identityNotice" in row]==[63,64]
    args=("browse","--index",path,"--expected",item["sha256"],"--recursive","--kind","issues")
    begin,*rows,end=call(*args,code=3)
    assert begin["pinned"] and begin["metadataOnly"] and begin["sha256"]==item["sha256"]
    assert begin["origin"]==doc[0] and begin["totals"]==doc[-1]["totals"]
    assert end==dict(type="indexEnd",count=4,shown=4,truncated=False)
    assert len(rows)==4 and {r["path"] for r in rows}==warnings.keys()|blocked
    human=call(*args,code=3,plain=True)
    printed=[line for line in human.splitlines() if line.startswith("! ")]
    assert item["sha256"] in human and "已对照外部摘要" in human and len(printed)==4
    for row in rows:
        name=row["path"]
        line,=[line for line in printed if name in line]
        stored=doc[row["number"]+1]
        assert row["type"]=="indexItem" and row["issue"] and stored["name"]==name.split("\\")[-1]
        assert all(row[k]==stored.get(k) for k in ("objectId","kind","length","resource","withLayout","identityNotice","problem"))
        if name in warnings:
            assert (row["objectId"],row["length"],row["resource"])==warnings[name]
            assert row["kind"]=="File" and row["withLayout"] and row["problem"] is None
            assert row["identityNotice"] and row["identityNotice"] in line and "有映射" in line and "名称待核对" in line
        else:
            assert row["kind"]=="Ambiguous" and row["objectId"]==0 and not row["withLayout"]
            assert row["problem"] and row["identityNotice"] is None and "路径冲突" in line and "有映射" not in line

    # Rebuild both checksums in Python so a rejected version cannot be
    # explained by a stale digest. Write only new, isolated fixture files.
    def variant(version,code):
        def encode(row):return (json.dumps(row,ensure_ascii=False,separators=(",",":"))+"\n").encode("utf-8")
        doc[0]["version"]=version
        body=b"".join(map(encode,doc[:-1]))
        doc[-1]["bodySha256"]=hashlib.sha256(body).hexdigest()
        raw=body+encode(doc[-1])
        target=BASE/f"fixture-v{version}.apfsindex"
        with target.open("xb") as out:out.write(raw)
        result=call("browse","--index",target,"--expected",hashlib.sha256(raw).hexdigest(),
            "--recursive","--kind","issues",code=code)
        assert target.read_bytes()==raw
        return target,result
    unsupported,_=variant(3,1)
    for row in doc[1:-1]:row.pop("identityNotice",None)
    doc[-1]["totals"]["issues"]=2
    legacy,old=variant(1,3)
    assert old[0]["pinned"] and old[0]["origin"]["version"]==1 and old[-1]["count"]==2
    assert {r["path"] for r in old[1:-1]}==blocked and all(r["identityNotice"] is None for r in old[1:-1])
    assert hashlib.sha256(sample.read_bytes()).hexdigest()==digest
    assert hashlib.sha256(path.read_bytes()).hexdigest()==item["sha256"]
    return {path,unsupported,legacy}

if not __debug__:raise ValueError("Use normal Python verification")
saved=call("index","--demo","--to",BASE)[0]
assert saved["metadataOnly"] and saved["saved"]["totals"]["entries"]==15
info=saved["saved"]
path,_=check(info)
# Original v1 DemoTimeline records without the variable header and footer.
assert hashlib.sha256(b"".join(path.read_bytes().splitlines(keepends=True)[1:-1])).hexdigest()==\
    "123652545a1646fc7c8b57846de6d7658c33644f8d4d873c84006cdf0481fddf"
browse=("browse","--index",path)
data=call(*browse,"--recursive","--limit","2","--expected",info["sha256"].upper())
assert data[0]["metadataOnly"] and data[0]["pinned"] and data[0]["origin"]["checkpoint"]==20
assert data[-1]==dict(type="indexEnd",count=15,shown=2,truncated=True) and len(data)==4
assert not call(*browse)[0]["pinned"]
assert call(*browse,"--find","行程")[1]["path"]=="\\旅行手记\\行程表.csv"
assert call(*browse,"--path","旅行手记","--recursive","--kind","files")[-1]["count"]==3
assert call(*browse,"--path","旅行手记/行程表.csv")[1]["length"]==89
assert call(*browse,"--kind","documents","--recursive","--limit","0")[-1]["count"]==9
assert call(*browse,"--kind","images","--recursive")[-1]["count"]==0
for bad in [("--kind","1"),("--limit","-1"),("--limit","1000001"),("--demo",),
            ("--expected","A"*63),("--path","a","--path","b"),("--device",str(uuid.uuid4()))]:
    call(*browse,*bad,code=2)
call(*browse,"--expected","0"*64,code=1)
call(*browse,"--path","../folder",code=1)
call("index","--demo",code=2)
old=call("index","--demo","--checkpoint","16","--to",BASE,code=3)[0]["saved"]
previous,_=check(old)
assert previous!=path and old["origin"]["historical"] and old["totals"]["files"]==5
assert call("browse","--index",previous,"--recursive",code=3)[-1]["count"]==8
gaps=call("index","--image",ROOT/"artifacts/sample/Gaps.apfs","--to",BASE,code=3)[0]["saved"]
partial,_=check(gaps)
assert gaps["origin"]["partial"] and gaps["totals"]["gapFolders"]==1
assert call("browse","--index",partial,"--kind","gaps","--recursive",code=3)[-1]["count"]==1
extra=identity_checks()
assert set(BASE.iterdir())=={path,previous,partial}|extra
assert hashlib.sha256(path.read_bytes()).hexdigest()==info["sha256"]
print("PASS  independent framing and SHA-256, offline filters, strict inputs, historic and partial listings")
print("PASS  v1 compatibility, v2 readable notices and conflicts in text and JSON, resealed unknown version refused")
