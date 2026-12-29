"""Create a fresh private self-contained Windows package; no install or registry changes."""
import argparse
from contextlib import nullcontext
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess as sp
import sys
from tempfile import TemporaryDirectory
import xml.etree.ElementTree as et
from zipfile import ZipFile,ZipInfo,ZIP_DEFLATED

ROOT=Path(__file__).resolve().parents[1]
ART=ROOT/"artifacts"
PKG=Path(os.getenv("NUGET_PACKAGES",Path.home()/".nuget/packages")).resolve()
VERSION=et.parse(ROOT/"Directory.Build.props").findtext("PropertyGroup/Version")
NAME="APFS Reader "+VERSION
NOTICE="WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos"

def require(test,message):
    if not test:
        raise RuntimeError(message)

def digest(f):
    with f.open("rb") as buf:
        return hashlib.file_digest(buf,"sha256").hexdigest()

def execute(argv,log,env=None,timeout=180):
    print(">",argv[0],*argv[1:3],flush=True)
    si=sp.STARTUPINFO()
    si.dwFlags |= sp.STARTF_USESHOWWINDOW
    si.wShowWindow=sp.SW_HIDE
    with log.open("xb") as stream:
        r=sp.run(argv,cwd=ROOT,env=env,stdout=stream,stderr=sp.STDOUT,startupinfo=si,timeout=timeout,
                 creationflags=sp.CREATE_NO_WINDOW,stdin=sp.DEVNULL)
    if r.returncode:
        print(log.read_text(encoding="utf-8",errors="replace")[-1800:])
    require(r.returncode==0,f"Exit {r.returncode}. See {log}")

def check_folder(directory,hashes):
    seen={p.relative_to(directory).as_posix() for p in directory.rglob("*") if p.is_file()}
    require(seen==set(hashes),"Unexpected or missing portable file")
    for name,expected in hashes.items():
        f=directory/name
        require(not f.is_symlink() and digest(f)==expected,"Mismatch in "+name)

def stage_docs(app):
    readme=(ROOT/"docs/User-Guide.txt").read_text(encoding="utf-8-sig")
    require(NOTICE in readme and "https://github.com/winfsp/winfsp" in readme,"Missing WinFsp attribution")
    require(".sparsebundle" in readme and "bundle-components-v1" in readme and
            "Ctrl+Shift+O" in readme,"Missing or obsolete sparse image instructions")
    require(all(key in readme for key in (".apfsindex","Ctrl+Shift+S","Ctrl+Shift+I","browse --index","contains no file contents")),
            "Missing offline index instructions")
    require(all(key in readme for key in ("stat --demo","Paths and identity","hard links","100 nanoseconds")),
            "Missing APFS time and link instructions")
    for source,target in (("LICENSE","LICENSE.txt"),("THIRD_PARTY_NOTICES.md","Third-Party-Notices.txt")):
        shutil.copyfile(ROOT/source,app/target)
        require(digest(ROOT/source)==digest(app/target),"License copy changed")
    with (app/"User-Guide.txt").open("x",encoding="utf-8-sig",newline="\r\n") as f:
        f.write(readme)

def stage(base,*,preview=False):
    if preview:
        require(base.is_dir() and base.resolve()==base and base.parent==ART/"previews","Use a local preview directory")
    app=base/(NAME+" Preview" if preview else NAME)
    rt=app/"runtime"
    rt.mkdir(parents=True)
    for proj,exe in [("Desktop","APFSReader.exe"),("Cli","apfs.exe")]:
        # The published app has its own verified copy of every runtime file.
        # Keep the full release inputs for inspection, but avoid retaining two
        # redundant runtime trees in an ordinary developer preview.
        destination=TemporaryDirectory(prefix=proj+"-",dir=base) if preview else nullcontext(base/proj)
        with destination as folder:
            stage=Path(folder)
            require(stage.parent==base and stage.resolve()==stage,"Unexpected publish directory")
            execute(["dotnet","publish",f"src/{proj}","-c","Release","-r","win-x64","--self-contained","true",
                     "-o",stage,"--source",PKG,"-p:SatelliteResourceLanguages=zh-Hans","-p:ReaderLauncher="+str(app/exe)],
                    base/("publish-"+proj+".log"))
            require((app/exe).is_file(),"Missing portable app host")
            for f in stage.rglob("*"):
                if not f.is_file() or f==stage/exe:continue
                target=rt/f.relative_to(stage)
                if target.exists():
                    require(digest(target)==digest(f),"Runtime conflict: "+target.name)
                    continue
                target.parent.mkdir(parents=True,exist_ok=True)
                shutil.copyfile(f,target)
    runtime=json.loads((rt/"APFSReader.runtimeconfig.json").read_bytes())["runtimeOptions"]["includedFrameworks"]
    core,desktop=(next(f["version"] for f in runtime if f["name"]==n)
                  for n in ("Microsoft.NETCore.App","Microsoft.WindowsDesktop.App"))
    require(core==desktop,"Framework versions must match")
    require(json.loads((rt/"apfs.runtimeconfig.json").read_bytes())["runtimeOptions"]["includedFrameworks"]==runtime,
            "Different CLI runtime")
    notices=rt/"licenses"
    notices.mkdir()
    net=PKG/"microsoft.netcore.app.runtime.win-x64"/core
    desk=PKG/"microsoft.windowsdesktop.app.runtime.win-x64"/desktop
    shutil.copyfile(net/"LICENSE.TXT",notices/"dotnet.txt")
    shutil.copyfile(net/"THIRD-PARTY-NOTICES.TXT",notices/"dotnet-third-party.txt")
    shutil.copyfile(desk/"LICENSE",notices/"desktop.txt")
    shutil.copyfile(Path(os.environ["ProgramFiles(x86)"])/"WinFsp/License.txt",notices/"WinFsp.txt")
    stage_docs(app)
    if preview:
        with (app/"Preview.txt").open("x",encoding="utf-8",newline="\r\n") as f:
            f.write("APFS Reader "+VERSION+" for Windows x64 | Unsigned developer preview\n\n"
                    "Extract the entire folder. Keep runtime next to both launchers.\n"
                    "To open the sample without scanning devices or mounting a drive,\n"
                    "open PowerShell in this folder and run .\\APFSReader.exe --demo\n\n"
                    "For the drive manager, open APFSReader.exe. Drive letters require WinFsp.\n"
                    "This preview tests the sample and the bundled runtime. Live Windows\n"
                    "drive integration is untested in this build. Physical disks stay read-only.\n"
                    "Use disposable images to try edits. Keep an independent backup.\n"
                    "See User-Guide.txt and SHA256SUMS.txt for details.\n")
    require(digest(rt/"Demo.apfs")=="f66c3127dc608c90241feaf477c80bb14ba52d1668c42ede1a6e1c2adabb26d7",
            "Only the known synthetic sample may be shipped")
    require({p.name for p in app.rglob("*.exe")}=={"APFSReader.exe","apfs.exe","Apfs.Bridge.exe","createdump.exe"},
            "Unexpected executable list")
    for name in ["Apfs.Decode.dll","Apfs.Bridge.exe","LICENSE-lzfse.txt","LICENSE-bzip2.txt","LICENSE-xz-embedded.txt"]:
        require(digest(rt/name)==digest(ART/"native"/name),"Mismatched native file")
    files=sorted((f for f in app.rglob("*") if f.is_file()),key=lambda f:str(f).lower())
    known={(f.name,digest(f)) for tree in (net,desk) for f in (tree/"runtimes/win-x64").rglob("*")
           if f.is_file() and f.suffix.lower() in (".exe",".dll")}
    ours={"APFSReader.exe","apfs.exe","Apfs.Bridge.exe","Apfs.Core.dll","Apfs.Decode.dll","Apfs.Device.dll",
          "apfs.dll","Apfs.Export.dll","Apfs.Mount.dll","Apfs.Reader.dll","APFSReader.dll"}
    for f in files:
        if f.suffix.lower() in (".exe",".dll") and f.name not in ours:
            require((f.name,digest(f)) in known,"Not a bit-identical file from either installed .NET runtime pack: "+f.name)
        require(not any(marker in f.name.lower() for marker in ("lab.","test.","winfsp-","fixture",".pdb",".log",".private",
                                                                 "captured",".csv",".jsonl",".img","catalog.gz","expected."))
                or (f.name.startswith("System.Private.") and (f.name,digest(f)) in known),
                "Unexpected test or private file in release: "+f.name)
        if f.suffix.lower()==".json":
            require(f.name in {"apfs.deps.json","APFSReader.deps.json","apfs.runtimeconfig.json","APFSReader.runtimeconfig.json"},
                    "Unexpected manifest")
        if f.suffix.lower() not in (".dll",".txt",".exe",".apfs",".json"):
            raise RuntimeError("Unexpected type: "+f.name)
        if f.name.lower().startswith("apfs") or f.suffix.lower() in (".txt",".json"):
            data=f.read_bytes().lower()
            for key in (str(Path.home()),str(ROOT),str(ROOT).replace("\\","/")):
                require(not any(key.lower().encode(encoding) in data for encoding in ("utf8","utf-16le")),
                        "Local profile path embedded in "+f.name)
    hashes={f.relative_to(app).as_posix():digest(f) for f in files}
    sums=app/"SHA256SUMS.txt"
    with sums.open("x",encoding="utf-8",newline="\n") as f:
        for key,sha in hashes.items():
            f.write(sha+"  "+key+"\n")
    hashes[sums.name]=digest(sums)
    check_folder(app,hashes)
    return app,hashes

def test_launchers(base,app):
    env=os.environ.copy()
    env.update(DOTNET_ROOT=str(base/"no-global-runtime"),DOTNET_MULTILEVEL_LOOKUP="0",
               DOTNET_HOST_TRACE="1",DOTNET_HOST_TRACE_VERBOSITY="3")
    for exe,args in [("APFSReader.exe",["--self-test"]),("apfs.exe",["check","--json"])]:
        log=base/(exe+".log")
        execute([app/exe,*args],log,env,60)
        trace=log.read_text(encoding="utf-8",errors="replace")
        require(("runtime\\hostfxr.dll" in trace.lower() and "runtime\\coreclr.dll" in trace.lower()),
                "App host did not attest runtime load from package")

def test_portable(base,app,hashes):
    test_launchers(base,app)
    execute([sys.executable,"-I","-B","-X","utf8",ROOT/"tools/check-cli.py",app/"apfs.exe"],base/"program-check.log",timeout=360)
    execute([sys.executable,"-I","-B","-X","utf8",ROOT/"tools/check-input.py",app/"apfs.exe"],base/"path-check.log",timeout=120)
    execute([sys.executable,"-I","-B","-X","utf8",ROOT/"tools/check-segments.py",app/"apfs.exe"],base/"segment-check.log",timeout=240)
    execute([sys.executable,"-I","-B","-X","utf8",ROOT/"tools/check-more-segments.py",app/"apfs.exe"],base/"extra-segments.log",timeout=240)
    execute([sys.executable,"-I","-B","-X","utf8",ROOT/"tools/check-index.py",app/"apfs.exe"],base/"index-check.log",timeout=150)
    execute([sys.executable,"-I","-B","-X","utf8",ROOT/"tools/check-metadata.py",app/"apfs.exe"],base/"metadata-check.log",timeout=150)
    execute([sys.executable,"-I","-B","-X","utf8",ROOT/"tools/check-batches.py",app/"apfs.exe"],base/"batch-check.log",timeout=240)
    execute([sys.executable,"-I","-B","-X","utf8",ROOT/"tools/check-coverage.py",app/"apfs.exe"],base/"coverage-check.log",timeout=300)
    execute([sys.executable,"-I","-B","-X","utf8",ROOT/"tools/check-tags.py",app/"apfs.exe"],base/"tag-check.log",timeout=180)
    execute([sys.executable,"-I","-B","-X","utf8",ROOT/"tools/check-streams.py",app/"apfs.exe","--mount"],base/"stream-check.log",timeout=180)
    check_folder(app,hashes)
    print("PASS  both launchers, private runtime, CLI, demo mount + release, path guards, verified export, offline audit, directory index, Finder tags and resource streams",flush=True)

def bundle(base,app,hashes,revision=None,*,preview=False):
    name=NAME+" Preview" if preview else NAME
    require(app==base/name,"Unexpected package name")
    zipfile=base/(name+"-win-x64.zip")
    with ZipFile(zipfile,"x",compression=ZIP_DEFLATED,compresslevel=6) as z:
        for key in sorted(hashes):
            # Filesystem times and ACLs are intentionally outside the package.
            info=ZipInfo(name+"/"+key,date_time=(2000,1,1,0,0,0))
            info.create_system=0
            info.external_attr=0x20
            z.writestr(info,(app/key).read_bytes(),compress_type=ZIP_DEFLATED,compresslevel=6)
    with ZipFile(zipfile) as z:
        require(set(z.namelist())=={name+"/"+k for k in hashes} and len(z.infolist())==len(hashes),"zip inventory mismatch")
        for info in z.infolist():
            with z.open(info) as stream:
                require(hashlib.file_digest(stream,"sha256").hexdigest()==hashes[info.filename[len(name)+1:]],"zip mismatch")
    if revision is None and (ROOT/".git").exists():
        revision=sp.check_output(["git","rev-parse","HEAD"],cwd=ROOT,text=True).strip()
    result={"version":VERSION,"git":revision,
            "files":len(hashes),"bytes":sum((app/n).stat().st_size for n in hashes),
            "zip":zipfile.name,"bytesZip":zipfile.stat().st_size,"sha256":digest(zipfile),
            "desktop":hashes["APFSReader.exe"],"bridge":hashes["runtime/Apfs.Bridge.exe"],
            "sums":hashes["SHA256SUMS.txt"]}
    if preview:
        result.update(channel="preview",liveWindowsIntegration=False,signed=False)
    print(json.dumps(result,ensure_ascii=False,indent=2),flush=True)
    (base/"receipt.json").write_text(json.dumps(result,ensure_ascii=False,indent=2),encoding="utf-8")

def main():
    a=argparse.ArgumentParser()
    a.add_argument("tag")
    args=a.parse_args()
    require(re.fullmatch("[a-z0-9][a-z0-9-]{0,45}",args.tag),"Invalid staging name")
    base=ART/"releases"/args.tag
    base.mkdir(parents=True,exist_ok=False)
    require((ART/"assets/Reader.ico").is_file(),"Generate icons before packaging")
    app,hashes=stage(base)
    test_portable(base,app,hashes)
    bundle(base,app,hashes)

if __name__=="__main__":
    main()
