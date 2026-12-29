"""Windows integration test only. The shell probe is never staged with the app."""
from pathlib import Path
import runpy
import subprocess as sp

root=Path(__file__).resolve().parents[1]
out=root/"artifacts"/"shell-lab"
out.mkdir(exist_ok=True)
compiler,env=runpy.run_path(str(root/"tools/build-native.py"))["msvc"]()
for probe in ("ShellProbe","MediaProbe"):
    result=sp.run([compiler,"/nologo","/std:c++17","/EHsc","/MT","/O2","/W4","/WX","/utf-8",
        "/DUNICODE","/D_UNICODE","/DNDEBUG","/guard:cf","/GS","/sdl",f"/Fo{probe}.obj",
        str(root/f"tests/{probe}.cpp"),"ole32.lib","shell32.lib","uuid.lib","propsys.lib","gdi32.lib","bcrypt.lib",
        "/link","/DYNAMICBASE","/NXCOMPAT","/CETCOMPAT","/GUARD:CF","/Brepro",
        "/MANIFEST:EMBED","/SUBSYSTEM:CONSOLE",f"/OUT:{probe}.exe"],
        env=env,cwd=out,stdout=sp.PIPE,stderr=sp.STDOUT,creationflags=sp.CREATE_NO_WINDOW)
    print(result.stdout.decode("mbcs","replace"))
    if result.returncode:
        raise SystemExit(result.returncode)
