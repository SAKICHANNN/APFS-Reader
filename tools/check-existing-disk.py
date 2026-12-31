"""Check the fixed existing-disk fixtures and optionally save CLI or desktop copies. No mounts."""
from hashlib import sha256
import json
import os
from pathlib import Path
import re
import runpy
import stat
import subprocess
import sys
from uuid import uuid4


HERE = Path(__file__).parent
GPT = runpy.run_path(str(HERE / "check-gpt-interop.py"))
APFS = runpy.run_path(str(HERE / "check-existing-interop.py"))
FILES = runpy.run_path(str(HERE / "check-interop.py"))
PAD, SIZE, check = GPT["PAD"], APFS["SIZE"], GPT["check"]
DISK = SIZE + 2 * PAD
DIGEST = r" ([A-F0-9]{64})"


def parse(report):
    check(len(report) <= 4096, "Long test transcript")
    lines = report.decode("utf-8-sig").splitlines()
    check(len(lines) == 5 and re.fullmatch(r"PASS  [1-9][0-9]* closed GPT revision checks", lines[-1]),
          "Expected the complete existing-disk transcript")
    for line, pair in zip(lines[:4], ("exact-512", "fold-512", "exact-4096", "fold-4096"), strict=True):
        row = re.fullmatch(r"DISK-INPUT  (existing-disk-[0-9a-f]{32}) " + pair + DIGEST * 7, line)
        check(row, "Invalid test row")
        yield row[1], pair, row.groups()[1:]


def read(path, digest, limit):
    FILES["ordinary"](path)
    info = path.lstat()
    check(stat.S_ISREG(info.st_mode) and info.st_nlink == 1 and 0 < info.st_size <= limit,
          "Unexpected test file")
    with path.open("rb") as stream:
        data = stream.read(limit + 1)
    check(len(data) == info.st_size and sha256(data).hexdigest() == digest.lower(), "File changed")
    return data


def prior(saved, original):
    # On just these pinned fixtures the fourth NXSB is in block eight.
    # Present it to the external reader using only bytes of the result.
    # Hide the fifth descriptor in RAM so a newest-version reader sees XID 4.
    old = saved[32768:36864]
    check(old == original[32768:36864] and old[32:36] == b"NXSB" and
          int.from_bytes(old[16:24], "little") == 4 and saved[8224:8228] == b"NXSB" and
          int.from_bytes(saved[8208:8216], "little") == 5, "Expected both retained descriptors")
    view = bytearray(saved)
    view[:4096] = old
    view[8192:12288] = bytes(4096)
    return bytes(view)


def contents(reader, label, original, saved):
    inventory = APFS["inventory"]
    before = inventory(reader, original, label, 44)
    check(inventory(reader, prior(saved, original), label, 44) == before, "Prior view changed")
    after = inventory(reader, saved, label, 45)
    note, renamed = after.pop("note"), after.pop("renamed")
    empty = before.pop("empty")
    check(renamed[:7] == empty[:7] and renamed[8:] == empty[8:] and empty[0] == 18, "Rename")
    payload = bytes((73 * i + 41 * 17) & 255 for i in range(65539))
    check(note[:4] == (66, 2, stat.S_IFREG | 0o644, {}) and note[8:] == (len(payload), payload), "New file")
    check(after["dir/file"] == after["hardlink"], "Hard link aliases disagree")
    for path in APFS["LINKS"]:
        old, new = before.pop(path), after.pop(path)
        body = bytearray(old[-1])
        body[5:8] = b"\x03\x02\x01"
        check(old[0] == 20 and new[:6] == old[:6] and new[8:] == (len(body), body), "Shared stream edit")
    check(after == before, "Unrelated catalog changes")
    check(APFS["fixture_inodes"](saved, 5)[66][2] == stat.S_IFREG | 0o644, "New native inode")
    return before[APFS["LZFSE"]][-1] is None


def commands(root, rows, ids):
    """Optional real CLI run after independent validation of all four fixture pairs."""
    cli = FILES["ROOT"] / "src/Cli/bin/Release/net10.0-windows/apfs.exe"
    for path in (cli, cli.with_suffix(".dll")):
        FILES["ordinary"](path)
        check(path.is_file(), "Build the Release CLI first")
    run_id = uuid4().hex
    for _, pair, (source, inner, journal, edited, result, review, _) in rows:
        image = root / (pair + ".img")
        log = root / (pair + ".apfswork")
        prefix = pair + "-" + run_id
        output = root / (prefix + "-saved.img")
        recovered = root / (prefix + "-review.img")
        before = set(root.iterdir())
        sector = int(pair.split("-")[1])

        def command(*args, code=0, preserve=True):
            flags = ["--preserve-volume"] if preserve else []
            r = subprocess.run([cli, "save-image", *flags, "--image", image, "--workspace", log,
                                "--json", "--quiet", *args], cwd=FILES["ROOT"], stdin=subprocess.DEVNULL,
                               stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=120)
            check(r.returncode == code, f"Unexpected exit {r.returncode} for {args[0]}")
            if code:
                check(not r.stdout and r.stderr, "Failed save emitted a receipt")
                return
            row = json.loads(r.stdout)
            check(row["type"] == "save-image" and row["diskImage"] and row["preserveVolume"] and
                  row["mayContainDeletedData"], "Missing disk copy disclosures")
            return row

        preview = command("--preview")
        plan = preview["review"]
        check(preview["preview"] and preview["freshnessUnknown"] and plan["freshnessUnknown"] and
              "result" not in preview and plan["reviewId"] == review and plan["imageBytes"] == DISK and
              plan["partitionBytes"] == SIZE and plan["sectorBytes"] == sector and
              plan["minimumFreeBytes"] == DISK + (128 << 20) and plan["sourceSha256"] == source and
              plan["sourcePartitionSha256"] == inner and plan["workspaceSha256"] == journal and
              plan["plannedPartitionSha256"] == edited and "plannedSha256" not in plan, "Wrong disk preview")
        to = ["--to", output]
        checked = ["--expected-workspace", journal.lower()]
        approved = ["--review-id", review.lower()]
        if pair == "exact-512":
            for args in (to, approved, ["--preview", *to], ["--preview", *checked], ["--preview", *approved],
                         [*to, *approved, *checked], [*to, *checked, "--sparse"], [*to, *checked, "--fit"],
                         [*to, *checked, "--size-mib", "4"], [*to, "--review-id", "0" * 64],
                         ["--to", output.with_suffix(".apfs"), *checked], ["--to", image, *checked]):
                command(*args, code=2)
            command(*to, *checked, preserve=False, code=2)
            command(*to, "--review-id", journal, code=1)
            command(*to, "--expected-workspace", review, code=1)
        check(set(root.iterdir()) == before, "Preview or refusal created a file")
        for target, flags in ((output, checked), (recovered, approved)):
            row = command("--to", target, *flags)
            if target == output:
                check("recovery" not in row and "reviewId" not in row, "Lost checked provenance")
                command("--to", target, *flags, code=1)
            else:
                check(row["recovery"] and row["reviewId"] == review and row["freshnessUnknown"],
                      "Lost review provenance")
            saved = row["result"]
            layout = saved["layout"]
            check(saved["path"] == str(target) and saved["bytes"] == DISK and saved["sourceSha256"] == source and
                  saved["sourcePartitionSha256"] == inner and saved["partitionSha256"] == edited and
                  saved["workspaceSha256"] == journal and saved["generation"] == plan["generation"] and
                  saved["volumeId"] == plan["volumeId"] and saved["containerId"] == plan["containerId"],
                  "Unbound disk receipt")
            raw = read(target, saved["sha256"], DISK)
            pair_ids = GPT["frame"](raw[:PAD], raw[-PAD:], sector, SIZE)
            check(len(raw) == DISK and sha256(raw[PAD:-PAD]).hexdigest().upper() == edited and
                  layout["sectorBytes"] == sector and layout["partitionBytes"] == SIZE and
                  layout["partitionStart"] == PAD and layout["diskBytes"] == DISK and
                  tuple(map(str, pair_ids)) == (layout["diskId"], layout["partitionId"]),
                  "Published disk differs from the receipt")
            ids.update(pair_ids)
        check(set(root.iterdir()) == before | {output, recovered}, "Unexpected CLI output")
        read(image, source, DISK)
        read(log, journal, SIZE)
        read(root / (pair + "-saved.img"), result, DISK)
    check(len(ids) == 40, "CLI reused a GPT ID")
    print("PASS  4 read-only previews, 8 CLI disk copies, 40 distinct GPT IDs and 19 refusals")


def dialogs(root, rows, ids):
    """Run the isolated WPF dialog in both languages without opening a drive."""
    exe = FILES["ROOT"] / "checks/bin/Release/net10.0-windows/Apfs.DesktopTests.exe"
    for path in (exe, exe.with_suffix(".dll"), FILES["ROOT"] / "artifacts/screens"):
        FILES["ordinary"](path)
    flag = "--disk-revision-dialog"
    check(exe.is_file() and flag.encode("utf-16-le") in exe.with_suffix(".dll").read_bytes(),
          "Build the current Release desktop tests first")
    for language, row in zip(("en", "zh"), (rows[0], rows[3]), strict=True):
        folder, pair, (source, _, journal, edited, saved, _, _) = row
        sector = int(pair.split("-")[1])
        before = set(root.iterdir())
        child = subprocess.run([exe, flag, language, folder[-32:], source, journal, edited],
                               cwd=FILES["ROOT"], stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                               check=True, timeout=120)
        line = child.stdout.decode("utf-8-sig").strip()
        match = re.fullmatch(r"PASS  offline disk revision dialog " + language +
                             r" (disk-dialog-[0-9a-f]{32})" + DIGEST * 2, line)
        check(match, "Unexpected desktop result")
        prefix, first, second = match.groups()
        expected = read(root / (pair + "-saved.img"), saved, DISK)[PAD:-PAD]
        extra = set()
        for suffix, digest in ((".img", first), ("-review.img", second)):
            target = root / (prefix + suffix)
            data = read(target, digest, DISK)
            check(len(data) == DISK and data[PAD:-PAD] == expected, "Desktop changed the planned partition")
            ids.update(GPT["frame"](data[:PAD], data[-PAD:], sector, SIZE))
            extra.add(target)
        for phase in ("checked", "narrow", "review", "recovered"):
            shot = root / (prefix + "-" + phase + ".png")
            FILES["ordinary"](shot)
            check(shot.is_file() and 0 < shot.stat().st_size < 4 << 20, "Missing desktop capture")
            extra.add(shot)
        check(not before.intersection(extra) and set(root.iterdir()) == before | extra, "Unexpected desktop output")
        read(root / (pair + ".img"), source, DISK)
        read(root / (pair + ".apfswork"), journal, SIZE)
    check(len(ids) == 32, "Desktop reused a GPT ID")
    print("PASS  2 languages, 4 disk copies, 32 distinct GPT IDs and 8 desktop captures")


def verify(reader, report, cli=False, desktop=False):
    rows = list(parse(report))
    check(len({row[0] for row in rows}) == 1, "Mixed test runs")
    root = FILES["SCRATCH"] / rows[0][0]
    for folder in (root.parent.parent, root.parent, root):
        FILES["ordinary"](folder)
        check(folder.is_dir(), "Expected test folder")
    ids = set()
    limited = False
    for _, pair, (source, inner, journal, edited, result, review, recovered) in rows:
        sector = int(pair.split("-")[1])
        label, baseline = APFS["CASES"]["folded" if pair.startswith("fold") else "sensitive"]
        check(inner.lower() == baseline, "Unknown APFS fixture")
        read(root / (pair + ".apfswork"), journal, SIZE)
        views = []
        material = f"APFS Reader disk recovery v1\n{source}\n{journal}\n{edited}\n".encode("ascii")
        check(sha256(material).hexdigest().upper() == review, "Wrong review ID")
        for suffix, whole, partition in ((".img", source, inner), ("-saved.img", result, edited),
                                         ("-review.img", recovered, edited)):
            raw = read(root / (pair + suffix), whole, DISK)
            check(len(raw) == DISK, "Wrong disk size")
            ids.update(GPT["frame"](raw[:PAD], raw[-PAD:], sector, SIZE))
            data = raw[PAD:-PAD]
            check(sha256(data).hexdigest() == partition.lower(), "Wrong APFS digest")
            views.append(data)
        check(views[0][72:88] == views[1][72:88], "APFS container UUID changed")
        check(views[1] == views[2] and result != recovered, "Reviewed partition or GPT identity changed")
        limited |= contents(reader, label, views[0], views[1])
    check(len(ids) == 24, "Repeated disk or partition ID")
    if limited:
        print("LIMIT  libfmos cannot decode the original LZFSE fork. Compared both stored attributes.")
    print("PASS  12 GPT images, 24 distinct GPT IDs, 4 journals, 4 review IDs, 12 APFS views and 4 native inode maps")
    if cli:
        commands(root, rows, ids)
    elif desktop:
        dialogs(root, rows, ids)


if __name__ == "__main__":
    if os.name != "nt" or not sys.flags.isolated or sys.argv[1:] not in ([], ["--cli"], ["--desktop"]) or sys.stdin.isatty():
        raise SystemExit("Pipe the existing-disk test output to python -I -B -X utf8 tools/check-existing-disk.py [--cli|--desktop]")
    import pyfsapfs
    check(pyfsapfs.get_version() == "20261030", "Use tools/interop-requirements.txt")
    verify(pyfsapfs, sys.stdin.buffer.read(4097), cli="--cli" in sys.argv, desktop="--desktop" in sys.argv)
