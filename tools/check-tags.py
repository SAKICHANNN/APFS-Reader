"""Read-only CLI tests. Prepare sample.py, scenarios.py and finder-tags-fixtures.py first."""
from hashlib import sha256
import json
from pathlib import Path
import signal
import subprocess as sp
import sys

if not __debug__:raise ValueError("Run without optimizations")
ROOT=Path(__file__).resolve().parents[1]
BIN=Path(sys.argv[1]).resolve() if len(sys.argv)>1 else ROOT/"src/Cli/bin/Release/net10.0-windows/apfs.exe"
SAMPLE=ROOT/"artifacts/sample"
CLEAN=SAMPLE/"FinderTagsClean.apfs"
BAD=SAMPLE/"FinderTags.apfs"
WIDE=SAMPLE/"Crowded.apfs"
ALIASES=SAMPLE/"Adversarial.apfs"
DEMO=SAMPLE/"Demo.apfs"
PINS={
    CLEAN:"c5dacb8f9d1399d5b54a1d2d7d056d739a4606b3ce9f93248494310475aefb16",
    BAD:"70bbca3d5eea381d307bd7458f97265c086ba491f6dab5b53f143b079e34e959",
    WIDE:"ebb8d54d0f4d81abc723a2e33dcdb0364add157c557f9a4efab4e6e2e79b90c5",
    ALIASES:"7ffd23a4348f745b4e8c89186e335bef5e4db28c5204b135fb2499258bfdf8c5",
    DEMO:"38cc626f9ba930c3f5609b228ae6dccd7edbf317608b65c00aa0d863ce8aa679"
}

def validate():
    for path,digest in PINS.items():
        assert path.resolve()==path and path.stat().st_size<20*1024*1024
        assert sha256(path.read_bytes()).hexdigest()==digest,path

def run(*args,src=CLEAN,code=0,text=False):
    source=["--demo"] if src is None else ["--image",src]
    flags=["--quiet"] if text else ["--quiet","--json"]
    p=sp.run([BIN,"tags",*source,*args,*flags],cwd=ROOT,timeout=60,
             stdin=sp.DEVNULL,capture_output=True,creationflags=sp.CREATE_NO_WINDOW)
    error=p.stderr.decode("utf-8")
    if p.returncode!=code:
        raise ValueError(f"{str(args)[:160]} expected {code}, got {p.returncode} {error[:300]}")
    out=p.stdout.decode("utf-8")
    if code in (1,2):
        assert not out and error
        return error
    if text:return out
    if "--check-space" in args:
        return [json.loads(line) for line in out.splitlines()]
    assert len(out.splitlines())==1 and "\u202e" not in out
    return json.loads(out)

def interrupt():
    # Only this helper and its own child share a hidden console. Break is
    # targeted to the fresh child group, never the parent or group zero.
    with sp.Popen([BIN,"tags","--image",WIDE,"--path","/","--json"],cwd=ROOT,
                  stdin=sp.DEVNULL,stdout=sp.PIPE,stderr=sp.PIPE,creationflags=sp.CREATE_NEW_PROCESS_GROUP) as child:
        assert child.stderr.readline() and child.poll() is None and child.pid>0
        child.send_signal(signal.CTRL_BREAK_EVENT)
        out,err=child.communicate(timeout=30)
        assert child.returncode==130 and not out and "取消" in err.decode("utf-8")

validate()
if sys.argv[2:]==["--interrupt"]:
    interrupt()
    sys.exit(0)
if len(sys.argv)>2:raise ValueError("Optional argument: path to apfs.exe")

volume="15f1069c-a7a1-4a8d-87a2-e35d22626d64"
expected=[
    ("精选",6,"Red"),("待修",5,"Yellow"),("北海道 🌊",4,"Blue"),("归档",0,"None"),
    ("e\u0301",None,"Unspecified"),("蓝色",None,"Unspecified"),("自定义",9,"Unknown")
]
selected=run("--path","精选.CR3","--volume",volume,"--partition","1","--checkpoint","20")
assert selected["type"]=="tags" and selected["volume"]==volume and selected["volumeXid"]==20
assert selected["originalPath"]=="/精选.CR3" and selected["path"]=="\\精选.CR3" and selected["objectId"]==40
assert selected["kind"]=="File" and not selected["historical"] and not selected["partial"]
assert selected["attribute"]=="com.apple.metadata:_kMDItemUserTags" and selected["attributeBytes"]==121
assert selected["readPasses"]==2 and selected["state"]=="present" and selected["count"]==7
assert selected["colorSource"]=="attributeSuffix"
assert selected["tags"]==[dict(name=name,raw=name+("" if n is None else "\n"+str(n)),colorCode=n,color=color)
                          for name,n,color in expected]
assert run("--path","导出.TIF")["tags"]==selected["tags"]
assert run("--path","上限.txt")["attributeBytes"]==65536
folder=run("--path","拍摄")
assert folder["kind"]=="Folder" and folder["count"]==1 and folder["tags"][0]["raw"]=="胶片\n3"
assert [t["name"] for t in run("--path","拍摄/样片.NEF")["tags"]]==["待选","原片/北","..\\旁片","待选"]
empty=run("--path","空列表.txt")
assert empty["state"]=="empty" and empty["count"]==0 and empty["tags"]==[] and empty["readPasses"]==2
for src,name in [(CLEAN,"无标签.JPG"),(CLEAN,"/"),(DEMO,"欢迎使用.txt"),(None,"欢迎使用.txt")]:
    missing=run("--path",name,src=src)
    assert missing["state"]=="absent" and missing["attributeBytes"] is None
    assert missing["tags"] is None and missing["count"] is None and missing["readPasses"]==0
print("PASS  Finder tag source selection, two reads, raw text, suffixes, directory, empty and absent")

assert "--allow-partial" in run("--path","精选.CR3",src=BAD,code=2)
limited=run("--path","精选.CR3","--allow-partial",src=BAD,code=3)
assert limited["partial"] and limited["tags"]==selected["tags"]
assert run("--path","无标签.JPG",src=BAD,code=3)["state"]=="absent"
assert run("--checkpoint","16","--path","欢迎使用.txt",src=None,code=3)["historical"]
space,tagged=run("--path","欢迎使用.txt","--check-space",src=None)
assert space["type"]=="space" and space["result"]["complete"] and tagged["state"]=="absent"
blocked,=run("--path","精选.CR3","--check-space",code=4)
assert blocked["type"]=="space" and not blocked["supported"]
for name in ("损坏","无数据","混合类型","异常颜色","异常方向"):
    assert "无法解析 Finder 标签属性" in run("--path",name+".txt","--allow-partial",src=BAD,code=1)
assert "64 KiB" in run("--path","过大.txt","--allow-partial",src=BAD,code=1)
assert "无法读取 Finder 标签属性" in run("--path","缺少区段.txt","--allow-partial",src=BAD,code=1)
assert "未跟随" in run("--path","边界/链接",src=ALIASES,code=1)
assert "找不到" in run("--path","没有这个文件.txt",code=1)
run("--path","../outside",code=1)
for args in ((),("--path",),("--path","x","--path","y"),("--path","x","--recursive"),
             ("--path","/","--attribute","a"),("--path","/","--json"),("--path","/","--image",CLEAN),
             ("--path","/","--allow-partial","--allow-partial"),("--path","/","--partition","2"),
             ("--path","/","--volume","bad"),("--path","/","--snapshot","999"),("--path","x"*32000)):
    run(*args,code=2)
print("PASS  risk confirmation, partial and historical catalogs, missing data, over-limit and invalid options")

text=run("--path","精选.CR3",text=True)
assert "属性色码 6（红色）" in text and "属性色码 9（未知）" in text and "未记录色码" in text
assert len(text.splitlines())==9 and "可能与 Finder 当前显示不同" in text
assert "列表为空" in run("--path","空列表.txt",text=True)
assert "未找到 Finder 标签属性" in run("--path","无标签.JPG",text=True)
alias=run("--path","边界/a~202Eb",src=ALIASES,code=3)
assert alias["originalPath"]=="/边界/a\u202eb"
text=run("--path","边界/a~202Eb",src=ALIASES,code=3,text=True)
assert "a\\u202Eb" in text and "\u202e" not in text
for args,code in [(("--path","x\x01\u202e\u2066\u2028y"),1),(("--x\x01\u202e\u2066\u2028y",),2)]:
    error=run(*args,code=code)
    assert "x\\u0001\\u202E\\u2066\\u2028y" in error and len(error.splitlines())==1
print("PASS  terminal escaping and lossless JSON original names")

hidden=sp.STARTUPINFO(dwFlags=sp.STARTF_USESHOWWINDOW,wShowWindow=sp.SW_HIDE)
helper=sp.run([sys.executable,"-B",Path(__file__).resolve(),BIN,"--interrupt"],cwd=ROOT,stdin=sp.DEVNULL,
              timeout=60,capture_output=True,creationflags=sp.CREATE_NEW_CONSOLE,startupinfo=hidden)
if helper.returncode!=0:raise ValueError("Failed interruption check: "+helper.stderr.decode("utf-8","replace"))
validate()
print("PASS  targeted Ctrl+Break returned 130 with no output and all synthetic source digests unchanged")
