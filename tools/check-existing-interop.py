"""Read detached revisions of both pinned public APFS cases without a mount."""
import hashlib
import io
import json
import os
from pathlib import Path
import re
import runpy
import stat
import subprocess
import sys

SIZE = 4 << 20
CASES = {
    "sensitive": ("Case Sensitive", "8e7ae7cb2b6d27c48f465635d000aa4a5004cbc21cf5777b681f7369c414ccc2"),
    "folded": ("Case Insensitive", "2e4275103da21cd40777c16679ce66d55ecc7d7ebce3a3a5edd873415860bb34"),
}
# (block-zero XID, visible XID). The ring advances before the clean primary.
VIEWS = ((4, 4), (4, 4), (4, 5), (5, 5), (7, 7), (8, 8), (15, 15),
         (20, 20), (20, 21), (21, 21), (26, 26), (27, 27),
         (28, 28), (29, 29), (29, 29), (29, 30), (30, 30), (31, 31), (32, 32),
         (33, 33), (34, 34), (35, 35), (36, 36), (36, 36), (36, 37), (37, 37),
         (38, 38), (39, 39))
LINKS = {"hardlink", "dir/file"}
LZFSE = "dir/compressed-lzfse-fork"
STAMP = 1_900_000_000_000_000_000


def check(ok, detail):
    if not ok:
        raise ValueError(detail)


def body(version):
    if version == 4:
        return "\uf8ff File System\n".encode()
    if version >= 36:
        size = 637 * 4096 + 173
        cycle = bytes((73 * i + 41 * 36) & 255 for i in range(256))
        data = bytearray((cycle * (size // 256 + 1))[:size])
        if version >= 37:
            data[302 * 4096 - 1] ^= 1
            data[302 * 4096] ^= 1
        if version >= 38:
            del data[636 * 4096 + 40:]
        return bytes(data).ljust(size, b"\0") if version == 39 else bytes(data)
    version = min(version, 26)
    size = (0, 1, 4095, 4096, 4097, 8193, 69743)[version % 7]
    return bytes((73 * i + 41 * version) & 255 for i in range(size))


def content(entry, path):
    if not entry.size or not stat.S_ISREG(entry.file_mode):
        return b""
    try:
        value = entry.read(entry.size)
    except OSError as error:
        # This specific libfmos failure also occurs on both original samples.
        # Compare both stored attributes and check the decoded digest in C#.
        if path != LZFSE or "libfmos_lzfse_decompress: invalid compressed data size" not in str(error):
            raise
        return None
    check(len(value) == entry.size, f"Short read for {path}")
    return value


def namespace(version):
    """Expected new records, independent of the writer's tree and space plans."""
    extra = {}

    def stamp(xid):
        return STAMP + 100_000 + xid * 1000

    def add(path, number, parent, data=None, created=28, modified=None, changed=None):
        mode = 0o40755 if data is None else 0o100644
        contents = data or b""
        extra[path] = (number, parent, mode, {}, stamp(created), stamp(created),
                       stamp(modified or created), stamp(changed or modified or created),
                       len(contents), contents)

    if 28 <= version <= 34:
        add("相册", 66, 2, modified=min(30, version))
    if 28 <= version <= 33:
        folder = "相册/Re\u0301sume\u0301" if version == 28 else "Final"
        add(folder, 67, 66 if version == 28 else 2, modified=28 if version == 29 else version,
            changed=version)
        report = folder + "/result.raw"
        saved = bytes((73 * i + 41 * 29) & 255 for i in range(9017))
        if version < 30:
            add(report, 68, 67, bytes((73 * i + 41 * 28) & 255 for i in range(513)))
            add("相册/temp", 69, 66, saved)
        elif version == 30:
            add(report, 69, 67, saved, changed=30)
        elif version == 32:
            add(report, 70, 67, b"*", created=32)
    return extra


def inventory(reader, data, label, count):
    image = reader.container()
    records = {}
    with io.BytesIO(data) as stream:
        image.open_file_object(stream)
        try:
            check(image.size == SIZE and image.number_of_volumes == 1, "Wrong container")
            volume = image.volumes[0]
            check(volume.name == label and volume.root_directory.identifier == 2, "Wrong volume")
            pending = [("", volume.root_directory)]
            while pending:
                prefix, parent = pending.pop()
                for entry in parent.sub_file_entries:
                    path = prefix + entry.name
                    check(path not in records and len(records) < count and entry.size < SIZE, "Unexpected entry")
                    attrs = {}
                    for attr in entry.extended_attributes:
                        check(attr.name not in attrs and attr.size < SIZE, "Unexpected attribute")
                        attrs[attr.name] = attr.read(attr.size) if attr.size else b""
                        check(len(attrs[attr.name]) == attr.size, "Short attribute")
                    check(len(attrs) == entry.number_of_extended_attributes, "Missing attribute")
                    records[path] = (
                        entry.identifier, entry.parent_identifier, entry.file_mode, attrs,
                        entry.get_creation_time_as_integer(), entry.get_access_time_as_integer(),
                        entry.get_modification_time_as_integer(), entry.get_inode_change_time_as_integer(),
                        entry.size, content(entry, path))
                    if stat.S_ISDIR(entry.file_mode):
                        pending.append((path + "/", entry))
                    if path in LINKS or path == "empty" or entry.identifier >= 66:
                        found = parent.get_sub_file_entry_by_name(entry.name)
                        check(found is not None and found.identifier == entry.identifier and
                              content(found, path) == records[path][-1], f"Lookup failed for {path}")
        finally:
            image.close()
    check(len(records) == count, "Missing paths")
    return records


def verify(reader, profile, frames, views=VIEWS):
    label, digest = CASES[profile]
    check(len(frames) == len(views) * SIZE, "Unexpected binary output size")
    check(hashlib.sha256(frames[:SIZE]).hexdigest() == digest, "Unexpected baseline")
    for i, (primary, visible) in enumerate(views):
        data = frames[i * SIZE:(i + 1) * SIZE]
        check(int.from_bytes(data[16:24], "little") == primary, "Unexpected primary version")
        extra = namespace(visible)
        observed = inventory(reader, data, label, 44 + len(extra))
        if not i:
            baseline = observed
            check(all(baseline[path][0] == 20 and baseline[path][-1] == body(4) for path in LINKS)
                  and baseline["empty"][0] == 18 and baseline["empty"][-1] == b"", "Invalid controls")
            check({k: hashlib.sha256(v).hexdigest() for k, v in observed[LZFSE][3].items()} == {
                "com.apple.ResourceFork": "c66f3112bd94ddd07537bff622d90e357491b54b1b051be7c8570374d9e9e4e3",
                "com.apple.decmpfs": "38358d6149de2760cc0e562cc903ccb6736f266e5fb97cc12b31a86b97004079",
            }, "Unexpected compressed fork")
        expected = baseline.copy()
        if visible > 4:
            stamp = STAMP + (100_000 + visible * 1000 if visible >= 36 else min(visible, 26) * 1000)
            value = body(visible)
            for path in LINKS:
                expected[path] = baseline[path][:6] + (stamp, stamp, len(value), value)
        if visible >= 27:
            stamp = STAMP + 50_000
            expected["empty"] = baseline["empty"][:6] + (stamp, stamp, 3, bytes((2, 4, 6)))
        expected.update(extra)
        check(expected.keys() == observed.keys(), f"Paths changed in frame {i} at XID {visible}")
        for path, want in expected.items():
            check(observed[path] == want, f"Frame {i} at XID {visible} differs for {path}")
    if baseline[LZFSE][-1] is None:
        print("LIMIT  libfmos cannot decode the original LZFSE fork. Stored bytes and project decode checked.")
    print(f"PASS  {label}, {len(views)} views, {len(baseline)} base paths, checked contents and attributes")


def stored(reader, helpers):
    ordinary, scratch = helpers["ordinary"], helpers["SCRATCH"]
    ordinary(scratch)
    run = subprocess.run([helpers["TESTS"], "existing-stage"], cwd=helpers["ROOT"], check=True,
                         stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, timeout=180)
    seen, folder = set(), None
    for row in run.stdout.splitlines():
        if not row.startswith(b"STAGE"):
            continue
        match = re.fullmatch(rb"STAGE  (stage-[0-9a-f]{32}) (sensitive|folded) "
                             rb"(\.apfs-[0-9a-f]{32}\.partial) ([0-9A-F]{64}) ([0-9A-F]{64})", row)
        check(match is not None, "Invalid staging report")
        name, profile, partial, before, after = (v.decode("ascii") for v in match.groups())
        check(profile not in seen and folder in (None, name), "Mixed or repeated staging results")
        seen.add(profile)
        folder = name

        def load(leaf, digest):
            path = scratch / name / leaf
            ordinary(path)
            info = path.stat()
            check(info.st_nlink == 1 and info.st_size == SIZE and path.is_file(), "Invalid sample")
            with path.open("rb") as stream:
                data = stream.read(SIZE + 1)
            check(len(data) == SIZE and hashlib.sha256(data).hexdigest() == digest.lower(),
                  "Stored sample changed")
            return data

        data = (load(profile + "-input.apfs", CASES[profile][1]) + load(partial, before) +
                load(profile + "-saved.apfs", after))
        verify(reader, profile, data, ((4, 4), (4, 9), (15, 15)))
    check(seen == CASES.keys(), "Missing stored results")
    print(f"PASS  stored sample copies under artifacts/scratch/{folder}")


def fixture_inodes(raw, xid, primary=0):
    """Check native flags through the object maps of a 4 MiB copy."""
    cow = runpy.run_path(str(Path(__file__).with_name("native-apfs-cow.py")))
    checked, get, records = cow["checked"], cow["get"], cow["records"]
    nx = checked(raw, primary, xid, 0x80000001, 1)
    check(nx[32:36] == b"NXSB" and cow["select"](raw) == xid, "Sample checkpoint")

    def mappings(addr):
        obj = checked(raw, addr, xid, 0x4000000B, addr)
        tree = get(obj, 48)
        root = checked(raw, tree, xid, 0x40000002, tree, 11)
        pairs = {}
        for k, v, _, _ in records(root):
            oid = get(k, 0)
            check(oid not in pairs and get(k, 8) == xid and get(v, 0) == 4096 << 32, "Sample mapping")
            pairs[oid] = get(v, 8)
        check(len(pairs) == get(root, 4080), "Sample mapping count")
        return pairs

    container = mappings(get(nx, 160))
    volume_id = get(nx, 184)
    check(list(container) == [volume_id], "Sample volume count")
    volume = checked(raw, container[volume_id], xid, 13, volume_id)
    nodes = mappings(get(volume, 128))
    root_id = get(volume, 136)
    root = checked(raw, nodes.pop(root_id), xid, 2, root_id, 14)
    check(get(root, 34, "H") == 1, "Expected a two-level sample catalog")
    output = {}
    for key, pointer, _, _ in records(root):
        oid = get(pointer, 0)
        leaf = checked(raw, nodes.pop(oid), xid, 3, oid, 14)
        rows = list(records(leaf))
        check(rows and rows[0][0] == key and get(leaf, 34, "H") == 0, "Sample leaf")
        for k, v, _, _ in rows:
            item = get(k, 0)
            if item >> 60 != 3:
                continue
            number = item & ((1 << 60) - 1)
            check(number not in output and len(v) >= 92, "Sample inode")
            output[number] = (get(v, 48), get(v, 68, "I"), get(v, 80, "H"))
    check(not nodes, "Unvisited sample nodes")
    return output


def interrupted(reader, helpers, draft=None, sector=None):
    if sector is not None:
        check(sector in (512, 4096), "Unexpected test sector size")
        gpt = runpy.run_path(str(Path(__file__).with_name("check-gpt-interop.py")))
    pad = gpt["PAD"] if sector else 0
    extent = SIZE + 2 * pad
    extension = ".img" if sector else ".apfs"
    root, scratch, ordinary = helpers["ROOT"], helpers["SCRATCH"], helpers["ordinary"]
    tool = root / "src/Cli/bin/Release/net10.0-windows/apfs.exe"
    for path in (scratch, tool, tool.with_suffix(".dll")):
        ordinary(path)
        check(path.exists(), "Build the CLI and tests before running the interruption test")
    env = os.environ.copy()
    env.update(APFS_BUILD_OFFLINE="1", APFS_LAB_CHECKOUT=str(root))
    for profile, (label, digest) in CASES.items():
        mode = "existing-disk-exit" if sector else "existing-exit"
        args = [helpers["TESTS"], mode, "--synthetic-only", profile]
        if sector:
            args.extend([str(sector), draft or "linked"])
        elif draft:
            args.append(draft)
        run = subprocess.run(args,
                             cwd=root, env=env, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, timeout=240)
        prefix = b"disk-exit-" if sector else b"existing-exit-"
        match = re.fullmatch(rb"EXISTING-EXIT  (" + prefix + rb"[0-9a-f]{32}) (\.apfs-[0-9a-f]{32}\.partial) "
                             rb"26 ([1-9][0-9]{0,3}) ([1-9][0-9]{0,3}) ([0-9A-F]{64})\r?\n", run.stdout)
        check(run.returncode == 73 and match is not None, "Missing deliberate exit or stage identity")
        name, partial, flushed, latest, log_sha = (part.decode("ascii") for part in match.groups())
        check(int(latest) == int(flushed) + (4 if draft == "replacement" else 1),
              "The last edits did not reach the journal")
        folder = scratch / name
        ordinary(folder)
        source, journal, stage = folder / ("source" + extension), folder / "edits.apfswork", folder / partial
        original_files = {source, journal, stage}
        check(set(folder.iterdir()) == original_files, "Unexpected publication before drain")

        def checked(path, limit=extent):
            ordinary(path)
            info = path.stat()
            check(path.is_file() and info.st_nlink == 1 and 0 < info.st_size <= limit, "Invalid test file")
            with path.open("rb") as stream:
                data = stream.read(limit + 1)
            check(len(data) == info.st_size, "Test file changed")
            return data

        ids = set()

        def partition(contents, receipt=None):
            check(len(contents) == extent, "Unexpected file size")
            if not sector:
                return contents
            pair = gpt["frame"](contents[:pad], contents[-pad:], sector, SIZE)
            check(not ids.intersection(pair), "GPT IDs reused after interruption")
            ids.update(pair)
            inner = contents[pad:-pad]
            if receipt is not None:
                layout = receipt["layout"]
                check(receipt["partitionSha256"] == hashlib.sha256(inner).hexdigest().upper() and
                      receipt["sourcePartitionSha256"].lower() == digest and
                      (layout["diskId"], layout["partitionId"]) == tuple(map(str, pair)) and
                      layout["sectorBytes"] == sector and layout["partitionBytes"] == SIZE and
                      layout["partitionStart"] == pad and layout["diskBytes"] == extent,
                      "Wrong GPT recovery receipt")
            return inner

        original, unfinished, log = checked(source), checked(stage), checked(journal, 16 << 20)
        before, raw = partition(original), partition(unfinished)
        source_sha = hashlib.sha256(original).hexdigest().upper()
        check(hashlib.sha256(before).hexdigest() == digest and hashlib.sha256(log).hexdigest().upper() == log_sha,
              "Changed source or journal")
        check(len(raw) == SIZE and raw[:4096] == before[:4096], "Opening primary changed")
        first = int.from_bytes(before[112:120], "little")
        count = int.from_bytes(before[104:108], "little")
        check(0 < first < first + count <= SIZE // 4096, "Unexpected fixture layout")
        slots = (i * 4096 for i in range(first, first + count))
        versions = [int.from_bytes(raw[i + 16:i + 24], "little") for i in slots if raw[i + 32:i + 36] == b"NXSB"]
        check(sorted(versions) == [24, 25, 26], "Unexpected retained checkpoints")
        baseline = inventory(reader, before, label, 44)
        length = 65539 if draft else 8193
        data = bytearray((i * 73 + 26 * 41) & 255 for i in range(length))

        def compare(image, recovered=False):
            replaced = recovered and draft == "replacement"
            actual = inventory(reader, image, label, 45 if draft and not replaced else 44)
            if draft:
                # A pending delete has not reached Cleanup. It must not
                # discard the open file, even when the process has exited.
                record = actual.pop("empty" if replaced else "editor.tmp")
                if replaced:
                    expected = {k: v for k, v in baseline.items() if k != "empty"}
                else:
                    expected = baseline
                bits = 0x2000 if replaced else 0x2100
                hints = {"APFSReader.WindowsFileHints": b"APFSWIN1" + bits.to_bytes(4, "little")}
                mode = stat.S_IFREG | (0o444 if replaced else 0o644)
                check(actual == expected, "Unrelated metadata changed on interrupted save")
                check(record[:4] == (66, 2, mode, hints) and record[-2:] == (length, data),
                      "Incorrect draft, replacement or hints")
                # The pinned Python reader exposes the mode but not BSD
                # flags. Resolve the inode directly as a separate check.
                primary = 0 if recovered else next(i for i in range(first, first + count)
                    if image[4096*i + 32:4096*i + 36] == b"NXSB" and
                    int.from_bytes(image[4096*i + 16:4096*i + 24], "little") == 26)
                inodes = fixture_inodes(image, 5 if recovered else 26, primary)
                check(inodes[66] == (0x8000, 0 if replaced else 0x8000, mode) and
                      (18 in inodes) != replaced, "Wrong visibility, permissions or replacement victim")
                return
            check(actual.keys() == baseline.keys(), "Lost paths in session")
            for key, old in baseline.items():
                new = actual[key]
                if key in LINKS:
                    check(new[:5] == old[:5] and new[-2:] == (len(data), data), f"Last write to {key}")
                else:
                    check(new == old, f"Unexpected change to {key}")

        compare(raw)
        def command(*args, code=0, preserve=True):
            flags = ["--preserve-volume"] if preserve else []
            result = subprocess.run([tool, "save-image", *flags, "--image", source, "--workspace", journal,
                                     "--json", "--quiet", *args], cwd=root, env=env, stdin=subprocess.DEVNULL,
                                    stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=180)
            check(result.returncode == code, f"Unexpected exit for {args[0]}: {result.returncode}")
            if code:
                check(not result.stdout and result.stderr, "A failed review must not emit a receipt")
                return
            return json.loads(result.stdout)

        preview = command("--preview")
        review = preview["review"]
        check(preview["preview"] and preview["freshnessUnknown"] and review["freshnessUnknown"] and
              preview["preserveVolume"] and preview["mayContainDeletedData"] and "result" not in preview,
              "Preview must disclose unknown freshness and retained data")
        check(review["originalCheckpoint"] == 4 and review["plannedCheckpoint"] == 5 and
              review["generation"] == int(latest) and review["imageBytes"] == extent and
              review["workspaceBytes"] == len(log) and review["sourceSha256"] == source_sha and
              review["workspaceSha256"] == log_sha, "Incorrect review inputs")
        if sector:
            check(preview["diskImage"] and review["sectorBytes"] == sector and review["partitionBytes"] == SIZE and
                  review["sourcePartitionSha256"].lower() == digest and "plannedSha256" not in review,
                  "Incorrect disk preview")
        planned = review["plannedPartitionSha256" if sector else "plannedSha256"]
        domain = "disk recovery" if sector else "recovery"
        pin = f"APFS Reader {domain} v1\n{source_sha}\n{log_sha}\n{planned}\n"
        review_id = hashlib.sha256(pin.encode("ascii")).hexdigest()
        check(review["reviewId"] == review_id.upper(), "Review is not bound to all three files")
        check(set(folder.iterdir()) == original_files, "Review must create no output")

        reviewed = folder / ("reviewed" + extension)
        if not draft and profile == "sensitive":
            to, check_log, confirm = ["--to", reviewed], ["--expected-workspace", log_sha], ["--review-id", review_id]
            for args in (to, confirm, ["--preview", *to], ["--preview", *confirm], ["--preview", *check_log],
                         ["--preview", "--fit"], ["--preview", "--sparse"], ["--preview", "--size-mib", "4"],
                         [*to, *confirm, *check_log], [*to, *confirm, "--sparse"], [*to, *confirm, *confirm],
                         [*to, "--review-id", "0" * 64], [*to, "--review-id", "x" * 64], [*to, "--review-id", "a"]):
                command(*args, code=2)
            command("--preview", code=2, preserve=False)
            command(*to, *confirm, code=2, preserve=False)
            command(*to, "--review-id", log_sha, code=1)
            command(*to, "--expected-workspace", review_id, code=1)
            check(set(folder.iterdir()) == original_files, "Refusals must not start a copy")

        accepted = command("--review-id", review_id, "--to", reviewed)
        check(accepted["recovery"] and accepted["freshnessUnknown"] and accepted["reviewId"] == review_id.upper() and
              accepted["preserveVolume"] and accepted["mayContainDeletedData"] and
              accepted["result"]["partitionSha256" if sector else "sha256"] == planned, "Missing recovery disclosure")
        recovered = folder / ("recovered" + extension)
        result = command("--expected-workspace", log_sha, "--to", recovered)
        check("recovery" not in result and "reviewId" not in result, "Checked save changed provenance")
        check(set(folder.iterdir()) == original_files | {recovered, reviewed}, "Unexpected recovery file set")
        images = []
        for path, item in ((recovered, result), (reviewed, accepted)):
            saved = checked(path)
            receipt = item["result"]
            image = partition(saved, receipt)
            check(int.from_bytes(image[16:24], "little") == 5, "Recovery must start with the original")
            check(receipt["generation"] == int(latest) and receipt["bytes"] == len(saved) == extent and
                  receipt["sha256"].lower() == hashlib.sha256(saved).hexdigest() and
                  receipt["sourceSha256"] == source_sha and receipt["workspaceSha256"].upper() == log_sha and
                  hashlib.sha256(image).hexdigest().upper() == planned and bool(item.get("diskImage")) == bool(sector),
                  "Unbound recovery receipt")
            images.append(image)
        image = images[0]
        check(image == images[1] and len(ids) == (8 if sector else 0), "Recovery copies differ or share a GPT ID")
        offset = 65534 if draft else 4094
        data[offset:offset + 4] = bytes((7, 61, 122, 250))
        compare(image, recovered=True)
        check(checked(source) == original and checked(stage) == unfinished and checked(journal, 16 << 20) == log,
              "Recovery changed an input")
        print(f"PASS  {profile} {draft or 'linked'} process exit, checkpoint 26 with opening primary, "
              f"journal {flushed} to {latest}, both copies checked under artifacts/scratch/{name}")


def windows_result(reader, helpers):
    """Read the prior test's transcript. This command never starts a host."""
    check(not sys.stdin.isatty(), "Pipe the successful existing-windows test output into this check")
    lines = sys.stdin.buffer.read(1025)
    check(len(lines) <= 1024, "Long test report")
    lines = lines.decode("utf-8-sig").splitlines()
    check(len(lines) == 5 and lines[1] == "ROOT  checked APFS-LOCAL with matching fixture data" and
          lines[3] == "CLOSED  True", "Incomplete Windows test")
    folder = re.fullmatch(r"WINDOWS  (existing-windows-[a-f0-9]{32})", lines[0])
    checkpoints = re.fullmatch(r"FLUSH  ([0-9]{1,3}) ([0-9]{1,3})", lines[2])
    report = re.fullmatch(r"PASS  Windows copy ([0-9]{1,3}) ([A-F0-9]{64}) ([A-F0-9]{64}) ([A-F0-9]{64})",
                          lines[4])
    check(folder and checkpoints and report, "Invalid Windows report")
    xid, original, journal, output = report.groups()
    first, second = map(int, checkpoints.groups())
    label, digest = CASES["sensitive"]
    check(4 < first < second < int(xid) and original.lower() == digest, "Unexpected copy history")
    directory = helpers["SCRATCH"] / folder[1]
    for part in (directory.parent.parent, directory.parent, directory):
        check(not part.lstat().st_file_attributes & 0x441400 and part.is_dir(), "Unexpected test folder")
        helpers["ordinary"](part)

    def load(leaf, expected):
        path = directory / leaf
        info = path.lstat()
        check(stat.S_ISREG(info.st_mode) and not info.st_file_attributes & 0x441400 and info.st_nlink == 1
              and 0 < info.st_size <= SIZE, "Invalid copy file")
        helpers["ordinary"](path)
        with path.open("rb") as stream:
            value = stream.read(SIZE + 1)
        check(len(value) == info.st_size and hashlib.sha256(value).hexdigest() == expected.lower(),
              "Windows result changed")
        return value

    before = inventory(reader, load("original.apfs", original), label, 44)
    load("saved.apfs.apfswork", journal)
    raw = load("saved.apfs", output)
    check(int.from_bytes(raw[16:24], "little") == int(xid), "Unfinished primary")
    after = inventory(reader, raw, label, 45)
    added = after.pop("Windows edits.bin")
    data = bytearray((i * 73 + 31 * 41) & 255 for i in range(131089))
    for offset in (65535, 65536, -1):
        data[offset] ^= 1
    check(before == after and added[:4] == (66, 2, stat.S_IFREG | 0o644, {}) and
          added[-2:] == (len(data), data), "Unexpected Windows edit")
    if before[LZFSE][-1] is None:
        print("LIMIT  libfmos cannot decode the original LZFSE fork. Compared both stored attributes.")
    print(f"PASS  Windows copy XID {xid}, 44 original paths, three digests and {len(data)} edited bytes")


def main():
    options = ([], ["--stored"], ["--interrupted"], ["--draft-exit"], ["--windows-result"],
               ["--disk-exit", "512"], ["--disk-exit", "4096"])
    if os.name != "nt" or not sys.flags.isolated or sys.argv[1:] not in options:
        raise SystemExit("Run python -I -B -X utf8 tools/check-existing-interop.py "
                         "[--stored | --interrupted | --draft-exit | --disk-exit 512|4096 | --windows-result]")
    import pyfsapfs
    check(pyfsapfs.get_version() == "20261030", "Use tools/interop-requirements.txt")
    helpers = runpy.run_path(str(Path(__file__).with_name("check-interop.py")))
    if sys.argv[1:] == ["--windows-result"]:
        return windows_result(pyfsapfs, helpers)
    root, tests = helpers["ROOT"], helpers["TESTS"]
    for path in (tests, tests.with_suffix(".dll"), root / "artifacts/fixtures"):
        helpers["ordinary"](path)
    if sys.argv[1:2] == ["--disk-exit"]:
        for draft in (None, "pending", "replacement"):
            interrupted(pyfsapfs, helpers, draft, int(sys.argv[2]))
        return
    if sys.argv[1:] == ["--draft-exit"]:
        interrupted(pyfsapfs, helpers, "pending")
        return interrupted(pyfsapfs, helpers, "replacement")
    if sys.argv[1:] == ["--interrupted"]:
        return interrupted(pyfsapfs, helpers)
    if sys.argv[1:]:
        return stored(pyfsapfs, helpers)
    for profile in CASES:
        run = subprocess.run([tests, "existing-interop", profile], cwd=root, check=True,
                             stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, timeout=180)
        verify(pyfsapfs, profile, run.stdout)


if __name__ == "__main__":
    main()
