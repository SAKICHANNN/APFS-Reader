"""Offline CLI integration tests. Only our fixed demo is mounted. No data on any real APFS volume is opened."""
import ctypes
import hashlib
import json
import subprocess as sp
import sys
import uuid
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
BIN = Path(sys.argv[1]).resolve() if len(sys.argv)>1 else ROOT / "src/Cli/bin/Release/net10.0-windows/apfs.exe"
OUTPUT = ROOT / "artifacts/cli-check"
OUTPUT.mkdir(exist_ok=True)
FIX = ROOT / "artifacts/fixtures"
DEMO = BIN.parent / "Demo.apfs"
if not DEMO.exists(): DEMO=BIN.parent/"runtime/Demo.apfs"
assert hashlib.sha256(DEMO.read_bytes()).hexdigest() == "f66c3127dc608c90241feaf477c80bb14ba52d1668c42ede1a6e1c2adabb26d7"

def call(*args, code=0):
    result = sp.run([str(BIN), *args, "--json", "--quiet"], cwd=OUTPUT, input=b"\r\n",
                    capture_output=True, timeout=60, creationflags=sp.CREATE_NO_WINDOW)
    assert result.returncode == code, (args, result.returncode, result.stderr.decode("utf-8","replace"))
    return [json.loads(x) for x in result.stdout.splitlines()]

inventory = call("list")[0]
assert inventory["type"] == "devices" and isinstance(inventory["skipped"], list)
assert all(set(r) == {"diskNumber", "partitionNumber", "reason", "description"} and
           isinstance(r["reason"], str) and r["description"] for r in inventory["skipped"])
assert all("hardwareToken" not in row and "serialNumber" not in row for row in inventory["devices"])
health=call("check")[0]["result"]
assert health["passed"] and health["bytes"]==30659 and health["files"]==11
assert health["contentFingerprint"]=="1fcb61514cd5acff6275911f7c0e245cacfbbf7dddcf0ca8c6559b3300a75f02"
assert {v["name"] for v in health["decoders"] if v["passed"]}=={"Zlib","ADC","XZ","Bzip2","LZVN","LZFSE","LZBITMAP"}
assert call("inspect","--demo")[0]["selected"]==20
diff=["diff","--demo","--from-checkpoint","16"]
summary=call(*diff,code=3)
assert len(summary)==1 and summary[0]["reference"]["historical"] and not summary[0]["checkedFiles"]
assert summary[0]["totals"]["count"]==17 and summary[0]["totals"]["changedFields"]==2
assert len(call(*diff,"--rows","attention",code=3))==14
assert len(call(*diff,"--rows","current",code=3))==10
assert len(call(*diff,"--rows","reference",code=3))==3
assert len(call(*diff,"--find","海岸",code=3))==2
assert call("diff","--demo",code=2)==[]
assert call(*diff,"--from-volume",code=2)==[]
assert call(*diff,"--rows","new",code=2)==[]
assert call(*diff,"--hash-pair","旅行手记/行程表.csv",code=2)==[]
assert call(*diff,"--hash-pair","旅行手记","--allow-partial",code=2)==[]
assert call(*diff,"--hash-pair","旅行手记/行程表.csv","--allow-partial",code=3)[1]["item"]["hashes"]["same"]
details=call(*diff,"--hash-pair","旅行手记/海岸日记.txt","--allow-partial","--rows","fields","--report",OUTPUT,code=4)
assert len(details)==5 and details[0]["differentFiles"]==1 and not details[1]["item"]["hashes"]["same"]
report=details[-1]["saved"]
data=Path(report["path"]).read_bytes()
assert hashlib.sha256(data).hexdigest()==report["sha256"] and len(data)==report["length"]
lines=[json.loads(line) for line in data.splitlines()]
assert len(lines)==19 and lines[0]["items"]==17 and lines[-1]["checkedFiles"]==1
assert lines[0]["type"]=="versionsBegin" and lines[-1]["type"]=="versionsEnd"
assert sum(bool(x["hashes"]) for x in lines[1:-1])==1 and lines[-1]["differentFiles"]==1
assert [x["hashes"] for x in lines[1:-1] if x["hashes"]]==[details[1]["item"]["hashes"]]
print("PASS  checkpoint diff, explicit rereads, scoped rows and independently hashed complete report")
assert call("image-check","--demo")[0]["result"]["storedSha256"]==hashlib.sha256(DEMO.read_bytes()).hexdigest()
sparse=ROOT/"artifacts"/"sparse-cases"
timeline=hashlib.sha256(DEMO.read_bytes()).hexdigest()
for bundle in (False,True):
    suffix=".sparsebundle" if bundle else ".sparseimage"
    path=sparse/("Timeline"+suffix)
    stored="f24a2c40550e710a537c230908706c60fd16af40eb7df45e4c6e41c41d0ea50a" if bundle \
            else hashlib.sha256(path.read_bytes()).hexdigest()
    header=call("inspect","--image",path)[0]
    layout=header["sparseInfo"]
    assert header["selected"]==20 and layout["directory"]==bundle and layout["suppliedBands"]==8
    assert layout["logicalBytes"]==4194304 and layout["absentBytes"]==3670016 and layout["hasBackup"]==bundle
    assert layout["shortTailBytes"]==(212480 if bundle else 0)
    v=call("image-check","--image",path,"--expected",stored,"--logical",timeline.upper())[0]
    assert v["result"]["sparse"]==layout and v["storedMatches"] and v["logicalMatches"]
    assert v["storedScope"]==("bundle-components-v1" if bundle else "file")
    wrong=call("image-check","--image",path,"--expected",timeline,"--logical",stored,code=4)[0]
    assert not wrong["storedMatches"] and not wrong["logicalMatches"]
    assert call("hash","--image",path,"--path","旅行手记/海岸日记.txt")[0]["first"]==\
        "da1c6af1650118ffe4606fc3a6708d1107f7df3bf402cd1b5e9d3ee796a27577"
    assert len(call("inspect","--image",sparse/("Dual"+suffix))[0]["partitions"])==2
print("PASS  SPARSEIMAGE and SPARSEBUNDLE, typed scope, packed, component and logical digests, GPT and APFS")
dmg=ROOT/"artifacts/udif-tests/test.dmg"
packed="2f2dd76cc552082824d42823d076c0d01924ebdb2e0dc5a0a6e5280a17a14613"
logical="a82709e4983e2aa5b51f83dc4de78236a01a225c9df1fe3c376f5b210f8e1a9e"
assert call("inspect","--image",dmg)[0]["imageInfo"]["tables"]==7
img=call("image-check","--image",dmg,"--expected",packed,"--logical",logical.upper())[0]
assert img["storedMatches"] and img["logicalMatches"] and img["result"]["logicalBytesWithCrc"]==460288
assert call("image-check","--image",dmg,"--logical",packed,code=4)[0]["logicalMatches"] is False
assert call("image-check","--image",dmg,"--expected",logical,code=4)[0]["storedMatches"] is False
assert call("image-check","--device",str(uuid.uuid4()),code=2)==[]
assert call("image-check","--demo","--logical","0"*65,code=2)==[]
assert call("image-check","--demo","--partition","1",code=2)==[]
assert call("hash","--image",dmg,"--path","README.md")[0]["first"]==\
       "ff366805e19cc3d7267aad3345abf545db805c00cb202387b0c3099885fb4cdb"
dmgcopy=call("copy","--image",dmg,"--path","README.md","--attributes","--to",OUTPUT)[0]["result"]
assert dmgcopy["verifiedAttributes"]==1 and dmgcopy["verifiedFiles"]==1 and dmgcopy["complete"]
assert call("audit","--folder",dmgcopy["folder"],"--expected",dmgcopy["manifestSha256"])[-1]["result"]["complete"]
print("PASS  APFS DMG, separate packed and logical checks, attribute export, pinned offline audit")
assert call("inspect","--demo")[0]["space"]["plan"]["maximumBytes"]==16384
space_demo=call("space","--demo")[0]["result"]
assert space_demo["consistent"] and space_demo["freeIndexBlocks"]==0
# Keep the aggregate count intact. Only the current volume header is now marked free.
def index_sample():
    data=bytearray(DEMO.read_bytes())
    pos=81*4096
    for block,allocated in ((22,True),(900,False)):
        byte=pos+block//8
        bit=1<<(block%8)
        assert bool(data[byte]&bit) == allocated
        data[byte]^=bit
    path=OUTPUT/("index-conflict-"+uuid.uuid4().hex+".apfs")
    with path.open("xb") as out:out.write(data)
    return path
index_conflict=index_sample()
issue=call("space","--image",index_conflict,code=4)[0]["result"]
assert issue["complete"] and not issue["consistent"] and issue["countedFreeBytes"]==issue["reportedFreeBytes"]
assert issue["freeIndexBlocks"]==1 and issue["freeReservedBlocks"]==issue["blockedStreams"]==0
checked=call("tree","--image",index_conflict,"--check-space","--recursive",code=3)
assert checked[0]["result"]==issue and checked[1]["stats"]["readableFiles"]==11
assert all(x["allocation"]!="Conflict" for x in checked[2:])
print("PASS  a free index block is distinct from a blocked stream, partial output with unchanged totals")
assert call("space","--image",FIX/"case_sensitive.img")[0]["result"]["countedFreeBytes"]==3354624
assert call("space","--image",FIX/"corrupt.img",code=3)[0]["historical"]
assert call("space","--image",FIX/"jhfs_converted.img",code=4)[0]["supported"] is False
assert call("mount","--image",FIX/"jhfs_converted.img","--allow-partial","--check-space",code=4)[0]["supported"] is False
assert call("inspect","--demo","--check-space",code=2)==[]
badspace=ROOT/"artifacts/sample/AllocationConflicts.apfs"
badcheck=call("space","--image",badspace,code=4)[0]["result"]
assert not badcheck["consistent"] and badcheck["complete"] and badcheck["blockedFiles"]==4
tree=call("tree","--image",badspace,"--check-space","--recursive",code=3)
assert tree[1]["stats"]["readableFiles"]==7
assert {r["path"].split("\\")[-1] for r in tree[2:] if r["allocation"]=="Conflict"}==\
       {"欢迎使用.txt","分段数据.bin","稀疏数据.bin","外部压缩.txt"}
assert call("hash","--image",badspace,"--check-space","--path","欢迎使用.txt",code=1)==[tree[0]]
assert call("hash","--image",badspace,"--check-space","--path","读取测试/内联压缩.txt",code=3)[-1]["same"]
saved_good=call("copy","--image",badspace,"--check-space","--path","旅行手记","--allow-partial","--to",OUTPUT,code=3)[-1]["result"]
assert saved_good["verifiedFiles"]==3
assert call("audit","--folder",saved_good["folder"],code=3)[-1]["result"]["partial"]
print("PASS  space metadata check, isolated conflicts, blocked reads and partial copy history")
dual=ROOT/"artifacts/sample/Dual.img"
assert len(call("inspect","--image",dual)[0]["partitions"])==2
assert call("image-check","--image",dual)[0]["result"]["logicalSha256"]==hashlib.sha256(dual.read_bytes()).hexdigest()
assert call("tree","--image",dual,code=2)==[]
hashes=[call("hash","--image",dual,"--partition",str(n),"--path","欢迎使用.txt")[0]["first"] for n in (1,2)]
assert hashes[0]!=hashes[1]
multi=ROOT/"artifacts/sample/Volumes.apfs"
volumes=call("inspect","--image",multi)
assert len(volumes)==3
assert call("tree","--image",multi,code=2)==[]
assert len(call("tree","--image",multi,"--volume",volumes[2]["uuid"]))==2
views=call("tree","--image",ROOT/"artifacts/sample/References.apfs","--volume",volumes[2]["uuid"])
assert views[0]["allocations"]["matched"]==3 and views[0]["allocations"]["shared"]==2
assert {item["allocation"] for item in views[1:]}=={"NoExternalData","Shared","Matched"}
assert [a["allocation"] for item in views[1:] for a in item["attributes"]]==["Matched"]
assert call("inspect","--image",FIX/"corrupt.img",code=3)[0]["historical"]
snapshots=call("inspect","--image",FIX/"snapshot.img","--snapshots")
assert len(snapshots)==514
latest=str(next(r["xid"] for r in snapshots if r.get("name")=="Snapshot 511"))
pair=["diff","--image",FIX/"snapshot.img","--snapshot","4"]
assert call(*pair,"--from-volume","--rows","current")[1]["current"]["path"]=="\\file"
assert call(*pair,"--from-snapshot","4",code=2)==[]
first_last=call(*pair,"--from-snapshot",latest,"--hash-pair","file",code=4)
assert first_last[1]["item"]["hashes"]["currentSha256"]==hashlib.sha256(b"Snapshot 0\n").hexdigest()
assert first_last[1]["item"]["hashes"]["referenceSha256"]==hashlib.sha256(b"Snapshot 511\n").hexdigest()
assert call("hash","--image",FIX/"snapshot.img","--snapshot","4","--path","file")[0]["first"] == \
       hashlib.sha256(b"Snapshot 0\n").hexdigest()
assert call("hash","--demo","--path","欢迎使用.txt","--expected","0"*64,code=4)[0]["expectedMatches"] is False
welcome=call("hash","--demo","--path","欢迎使用.txt")[0]
manifest=OUTPUT/("sums-"+uuid.uuid4().hex+".txt")
with manifest.open("xb") as stream:
    stream.write((welcome["first"]+"  欢迎使用.txt\n").encode("utf-8"))
fingerprint=hashlib.sha256(manifest.read_bytes()).hexdigest()
check=["verify","--demo","--manifest",manifest,"--path","\\"]
preview=call(*check,"--preview",code=3)
assert preview[1]["outcome"]=="Pending" and not preview[2]["allMatched"] and preview[2]["totals"]["compared"]==0
confirmed=call(*check,"--expected",fingerprint,"--repeat")
assert confirmed[0]["pinned"] and confirmed[1]["first"]==confirmed[1]["second"]==welcome["first"] and confirmed[2]["allMatched"]
report=call(*check,"--report",OUTPUT)[-1]["saved"]
assert report["items"]==1 and hashlib.sha256(Path(report["path"]).read_bytes()).hexdigest()==report["sha256"]
assert json.loads(Path(report["path"]).read_text(encoding="utf-8").splitlines()[-1])["allMatched"]
assert call(*check,"--expected","1"*64,code=1)==[]
assert call(*check,"--preview","--repeat",code=2)==[]
assert call("verify","--demo","--manifest",manifest,code=2)==[]
assert call("verify","--demo","--manifest",manifest,"--path","旅行手记",code=3)[1]["outcome"]=="Missing"
assert call("verify","--image",FIX/"corrupt.img","--manifest",manifest,"--path","\\",code=2)==[]
assert call("verify","--image",FIX/"corrupt.img","--manifest",manifest,"--path","\\","--preview",code=3)[0]["historical"]
print("PASS  manifest preview, repeat comparison, exact roots, fingerprint and partial view gates")
isolated=OUTPUT/("isolated-"+uuid.uuid4().hex+".json")
gap=ROOT/"artifacts/sample/Gaps.apfs"
payloads=[]
for number,filename in [(101,"相片/B.txt"),(102,"相片/C.txt"),(106,"相片/G.txt")]:
    data=f"payload {number}\n".encode()
    payloads.append([filename,len(data),hashlib.sha256(data).hexdigest(),filename,"copied"])
with isolated.open("x",encoding="utf-8") as stream:
    json.dump(payloads,stream,ensure_ascii=False)
trusted=hashlib.sha256(isolated.read_bytes()).hexdigest()
base=["--image",gap,"--manifest",isolated,"--path","\\"]
regular=call("verify",*base,"--preview",code=3)
assert regular[0]["plan"]["candidates"]==2 and regular[0]["plan"]["missing"]==3 and regular[3]["candidateExcluded"]
propose=["candidates",*base]
candidates=call(*propose,code=3)
assert candidates[0]["selected"]==2 and candidates[0]["bytes"]==24 and candidates[-1]["pending"]==2
assert all(e["first"] is None and e["directoryOutcome"]=="Missing" for e in candidates[1:-1])
read=["--read","--expected",trusted,"--allow-partial"]
for bad in [["--read"],["--read","--expected",trusted],["--to",OUTPUT],["--preview",*read],
            ["--items","2-1"],["--items","1,1"],["--items","0"],["--items","1-2,2-3"],["--items","3"]]:
    assert call(*propose,*bad,code=2)==[]
assert call(*propose,"--expected","0"*64,code=1)==[]
one=call(*propose,*read,"--items","2","--report",OUTPUT,code=3)
assert one[0]["selected"]==1 and one[1]["first"]==one[1]["second"]==payloads[1][2]
assert one[-2]["allMatched"] and one[-2]["batch"] is None
isolated_report=Path(one[-1]["saved"]["path"])
assert hashlib.sha256(isolated_report.read_bytes()).hexdigest()==one[-1]["saved"]["sha256"]
evidence=[json.loads(line) for line in isolated_report.read_bytes().splitlines()]
assert evidence[0]["referenceCount"]==3 and evidence[0]["items"]==1 and evidence[1]["expected"]["number"]==2
assert evidence[-1]["type"]=="independentEnd" and evidence[-1]["matches"]==1
outcome=call(*propose,*read,"--items","1-2","--to",OUTPUT,code=3)
saved=outcome[-1]["batch"]
assert outcome[-1]["allMatched"] and saved["verified"]==2 and saved["verifiedBytes"]==24
assert (Path(saved["folder"])/"文件"/outcome[1]["savedName"]).read_bytes()==b"payload 101\n"
inspected=call("audit","--folder",saved["folder"],"--expected",saved["manifestSha256"],code=3)[-1]
assert inspected["result"]["independentManifest"]==trusted and inspected["result"]["complete"]
print("PASS  independent subset CLI, no implicit reads, manifest gates, exact range, report and isolated audit")
assert len(call("tree","--demo","--recursive"))==16
assert len(call("tree","--demo","--recursive","--find","海岸"))==2
mac=FIX/"case_sensitive.img"
resource=call("tree","--image",mac,"--path","dir/resourcefork")[1]["attributes"]
assert any(x["name"]=="com.apple.ResourceFork" and x["length"]==19 for x in resource)
assert call("hash","--image",mac,"--path","dir/resourcefork","--attribute","com.apple.ResourceFork")[0]["first"]==\
       hashlib.sha256(b"Resource fork data\n").hexdigest()
assert call("hash","--image",mac,"--path","dir/resourcefork","--attribute","unknown",code=2)==[]
custom=call("copy","--image",mac,"--path","dir/xattr-large","--attributes","--to",OUTPUT)[0]["result"]
assert custom["verifiedAttributes"]>0 and custom["verifiedFiles"]==1 and custom["complete"]
assert hashlib.sha256(Path(custom["manifest"]).read_bytes()).hexdigest()==custom["manifestSha256"]
assert call("audit","--folder",custom["folder"],"--expected",custom["manifestSha256"])[-1]["result"]["pinned"]
assert call("audit","--folder",custom["folder"],"--expected","0"*64,code=1)==[]
assert call("audit","--folder",custom["folder"],"--demo",code=2)==[]
reference=call("copy","--demo","--path","欢迎使用.txt","--to",OUTPUT)[0]["result"]
known=Path(reference["folder"])/"文件"/"欢迎使用.txt"
assert known.is_file()
local=["verify-local","--demo","--path","欢迎使用.txt","--local",known]
plan,entry,summary=call(*local,"--rows","all",code=3)
assert not plan["read"] and not summary["allVisibleMatch"] and summary["state"]=="Preview"
assert entry["localHash"] is None and entry["sourceHash"] is None and entry["outcome"]=="Pending"
checked=call(*local,"--rows","all","--read","--repeat","--report",OUTPUT)
assert checked[2]["allVisibleMatch"] and checked[2]["totals"]["matches"]==1 and checked[2]["repeat"]
assert all(checked[1][k]==welcome["first"] for k in ("localHash","localRepeat","sourceHash","sourceRepeat"))
stored=checked[-1]["saved"]
assert hashlib.sha256(Path(stored["path"]).read_bytes()).hexdigest()==stored["sha256"]
assert call(*local,"--read","--preview",code=2)==[]
assert call(*local,"--repeat",code=2)==[]
assert call(*local,"--rows","verified",code=2)==[]
assert call(*local,"--checkpoint","16","--read",code=2)==[]
assert call(*local,"--checkpoint","16","--read","--allow-partial",code=3)[-1]["limited"]
negative=OUTPUT/("changed-"+uuid.uuid4().hex+".txt")
with negative.open("xb") as stream:
    altered=bytearray(known.read_bytes())
    altered[-1]^=1
    stream.write(altered)
different=call(*local[:-1],negative,"--read","--rows","different",code=4)
assert different[1]["outcome"]=="Mismatch" and not different[-1]["allVisibleMatch"]
incomplete=call("verify-local","--demo","--path","\\","--local",known.parent,"--read","--rows","summary",code=3)
assert incomplete[-1]["totals"]["matches"]==1 and incomplete[-1]["totals"]["missing"]==14
for bad in (["--save","missing","--to",OUTPUT],["--read","--to",OUTPUT],["--read","--save","both"],
            ["--read","--save","unread","--to",OUTPUT],["--read","--attributes"]):
    assert call(*local,*bad,code=2)==[]
before=set(OUTPUT.iterdir())
empty_set=call(*local,"--read","--save","both","--to",OUTPUT)
assert empty_set[-1]["files"]==0 and before==set(OUTPUT.iterdir())
single=call(*local[:-1],negative,"--read","--save","different","--to",OUTPUT,code=4)
assert single[-2]["files"]==1 and single[-1]["type"]=="localCopy"
subset=single[-1]["result"]
assert subset["complete"] and subset["verifiedFiles"]==1 and negative.read_bytes()!=known.read_bytes()
assert (Path(subset["folder"])/"文件"/known.name).read_bytes()==known.read_bytes()
assert call("audit","--folder",subset["folder"],"--expected",subset["manifestSha256"])[-1]["result"]["complete"]
folder=["verify-local","--demo","--path","\\","--local",known.parent,"--read","--rows","summary","--save","missing","--to"]
assert call(*folder,known.parent,code=1)[-1]["type"]=="localSelection"
assert list(known.parent.iterdir())==[known]
subset=call(*folder,OUTPUT,"--attributes",code=3)
assert subset[-2]["files"]==10 and subset[-1]["result"]["complete"] and subset[-1]["result"]["verifiedFiles"]==10
assert not (Path(subset[-1]["result"]["folder"])/"文件"/known.name).exists()
print("PASS  ordinary APFS copy subset, out-of-tree destination, empty selection, changed input, audit and original exit codes")
assert hashlib.sha256(known.read_bytes()).hexdigest()==welcome["first"]
print("PASS  verify-local explicit preview, equal size changed data, visible scope, SHA-256 output, history and status gates")
against=["--against",reference["folder"],"--expected",reference["manifestSha256"]]
assert call("compare","--demo","--path","欢迎使用.txt",*against)[0]["review"]["matchedFiles"]==1
assert call("compare","--demo","--path","\\",*against,code=3)[0]["remaining"]["files"]==10
assert call("compare","--demo","--path","\\","--against",custom["folder"],code=1)==[]
assert call("copy","--demo","--path","\\","--to",OUTPUT,"--expected","0"*64,code=2)==[]
assert len(call("copy","--demo","--path","欢迎使用.txt","--to",OUTPUT,*against))==1
patch=call("copy","--demo","--path","\\","--to",OUTPUT,*against)[-1]["result"]
assert patch["verifiedFiles"]==10 and patch["comparison"]["matchedFiles"]==1
assert call("audit","--folder",patch["folder"])[-1]["result"]["previousReceipt"]==reference["manifestSha256"]
assert call("hash","--demo","--path","../invalid",code=1)==[]
assert call("mount","--demo","--drive","C",code=2)==[]
assert call("mount","--image",FIX/"corrupt.img",code=1)==[]
assert call("hash","--device","3","--path","never",code=2)==[]
assert call("copy","--demo","--path","旅行手记","--to",OUTPUT)[0]["result"]["verified"]==3
drive=call("mount","--demo")
assert drive[0]["readOnly"] is True and drive[1]["type"]=="unmounted" and not drive[1]["lost"]
checked=call("mount","--demo","--check-space")
assert checked[0]["result"]["consistent"] and checked[1]["readOnly"] and not checked[2]["lost"]
query=ctypes.WinDLL("kernel32",use_last_error=True).QueryDosDeviceW
query.argtypes=[ctypes.c_wchar_p,ctypes.c_wchar_p,ctypes.c_uint32]
query.restype=ctypes.c_uint32
def free(letter):
    path=ctypes.create_unicode_buffer(32768)
    return not query(letter+":",path,len(path)) and ctypes.get_last_error()==2

right,left=[x for x in "RSTUVWXYZQPONMLKJIHGFED" if free(x)][:2]
dual=["mount","--demo","--reference-drive",right.lower()+":"]
assert call(*dual,code=2)==[]
assert call("mount","--demo","--from-checkpoint","16",code=2)==[]
assert call(*dual,"--from-volume",code=2)==[]
dual.extend(["--from-checkpoint","16"])
assert call(*dual,code=1)==[]
assert call(*dual,"--drive",right,code=2)==[]
assert call(*dual,"--check-space","--allow-partial",code=2)==[]
assert call(*dual,"--drive","C","--allow-partial",code=2)==[]
assert call(*dual,"--from-snapshot","2x","--allow-partial",code=2)==[]
for override in ([],["--drive",left]):
    mounted,stopped=call(*dual,"--allow-partial",*override)
    assert mounted["type"]=="mounted" and mounted["readOnly"] and mounted["limited"]
    assert mounted["root"]==left+":\\" and mounted["referenceRoot"]==right+":\\"
    assert mounted["current"]["checkpoint"]==20 and mounted["reference"]["checkpoint"]==16
    assert stopped["type"]=="unmounted" and not stopped["lost"] and not stopped["errors"]
    for key in ["reads","bytesRead","errors"]:
        assert stopped[key]==stopped["current"][key]+stopped["reference"][key]
    assert free(left) and free(right)
print("PASS  CLI discovery, inspect, snapshots, wrong digest, tree, filtering, denied paths, verified copy and single/dual mounts")
