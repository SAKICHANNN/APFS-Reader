"""Path selection on generated APFS images and their offline listings. No mounts."""
from hashlib import sha256
import json
from pathlib import Path
import runpy
import subprocess as sp
import sys
from types import SimpleNamespace
import uuid

if not __debug__:raise ValueError("Run with assertions enabled")
ROOT=Path(__file__).resolve().parents[1]
BIN=Path(sys.argv[1]).resolve() if len(sys.argv)>1 else ROOT/"src/Cli/bin/Release/net10.0-windows/apfs.exe"
S=SimpleNamespace(**runpy.run_path(str(ROOT/"tools/sample.py")))
BASE=ROOT/"artifacts"/"lookup-check"/uuid.uuid4().hex
assert BASE.parent.resolve()==BASE.parent
BASE.mkdir(parents=True,exist_ok=False)
assert BASE.resolve()==BASE
IMAGE=BASE/"lookup.apfs"
LIVE=("--image",IMAGE)
DATA={}

def write(path,data):
    with path.open("xb") as out:out.write(data)

def fixture():
    disk=S.build()
    records=[S.inode(2,1,4)]
    def store(block,data):
        assert 0<len(data)<=S.BS
        disk[block*S.BS:(block+1)*S.BS]=data.ljust(S.BS,b"\0")
    folders=[(30,"Album"),(31,"album"),(32,"Folder")]
    for oid,name in folders:
        records.extend((S.entry(2,oid,name,4),S.inode(oid,2,4)))
    names=["A.jpg","a.jpg","a~29.jpg","CON.txt","_CON.txt","a:b","a~003Ab",
           "é","e\u0301","end.","end~002E",r"Folder\Item","Only.txt","a?b","欢迎使用.txt"]
    files=[(2,name) for name in names]+[(30,"Image"),(31,"Image"),(32,"Item")]
    for oid,(parent,name) in enumerate(files,40):
        data=DATA[oid]=f"synthetic payload {oid}\n".encode()
        block=130 if name=="欢迎使用.txt" else 300+oid
        records.extend((S.entry(parent,oid,name,8),S.inode(oid,parent,8,len(data)),S.run(oid,0,block,S.BS)))
        store(block,data)
    image=S.timeline(S.application_demo(S.finish_image(records,store,len(files),len(folders),disk)))
    write(IMAGE,image)
    return sha256(image).hexdigest()

def call(command,*args,code=0,collision=False):
    result=sp.run([BIN,command,*args,"--json","--quiet"],cwd=BASE,stdin=sp.DEVNULL,
                  capture_output=True,timeout=60,creationflags=sp.CREATE_NO_WINDOW)
    error=result.stderr.decode("utf-8")
    assert result.returncode==code,(command,args,result.returncode,error[:500])
    if code in (1,2):assert error and not result.stdout
    if collision:assert "--path-mode virtual" in error and "--path-mode original" in error,error
    return [json.loads(line) for line in result.stdout.splitlines()]

digest=fixture()
tree=call("tree",*LIVE,"--recursive")
rows={item["originalPath"]:item for item in tree[1:]}
assert len(rows)==21 and rows["/A.jpg"]["path"]==r"\A.jpg"
assert rows["/a.jpg"]["path"]==r"\a~29.jpg" and rows["/a~29.jpg"]["objectId"]==42
saved=call("index",*LIVE,"--to",BASE)[0]["saved"]
index=Path(saved["path"])
assert index.parent==BASE and saved["origin"]["version"]==1
offline=("--index",index,"--expected",saved["sha256"])
for text in ["a.jpg","A.JPG","a~29.jpg","_CON.txt","a~003Ab","é","e\u0301","end~002E",
             "album/Image",r"Folder\Item"]:
    call("hash",*LIVE,"--path",text,code=2,collision=True)
    call("browse",*offline,"--path",text,code=2,collision=True)

for raw in ["/a.jpg","/A.jpg","/a~29.jpg","/CON.txt","/_CON.txt","/a:b","/a~003Ab",
            "/é","/e\u0301","/album/Image","/Album/Image","/Folder/Item",r"/Folder\Item"]:
    row=rows[raw]
    oid=row["objectId"]
    for mode,name in [("original",raw),("virtual",row["path"])]:
        choice=("--path",name,"--path-mode",mode)
        item,=call("hash",*LIVE,*choice)
        assert item["path"]==row["path"] and item["first"]==item["second"]==sha256(DATA[oid]).hexdigest()
        result=call("browse",*offline,*choice)[1]
        assert result["originalPath"]==raw and result["objectId"]==oid
print("PASS  collision refusal and exact paths across APFS and v1 index, both data hashes checked")

manifest=BASE/"reference.json"
data=DATA[55]
write(manifest,json.dumps([["Image",len(data),sha256(data).hexdigest(),"Image","copied"]]).encode())
output=BASE/"batch"
output.mkdir()
for command,extra in [
        ("tree",()),("stat",()),("tags",()),("verify-local",("--local",manifest)),
        ("verify",("--manifest",manifest,"--preview")),("candidates",("--manifest",manifest)),
        ("copy",("--path","only.TXT","--to",output)),("compare",("--path","only.TXT","--against",output))]:
    call(command,*LIVE,*extra,"--path","album",code=2,collision=True)
assert not list(output.iterdir())
diff=(*LIVE,"--from-checkpoint","16","--allow-partial","--hash-pair")
call("diff",*diff,"a.jpg",code=2,collision=True)
assert call("diff",*diff,"/欢迎使用.txt","--path-mode","original",code=3)[1]["item"]["hashes"]["same"]
for bad in [("--path-mode","original"),("--path","Only.txt","--path-mode","unknown"),
            ("--path","A.jpg","--path-mode","auto","--path-mode","virtual")]:
    call("tree",*LIVE,*bad,code=2)
call("hash",*LIVE,"--path","a.jpg","--path-mode","virtual",code=1)
call("stat",*LIVE,"--path","A.JPG","--path-mode","original",code=1)
assert call("stat",*LIVE,"--path","ONLY.TXT")[0]["objectId"]==52
assert call("tags",*LIVE,"--path","a~003Fb")[0]["objectId"]==53
assert call("browse",*offline,"--path","folder/item")[1]["objectId"]==57
batch=call("copy",*LIVE,"--path","/a.jpg","--path","/A.jpg","--path-mode","original","--to",output)[0]["result"]
assert batch["complete"] and batch["verifiedFiles"]==2
folder=Path(batch["folder"])
assert folder.parent==output and folder.resolve()==folder
for raw in ["/a.jpg","/A.jpg"]:
    name=rows[raw]["path"][1:]
    matches=list(folder.rglob(name))
    assert len(matches)==1 and matches[0].read_bytes()==DATA[rows[raw]["objectId"]]
    # Compare the saved bytes independently of whether Windows had to give
    # the name a suffix. A naming warning alone must never cause a new copy.
    renamed=name!=raw[1:]
    args=(*LIVE,"--path",raw,"--path-mode","original","--local",matches[0],"--read","--repeat")
    before=set(output.iterdir())
    plan,body,summary,selection=call("verify-local",*args,"--rows","all","--save","both","--to",output,code=3 if renamed else 0)
    assert plan["totals"]["nameReview"]==summary["totals"]["nameReview"]==int(renamed)
    assert summary["totals"]["attention"]==summary["totals"]["renamedPaths"]==int(renamed)
    assert body["rawPath"]==raw and body["path"]==rows[raw]["path"] and body["outcome"]=="Match"
    assert body["needsNameReview"]==body["pathRenamed"]==renamed and body["identityNotice"] is None
    assert summary["allVisibleMatch"] and summary["totals"]["different"]==0
    assert selection["files"]==0 and before==set(output.iterdir())
    other=rows["/A.jpg" if raw=="/a.jpg" else "/a.jpg"]
    swapped=next(folder.rglob(other["path"][1:]))
    result=call("verify-local",*LIVE,"--path",raw,"--path-mode","original","--local",swapped,"--read",code=4)
    assert result[1]["outcome"]=="Mismatch" and result[1]["pathRenamed"]==renamed
    assert result[-1]["totals"]["different"]==1 and not result[-1]["allVisibleMatch"]
print("PASS  both case-sensitive originals matched independently, swapped contents failed, names alone made no copies")
assert sha256(index.read_bytes()).hexdigest()==saved["sha256"] and sha256(IMAGE.read_bytes()).hexdigest()==digest
print("PASS  all path commands, version pair, batch refusal before output and exact two-file copy",BASE)
