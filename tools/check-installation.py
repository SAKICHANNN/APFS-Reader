"""Self-test with specific components missing. Fresh private directories only."""
import json
from pathlib import Path
import subprocess as sp
from uuid import uuid4

ROOT=Path(__file__).resolve().parents[1]
SOURCE=ROOT/"src/Cli/bin/Release/net10.0-windows"
PRIVATE=ROOT/"artifacts/component-tests"/uuid4().hex
FILES=("apfs.exe","apfs.dll","apfs.deps.json","apfs.runtimeconfig.json",
       "Apfs.Core.dll","Apfs.Device.dll","Apfs.Reader.dll","Apfs.Export.dll","Apfs.Mount.dll",
       "Apfs.Bridge.exe","Apfs.Decode.dll","Demo.apfs")

def run(home,*options,expected=0):
    result=sp.run([home/"apfs.exe",*options,"--json","--quiet"],capture_output=True,
                  creationflags=sp.CREATE_NO_WINDOW,stdin=sp.DEVNULL,cwd=home,timeout=30)
    if result.returncode!=expected:
        raise RuntimeError((home.name,options,result.returncode,result.stderr.decode("utf-8","replace")))
    return [json.loads(line) for line in result.stdout.splitlines()]

def prepare(tag,omitted):
    home=PRIVATE/tag
    home.mkdir(parents=True,exist_ok=False)
    for name in FILES:
        if name in omitted:continue
        original=SOURCE/name
        if not original.is_file() or original.is_symlink():
            raise ValueError(name)
        with (home/name).open("xb") as target:
            target.write(original.read_bytes())
    return home

if __name__=="__main__":
    missing=prepare("without-decoder",{"Apfs.Decode.dll"})
    status=run(missing,"check",expected=4)[0]["result"]
    assert not status["passed"] and not status["codec"] and status["bridgeError"] is None
    assert {i["name"] for i in status["decoders"] if i["passed"]}=={"Zlib","LZBITMAP","ADC"}
    assert run(missing,"hash","--demo","--path","欢迎使用.txt")[0]["same"]
    assert run(missing,"hash","--image",ROOT/"artifacts/sample/MacCompression.apfs",
               "--path","fork-14.bin")[0]["first"]=="ac88eecdd8232d6905eb89ae22df4712a70d455a9fc7a038f51041b3750ddfae"
    print("PASS  missing native decoder is reported and unrelated formats still work")
    without=prepare("without-assistant",{"Apfs.Bridge.exe"})
    status=run(without,"check",expected=4)[0]["result"]
    assert not status["passed"] and status["codec"] and status["bridgeError"]
    assert run(without,"image-check","--image",ROOT/"artifacts/udif-tests/test.dmg")[0]["result"]["tablesVerified"]==7
    print("PASS  missing assistant blocks full self-check, local image still verified")
    partial=prepare("without-demo",{"Demo.apfs"})
    assert not run(partial,"check",expected=1)
    print("PASS  missing demo cannot pass the self-check")
