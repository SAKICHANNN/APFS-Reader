"""Build the x64 reader bridge and decoder from pinned source trees."""
import argparse
import hashlib
import io
import os
from pathlib import Path
import shutil
import subprocess as sp
import tarfile
from urllib.request import urlopen

ROOT = Path(__file__).resolve().parents[1]
SOURCE = ROOT / "artifacts" / "lzfse"
OUT = ROOT / "artifacts" / "native"
REV = "e634ca58b4821d9f3d560cdc6df5dec02ffc93fd"
UPSTREAM = "https://github.com/lzfse/lzfse.git"
XZREV = "52f2742ffcc8e19ad8fed94c03b8b16337b28bd0"

def dependency(name, prefix, digest, urls, files):
    """Only materialize regular files on a fixed, local allowlist."""
    home = ROOT / "artifacts"
    archive = home / name
    if not archive.exists() and os.getenv("APFS_BUILD_OFFLINE")!="1":
        for url in urls:
            try:
                with urlopen(url, timeout=40) as response:
                    body = response.read(1_500_000)
                if hashlib.sha256(body).hexdigest() == digest:
                    with archive.open("xb") as target:
                        target.write(body)
                    break
            except OSError as error:
                print("Could not retrieve", url, error)
    if not archive.is_file() or archive.stat().st_size > 1_500_000:
        raise RuntimeError("Missing verified dependency " + name)
    data = archive.read_bytes()
    if hashlib.sha256(data).hexdigest() != digest:
        raise RuntimeError("Source verification failed for " + name)
    src = home / "third-party" / prefix
    src.mkdir(parents=True, exist_ok=True)
    with tarfile.open(fileobj=io.BytesIO(data), mode="r:gz") as stream:
        for file in files:
            member = stream.getmember(prefix + "/" + file)
            if not member.isfile() or member.size > 500_000:
                raise RuntimeError("Unexpected dependency entry " + file)
            content = stream.extractfile(member).read()
            path = src / Path(file).name
            if not path.exists():
                with path.open("xb") as target:
                    target.write(content)
            elif not path.is_file() or path.read_bytes() != content:
                raise RuntimeError("Modified source " + path.name)
    if any(not p.is_file() or p.is_symlink() for p in src.iterdir()) or \
            {p.name for p in src.iterdir()} != {Path(f).name for f in files}:
        raise RuntimeError("Unexpected files in " + prefix)
    return src

def image_codecs():
    bz = dependency("bzip2-1.0.8.tar.gz", "bzip2-1.0.8",
        "ab5a03176ee106d3f0fa90e381da478ddae405918153cca248e682cd0c4a2269",
        ["https://sourceware.org/pub/bzip2/bzip2-1.0.8.tar.gz",
         "https://deb.debian.org/debian/pool/main/b/bzip2/bzip2_1.0.8.orig.tar.gz"],
        ["bzlib.h", "bzlib_private.h", "bzlib.c", "huffman.c", "crctable.c",
         "decompress.c", "randtable.c", "compress.c", "blocksort.c", "LICENSE"])
    xz = dependency("xz-embedded.tar.gz", "xz-embedded-" + XZREV,
        "971cb85cda03d4280c801671cf8f3fcbd7e1d194e90db6cc8fc4acc8f57a61dc",
        ["https://codeload.github.com/tukaani-project/xz-embedded/tar.gz/" + XZREV],
        ["COPYING", "userspace/xz_config.h", "linux/include/linux/xz.h"] +
        ["linux/lib/xz/" + f for f in ["xz_private.h", "xz_stream.h", "xz_lzma2.h",
         "xz_crc32.c", "xz_crc64.c", "xz_sha256.c", "xz_dec_lzma2.c", "xz_dec_stream.c"]])
    return bz, xz

def run(*args, **kwargs):
    return sp.check_output(args, creationflags=sp.CREATE_NO_WINDOW, **kwargs)

def compile_native(args, env):
    proc = sp.run(args, creationflags=sp.CREATE_NO_WINDOW, env=env, cwd=OUT,
                  stdout=sp.PIPE, stderr=sp.STDOUT)
    if proc.returncode:
        print(proc.stdout.decode("mbcs", "replace"))
        raise RuntimeError("Compilation failed: " + str(proc.returncode))

def msvc():
    vswhere = Path(os.environ["ProgramFiles(x86)"]) / "Microsoft Visual Studio/Installer/vswhere.exe"
    vs = Path(run(str(vswhere), "-latest", "-products", "*", "-requires",
                  "Microsoft.VisualStudio.Component.VC.Tools.x86.x64", "-property",
                  "installationPath", "-utf8").decode("utf-8-sig").strip())
    vc = vs / "VC/Auxiliary/Build/vcvars64.bat"
    if not vc.is_file():
        raise RuntimeError("Install the x64 MSVC build tools")
    windows = Path(os.environ["SystemRoot"])
    system = windows / "System32"
    shell = str(system / "cmd.exe")
    # vcvars extends PATH inside cmd.exe. In a developer shell this can
    # exceed the 8191-character expansion limit before the first compiler
    # starts. Use only Windows tools for the child that locates the SDK.
    paths = (system, windows, system / "Wbem", system / "WindowsPowerShell/v1.0")
    bootstrap = os.environ.copy()
    bootstrap["PATH"] = os.pathsep.join(map(str, paths))
    lines = sp.check_output(f'"{shell}" /d /u /c call "{vc}" >nul && set', env=bootstrap,
                            creationflags=sp.CREATE_NO_WINDOW).decode("utf-16le").splitlines()
    env = {k.upper(): v for line in lines if "=" in line and not line.startswith("=")
           for k, v in [line.split("=", 1)]}
    compiler = Path(env["VCTOOLSINSTALLDIR"]) / "bin/Hostx64/x64/cl.exe"
    return str(compiler), env

def codec(compiler, env):
    if not SOURCE.exists():
        if os.getenv("APFS_BUILD_OFFLINE")=="1":
            raise RuntimeError("Missing pinned LZFSE source in offline mode. Run tools/verify.py with --fetch first.")
        SOURCE.parent.mkdir(parents=True, exist_ok=True)
        run("git", "init", "--template=", str(SOURCE))
        run("git", "-C", str(SOURCE), "config", "core.autocrlf", "false")
        run("git", "-C", str(SOURCE), "fetch", "--no-tags", "--no-recurse-submodules", "--depth", "1", UPSTREAM, REV)
        run("git", "-C", str(SOURCE), "checkout", "--detach", REV)
    if run("git", "-C", str(SOURCE), "rev-parse", "HEAD").strip().decode() != REV or \
       run("git", "-C", str(SOURCE), "status", "--porcelain", "--ignored", "--", "src", "LICENSE").strip():
        raise RuntimeError("Expected an unmodified, pinned lzfse source directory")
    src = SOURCE / "src"
    files = [str(src / f) for f in ["lzfse_decode_base.c", "lzfse_fse.c", "lzvn_decode_base.c"]]
    bz, xz = image_codecs()
    files.extend(str(p) for tree in (bz, xz) for p in sorted(tree.glob("*.c")))
    dll = OUT / "Apfs.Decode.dll"
    compile_native([str(compiler), "/nologo", "/LD", "/MT", "/O2", "/guard:cf", "/GS", "/sdl",
            "/Gy", "/DBZ_NO_STDIO", "/DWIN32_LEAN_AND_MEAN", "/DNOMINMAX",
            "/DXZ_DEC_SINGLE", "/DXZ_USE_CRC64", "/DXZ_USE_SHA256",
            "/I" + str(bz), "/I" + str(xz), "/I" + str(src), "/DNDEBUG", "/D_CRT_SECURE_NO_WARNINGS",
            "/WX", str(ROOT / "native/image.c"), str(ROOT / "native/decode.c"),
            *files, "/link", "/DYNAMICBASE", "/NXCOMPAT", "/CETCOMPAT", "/GUARD:CF",
            "/Brepro", "/OPT:REF", "/OUT:" + str(dll)], env)
    (OUT / "LICENSE-lzfse.txt").write_bytes(run("git", "-C", str(SOURCE), "show", REV + ":LICENSE"))
    shutil.copyfile(bz / "LICENSE", OUT / "LICENSE-bzip2.txt")
    shutil.copyfile(xz / "COPYING", OUT / "LICENSE-xz-embedded.txt")
    print("Apfs.Decode.dll SHA-256", hashlib.sha256(dll.read_bytes()).hexdigest())

def bridge(compiler, env, lab=False):
    name = "Apfs.Bridge.Lab" if lab else "Apfs.Bridge"
    binary = OUT / (name + ".exe")
    config = ["/DAPFS_LAB"] if lab else []
    rc = Path(env["WINDOWSSDKVERBINPATH"]) / "x64/rc.exe"
    resource = name + ".res"
    sp.run([str(rc), "/nologo", *config, "/fo", resource, str(ROOT / "native/bridge.rc")],
           creationflags=sp.CREATE_NO_WINDOW, check=True, env=env, cwd=OUT)
    sp.run([compiler, "/nologo", "/std:c++17", "/EHsc", "/MT", "/O2", "/W4", "/WX", "/utf-8",
            "/DUNICODE", "/D_UNICODE", "/DNDEBUG", "/guard:cf", "/GS", "/sdl", *config,
            "/Fo" + name + ".obj", str(ROOT / "native/bridge.cpp"), resource, "advapi32.lib", "cfgmgr32.lib",
            "/link", "/DYNAMICBASE", "/NXCOMPAT", "/CETCOMPAT", "/GUARD:CF", "/Brepro",
            "/MANIFEST:EMBED", "/SUBSYSTEM:CONSOLE" if lab else "/SUBSYSTEM:WINDOWS",
            "/ENTRY:wmainCRTStartup", "/OUT:" + str(binary)],
           creationflags=sp.CREATE_NO_WINDOW, check=True, env=env, cwd=OUT)
    print(binary.name, "SHA-256", hashlib.sha256(binary.read_bytes()).hexdigest())

if __name__ == "__main__":
    options=argparse.ArgumentParser()
    options.add_argument("--codec-only",action="store_true")
    args=options.parse_args()
    OUT.mkdir(parents=True, exist_ok=True)
    cl, environment = msvc()
    codec(cl, environment)
    if not args.codec_only:
        bridge(cl, environment)
        bridge(cl, environment, lab=True)
