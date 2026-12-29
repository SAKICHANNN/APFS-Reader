"""Exercise ordinary Windows paths using only an owned local APFS demonstration image."""
from pathlib import Path
import ctypes
from ctypes import wintypes as w
import hashlib
import os
import plistlib
import subprocess as sp
import sys
import uuid

ROOT=Path(__file__).resolve().parents[1]
BIN=Path(sys.argv[1]).resolve() if len(sys.argv)>1 else ROOT/"src/Cli/bin/Release/net10.0-windows/apfs.exe"
BASE=ROOT/"artifacts"/"input-tests"/uuid.uuid4().hex
DEMO=ROOT/"artifacts"/"sample"/"DemoTimeline.apfs"
DIGEST="f66c3127dc608c90241feaf477c80bb14ba52d1668c42ede1a6e1c2adabb26d7"
image=DEMO.read_bytes()
if hashlib.sha256(image).hexdigest()!=DIGEST:
    raise ValueError("Use only the packaged demonstration fixture")
BASE.mkdir(parents=True,exist_ok=False)
if BASE.resolve()!=BASE or not BASE.is_relative_to(ROOT/"artifacts"/"input-tests"):
    raise RuntimeError("Expected a fresh, ordinary test directory")

def write_fixture(name):
    with name.open("xb") as stream:
        stream.write(image)
    return name

def inspect(path,allowed):
    r=sp.run([BIN,"inspect","--image",path,"--json","--quiet"],stdin=sp.DEVNULL,
        stdout=sp.PIPE,stderr=sp.PIPE,creationflags=sp.CREATE_NO_WINDOW,cwd=ROOT,timeout=60)
    if r.returncode!=(0 if allowed else 1) or (allowed and b'"selected":20' not in r.stdout) or (not allowed and r.stdout):
        raise RuntimeError(f"{Path(path).name}: wanted allowed={allowed}, exit={r.returncode}, "
                           f"stdout bytes={len(r.stdout)}, error={r.stderr[:160].decode('utf-8','replace')}")
    print("accepted" if allowed else "refused",Path(path).name,flush=True)

normal=BASE/"本地示例"
normal.mkdir()
direct=write_fixture(normal/"volume.apfs")
inspect(direct,True)
junction=BASE/"redirect"
pwsh=Path(os.environ["SystemRoot"])/"System32"/"WindowsPowerShell"/"v1.0"/"powershell.exe"
command="$ErrorActionPreference='Stop'; New-Item -ItemType Junction -Path $env:APFS_TEST_JUNCTION -Target $env:APFS_TEST_REAL | Out-Null"
sp.run([pwsh,"-NoProfile","-NonInteractive","-WindowStyle","Hidden","-Command",command],
       env={**os.environ,"APFS_TEST_JUNCTION":str(junction),"APFS_TEST_REAL":str(normal)},cwd=ROOT,
       stdin=sp.DEVNULL,check=True,creationflags=sp.CREATE_NO_WINDOW,timeout=60)
if junction.resolve()!=normal or not os.lstat(junction).st_file_attributes & 0x400:
    raise RuntimeError("Failed to establish the isolated junction test")
inspect(junction/direct.name,False)
def run(code,*args):
    request=sp.run([BIN,*args,"--json","--quiet"],stdin=sp.DEVNULL,stdout=sp.PIPE,stderr=sp.PIPE,
                   creationflags=sp.CREATE_NO_WINDOW,cwd=ROOT,timeout=60)
    if request.returncode!=code:
        raise RuntimeError(f"{args[0]} expected {code}, exit={request.returncode}, {request.stderr[:180]}")

digest=normal/"sums.txt"
with digest.open("xb") as stream:
    stream.write(("0"*64+"  欢迎使用.txt\n").encode("utf8"))
run(3,"verify","--demo","--path","\\","--preview","--manifest",digest)
run(1,"verify","--demo","--path","\\","--preview","--manifest",junction/digest.name)
run(1,"copy","--demo","--path","欢迎使用.txt","--to",junction)
if set(normal.iterdir())!={direct,digest}:
    raise RuntimeError("An operation wrote into the redirected folder")
print("PASS  normal manifest accepted, redirected manifest and copy destination rejected")

# The spelling must survive argv. pathlib joins would hide a trailing slash
# and "." before apfs.exe can apply its file-versus-directory check.
def spelling(*args):
    request=sp.run([BIN,*args,"--json","--quiet"],stdin=sp.DEVNULL,stdout=sp.PIPE,stderr=sp.PIPE,
                   creationflags=sp.CREATE_NO_WINDOW,cwd=ROOT,timeout=60)
    error=request.stderr.decode("utf8","replace")
    if request.returncode!=2 or request.stdout or not ("英文句点" in error or "路径末尾需要文件名" in error):
        raise RuntimeError(f"local spelling: {args!r}, code={request.returncode}, {error[:160]}")
for suffix in ("."," "):
    spelling("inspect","--image",str(direct)+suffix)
    spelling("image-check","--image",direct,"--segment",str(digest)+suffix)
    spelling("verify","--demo","--path","\\","--preview","--manifest",str(digest)+suffix)
    spelling("verify-local","--demo","--path","欢迎使用.txt","--local",str(digest)+suffix,"--read")
    spelling("browse","--index",str(digest)+suffix)
    spelling("audit","--folder",str(normal)+suffix)
    spelling("copy","--demo","--path","欢迎使用.txt","--to",str(normal)+suffix)
    spelling("compare","--demo","--path","欢迎使用.txt","--against",str(normal)+suffix)
    spelling("verify","--demo","--path","\\","--manifest",digest,"--report",str(normal)+suffix)
    spelling("inspect","--image",str(normal)+"\\bad"+suffix+"\\..\\"+direct.name)
for slash in ("\\","/","\\.","/."):
    spelling("verify-local","--demo","--path","欢迎使用.txt","--local",str(digest)+slash,"--read")
inspect(str(normal)+"\\.\\"+direct.name,True)
run(3,"verify-local","--demo","--path","旅行手记","--local",str(normal)+"\\.","--preview")
if set(normal.iterdir())!={direct,digest} or hashlib.sha256(direct.read_bytes()).hexdigest()!=DIGEST:
    raise RuntimeError("local path check altered a test sample")
print("PASS  24 CLI path spelling cases, navigation preserved and no redirected output")
alias=normal/"alias.img"
os.link(direct,alias)
inspect(alias,False)
inspect(direct,False)
offline=write_fixture(normal/"offline.img")
native=ctypes.WinDLL("kernel32",use_last_error=True)
attributes=native.SetFileAttributesW
attributes.argtypes=[w.LPCWSTR,w.DWORD]
attributes.restype=w.BOOL
if not attributes(str(offline),0x1000):
    raise ctypes.WinError(ctypes.get_last_error())
if not attributes(str(digest),0x1000):
    raise ctypes.WinError(ctypes.get_last_error())
run(1,"verify","--demo","--path","\\","--preview","--manifest",digest)
inspect(offline,False)
longname=normal/("测试"*38)/("subfolder-"*7)
longname.mkdir(parents=True)
inspect(write_fixture(longname/"雪山 β.APFS"),True)
inspect(str(offline)+":hidden",False)
inspect(normal/"CON.txt",False)
if hashlib.sha256(direct.read_bytes()).hexdigest()!=DIGEST:
    raise RuntimeError("Input changed")
print("PASS  direct, long and Unicode image paths; redirected ancestors, hard links, offline, device and ADS refused")

# The wrapper consists only of generated XML and one band containing the exact
# same public demonstration image as above. Redirect only between our own paths.
meta=plistlib.dumps({"band-size":len(image),"size":len(image),"bundle-backingstore-version":1,
                    "diskimage-bundle-type":"com.apple.diskimage.sparsebundle"})
def make_root(name):
    sub=normal/name
    sub.mkdir()
    with (sub/"Info.plist").open("xb") as f:f.write(meta)
    return sub
def redirect_to(path,target):
    sp.run([pwsh,"-NoProfile","-NonInteractive","-WindowStyle","Hidden","-Command",command],
           env={**os.environ,"APFS_TEST_JUNCTION":str(path),"APFS_TEST_REAL":str(target)},cwd=ROOT,
           stdin=sp.DEVNULL,check=True,creationflags=sp.CREATE_NO_WINDOW,timeout=60)
    if path.resolve()!=target or not os.lstat(path).st_file_attributes & 0x400:
        raise RuntimeError("Invalid local sparsebundle redirection fixture")

valid=make_root("相册 A.sparsebundle")
bands=valid/"bands"
bands.mkdir()
member=write_fixture(bands/"0")
inspect(valid,True)
inspect(member,False)
inspect(junction/valid.name,False)
alias_root=BASE/"alias.sparsebundle"
redirect_to(alias_root,valid)
inspect(alias_root,False)
aliased=make_root("alias-bands.sparsebundle")
redirect_to(aliased/"bands",bands)
inspect(aliased,False)
aliased_meta=make_root("meta.sparsebundle")
os.link(aliased_meta/"Info.plist",aliased_meta/"Info.bckup")
(aliased_meta/"bands").mkdir()
write_fixture(aliased_meta/"bands"/"0")
inspect(aliased_meta,False)
run(1,"copy","--demo","--path","欢迎使用.txt","--to",valid)
run(1,"copy","--demo","--path","欢迎使用.txt","--to",bands)
if set(valid.iterdir())!={valid/"Info.plist",bands} or set(bands.iterdir())!={member} or \
        hashlib.sha256(member.read_bytes()).hexdigest()!=DIGEST or (valid/"Info.plist").read_bytes()!=meta:
    raise RuntimeError("Bundle input changed")
print("PASS  sparsebundle pins root and bands, rejects redirected and linked sources and all nested output")
run(1,"index","--demo","--to",junction)
run(1,"index","--demo","--to",valid)
run(0,"index","--demo","--to",normal)
index_file,=normal.glob("*.apfsindex")
run(0,"browse","--index",index_file)
run(1,"browse","--index",junction/index_file.name)
if set(valid.iterdir())!={valid/"Info.plist",bands}:raise RuntimeError("Index saved in a bundle")
print("PASS  directory-index containment for redirected paths and bundle members")
