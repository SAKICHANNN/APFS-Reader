"""Promote a verified portable build to unused paths and retest in place."""
import argparse
from pathlib import Path, PurePosixPath
import hashlib
import json
import os
import re
import runpy
import shutil
import stat
import subprocess as sp
from types import SimpleNamespace
from zipfile import ZipFile

stage=SimpleNamespace(**runpy.run_path(str(Path(__file__).with_name("stage.py"))))
require=stage.require

def normal(folder):
    require(folder.is_dir() and folder.resolve(strict=True)==folder,"Expected canonical local directory")
    for p in (folder,*folder.parents):
        require(not p.lstat().st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT,"Directory is redirected")
    return folder

def new_copy(source,target):
    require(not source.lstat().st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT,"Redirected input")
    normal(target.parent)
    with source.open("rb") as read,target.open("xb") as write:
        shutil.copyfileobj(read,write,length=1024*1024)
        write.flush()
        os.fsync(write.fileno())
    require(stage.digest(source)==stage.digest(target),"Final file mismatch")

def promote(tag,output,expected):
    require(os.name=="nt" and re.fullmatch("[a-z0-9][a-z0-9-]{0,45}",tag),"Invalid platform or staging name")
    require(re.fullmatch("[a-f0-9]{64}",expected),"Specify the separately recorded ZIP SHA-256")
    output=Path(os.path.abspath(output))
    require(len(output.drive)==2 and output.drive.lower()==stage.ROOT.drive.lower(),"Select a local build volume directory")
    normal(output)
    base=normal(stage.ART/"releases"/tag)
    meta=json.loads((base/"receipt.json").read_bytes())
    require(meta["version"]==stage.VERSION and meta["zip"]==stage.NAME+"-win-x64.zip","Version mismatch")
    require(re.fullmatch("[a-f0-9]{40}",meta["git"]),"Expected Git source id")
    sp.run(["git","diff","--quiet",meta["git"],"--","src","native","Directory.Build.props",
            "Directory.Build.targets","docs/User-Guide.txt","LICENSE","THIRD_PARTY_NOTICES.md","tools/stage.py"],check=True,cwd=stage.ROOT)
    bundle=base/meta["zip"]
    original=normal(base/stage.NAME)
    app=output/stage.NAME
    zip_path=output/meta["zip"]
    require(stage.digest(bundle)==expected==meta["sha256"],"ZIP SHA-256 changed")
    require(not any(os.path.lexists(path) for path in (app,zip_path)),"Output already exists")
    hashes={}
    with ZipFile(bundle) as archive:
        unique=set()
        for info in archive.infolist():
            posix=PurePosixPath(info.filename)
            require(str(posix)==info.filename and len(posix.parts)>=2 and posix.parts[0]==stage.NAME and
                    not set(posix.parts).intersection({".",".."}) and not any(
                        ":" in x or "\\" in x or x.endswith((" ",".")) for x in posix.parts),"Unsafe member")
            name=posix.relative_to(stage.NAME).as_posix()
            require(name.casefold() not in unique and not info.is_dir(),"Duplicate output")
            unique.add(name.casefold())
            with archive.open(info) as read:
                hashes[name]=hashlib.file_digest(read,"sha256").hexdigest()
    require(len(hashes)==meta["files"] and hashes["SHA256SUMS.txt"]==meta["sums"] and
            hashes["APFSReader.exe"]==meta["desktop"] and hashes["runtime/Apfs.Bridge.exe"]==meta["bridge"],
            "Unexpected release inventory")
    stage.check_folder(original,hashes)
    log=base/"verified-output"
    log.mkdir(exist_ok=False)
    app.mkdir(exist_ok=False)
    for name in sorted(hashes,key=lambda n:(n.lower().endswith(".exe"),n)):
        target=app/name
        target.parent.mkdir(parents=True,exist_ok=True)
        new_copy(original/name,target)
    stage.check_folder(app,hashes)
    stage.test_portable(log,app,hashes)
    new_copy(bundle,zip_path)
    require(stage.digest(zip_path)==expected,"Transport mismatch")
    with (log/"delivered.json").open("x",encoding="utf-8") as out:
        json.dump(dict(meta,location=str(app),archive=str(zip_path)),out,ensure_ascii=False,indent=2)
    print("PASS  distribution",app,meta["git"],expected)

if __name__=="__main__":
    ap=argparse.ArgumentParser()
    ap.add_argument("tag")
    ap.add_argument("output",type=Path)
    ap.add_argument("sha256")
    cfg=ap.parse_args()
    promote(cfg.tag,cfg.output,cfg.sha256)
