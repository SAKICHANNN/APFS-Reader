"""Build a self-contained developer preview. No device, mount or Shell operations."""
import argparse
import json
import os
from pathlib import Path
import re
import runpy
import subprocess as sp
import sys
from types import SimpleNamespace

TOOLS=Path(__file__).resolve().parent
stage=SimpleNamespace(**runpy.run_path(str(TOOLS/"stage.py")))
verify=SimpleNamespace(**runpy.run_path(str(TOOLS/"verify.py")))
source=SimpleNamespace(**runpy.run_path(str(TOOLS/"source-scope.py")))
require=stage.require


def demo(base,app,hashes):
    stage.test_launchers(base,app)
    env=os.environ.copy()
    env.update(DOTNET_ROOT=str(base/"no-global-runtime"),DOTNET_MULTILEVEL_LOOKUP="0",
               DOTNET_HOST_TRACE="0",COREHOST_TRACE="0")

    def run(name,*args):
        with (base/(name+".log")).open("xb") as log:
            output=sp.check_output([app/"apfs.exe",*args,"--json"],cwd=base,env=env,
                stdin=sp.DEVNULL,stderr=log,timeout=60,creationflags=sp.CREATE_NO_WINDOW)
        return [json.loads(line) for line in output.splitlines()]

    check,=run("diagnostic","check")
    status=check["result"]
    require(check["type"]=="check" and status["passed"] is True and status["version"]==stage.VERSION
            and status["files"]==11 and status["bytes"]==30659 and status["bridgeError"] is None
            and status["contentFingerprint"]=="1fcb61514cd5acff6275911f7c0e245cacfbbf7dddcf0ca8c6559b3300a75f02",
            "Unexpected sample diagnostic")
    catalog,*items=run("directory","tree","--demo","--recursive")
    files=[entry for entry in items if entry["kind"]=="File" and entry["readable"] is True]
    require(catalog["type"]=="catalog" and catalog["xid"]==20 and not catalog["notices"]
            and len(items)==len({entry["originalPath"] for entry in items if entry["type"]=="entry"})==15
            and sum(entry["kind"]=="Folder" for entry in items)==4 and len(files)==11
            and sum(entry["length"] for entry in files)==30659,"Unexpected sample contents")
    stage.execute([sys.executable,"-I","-B","-X","utf8",TOOLS/"check-help.py",app/"apfs.exe"],
                  base/"help.log",env)
    stage.check_folder(app,hashes)
    print("PASS  private runtime, desktop render, CLI diagnostic, sample tree and bilingual help",flush=True)


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("tag")
    parser.add_argument("revision")
    args=parser.parse_args()
    require(verify.valid_tag(args.tag) and re.fullmatch("[a-f0-9]{40}",args.revision),"Invalid label or commit")
    require(sys.flags.isolated and not sys.flags.optimize and sys.flags.dont_write_bytecode
            and Path.cwd()==stage.ROOT==Path(__file__).absolute().parents[1]
            and os.environ.get("APFS_BUILD_OFFLINE")=="1","Use tools/verify.py build --preview TAG")
    source.verify(args.revision)
    base=stage.ART/"previews"/args.tag
    verify.validate_path(base)
    base.mkdir(parents=True,exist_ok=False)
    verify.validate_path(base)
    app,hashes=stage.stage(base,preview=True)
    demo(base,app,hashes)
    source.verify(args.revision)
    stage.bundle(base,app,hashes,args.revision,preview=True)


if __name__=="__main__":
    main()
