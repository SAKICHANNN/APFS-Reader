"""检查命名流选项。仅 --mount 会临时挂载指定公开样本和随附示例。"""
import argparse
from concurrent.futures import ThreadPoolExecutor
import ctypes
import hashlib
import json
from pathlib import Path
import subprocess as sp
import time

ROOT = Path(__file__).resolve().parents[1]
parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("exe", type=Path, nargs="?", default=ROOT/"src/Cli/bin/Release/net10.0-windows/apfs.exe")
parser.add_argument("--mount", action="store_true", help="使用两个空闲盘符验证单盘和双盘挂载")
options = parser.parse_args()
exe = options.exe.resolve()
flag = "--resource-streams"
sample = ROOT/"artifacts/fixtures/case_sensitive.img"
demo = exe.parent/"Demo.apfs"
if not demo.exists():
    demo = exe.parent/"runtime/Demo.apfs"
if hashlib.sha256(sample.read_bytes()).hexdigest() != "8e7ae7cb2b6d27c48f465635d000aa4a5004cbc21cf5777b681f7369c414ccc2" or \
   hashlib.sha256(demo.read_bytes()).hexdigest() != "f66c3127dc608c90241feaf477c80bb14ba52d1668c42ede1a6e1c2adabb26d7":
    raise RuntimeError("样本与已知摘要不符")


def run(*args, code=0, error=None):
    result = sp.run([exe, *args, "--quiet"], input=b"\r\n", cwd=ROOT, capture_output=True,
                    timeout=60, creationflags=sp.CREATE_NO_WINDOW)
    message = result.stderr.decode("utf-8", "replace")
    assert result.returncode == code and (error is None or error in message), (args, result.returncode, message)
    return result.stdout.decode("utf-8")


help_text = run("help", "--lang", "zh")
assert all(word in help_text for word in (flag, "AFP_Resource", "默认关闭", "压缩文件", "apfs copy"))
for command in ("tree", "stat", "hash", "copy", "verify-local", "diff", "check"):
    assert not run(command, flag, code=2, error="未知或不适用的选项 "+flag)
assert not run("mount", flag, flag, code=2, error="选项重复")
assert not run("mount", flag, "true", code=2, error="未知或不适用的选项 true")
assert not run("mount", flag, code=2, error="请指定一个来源")
payload = b"Resource fork data\n"
info = json.loads(run("hash", "--image", sample, "--path", "dir/resourcefork",
                      "--attribute", "com.apple.ResourceFork", "--json"))
assert info["length"] == len(payload) and info["same"] and info["first"] == hashlib.sha256(payload).hexdigest()
print("通过  命令行帮助、选项范围、重复参数和公开样本资源分支摘要")
if not options.mount:
    raise SystemExit(0)

kernel = ctypes.WinDLL("kernel32", use_last_error=True)
query = kernel.QueryDosDeviceW
query.argtypes = [ctypes.c_wchar_p, ctypes.c_wchar_p, ctypes.c_uint32]
query.restype = ctypes.c_uint32
volume = kernel.GetVolumeInformationW
word = ctypes.c_uint32
volume.argtypes = [ctypes.c_wchar_p, ctypes.c_wchar_p, word, ctypes.POINTER(word), ctypes.POINTER(word),
                   ctypes.POINTER(word), ctypes.c_wchar_p, word]
volume.restype = ctypes.c_int
open_file = kernel.CreateFileW
open_file.argtypes = [ctypes.c_wchar_p, word, word, ctypes.c_void_p, word, word, ctypes.c_void_p]
open_file.restype = ctypes.c_void_p
read_file = kernel.ReadFile
read_file.argtypes = [ctypes.c_void_p, ctypes.c_void_p, word, ctypes.POINTER(word), ctypes.c_void_p]
read_file.restype = ctypes.c_int
close_file = kernel.CloseHandle
close_file.argtypes = [ctypes.c_void_p]
close_file.restype = ctypes.c_int


def free(letter):
    buffer = ctypes.create_unicode_buffer(32768)
    return not query(letter+":", buffer, len(buffer)) and ctypes.get_last_error() == 2


def released():
    until = time.monotonic()+5
    while time.monotonic() < until:
        if free(left) and free(right):
            return
        time.sleep(0.05)
    raise RuntimeError("测试盘符未全部释放")


def check_volume(letter, enabled):
    root = letter+":\\"
    flags = word()
    fs = ctypes.create_unicode_buffer(64)
    if not volume(root, None, 0, None, None, ctypes.byref(flags), fs, len(fs)):
        raise ctypes.WinError(ctypes.get_last_error())
    if fs.value != "APFS-RO" or not flags.value & 0x80000 or bool(flags.value & 0x40000) != enabled:
        raise RuntimeError(f"{root} 的文件系统或只读、命名流标记不符合预期")
    return Path(root)


def check_fork(path, enabled):
    # Python 的文件接口可能只保留 errno 22。直接检查 Windows 的原始错误码。
    handle = open_file(str(path), 0x80000000, 7, None, 3, 0, None)
    if handle == ctypes.c_void_p(-1).value:
        error = ctypes.get_last_error()
        if enabled or error not in (2, 3, 123):
            raise ctypes.WinError(error)
        return
    try:
        if not enabled:
            raise AssertionError("默认挂载意外提供了命名流")
        buffer = ctypes.create_string_buffer(len(payload)+1)
        count = word()
        if not read_file(handle, buffer, len(buffer), ctypes.byref(count), None):
            raise ctypes.WinError(ctypes.get_last_error())
        assert buffer.raw[:count.value] == payload
    finally:
        close_file(handle)


def inspect_live(args, enabled, pair):
    with sp.Popen([exe, *args, "--json", "--quiet"], cwd=ROOT, stdin=sp.PIPE, stdout=sp.PIPE,
                  stderr=sp.PIPE, creationflags=sp.CREATE_NO_WINDOW) as client, ThreadPoolExecutor(1) as pool:
        try:
            mounted = json.loads(pool.submit(client.stdout.readline).result(timeout=60))
            assert mounted["type"] == "mounted" and mounted["readOnly"] and mounted["resourceStreams"] is enabled
            note = mounted["resourceStreamNote"]
            assert "apfs copy" in note and "AFP_Resource" in note and ("压缩文件" in note if enabled else "只提供正文" in note)
            current = check_volume(left, enabled)
            assert mounted["root"] == str(current)
            if pair:
                other = check_volume(right, enabled)
                assert mounted["referenceRoot"] == str(other) and mounted["referenceResourceStreams"] is enabled
                assert mounted["current"]["checkpoint"] == 20 and mounted["reference"]["checkpoint"] == 16
                assert (current/"旅行手记/海岸日记.txt").read_bytes() != (other/"旅行手记/海岸日记.txt").read_bytes()
            else:
                assert "referenceResourceStreams" not in mounted and (current/"dir/resourcefork").read_bytes() == b""
                check_fork(current/"dir/resourcefork:AFP_Resource", enabled)
        finally:
            client.stdin.close()
            try:
                client.wait(timeout=20)
            except sp.TimeoutExpired:
                client.kill()
                client.wait()
                raise
            finally:
                released()
        assert client.returncode == 0, client.stderr.read().decode("utf-8", "replace")
        stopped = json.loads(client.stdout.read())
        assert stopped["type"] == "unmounted" and not stopped["lost"] and stopped["errors"] == 0


left, right = [letter for letter in "RSTUVWXYZQPONMLKJIHGFED" if free(letter)][:2]
single = ["mount", "--image", sample, "--drive", left]
dual = ["mount", "--demo", "--drive", left, "--reference-drive", right, "--from-checkpoint", "16"]
assert not run(*dual, flag, "--json", code=1, error="--allow-partial")
released()
for enabled in (False, True):
    for pair in (False, True):
        args = [*dual, "--allow-partial"] if pair else single
        if enabled:
            args = [*args, flag]
        inspect_live(args, enabled, pair)
        text = run(*args)
        released()
        assert text.count("资源分支已开启" if enabled else "资源分支已关闭") == 1+int(pair)
        assert "AFP_Resource" in text and "apfs copy" in text and "已卸载" in text
print("通过  单盘和双盘命名流开关、历史确认、Windows 卷标志、资源分支读回、文本和 JSON 输出及卸载")
