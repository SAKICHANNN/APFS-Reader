"""Build the local reader and exercise only synthetic or pinned public fixtures."""
import argparse
import datetime as dt
import hashlib
import json
import os
from pathlib import Path
import runpy
import re
import shutil
import stat
import subprocess as sp
import sys
import time
from uuid import uuid4
from xml.etree import ElementTree

ROOT=Path(__file__).resolve().parents[1]
ART=ROOT/"artifacts"

def validate_path(path):
    if not path.is_relative_to(ROOT):
        raise ValueError("Expected a path in the source tree")
    at=ROOT
    for piece in path.relative_to(ROOT).parts:
        at/=piece
        try:
            metadata=at.lstat()
        except FileNotFoundError:
            return
        if metadata.st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT:
            raise ValueError("Unexpected redirected path "+str(at))

def fingerprint(path):
    validate_path(path)
    with path.open("rb") as stream:
        return hashlib.file_digest(stream,"sha256").hexdigest()

def valid_tag(tag):
    return (re.fullmatch("[a-z0-9][a-z0-9-]{0,45}",tag) is not None
            and not re.fullmatch("con|prn|aux|nul|(?:com|lpt)[1-9]",tag))

def main():
    cli=argparse.ArgumentParser(description=__doc__)
    cli.add_argument("profile",choices=("build","fixtures","windows"),nargs="?",default="build",
        help="build + synthetic checks, add public data, or also test temporary WinFsp drive letters")
    cli.add_argument("--fetch",action="store_true",help="allow retrieving missing source and fixture files")
    cli.add_argument("--preview",metavar="TAG",help="build an unsigned sample-tested portable ZIP without mounting a drive")
    cli.add_argument("--package",metavar="TAG",help="create a fresh portable build after the windows profile")
    cli.add_argument("--media",action="store_true",help="check the two pinned synthetic media volumes and explicitly refresh only their Shell thumbnails")
    cli.add_argument("--view",action="store_true",help="exercise an embedded hidden Windows folder view only on the pinned synthetic timeline")
    cli.add_argument("--stress",action="store_true",help="exercise WPF against the six synthetic receipts produced by this verification")
    cli.add_argument("--driver-lab",action="store_true",
        help="also run the project-bound synthetic new-volume and interrupted-host tests on Windows")
    args=cli.parse_args()
    if sys.flags.optimize or not sys.flags.isolated or not sys.flags.dont_write_bytecode:
        cli.error("Run python -I -B tools/verify.py without optimization")
    if args.profile!="build" or args.preview is not None:
        # The chosen test profile binds only this root. Never inherit another
        # checkout or run a fixture writer from a directory reached by a link.
        if (Path(__file__).absolute().parents[1]!=ROOT or Path.cwd()!=ROOT or
                os.environ.get("APFS_LAB_CHECKOUT",str(ROOT))!=str(ROOT)):
            cli.error("Run in the checkout root and clear any stale APFS_LAB_CHECKOUT")
    if args.driver_lab:
        here=Path(__file__).absolute()
        allowed=runpy.run_path(str(here.with_name("driver-lab.py")))["allowed"]
        if args.profile!="windows" or here.parents[1]!=ROOT or args.fetch or not allowed(ROOT,dedicated=True):
            cli.error("--driver-lab needs the current fixed NTFS checkout, APFS_LAB_CHECKOUT and APFS_BUILD_OFFLINE=1")
    if args.stress and args.profile!="windows":
        cli.error("--stress requires the windows profile")
    if args.view and args.profile!="windows":
        cli.error("--view requires the windows profile")
    if args.media and args.profile!="windows":
        cli.error("--media requires the windows profile")
    for tag,profile,option in ((args.package,"windows","--package"),(args.preview,"build","--preview")):
        if tag is not None and (args.profile!=profile or not valid_tag(tag)):
            cli.error(f"{option} requires {profile} and a new lowercase alphanumeric or hyphen label")
    if os.name!="nt" or sys.version_info<(3,11):
        cli.error("Use x64 Windows with Python 3.11 or newer")
    for tool in ("dotnet","git"):
        if not shutil.which(tool):
            cli.error("Missing build tool: "+tool)
    if args.preview:
        validate_path(ART/"previews"/args.preview)
        if (ART/"previews"/args.preview).exists():
            cli.error("The preview label is already in use")
    if args.package and (ART/"releases"/args.package).exists():
        cli.error("The staging label is already in use")
    for sub in ("scratch","native","assets","sample","lzfse","third-party","fixtures","bitmap-tests","udif-tests",
                "verification","releases","screens","component-tests","cli-check","review-check","input-tests",
                "local-check","local-ui","shell-check","copy-test","mount-check","sparse-tests","sparse-cases","index-check","batch-check","batch-ui",
                "binary-plist","segment-tests","udif-segments","selection-checks","media-sample","shell-lab","lookup-check","coverage-check","coverage-scale","view-lab","view-check"):
        validate_path(ART/sub)
    winfsp=Path(os.environ.get("WinFspDir",Path(os.environ["ProgramFiles(x86)"])/"WinFsp/bin"))
    if not (winfsp/"winfsp-msil.dll").is_file():
        cli.error("Build requires the WinFsp .NET interface in WinFspDir")
    now=dt.datetime.now(dt.timezone.utc)
    folder=ART/"verification"/(now.strftime("%Y%m%d-%H%M%SZ-")+uuid4().hex[:12])
    folder.mkdir(parents=True,exist_ok=False)
    if args.driver_lab:
        scratch=ART/"scratch"
        validate_path(scratch)
        scratch.mkdir(exist_ok=True)
        validate_path(scratch)
        if not scratch.is_dir() or scratch.lstat().st_file_attributes & 0x441400:
            raise ValueError("Expected a local, unredirected driver test directory")
    revision=None
    if (ROOT/".git").exists():
        head=sp.run(["git","rev-parse","--quiet","--verify","HEAD"],cwd=ROOT,text=True,stdout=sp.PIPE)
        if head.returncode==0:
            revision=head.stdout.strip()
        elif head.returncode!=1:
            raise RuntimeError("Unable to resolve the checkout revision")
    if (args.package or args.preview) and not revision:
        cli.error("Packaging requires a clean, committed Git checkout")
    env=os.environ.copy()
    env.update(APFS_BUILD_OFFLINE="0" if args.fetch else "1",DOTNET_CLI_TELEMETRY_OPTOUT="1",
        DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE="1",GIT_TERMINAL_PROMPT="0",
        DOTNET_NOLOGO="1",PYTHONUTF8="1")
    meta=dict(utc=now.isoformat(),profile=args.profile,fetch=args.fetch,package=args.package,previewTag=args.preview,media=args.media,view=args.view,stress=args.stress,driverLab=args.driver_lab,
        version=ElementTree.parse(ROOT/"Directory.Build.props").findtext("PropertyGroup/Version"),
        git=revision,python=sys.version.split()[0],steps=[],passed=False)
    print("Verification record",folder.relative_to(ROOT),flush=True)

    def run(label,command):
        path=folder/(label+".txt")
        print(">",label,flush=True)
        start=time.perf_counter()
        with path.open("xb") as log:
            result=sp.run(command,env=env,stdin=sp.DEVNULL,stdout=log,stderr=sp.STDOUT,
                creationflags=sp.CREATE_NO_WINDOW,cwd=ROOT)
        seconds=round(time.perf_counter()-start,3)
        meta["steps"].append(dict(step=label,seconds=seconds,exit=result.returncode,logSHA256=fingerprint(path)))
        if result.returncode:
            print(path.read_text("utf-8",errors="replace")[-2200:].strip(),flush=True)
            raise RuntimeError("Failed at "+label+". See "+str(path))
        print(f"  passed in {seconds:.2f} s",flush=True)
        return path

    def python(label,*args):
        return run(label,[sys.executable,"-I","-B","-X","utf8","-u","tools/"+label+".py",*args])
    def test(name):
        return run("tests-"+name,["dotnet","run","--project","tests","-c","Release","--no-build","--",name])
    def with_test_env(values,action):
        old={key:env.get(key) for key in values}
        env.update(values)
        try:
            return action()
        finally:
            for key,value in old.items():
                if value is None:del env[key]
                else:env[key]=value
    def check(label,*args):
        run(label,["dotnet","run","--project","checks","-c","Release","--no-build","--",*args])

    try:
        if (args.package or args.preview) and revision:
            python("source-scope",revision)
        sdk=run("sdk",["dotnet","--version"]).read_text("utf-8-sig").strip()
        meta["sdk"]=sdk
        if not sdk.startswith("10."):
            raise RuntimeError("Please select the .NET 10 SDK for this build")
        python("build-native")
        python("sample")
        python("scenarios")
        python("segment-sample")
        python("sparse-cases")
        python("binary-plist-fixtures")
        python("finder-tags-fixtures")
        if args.profile!="build":
            for label in ("fixtures","udif-fixtures","bitmap-fixtures","sparse-fixtures"):
                python(label)
            python("udif-segment-fixtures",*(["--fetch"] if args.fetch else []))
        packages=Path(os.getenv("NUGET_PACKAGES",Path.home()/".nuget/packages")).resolve()
        feed="https://api.nuget.org/v3/index.json" if args.fetch else str(packages)
        # No third-party managed packages. An offline SDK-only build also works with an empty local feed.
        if not args.fetch and not packages.is_dir():
            empty=folder/"empty-feed"
            empty.mkdir()
            feed=str(empty)
        if args.package or args.preview:
            run("restore-runtime",["dotnet","restore","src/Desktop","-r","win-x64","-p:SelfContained=true","--source",feed])
        run("restore",["dotnet","restore","--source",feed])
        # Fetch permissions end after restore. Keep the child environment
        # separate from the developer's shell and from a dedicated driver lab.
        env["APFS_BUILD_OFFLINE"]="1"
        if args.profile!="build":
            env["APFS_LAB_CHECKOUT"]=str(ROOT)
            python("driver-lab")
        build=["dotnet","build","-c","Release","--no-restore","--nologo"]
        run("bootstrap",build)
        check("icon","--icon")
        run("build",build)
        bin_dir=Path("bin/Release/net10.0-windows")
        exe=ROOT/"src/Cli"/bin_dir/"apfs.exe"
        demo=run("components",[exe,"check","--json","--quiet"])
        health=json.loads(demo.read_bytes())["result"]
        if not health["passed"] or health["version"]!=meta["version"] or health["files"]!=11:
            raise RuntimeError("Unexpected component test result")
        meta["components"]={name:fingerprint(ART/"native"/name) for name in ("Apfs.Decode.dll","Apfs.Bridge.exe")}
        for project in ("Desktop","Cli"):
            runtime=ROOT/"src"/project/bin_dir
            for name,digest in meta["components"].items():
                if fingerprint(runtime/name)!=digest:
                    raise RuntimeError("Stale native component in "+project)
            if fingerprint(runtime/"Demo.apfs")!=fingerprint(ART/"sample/DemoTimeline.apfs"):
                raise RuntimeError("Unexpected demo in "+project)
        test("binary-plist")
        test("finder-tags")
        test("extent-read")
        test("resource-index")
        test("discovery-report")
        test("map-budget")
        test("access-transition")
        test("volume-choice")
        test("mount-labels")
        test("folder-location")
        test("folder-identity")
        test("folder-host")
        test("workspace-history")
        test("workspace-read-windows")
        test("recovery-scan")
        test("new-drive-space")
        test("native-cli-options")
        test("native-opening")
        test("checkpoint-cuts")
        test("unicode9-names")
        test("image-fit")
        test("image-reopen-check")
        test("standalone-names")
        test("local-copy-plan")
        test("local-drive")
        # This offline test provisions a synthetic profile under scratch.
        # Bind only its child. Do not opt a build into a driver lab.
        with_test_env({"APFS_LAB_CHECKOUT":str(ROOT)},lambda:test("local-checks"))
        test("local-scale")
        test("workspace-maintenance")
        versions=test("workspace-versions").read_text("utf-8-sig").splitlines()
        inputs=[line.split()[1:] for line in versions if line.startswith("VERSION-INPUTS  ")]
        if len(inputs)!=1 or len(inputs[0])!=5 or not re.fullmatch("version-[a-f0-9]{32}",inputs[0][0]) or not all(
                re.fullmatch("[A-F0-9]{64}",s) for s in inputs[0][1:4]) or not re.fullmatch("[1-9][0-9]?",inputs[0][4]):
            raise RuntimeError("Missing workspace version fixture identities")
        validate_path(ART/"scratch"/inputs[0][0])
        check("history-ui","--history-ui",*inputs[0])
        python("check-help",exe)
        check("offline-start","--offline-start")
        check("english-home","--english-home")
        check("english-setup","--english-setup")
        check("local-drive-ui","--local-drive-ui")
        check("english-browser","--english-browser")
        check("folder-choice","--folder-choice-only")
        check("disconnect-review","--unmount-review-only")
        if args.profile=="build":
            test("sample")
        else:
            test("driver-lab")
            python("check-installation")
            test("core")
            test("lab-checkpoint")
            test("existing-names")
            test("existing-volume")
            test("existing-queue")
            test("existing-space")
            test("existing-placement")
            test("existing-chunks")
            test("existing-target")
            test("existing-audit")
            test("existing-stage")
            test("existing-sparse")
            test("existing-session")
            test("existing-backing")
            test("existing-host")
            copies=test("existing-request").read_text("utf-8-sig").splitlines()
            generated=[line.split()[1] for line in copies if line.startswith("COPY  ")]
            if len(generated)!=2 or generated[0]!=generated[1] or not re.fullmatch(
                    "existing-request-[a-f0-9]{32}",generated[0]):
                raise RuntimeError("Missing editable copy test folder")
            python("check-edit-preview",generated[0])
            for language in ("en","zh"):
                check("copy-dialog-"+language,"--copy-dialog",language,generated[0].removeprefix("existing-request-"))
            test("existing-admission")
            test("existing-hints")
            test("existing-tags")
            test("existing-pressure")
            test("existing-stream")
            test("existing-publish")
            test("existing-cuts")
            test("existing-create")
            test("existing-move")
            examples=test("existing-callbacks").read_text("utf-8-sig").splitlines()
            pairs=[line.split()[1:] for line in examples if line.startswith("REVISION-INPUTS  ")]
            if len(pairs)!=2 or any(len(row)!=4 for row in pairs) or pairs[0][0]!=pairs[1][0]:
                raise RuntimeError("Missing private image revision fixtures")
            for (folder,case,digest,planned),lang,kind in zip(pairs,("en","zh"),("Unicode9","Unicode9Folded")):
                if not re.fullmatch("existing-[a-f0-9]{32}",folder) or case!=kind or not all(
                        re.fullmatch("[A-F0-9]{64}",value) for value in (digest,planned)):
                    raise RuntimeError("Unexpected private revision fixture")
                validate_path(ART/"scratch"/folder)
                check("revision-dialog-"+lang,"--revision-dialog",lang,folder[9:],digest,planned)
            test("fresh-image")
            test("sparse-output")
            test("workspace-data")
            test("workspace-dense")
            test("image-revision")
            test("active-image")
            test("workspace-close")
            recovery=test("workspace-recovery").read_text("utf-8-sig").splitlines()
            fixtures=[line.split()[1:] for line in recovery if line.startswith("RECOVERY-INPUTS  ")]
            if len(fixtures)!=1 or len(fixtures[0])!=5 or not re.fullmatch("recover-[a-f0-9]{32}",fixtures[0][0]) or not all(
                    re.fullmatch("[A-F0-9]{64}",s) for s in fixtures[0][1:]):
                raise RuntimeError("Missing workspace recovery identities")
            validate_path(ART/"scratch"/fixtures[0][0])
            python("check-recovery",exe,*fixtures[0])
            if args.driver_lab:
                for case in ("journal-io","native-plan","native-stream-edits","gpt-stage","gpt-sparse-stage","native-disk","gpt-reopen","gpt-chunk-stage","workspace-query","live-images","live-dispatch","live-volumes","live-long","live-large","large-profiles",
                             "chunk-refusal","reopen-source","continuation","continuation-history",
                             "continuation-anchor","continuation-publish","continuation-admission",
                             "chunk-continuation","chunk-continuation-large","chunk-continuation-wide",
                             "sparse-seed","active-chunk-continuation",
                             "active-continuation","published-workspace","workspace-import","workspace-source",
                             "workspace-range","verified-slice","fragment-read","fragment-meter","capture-blocks","source-binding","workspace-destination",
                             "destination-root","partition-index-file","receipt-folder","device-workspace","destination-ntfs",
                             "partition-index-ntfs","indexed-session","device-journal","device-recovery",
                             "device-service","capture-device","drive-startup"):
                    test(case)
                if args.stress:
                    test("capture-large")
                    test("sparse-seed-huge")
                    test("chunk-continuation-huge")
                    run("transfer-vectors",[sys.executable,"-I","-B","-X","utf8","-u",
                                            ROOT/"tools/check-new-volume-transfer.py","--self-test"])
                run("tests-lab-crash-process",[ROOT/"tests"/bin_dir/"Apfs.Tests.exe","lab-crash-process"])
            limits=python("check-space-budget")
            if args.profile=="windows":
                # Pass only a local test ID. The desktop verifier pins every
                # physical member, without hashing the logical 24 TB images.
                pair=json.loads(limits.read_text("utf-8-sig").splitlines()[0])
                local=ART/"scratch"
                generated=Path(pair["sparse"]).parent
                match=re.fullmatch(r"space-budget-([a-z0-5]{8}\.[a-z0-5]{3})",generated.name)
                if not match or generated.parent!=local or Path(pair["over"]).parent!=generated:
                    raise RuntimeError("Unexpected allocation fixture directory")
                validate_path(generated)
                with_test_env({"APFS_READER_SPACE_BUDGET_ID":match[1]},
                    lambda:check("desktop-space-budget","--space-budget-only"))
                with_test_env(dict.fromkeys(("TMP","TEMP","APFS_BUILD_TEMP"),str(local)),
                    lambda:test("space-budget-mount"))
            test("copy")
            test("local")
            test("index")
            test("stream-claims")
            test("paging-mount" if args.profile=="windows" else "paging")
            test("metadata-mount" if args.profile=="windows" else "metadata")
            test("segments-mount" if args.profile=="windows" else "segments")
            test("selection-mount" if args.profile=="windows" else "selection")
            test("large-mount" if args.profile=="windows" else "large")
            python("check-segments",exe)
            python("check-more-segments",exe)
            test("power-subscribe" if args.profile=="windows" else "power")
            test("coverage")
            scale=test("coverage-scale")
            if args.stress:
                # Bind only this run's freshly generated synthetic sample. The
                # WPF test independently checks every file type, size and hash.
                records=[json.loads(line) for line in scale.read_text("utf-8-sig").splitlines()
                         if line.startswith('{"output":')]
                if len(records)!=1 or records[0].get("observations")!=300000 or records[0].get("actualPayloadFiles")!=0:
                    raise RuntimeError("Missing coverage stress fixture output")
                generated=Path(records[0]["output"])
                if generated.parent!=ART/"coverage-scale" or not re.fullmatch("[a-f0-9]{32}",generated.name):
                    raise RuntimeError("Unexpected coverage stress fixture location")
                validate_path(generated)
                with_test_env({"APFS_READER_COVERAGE_SCALE_ID":generated.name},
                    lambda:check("desktop-coverage-stress","--coverage-stress"))
            test("lookup")
            python("check-lookup",exe)
            python("check-index",exe)
            python("check-metadata",exe)
            python("check-batches",exe)
            python("check-coverage",exe)
            python("check-tags",exe)
            python("check-input")
            # All drives and Explorer calls in this workflow are simulated.
            check("desktop-navigation","--desktop-navigation")
            if args.profile=="windows":
                python("build-shell")
                if args.view:
                    python("build-view","--test-only")
                    test("shell-view")
                if args.media:
                    python("media-sample")
                    check("desktop-media","--thumbnail-only")
                    python("check-media",exe,"--mount","--fresh")
                for case in ("compression-mount","udif-mount","sparse-mount","mount","pairs","shell","shell-outcomes","stream-mount",
                             "link-mount","stream-claims-mount","activity-mount","app-drive","workspace-mount","native-drive","fresh-mount","cycle-mount","bridge","wide","explorer"):
                    test(case)
                check("drive-center","--drive-center")
                check("new-volume-dialog","--new-volume-dialog")
                check("new-volume-modal","--new-volume-modal")
                check("recovery-ui","--recovery-ui",fixtures[0][0])
                if args.driver_lab:
                    check("device-workspace-dialog","--device-workspace-dialog")
                    check("live-home","--live-home")
                    python("check-volume-choice",exe)
                    test("indexed-drive")
                    python("check-host-recovery")
                    test("live-mount")
                    test("live-query")
                    python("check-new-drive",exe,"16")
                    python("check-shell-roundtrip",exe)
                    disk=python("check-disk-drive",exe,"512","4").read_text("utf-8-sig").splitlines()
                    if not disk or not re.fullmatch("FRESH  fresh-apfs-[a-f0-9]{32}",disk[0]):
                        raise RuntimeError("Missing private disk fixture")
                    messages=[json.loads(line) for line in disk[1:]]
                    proofs=[e["receipt"] for e in messages if e.get("action")=="disk"]
                    if len(proofs)!=1 or not re.fullmatch("[a-f0-9]{64}",proofs[0]) or messages[-1].get("action")!="passed":
                        raise RuntimeError("Missing verified disk receipt")
                    check("disk-dialog","--disk-dialog",disk[0].split()[1],proofs[0])
                    run("check-disk-resume",[sys.executable,"-I","-B","-X","utf8","-u",
                                             ROOT/"tools/check-disk-drive.py",exe,"4096","4","--resume"])
                    python("check-new-volume-transfer",exe,"192")
                    resume=python("check-resume-drive",exe,"4").read_text("utf-8-sig").splitlines()
                    if not resume or not re.fullmatch("FRESH  fresh-apfs-[a-f0-9]{32}",resume[0]):
                        raise RuntimeError("Missing private resume fixture")
                    messages=[json.loads(line) for line in resume[1:]]
                    hashes=[m["sha256"] for m in messages if m.get("action")=="source-retained"]
                    if len(hashes)!=1 or not re.fullmatch("[a-f0-9]{64}",hashes[0]) or messages[-1].get("action")!="passed":
                        raise RuntimeError("Missing verified previous image digest")
                    check("resume-dialog","--resume-dialog",resume[0].split()[1],hashes[0])
                    continued=python("check-continued-drive",exe).read_text("utf-8-sig").splitlines()
                    if not continued or not re.fullmatch("FRESH  fresh-apfs-[a-f0-9]{32}",continued[0]):
                        raise RuntimeError("Missing private history fixture")
                    events=[json.loads(line) for line in continued[1:]]
                    proofs=[e for e in events if e.get("action")=="saved-proof"]
                    retained=[e for e in events if e.get("action")=="source-retained"]
                    refused=[e.get("reason") for e in events if e.get("action")=="history-refused"]
                    if (len(proofs)!=1 or not re.fullmatch("[a-f0-9]{64}",proofs[0]["digest"]) or
                        len(retained)!=1 or refused!=["missing","changed"] or
                        not (2<=retained[0]["start"]<=7<proofs[0]["xid"]==retained[0]["resumed"]<retained[0]["final"]) or
                        [e.get("sha256") for e in events if e.get("action")=="idle-identical"]!=[retained[0]["sha256"]] or
                        [e["name"] for e in events if e.get("action")=="recovered"]!=["rescued.apfs","second.apfs"] or
                        events[-1]!={"action":"passed","images":8,"workspaces":6}):
                        raise RuntimeError("Incomplete history verification or missing publication receipt")
                    check("history-dialog","--history-dialog",continued[0].split()[1],proofs[0]["digest"])
                python("check-drive-host",exe)
                python("check-workspace-host",exe)
                python("check-workspace-busy",exe)
                python("check-image-busy",exe)
                python("check-workspace-transfer",exe)
                python("check-image-options",exe)
                generated=python("check-image-drive",exe).read_text("utf-8-sig").splitlines()
                test_id=re.fullmatch(r"FRESH  fresh-apfs-([a-f0-9]{32})",generated[0])
                seed_hash=re.fullmatch(r"seed\.apfs  ([A-F0-9]{64})",generated[1])
                receipts=[json.loads(line) for line in generated if line.startswith('{"action": "bound"')]
                if test_id is None or seed_hash is None or len(receipts)!=2 or not all(
                        re.fullmatch(r"[A-F0-9]{64}",row["sha256"]) for row in receipts):
                    raise RuntimeError("Missing independently verified image or detach identities")
                validate_path(ART/"scratch"/("fresh-apfs-"+test_id[1]))
                check("image-dialog","--image-dialog",test_id[1],seed_hash[1],receipts[0]["sha256"])
                python("check-streams",exe,"--mount")
                check("desktop")
                python("check-cli")
            else:
                python("check-streams",exe)
                test("activity")
                test("compression")
                test("udif")
                test("sparse")
                check("desktop","--render-only")
        if args.preview:
            python("preview",args.preview,revision)
            receipt=ART/"previews"/args.preview/"receipt.json"
            validate_path(receipt)
            info=json.loads(receipt.read_bytes())
            if (info.get("git")!=revision or info.get("version")!=meta["version"] or
                    info.get("channel")!="preview" or info.get("liveWindowsIntegration") is not False or
                    info.get("signed") is not False or info.get("zip")!="APFS Reader "+meta["version"]+" Preview-win-x64.zip"
                    or fingerprint(receipt.parent/info["zip"])!=info.get("sha256")):
                raise RuntimeError("Unexpected preview receipt")
            meta["preview"]=info
            print("Preview",receipt.parent.relative_to(ROOT)/info["zip"],info["sha256"],flush=True)
        if args.package:
            python("stage",args.package)
            receipt=ART/"releases"/args.package/"receipt.json"
            meta["release"]=json.loads(receipt.read_bytes())
            launchers=list(receipt.parent.glob("APFS Reader */APFSReader.exe"))
            if len(launchers)!=1:raise RuntimeError("Missing staged desktop launcher")
            run("packaged-drive-ui",[ROOT/"checks"/bin_dir/"Apfs.DesktopTests.exe",
                                    "--center-external",launchers[0].parent])
            run("packaged-image-drive",[sys.executable,"-I","-B","-X","utf8",ROOT/"tools/check-image-drive.py",
                                     launchers[0].parent/"apfs.exe"])
            run("packaged-image-desktop",[sys.executable,"-I","-B","-X","utf8",ROOT/"tools/check-image-desktop.py",
                                         launchers[0].parent/"apfs.exe",ROOT/"checks"/bin_dir/"Apfs.DesktopTests.exe"])
            run("packaged-recovery",[sys.executable,"-I","-B","-X","utf8",ROOT/"tools/check-recovery.py",
                                      launchers[0].parent/"apfs.exe",*fixtures[0]])
            if args.driver_lab:
                run("packaged-resume-desktop",[sys.executable,"-I","-B","-X","utf8",ROOT/"tools/check-new-desktop.py",
                                               launchers[0].parent/"apfs.exe",ROOT/"checks"/bin_dir/"Apfs.DesktopTests.exe",
                                               "--resume"])
                run("packaged-continued-desktop",[sys.executable,"-I","-B","-X","utf8",ROOT/"tools/check-new-desktop.py",
                                                  launchers[0].parent/"apfs.exe",ROOT/"checks"/bin_dir/"Apfs.DesktopTests.exe",
                                                  "--continue"])
                run("packaged-continued-drive",[sys.executable,"-I","-B","-X","utf8",ROOT/"tools/check-continued-drive.py",
                                                launchers[0].parent/"apfs.exe"])
                run("packaged-new-drive",[sys.executable,"-I","-B","-X","utf8",ROOT/"tools/check-new-drive.py",
                                          launchers[0].parent/"apfs.exe","128"])
                run("packaged-disk-drive",[sys.executable,"-I","-B","-X","utf8",ROOT/"tools/check-disk-drive.py",
                                            launchers[0].parent/"apfs.exe","4096","16"])
                run("packaged-disk-resume",[sys.executable,"-I","-B","-X","utf8",ROOT/"tools/check-disk-drive.py",
                                             launchers[0].parent/"apfs.exe","512","4","--resume"])
                run("packaged-disk-desktop",[sys.executable,"-I","-B","-X","utf8",ROOT/"tools/check-new-desktop.py",
                                              launchers[0].parent/"apfs.exe",ROOT/"checks"/bin_dir/"Apfs.DesktopTests.exe",
                                              "--disk-image"])
                run("packaged-new-desktop",[sys.executable,"-I","-B","-X","utf8",ROOT/"tools/check-new-desktop.py",
                                             launchers[0].parent/"apfs.exe",ROOT/"checks"/bin_dir/"Apfs.DesktopTests.exe"])
        meta["passed"]=True
    except BaseException as exc:
        meta["failure"]=str(exc)[:1500]
        raise
    finally:
        meta["finishedUtc"]=dt.datetime.now(dt.timezone.utc).isoformat()
        with (folder/"verification.json").open("x",encoding="utf-8") as output:
            json.dump(meta,output,indent=2,ensure_ascii=False)
            output.write("\n")
    print("PASS",args.profile,len(meta["steps"]),"steps",flush=True)

if __name__=="__main__":
    main()
