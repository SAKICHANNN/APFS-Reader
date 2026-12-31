"""Reopen the fixed GPT edit sessions and their retained APFS checkpoints."""
from hashlib import sha256
import os
from pathlib import Path
import re
import runpy
import sys


disk = runpy.run_path(str(Path(__file__).with_name("check-existing-disk.py")))
cow = runpy.run_path(str(Path(__file__).with_name("native-apfs-cow.py")))
check, read = disk["check"], disk["read"]
apfs, files, gpt = disk["APFS"], disk["FILES"], disk["GPT"]
SIZE, PAD, DISK = disk["SIZE"], disk["PAD"], disk["DISK"]


def transcript(report, worker=False):
    rows = report.decode("utf-8-sig").splitlines()
    kind = "request" if worker else "session"
    end = "GPT requests and receipts" if worker else "durable GPT session checks"
    check(len(report) <= 4096 and len(rows) == 5 and
          re.fullmatch(r"PASS  [1-9][0-9]* " + end + " without a mount", rows[-1]),
          "Pipe the complete existing-disk-" + kind + " report")
    pairs = ("exact-512", "fold-512", "exact-4096", "fold-4096")
    for row, pair in zip(rows[:4], pairs, strict=True):
        prefix = "DISK-" + kind.upper() + "  (disk-" + kind + r"-[0-9a-f]{32}) "
        match = re.fullmatch(prefix + pair + disk["DIGEST"] * 5, row)
        check(match, "Invalid session receipt")
        yield match[1], pair, match.groups()[1:]


def snapshots(reader, label, original, saved):
    # The two new descriptors occupy fixed slots in these small controls.
    # Hide the sixth descriptor in memory to read the fifth transaction.
    primary = cow["checked"](saved, 0, 6, 0x80000001, 1)
    descriptor = cow["checked"](saved, 4, 6, 0x80000001, 1)
    # In this writer the clean primary is sealed once after its descriptor.
    # Only the checksum and NX_CNTR_OBJ_CKSUM_SET may differ.
    check(primary[8:984] == descriptor[8:984] and primary[992:] == descriptor[992:] and
          cow["get"](primary, 984) == cow["get"](descriptor, 984) + 1 and
          primary[32:36] == b"NXSB" and primary[72:88] == original[72:88], "Wrong clean primary")
    prior = bytearray(saved)
    prior[:4096] = saved[8192:12288]
    prior[16384:20480] = bytes(4096)
    prior = bytes(prior)
    # Includes all 44 original paths, the retained fourth transaction,
    # the fifth transaction with the rename, hard links and added file.
    limited = disk["contents"](reader, label, original, prior)
    before = apfs["inventory"](reader, prior, label, 45)
    after = apfs["inventory"](reader, saved, label, 45)
    old, new = before.pop("note"), after.pop("note")
    payload = bytearray(old[-1])
    payload[65534:65538] = bytes((17, 63, 97, 213))
    check(before == after and old[:6] == new[:6] and new[8:] == (len(payload), payload),
          "Unexpected change outside the four-byte edit")
    check(apfs["fixture_inodes"](saved, 6) == apfs["fixture_inodes"](prior, 5),
          "Inode identities, flags or modes changed")
    return limited


def worker_views(reader, label, idle, log, original, saved):
    check(log[:8] == b"APFSLOG1" and len(log) == (4096 if idle else 12288), "Unexpected worker journal")
    before = apfs["inventory"](reader, original, label, 44)
    after = apfs["inventory"](reader, saved, label, 44)
    if idle:
        check(original == saved and before == after, "Idle session changed its APFS partition")
    else:
        prior = disk["prior"](saved, original)
        check(apfs["inventory"](reader, prior, label, 44) == before, "Prior worker view changed")
        old, new = before.pop("empty"), after.pop("empty")
        check(before == after and old[:6] == new[:6] and old[8:] == (0, b"") and
              new[8:] == (4097, bytes(4097)), "Wrong file after extending the empty stream")
    return before[apfs["LZFSE"]][-1] is None


def commands(root, rows):
    """Only preview independently checked disk pairs. No letter or worker is requested."""
    helpers = runpy.run_path(str(Path(__file__).with_name("check-edit-preview.py")))
    snapshot, preview = helpers["previews"](root, DISK)
    before = snapshot()
    check(len(before) == 12, "Unexpected test directory")
    for _, pair, (source, baseline, journal, output, final) in rows:
        image = root / (pair + ".img")
        saved = root / (pair + "-copy.img")
        target = root / (pair + "-next.IMG")
        sector = int(pair.split("-")[1])
        idle = pair.startswith("fold")
        label, _ = apfs["CASES"]["folded" if idle else "sensitive"]
        check(before[saved.name + ".apfswork"] == journal.lower(), "Journal changed before preview")

        def verify_plan(path, whole, part, xid):
            raw = read(path, whole, DISK)
            disk_id, partition_id = gpt["frame"](raw[:PAD], raw[-PAD:], sector, SIZE)
            info = preview(path, target, "--expected", whole.lower())
            check(info["type"] == "copy-preview" and info["source"] == path.name and info["target"] == target.name
                  and info["journal"] == target.name + ".apfswork" and info["volumeName"] == label
                  and info["diskImage"] is True and info["expectedMatched"] is True
                  and info["sourceSha256"] == whole and info["sourcePartitionSha256"] == part
                  and info["sourceDisk"] == dict(diskId=str(disk_id), partitionId=str(partition_id),
                                             partitionBytes=SIZE, sectorBytes=sector, diskBytes=DISK, partitionStart=PAD)
                  and info["partitionBytes"] == SIZE and info["checkpoint"] == xid
                  and info["usesSparseStorage"] is False and info["seedBytes"] == info["imageBytes"] == DISK
                  and 0 < info["editBytes"] < SIZE and info["minimumFreeBytes"] > (128 << 20) + info["editBytes"] + DISK
                  and "--expected" in info["warning"] and not any(k in info for k in ("drive", "sessionId", "letter"))
                  and all(str(root) not in str(v) for v in info.values()), "Incomplete or unsafe disk preview")
            return info

        info = verify_plan(image, source, baseline, 4)
        check(preview(image, target) == dict(info, expectedMatched=False), "Unexpected default digest check")
        other = verify_plan(saved, output, final, 4 if idle else 5)
        check(info["containerId"] == other["containerId"] and info["volumeId"] == other["volumeId"]
              and info["volumeId"] != info["containerId"], "Wrong APFS identity")
        preview(image, target, "--expected", baseline, code=1)
        preview(saved, target, "--expected", source, code=1)
        preview(image, saved, code=1)
        preview(image, image, code=2)
        preview(image, target.with_suffix(".apfs"), code=2)
        preview(image, target, "--disk-image", code=2)
        preview(image, target, "--sector-size", str(sector), code=2)
    check(snapshot() == before, "Disk preview changed the inputs or created a file")
    print("PASS  44 disk CLI previews and refusals with no letter and unchanged inputs")


def verify(reader, report, worker=False, cli=False):
    check(not cli or worker, "Use the worker fixtures for CLI previews")
    rows = list(transcript(report, worker))
    check(len({row[0] for row in rows}) == 1, "Mixed runs")
    root = files["SCRATCH"] / rows[0][0]
    files["ordinary"](root)
    check(root.is_dir(), "Missing test directory")
    ids = set()
    limited = False
    for _, pair, (source, baseline, journal, output, final) in rows:
        sector = int(pair.split("-")[1])
        label, fixture = apfs["CASES"]["folded" if pair.startswith("fold") else "sensitive"]
        check(baseline.lower() == fixture, "Unexpected original partition")
        suffix = "-copy.img" if worker else "-saved.img"
        log = read(root / (pair + (suffix if worker else "") + ".apfswork"), journal, SIZE)
        views = []
        for leaf, whole, part in ((".img", source, baseline), (suffix, output, final)):
            raw = read(root / (pair + leaf), whole, DISK)
            check(len(raw) == DISK and sha256(raw[PAD:-PAD]).hexdigest() == part.lower(), "Wrong APFS bytes")
            ids.update(gpt["frame"](raw[:PAD], raw[-PAD:], sector, SIZE))
            views.append(raw[PAD:-PAD])
        if worker:
            limited |= worker_views(reader, label, pair.startswith("fold"), log, *views)
        else:
            limited |= snapshots(reader, label, *views)
    check(len(ids) == 16, "Unexpected GPT identity reuse")
    if cli:
        commands(root, rows)
    if limited:
        print("LIMIT  libfmos cannot decode the original LZFSE fork. Compared both stored attributes.")
    detail = "10 APFS views including 2 idle copies" if worker else "16 APFS views and 8 native inode maps"
    print(f"PASS  8 GPT images, 16 distinct GPT IDs, 4 journals, {detail}")


if __name__ == "__main__":
    if (os.name != "nt" or not sys.flags.isolated or sys.stdin.isatty() or
            sys.argv[1:] not in ([], ["--worker"], ["--worker", "--cli"])):
        raise SystemExit("Pipe a report to python -I -B -X utf8 tools/check-existing-disk-session.py [--worker [--cli]]")
    import pyfsapfs
    check(pyfsapfs.get_version() == "20261030", "Use tools/interop-requirements.txt")
    verify(pyfsapfs, sys.stdin.buffer.read(4097), worker="--worker" in sys.argv, cli="--cli" in sys.argv)
