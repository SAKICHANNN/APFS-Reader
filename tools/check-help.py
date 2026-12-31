"""Check CLI help in both languages. Never supply a source or request a drive."""
import argparse
from pathlib import Path
import re
import subprocess as sp

ROOT = Path(__file__).resolve().parents[1]
DEFAULT = ROOT / "src/Cli/bin/Release/net10.0-windows/apfs.exe"
CREDIT = "WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos"


def run(exe, *args, code=0):
    result = sp.run([exe, *args], cwd=ROOT, stdin=sp.DEVNULL, capture_output=True,
                    encoding="utf-8", creationflags=sp.CREATE_NO_WINDOW, timeout=20)
    if result.returncode != code:
        raise RuntimeError(f"Unexpected result for help {args!r}: {result.returncode}")
    if code:
        if result.stdout or "apfs help" not in result.stderr:
            raise RuntimeError("Invalid help request should show only a usage error")
    elif result.stderr or CREDIT not in result.stdout or "https://github.com/winfsp/winfsp" not in result.stdout:
        raise RuntimeError("Missing credit or unexpected diagnostic")
    return result.stdout


def check(exe):
    source = (ROOT / "src/Cli/Options.cs").read_text("utf-8")
    cases = source.split("var commandOptions=command switch", 1)[1].split("_=>throw", 1)[0]
    commands = set(re.findall(r'"([a-z][\w-]+)"', "\n".join(row.split("=>")[0] for row in cases.splitlines())))
    if len(commands) < 34:
        raise RuntimeError("The help inventory did not cover the parser")
    default = run(exe)
    if "apfs tree --demo" not in default or "apfs help attach" not in default or len(default.splitlines()) > 22:
        raise RuntimeError("Expected a concise, offline start page")
    syntax = {}
    for language in ("en", "zh"):
        page = run(exe, "help", "--lang", language)
        if bool(re.search("[\\u4e00-\\u9fff]", page)) != (language == "zh"):
            raise RuntimeError("Wrong language in the reference")
        usage = [line for line in page.splitlines() if line.startswith("apfs ")]
        if {line.split()[1] for line in usage} != commands:
            raise RuntimeError("Help and supported command names differ")
        syntax[language] = usage
        for command in sorted(commands):
            topic = run(exe, "help", command, "--lang", language)
            if command == "edit-drive" and not all(item in topic for item in (
                    "--preview", "--expected SHA256", "--drive T", "NEW.apfs.apfswork", "NEW.img.apfswork",
                    "--image SOURCE.img --to NEW.img --preview", "--to NEW.img --drive T", "GPT", "192 MiB",
                    "deleted files" if language == "en" else "已删除")):
                raise RuntimeError("Missing editable copy preview or privacy warning")
            if ("--preserve-volume" in topic) != (command == "save-image"):
                raise RuntimeError(f"Unexpected private revision option in {command}")
            if command == "save-image" and not all(item in topic for item in (
                    "--preserve-volume --expected-workspace SHA256", "deleted files" if language == "en" else "已删除")):
                raise RuntimeError("Missing workspace check or private-copy warning")
            if command == "save-image" and not all(item in topic for item in (
                    "SOURCE.img", "PRIVATE.img", "192 MiB", "new GPT IDs" if language == "en" else "新的 GPT 编号")):
                raise RuntimeError("Missing GPT copy usage or identity change")
            if ("--review-id" in topic) != (command == "save-image"):
                raise RuntimeError(f"Unexpected recovery option in {command}")
            if command == "save-image" and not all(item in topic for item in (
                    "--preserve-volume --preview", "--preserve-volume --review-id ID",
                    "older than your last edits" if language == "en" else "无法确认是否为最新版本")):
                raise RuntimeError("Missing recovery confirmation or freshness warning")
            if ("--fit" in topic) != (command == "save-image"):
                raise RuntimeError(f"Unexpected automatic image sizing in {command}")
            if ("--sparse" in topic) != (command in ("create-image", "save-image")):
                raise RuntimeError(f"Unexpected sparse storage options in {command}")
            shown = [line for line in topic.splitlines() if line.startswith("apfs ")]
            if shown != [line for line in usage if line.split()[1] == command]:
                raise RuntimeError(f"Mixed or missing examples for {command}")
            common = set(re.findall(r"^  (--[a-z-]+) +", topic, flags=re.MULTILINE))
            if command == "inspect" and ({"--snapshot", "--allow-partial", "--check-space"} & common
                                         or not {"--segment", "--device", "--volume"} <= common):
                raise RuntimeError("Inspection options must follow the parser")
            if command in ("attach", "mount") and not all(word in topic for word in
                    ("--resource-streams", "AFP_Resource", "apfs copy")):
                raise RuntimeError("Missing resource fork instructions")
        for command in ("attach", "detach", "new-drive", "edit-drive"):
            if run(exe, command, "--help", "--lang", language) != run(exe, "help", command, "--lang", language):
                raise RuntimeError("Help aliases disagree")
    if syntax["zh"] != syntax["en"]:
        raise RuntimeError("The two languages show different command syntax")
    for args in (("help", "other"), ("help", "mount", "detach"), ("help", "--lang", "fr"),
                 ("help", "--lang", "en", "--lang", "zh"), ("detach", "--help", "--drive")):
        run(exe, *args, code=2)
    print(f"PASS  {len(commands)} help topics in two languages, matching syntax, safe help aliases and invalid input")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("exe", nargs="?", type=Path, default=DEFAULT)
    check(parser.parse_args().exe.resolve(strict=True))
