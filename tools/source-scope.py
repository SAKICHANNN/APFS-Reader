"""Review the exact Git tree and its source export without reading test outputs."""
import argparse
import hashlib
from io import BytesIO
from pathlib import Path, PurePosixPath
import re
import subprocess
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parents[1]
PREFIX = "APFSReader/"
MAX_BYTES = 1024 * 1024
ROOT_FILES = {".gitattributes", ".gitignore", "LICENSE", "ApfsReader.slnx",
              "Directory.Build.props", "Directory.Build.targets"}
SUFFIXES = {".cs", ".csproj", ".cpp", ".c", ".h", ".py", ".xaml", ".rc",
            ".manifest", ".md", ".svg", ".txt", ".yml", ".yaml"}
DENIED_DIRS = {".git", ".vs", "artifacts", "bin", "obj", "__pycache__"}
# Report locations only. Never echo a matched value to a build log.
MARKERS = (
    ("profile path", re.compile(r"(?i)(?:\b[a-z]:/+users/|/(?:home|Users)/[^/\s]+/)")),
    ("machine identifier", re.compile(r"(?i)\bS-1-5-21-\d{5,}-\d{5,}-\d{5,}")),
    ("private key", re.compile(r"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----")),
    ("credential in URL", re.compile(r"(?i)https?://[^/\s]+@")),
    ("access token", re.compile(r"\b(?:github_pat_[a-zA-Z0-9_]{24,}|gh[oprsu]_[a-zA-Z0-9]{28,})\b")),
    ("invisible control", re.compile("[\\u202a-\\u202e\\u2066-\\u2069\\u200b]")),
)


def git(*args):
    return subprocess.check_output(["git", "--no-optional-locks", *args], cwd=ROOT)


def check_path(name):
    path = PurePosixPath(name)
    if (not name or path.is_absolute() or str(path) != name or "\\" in name
            or any(part in ("", ".", "..") or part.casefold() in DENIED_DIRS
                   or part.endswith((" ", ".")) or ":" in part for part in path.parts)
            or any(ord(c) < 32 for c in name)
            or name not in ROOT_FILES and path.suffix not in SUFFIXES):
        raise ValueError("Unexpected path or type in source tree")
    if path.suffix == ".txt" and name not in {"docs/User-Guide.txt", "tools/interop-requirements.txt"}:
        raise ValueError("Unexpected text attachment in source tree")


def check_text(name, data):
    check_path(name)
    if len(data) >= MAX_BYTES or b"\0" in data:
        raise ValueError("Binary or oversized source file: " + name)
    private = {str(p).casefold().replace("\\", "/") for p in (ROOT, Path.home())
               if p != Path(p.anchor)}
    text = data.decode("utf-8-sig")
    if name == "tools/interop-requirements.txt":
        # A single optional reader, one pinned version and exactly two
        # wheel hashes. Reject pip options, links or extra dependencies.
        lines = [line for line in text.splitlines() if not line.startswith("# ")]
        if (len(lines) != 3 or not re.fullmatch(r"libfsapfs-python==[0-9]{8} \\", lines[0])
                or not re.fullmatch(r"    --hash=sha256:[0-9a-f]{64} \\", lines[1])
                or not re.fullmatch(r"    --hash=sha256:[0-9a-f]{64}", lines[2])):
            raise ValueError("Unexpected optional reader requirements")
    for line_no, line in enumerate([name, *text.splitlines()]):
        line = line.replace("\\\\", "/").replace("\\", "/")
        folded = line.casefold()
        if any(path in folded for path in private):
            raise ValueError(f"Local path in {name} at line {line_no}")
        for label, pattern in MARKERS:
            if pattern.search(line):
                raise ValueError(f"Possible {label} in {name} at line {line_no}")


def tree_files(tree):
    # An archive alone could omit tracked content via export-ignore.
    files = {}
    known = set()
    for row in git("ls-tree", "-r", "-l", "-z", tree).split(b"\0"):
        if not row:
            continue
        metadata, raw = row.split(b"\t", 1)
        mode, kind, oid, size = metadata.split()
        name = raw.decode("utf-8")
        check_path(name)
        if (mode not in (b"100644", b"100755") or kind != b"blob"
                or not size.isdigit() or int(size) >= MAX_BYTES or name.casefold() in known):
            raise ValueError("Invalid entry or ambiguous source path")
        files[name] = (oid, int(size))
        known.add(name.casefold())
    required = ROOT_FILES | {"README.md", "THIRD_PARTY_NOTICES.md", "docs/User-Guide.txt"}
    if not required <= files.keys():
        raise ValueError("Missing required source files")
    return files


def verify_tree(tree):
    files = tree_files(tree)
    payload = b"".join(oid + b"\n" for oid, _ in files.values())
    result = subprocess.run(["git", "--no-optional-locks", "cat-file", "--batch"],
                            cwd=ROOT, input=payload, capture_output=True, check=True)
    stream = BytesIO(result.stdout)
    hashes = {}
    for name, (oid, expected) in files.items():
        if stream.readline().split() != [oid, b"blob", str(expected).encode()]:
            raise ValueError("Unexpected blob header")
        data = stream.read(expected)
        if len(data) != expected or stream.read(1) != b"\n":
            raise ValueError("Incomplete blob")
        check_text(name, data)
        hashes[name] = hashlib.sha256(data).digest()
    if stream.read(1):
        raise ValueError("Unexpected trailing data")
    return hashes


def verify(commit):
    if (git("rev-parse", "HEAD").decode().strip() != commit
            or git("status", "--porcelain", "-z")):
        raise ValueError("Stage only from the selected clean revision")
    hashes = verify_tree(commit)
    archive = git("archive", "--format=zip", "--prefix=" + PREFIX, commit)
    with ZipFile(BytesIO(archive)) as source:
        if source.comment != commit.encode("ascii"):
            raise ValueError("Unexpected archive revision")
        seen = set()
        for member in source.infolist():
            if member.is_dir():
                continue
            name = member.filename.removeprefix(PREFIX)
            if (member.filename != PREFIX + name or name in seen or name not in hashes
                    or member.file_size >= MAX_BYTES
                    or hashlib.sha256(source.read(member)).digest() != hashes[name]):
                raise ValueError("Git archive differs from the inspected source")
            seen.add(name)
        if seen != hashes.keys():
            raise ValueError("Source export omitted tracked content")
    print("PASS clean source revision", commit, "files", len(hashes),
          "zip", hashlib.sha256(archive).hexdigest())


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    group = parser.add_mutually_exclusive_group(required=True)
    group.add_argument("--staged", action="store_true", help="check all paths in the Git index")
    group.add_argument("commit", nargs="?", help="full commit ID at the clean checkout's HEAD")
    args = parser.parse_args()
    if args.staged:
        index_tree = git("write-tree").decode().strip()
        print("PASS staged tree", index_tree, "files", len(verify_tree(index_tree)))
    else:
        verify(args.commit)
