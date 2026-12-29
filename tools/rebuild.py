"""Recreate a staged ZIP from a fresh export of the recorded source commit.

Only checked dependency *sources* may be reused. No precompiled project
binaries, icons, generated samples, obj directories or PDBs cross this boundary.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import re
import runpy
import shutil
import stat
import subprocess as sp
import sys
from types import SimpleNamespace
from zipfile import ZipFile

base=SimpleNamespace(**runpy.run_path(str(Path(__file__).with_name("stage.py"))))
require=base.require
root=base.ROOT

def git(*args,cwd=root):
    return sp.check_output(["git","-c","core.autocrlf=false","-c","core.hooksPath=NUL",*args],
                           cwd=cwd,creationflags=sp.CREATE_NO_WINDOW)

def export(folder,revision):
    source=folder/("APFSReader-"+base.VERSION+"-source.zip")
    repo=folder/"clean"
    repo.mkdir()
    with source.open("xb") as output:
        output.write(git("archive","--format=zip","--prefix=APFSReader/",revision))
    expected={}
    for item in git("ls-tree","-r","-z",revision).decode("utf-8").strip("\0").split("\0"):
        header,name=item.split("\t",1)
        mode,kind,object_id=header.split(" ")
        require(mode=="100644" and kind=="blob","Expected source file")
        expected["APFSReader/"+name]=object_id
    with ZipFile(source) as archive:
        require(archive.comment==revision.encode() and set(archive.namelist())==
                set(expected).union(i.filename for i in archive.infolist() if i.is_dir()),"Wrong Git export")
        seen=set()
        for item in archive.infolist():
            p=PurePosixPath(item.filename)
            require(p.parts and p.parts[0]=="APFSReader" and all(
                part not in ("..",".git","artifacts","obj","bin") and "\\" not in part and ":" not in part
                and not part.endswith((" ",".")) for part in p.parts),"Bad source path")
            if item.is_dir():continue
            require(p.as_posix().casefold() not in seen and p.as_posix()==item.filename,"Duplicate source")
            seen.add(p.as_posix().casefold())
            data=archive.read(item)
            require(len(data)<1024*1024 and b"\0" not in data,"Unexpected binary or large input")
            require(hashlib.sha1(b"blob "+str(len(data)).encode()+b"\0"+data).hexdigest()==expected[p.as_posix()],
                    "Git export changed source bytes: "+p.as_posix())
            require(all(name not in data.decode("utf-8-sig").casefold() for name in
                        (str(Path.home()).casefold(),str(root).casefold())),"Private path embedded")
            local=repo.joinpath(*p.parts[1:])
            local.parent.mkdir(exist_ok=True,parents=True)
            with local.open("xb") as output:
                output.write(data)
    print("PASS Git export",len(seen),"files",base.digest(source),flush=True)
    return repo,source

def reuse_downloads(repo):
    dest=repo/"artifacts"
    dest.mkdir()
    for name in ("bzip2-1.0.8.tar.gz","xz-embedded.tar.gz"):
        archive=base.ART/name
        require(archive.is_file() and archive.stat().st_size<1_500_000,"Missing cached sources")
        with (dest/name).open("xb") as target:
            target.write(archive.read_bytes())
    rev=runpy.run_path(str(repo/"tools/build-native.py"))["REV"]
    apple=dest/"lzfse"
    git("init","--quiet","--template=",str(apple))
    git("config","core.autocrlf","false",cwd=apple)
    git("fetch","--quiet","--no-tags","--no-recurse-submodules","--depth","1",str(base.ART/"lzfse"),rev,cwd=apple)
    git("checkout","--quiet","--detach",rev,cwd=apple)

def rebuild(baseline,work):
    for label in (baseline,work):
        require(re.fullmatch("[a-z0-9][a-z0-9-]{0,45}",label),"Invalid build name")
    original=base.ART/"releases"/baseline
    receipt=json.loads((original/"receipt.json").read_bytes())
    revision=receipt["git"]
    require(re.fullmatch("[a-f0-9]{40}",revision) and receipt["version"]==base.VERSION and
            receipt["zip"]==base.NAME+"-win-x64.zip" and base.digest(original/receipt["zip"])==receipt["sha256"],
            "Incorrect staging record")
    require(revision==git("rev-parse","HEAD").strip().decode(),"Use the recorded source commit")
    require(shutil.disk_usage(root).free>3_000_000_000,"Insufficient local build space")
    parent=base.ART/"rebuild"
    parent.mkdir(exist_ok=True)
    for folder in (parent,base.ART,root):
        require(not folder.lstat().st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT,"Redirected folder")
    home=parent/work
    home.mkdir()
    repo,source=export(home,revision)
    reuse_downloads(repo)
    stage=SimpleNamespace(**runpy.run_path(str(repo/"tools/stage.py")))
    def run(label,argv):
        stage.execute(argv,home/(label+".log"))
    run("verify-build",[sys.executable,"-I","-B","-X","utf8","-u","tools/verify.py","build"])
    manifests=list((repo/"artifacts/verification").glob("*/verification.json"))
    require(len(manifests)==1,"Unexpected build certificate set")
    result=json.loads(manifests[0].read_bytes())
    require(result["passed"] and result["version"]==stage.VERSION and not result["fetch"] and
            result["profile"]=="build" and result["steps"][-1]["step"]=="tests-sample","Clean source did not pass offline tests")
    out=home/"verify"
    app,hashes=stage.stage(out)
    stage.bundle(out,app,hashes,revision)
    fresh=json.loads((out/"receipt.json").read_bytes())
    a=original/stage.NAME
    before={p.relative_to(a).as_posix():base.digest(p) for p in a.rglob("*") if p.is_file()}
    differences=sorted(name for name in before.keys()|hashes.keys() if before.get(name)!=hashes.get(name))
    report=dict(source=source.name,sourceSHA256=base.digest(source),revision=revision,
                original=receipt["sha256"],rebuilt=fresh["sha256"],differences=differences,
                exact=not differences and receipt==fresh)
    (home/"comparison.json").write_text(json.dumps(report,indent=2),encoding="utf-8")
    print(json.dumps(report,indent=2),flush=True)
    require(report["exact"],"Files or ZIP did not reproduce")
    print("PASS independent build matches every staged file and entire ZIP",flush=True)

if __name__=="__main__":
    parser=argparse.ArgumentParser()
    parser.add_argument("baseline")
    parser.add_argument("work")
    args=parser.parse_args()
    require(os.name=="nt","Use the same Windows x64 environment")
    rebuild(args.baseline,args.work)
