"""Build the test-only hidden Shell view probe. Never run or ship it here."""
from hashlib import sha256
import os
from pathlib import Path
import runpy
import subprocess as sp
import sys

if sys.argv[1:] != ["--test-only"]:
    raise SystemExit("Usage: python -B tools/build-view.py --test-only")
root = Path(__file__).resolve().parents[1]
art = root/"artifacts"
scratch = art/"scratch"
out = art/"view-lab"
demo = art/"sample/DemoTimeline.apfs"
source = root/"tests/ViewProbe.cpp"
for file in (scratch, out, demo, source, out/"ViewProbe.obj", out/"ViewProbe.exe"):
    if file.resolve() != file:
        raise ValueError("Unexpected redirect")
if sha256(demo.read_bytes()).hexdigest() != "f66c3127dc608c90241feaf477c80bb14ba52d1668c42ede1a6e1c2adabb26d7":
    raise ValueError("The pinned project demo is required")
scratch.mkdir(exist_ok=True)
out.mkdir(exist_ok=True)
os.environ.update(TEMP=str(scratch), TMP=str(scratch), APFS_BUILD_OFFLINE="1")
compiler, env = runpy.run_path(str(root/"tools/build-native.py"))["msvc"]()
env.update(TEMP=str(scratch), TMP=str(scratch), VSLANG="1033")
result = sp.run([compiler, "/nologo", "/std:c++17", "/EHsc", "/MT", "/O2", "/W4", "/WX", "/utf-8",
                 "/DUNICODE", "/D_UNICODE", "/DNDEBUG", "/guard:cf", "/GS", "/sdl", "/FoViewProbe.obj",
                 str(source), "ole32.lib", "shell32.lib", "uuid.lib", "propsys.lib", "user32.lib", "bcrypt.lib",
                 "/link", "/DYNAMICBASE", "/NXCOMPAT", "/CETCOMPAT", "/GUARD:CF", "/Brepro", "/MANIFEST:EMBED",
                 "/SUBSYSTEM:WINDOWS", "/OUT:ViewProbe.exe"],
                env=env, cwd=out, stdin=sp.DEVNULL, stdout=sp.PIPE, stderr=sp.STDOUT,
                creationflags=sp.CREATE_NO_WINDOW)
print(result.stdout.decode("mbcs", "replace"))
if result.returncode == 0:
    print("Compiled only", sha256((out/"ViewProbe.exe").read_bytes()).hexdigest())
raise SystemExit(result.returncode)
