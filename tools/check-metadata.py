"""Read-only inode metadata. Cross-check the JSON with independent timestamp and path expectations."""
from pathlib import Path
from datetime import datetime, timezone
import hashlib
import json
import struct
import subprocess as sp
import sys

if not __debug__:raise ValueError("Run without optimizations")
ROOT=Path(__file__).resolve().parents[1]
BIN=Path(sys.argv[1]).resolve() if len(sys.argv)>1 else ROOT/"src/Cli/bin/Release/net10.0-windows/apfs.exe"
SOURCE=ROOT/"artifacts/sample/Metadata.apfs"
def run(*args,exit=0,src=SOURCE,command="stat"):
    p=sp.run([BIN,command,"--image",src,*args,"--json","--quiet"],cwd=ROOT,timeout=60,
             capture_output=True,stdin=sp.DEVNULL,creationflags=sp.CREATE_NO_WINDOW)
    if p.returncode!=exit:raise ValueError(f"{args} expected {exit}, got {p.returncode} {p.stderr[:200]}")
    if exit in (1,2) and p.stdout:raise ValueError("Unexpected data after input rejection")
    return [json.loads(line) for line in p.stdout.splitlines()]

data=SOURCE.read_bytes()
assert hashlib.sha256(data).hexdigest()=="30551a94d9b85029301c85797088d26a024fd929a9c79bad10f67511d48e59fa"
entry,*names=run("--path","拍摄/母片.raw")
meta=entry["inode"]
assert entry["originalPath"]=="/拍摄/母片.raw" and entry["path"]=="\\拍摄\\母片.raw"
assert entry["visibleNames"]==3 and entry["pathsShown"]==3 and not entry["truncated"] and not entry["linkCountDiffers"]
assert {i["originalPath"] for i in names}=={"/拍摄/母片.raw","/精选/入选.raw","/原片.raw"}
assert all(i["objectId"]==61 and i["type"]=="fileName" for i in names)
assert [i["path"] for i in names if i["selected"]]==[entry["path"]]
assert (meta["owner"],meta["group"],meta["permissions"],meta["modeOctal"],meta["writeGeneration"])==(501,20,"0644","100644",0x89abcdef)
assert meta["linkCount"]==3 and meta["childCount"] is None
prefix=struct.pack("<QQ",30,61)
assert data.count(prefix)==1
offset=data.index(prefix)+16
for n,key in enumerate(("created","modified","changed","accessed")):
    value=struct.unpack_from("<Q",data,offset+n*8)[0]
    sec,sub=divmod(value,10**9)
    stamp=datetime.fromtimestamp(sec,tz=timezone.utc).strftime("%Y-%m-%dT%H:%M:%S")+f".{sub:09d}Z"
    assert meta[key]["utc"]==stamp and meta[key]["rawHex"]==f"{value:016X}"
assert run()[0]["inode"]["childCount"]==6 and run()[0]["inode"]["linkCount"] is None
assert run("--path","无时间.txt")[0]["inode"]["accessed"]["utc"] is None
special=run("--path","观察.txt",exit=3)[0]
assert special["inode"]["created"]["utc"]=="1969-12-31T23:59:59.999999999Z" and special["linkCountDiffers"]
assert run("--path","相同内容.raw")[0]["objectId"]==62
clipped=run("--path","原片.raw","--limit","1")
assert len(clipped)==2 and clipped[0]["truncated"]
assert len(run("--path","原片.raw","--limit","0"))==1
tree=run("--recursive",command="tree")
assert tree[0]["stats"]["multiNameFiles"]==1 and tree[0]["stats"]["distinctVisibleFiles"]==4
assert len([i for i in tree[1:] if i["visibleNames"]==3 and i["linkCount"]==3])==3
run("--path","..",exit=1)
run("--path","a","--path","b",exit=2)
run("--limit","1000001",exit=2)
assert data==SOURCE.read_bytes()
print("PASS  independent raw timestamp words, native fields, name sets, warning, summary, truncation and input gates")

identity=SOURCE.with_name("IdentityWarnings.apfs")
fingerprint="51395429e282de3553735f0c9b3129300012a6e47080a1941d560defeeaef4b8"
assert hashlib.sha256(identity.read_bytes()).hexdigest()==fingerprint
catalog,*rows=run("--recursive",src=identity,command="tree",exit=3)
assert len(rows)==9 and catalog["stats"]["unavailable"]==2
names={r["path"].replace("\\","/"):r for r in rows}
for path in ["/冲突甲.txt","/受影响/冲突乙.txt"]:
    row=names[path]
    assert not row["readable"] and row["objectId"]==0 and row["kind"]=="Ambiguous"
    assert not row["attributes"] and "冲突" in row["status"]
    run("--path",path,src=identity,command="hash",exit=1)
for path,body in [("/待核对.txt",b"review-root\n"),("/受影响/导入/单向警告.txt",b"review-nested\n")]:
    node,*others=run("--path",path,src=identity,exit=3)
    assert node["readable"] and not node["problem"] and "父目录" in node["identityNotice"]
    assert names[path]["identityNotice"]==others[0]["identityNotice"]==node["identityNotice"]
    item,=run("--path",path,src=identity,command="hash",exit=3)
    assert item["identityNotice"]==node["identityNotice"] and item["same"]
    assert item["first"]==item["second"]==hashlib.sha256(body).hexdigest()
assert {p for p,r in names.items() if r["readable"] and not r["identityNotice"]}=={"/受影响/正常同级.txt","/正常/可读.txt"}
assert hashlib.sha256(identity.read_bytes()).hexdigest()==fingerprint
print("PASS  directory identity warnings in stat, paths, tree and hash; conflicting paths unavailable")
