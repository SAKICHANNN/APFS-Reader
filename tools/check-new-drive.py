"""Exercise one new Windows drive and its read-only APFS result.

python -I -B -X utf8 tools/check-new-drive.py ABSOLUTE_APFS_EXE
Only paths below this run's fresh-apfs-* directory are used for new-drive.
"""
from base64 import urlsafe_b64decode, urlsafe_b64encode
from hashlib import sha256
import importlib.util
import json
from pathlib import Path
import runpy
from struct import unpack_from
import subprocess as sp
import sys
from uuid import UUID


SIZE = 4 << 20
PAGE = 4096


def check(ok, why):
    if not ok:
        raise RuntimeError(why)


def check_published_key(row):
    """Decode the detached receipt independently of the worker and desktop."""
    xid, key = row["nativeXid"], row.get("nativeHistoryKey")
    if xid < 8 or xid == 0x7fffffff:
        check(key is None, "unexpected history key")
        return
    check(isinstance(key, str) and len(key) == 208 and key.isascii(), "missing history key")
    data = urlsafe_b64decode(key)
    check(len(data) == 156 and urlsafe_b64encode(data).decode("ascii") == key and
          data[:8] == (b"APFSHK01" if SIZE <= 128 << 20 else b"APFSHK03" if SIZE in (4096 << 20, 16384 << 20) else b"APFSHK02") and
          unpack_from("<II", data, 8) == (SIZE >> 20, xid) and
          data[16:48].hex() == row["nativeSha256"].lower() and sha256(data[:124]).digest() == data[124:],
          "history key does not identify this native product")


def headers(blocks, xid, label, count, expected, *, directories=None):
    # Only our own clean, flat image. Older COW volume headers can still be
    # present. Select the one with the OID and XID of block zero.
    digest, head = sha256(), None
    for index, raw in enumerate(blocks):
        digest.update(raw)
        if not index:
            check(raw[32:36] == b"NXSB" and unpack_from("<IQ", raw, 36) == (PAGE, SIZE // PAGE) and
                  unpack_from("<Q", raw, 16) == (xid,), "unexpected clean checkpoint")
            oid, = unpack_from("<Q", raw, 184)
            container = UUID(bytes=raw[72:88])
        for i in range(0, len(raw), PAGE):
            if raw[i+32:i+36] == b"APSB" and unpack_from("<QQI", raw, i+8) == (oid, xid, 13):
                check(oid and head is None, "ambiguous current volume")
                head = raw[i:i+PAGE]
    check(head and digest.hexdigest() == expected, "missing current volume or changed image")
    ids = container, UUID(bytes=head[240:256])
    check(all(x.int for x in ids) and ids[0] != ids[1] and
          head[704:960].split(b"\0", 1)[0] == label.encode() and
          unpack_from("<QQ", head, 184) == (count, (2 if count else 0) if directories is None else directories), "unexpected volume identity or counts")
    return ids


def runner(images, base, suite, *, disk=None):
    host, client = suite.host, suite.client

    def fingerprint(path, size):
        if disk and path.name in disk.names:
            check(size == disk.size == SIZE, "unexpected partition size")
            return disk.fingerprint(suite, path)
        return suite.fingerprint(path, image_bytes=size)

    class Owned:
        def __init__(self, row, manager, letter, seen, image, xid, work, target, load=None, previous=None, history=False):
            self.history = history
            self.previous = previous
            self._image, self.load = image, load
            self.work, self.xid, self.target = work, xid, target
            self.row, self.letter = row, letter
            sid = UUID(row["sessionId"])
            check(len(letter) == 1 and letter in host.LETTERS and row["letter"] == letter and
                  row["root"] == letter + ":\\" and sid.int and sid not in seen and
                  0 < suite.counter(row, "volumeSerialNumber") <= 0xffffffff and
                  0 < suite.counter(row, "hostPid") <= 0xffffffff and row["hostPid"] != manager,
                  "unverified session")
            self.source(row, identity_only=True)
            self.session, self.device = str(sid), client.mapping(letter)
            self.handle = host.open_process(0x101000, False, row["hostPid"])
            check(self.handle, "cannot pin host")
            seen.add(sid)

        @property
        def image(self):
            # Only after registration. Never replace the receipt's identity
            # with a different image discovered during readback or cleanup.
            if self.load:
                self._image, self.load = self.load(), None
            return self._image

        def source(self, row, *, identity_only=False):
            im = self._image
            check(row.get("nativePreviousSha256") == self.previous and
                  row.get("nativeHistoryStartXid") == (self.xid if self.history else None),
                  "previous image or history binding changed")
            check(row["sourceKind"] == "image" and row["sourceName"] == im.path.name and
                  im.container.int and im.volume.int and im.container != im.volume and
                  row["volumeName"] == im.label and UUID(row["containerId"]) == im.container and
                  UUID(row["volumeId"]) == im.volume and row["capacity"] == SIZE and
                  row["volumeXid"] == row["checkpoint"] == self.xid and row["partition"] == 1 and
                  row["snapshot"] is None and row["readOnly"] is (self.work is None) and
                  row["resourceStreams"] is False and row["workspaceName"] == (self.work.name if self.work else None),
                  "wrong backing image, volume or workspace")
            if self.work:
                ids = UUID(row["nativeContainerId"]), UUID(row["nativeVolumeId"])
                check(row["nativeTargetName"] == self.target.name and all(x.int for x in ids) and
                      (ids == (im.container, im.volume) if self.history else
                       len(set((*ids, im.container, im.volume))) == 4) and
                      all(row[k] == self.row[k] for k in ("nativeContainerId", "nativeVolumeId", "nativeCapacityBytes")),
                      "native target identity changed or reused")
            if identity_only:
                return
            if disk and self.work:
                disk.bind(row, self.row)
            else:
                check(row.get("nativeDisk") is None and row.get("nativeDiskSha256") is None,
                      "unexpected GPT receipt")
            check(row["needsAttention"] is False and row["recoveredTailBytes"] == 0, "unclean active source")
            if self.work:
                capacity = suite.counter(row, "nativeCapacityBytes")
                check(0 < capacity < SIZE and capacity % PAGE == 0 and
                      suite.counter(row, "nativeFreeBytes") <= capacity and
                      1 <= suite.counter(row, "nativeXid") <= 0x7fffffff and
                      suite.counter(row, "nativeGeneration") <= suite.counter(row, "workspaceGeneration"),
                      "invalid native capacity or generation")
                if not disk and row.get("nativeSha256") is not None:
                    check_published_key(row)

        def identity(self, exe, rows):
            matches = [r for r in rows if r["letter"] == self.letter or r["hostPid"] == self.row["hostPid"]
                       or UUID(r["sessionId"]) == UUID(self.session)]
            check(len(matches) == 1 and host.same(matches[0], self.row), "session changed")
            row = matches[0]
            self.source(row, identity_only=True)
            host.verify_host(self.handle, exe)
            check(client.mapping(self.letter) == self.device, "mapping changed")
            client.check_volume(client.volume, row["root"], row["volumeSerialNumber"], self.work is None)
            return row

        def verify(self, exe, rows, *, between_hashes=False):
            row = self.identity(exe, rows)
            self.source(self.row)
            self.source(row)
            if between_hashes:
                # The seed has a read-only, no-write/no-delete pin for the
                # whole test. Recheck its identity between full 16 GiB reads.
                entry = suite.local(self.image.path).lstat()
                check(SIZE == 16384 << 20 and self.work and self.image.path == self.work.with_name("native.apfs.base.apfs")
                      and entry.st_size == SIZE and (entry.st_ino, SIZE) == self.image.stamp[:2], "seed changed")
            else:
                check(fingerprint(self.image.path, SIZE) == self.image.stamp, "pinned image changed")
            host.verify_host(self.handle, exe)
            check(client.mapping(self.letter) == self.device, "mapping changed during readback")
            check(row.get("nativeSha256") is None and row.get("workspaceSha256") is None and
                  row.get("nativeHistoryKey") is None,
                  "active mount advertised a final digest")
            if self.work:
                suite.absent(self.target)
                suite.exclusive(self.work)
            return row

    class NewDrive(base):
        def command_timeout(self, command):
            if SIZE >= 192 << 20 and command in ("new-drive", "resume-drive", "continue-drive", "attach", "detach", "workspace-check", "save-image"):
                return 180 + (SIZE >> 22)
            return super().command_timeout(command)

        def new_owner(self, row, manager, letter):
            # Registration follows immediately in the common call path.
            # Do not run another inventory command until we own the receipt.
            drive = super().new_owner(row, manager, letter)
            drive.cleanup_identity = drive.identity
            return drive

        def image_size(self, image):
            return SIZE

        def unchanged(self):
            for image in self.images.values():
                check(fingerprint(image.path, self.image_size(image)) == image.stamp, "source image changed")
            for path, stamp in self.logs.items():
                check(suite.fingerprint(path, workspace_bytes=stamp[1]) == stamp, "workspace file changed")

        def saved_file(self, end, files):
            if disk:
                return disk.output(self, suite, images, headers, end, files)
            return self.image_file(self.target, end["nativeXid"], files)

        def image_file(self, path, xid, files, *, directories=None):
            suite.pin(self.held, path)
            stamp = suite.fingerprint(path, image_bytes=SIZE)
            with path.open("rb") as stream:
                ids = headers(suite.blocks(stream, SIZE), xid, self.label, len(files), stamp[2], directories=directories)
            return images.Image(path, stamp, self.label, *ids)

        def manifest(self, image, files):
            digest = image.stamp[2].upper()
            with (self.cwd / (image.path.name + ".json")).open("x", encoding="utf-8") as f:
                json.dump(dict(Image=image.path.name, SHA256=digest, Files=files), f)
            self.emit("image", name=image.path.name, sha256=digest, files=len(files),
                      container=str(image.container), volume=str(image.volume))

        def acquire(self, letter, *, readonly=None, reject=False, previous=None, history=None, history_key=None):
            if history is not None:
                check(previous is not None and type(history) is int and 2 <= history < 0x7fffffff and
                      SIZE in suite.IMAGE_BYTES, "unsupported continuation")
            if history_key is not None:
                check(history is not None and history >= 8 and len(history_key) == 208, "unexpected history key")
            check(type(SIZE) is int and SIZE in suite.IMAGE_BYTES, "unsupported native test size")
            self.free(letter)
            prior = None
            if previous is not None:
                check(readonly is None and previous is self.images.get("previous") and
                      previous.path != self.target and previous.label == self.label, "foreign editable origin")
                self.unchanged()
                prior = previous.stamp[2].upper()
            if readonly is None:
                if not reject:
                    for path in (self.target, self.seed, self.work):
                        suite.absent(path)
                if prior:
                    for path in (self.target, self.seed, self.work):
                        suite.absent(path)
                    bad = ("F" if prior[0] != "F" else "0") + prior[1:]
                    command = "continue-drive" if history is not None else "resume-drive"
                    args = [command, "--image", str(previous.path), "--expected", bad if reject is True else prior,
                            "--to", str(self.target)]
                    if disk:
                        check(history is None and previous.path.name == "first.img" and
                              self.target.name == "next.img", "unexpected disk resume")
                        args += ["--disk-image"]
                    if history_key is not None:
                        args += ["--history-key", history_key]
                else:
                    args = ["new-drive", "--to", str(self.target), "--size-mib", str(SIZE >> 20), "--label", self.label]
                    if disk:
                        args += disk.options
            else:
                check(not reject and readonly > 1 and self.images["output"].path == self.target,
                      "not our published image")
                self.unchanged()
                args = ["attach", "--image", str(self.target)]
                args += (["--volume-name", self.label] if disk else
                         ["--volume", str(self.images["output"].volume), "--check-space"])

            def owner(row, manager, requested, seen):
                if readonly is not None:
                    return Owned(row, manager, requested, seen, self.images["output"], readonly, None, self.target)
                if history is not None:
                    return Owned(row, manager, requested, seen, previous, history, self.work, self.target,
                                 previous=prior, history=True)
                if reject and previous is None:
                    return Owned(row, manager, requested, seen, self.images["seed"], 1, self.work, self.target)

                def load():
                    check(self.owned.get(requested) is drive, "seed read before registration")
                    actual = self.image_file(self.seed, 1, [])
                    check(actual == expected._replace(stamp=actual.stamp), "seed identity mismatch")
                    self.images["seed"] = actual
                    return actual

                expected = images.Image(self.seed, None, self.label, UUID(row["containerId"]), UUID(row["volumeId"]))
                drive = Owned(row, manager, requested, seen, expected, 1, self.work, self.target, load, prior)
                return drive

            # host belongs to this private runner. Preserve its command deadlines,
            # process receipts, unambiguous session registration and cleanup.
            original = host.Owned
            try:
                host.Owned = owner
                self.call(*args, "--drive", letter, new=letter, reject=reject)
            finally:
                host.Owned = original
            if reject:
                self.free(letter)
                return
            drive = self.owned[letter]
            row = drive.verify(self.exe, self.rows())
            for state in (drive.row, row):
                check(state["bytesWritten"] == state["errors"] == 0 and state["workspaceGeneration"] == int(bool(prior) and history is None) and
                      state.get("nativeSha256") is None and state.get("workspaceSha256") is None, "dirty initial mount")
                if history is not None:
                    check(state["nativeXid"] == history and state["nativeGeneration"] == 0 and
                          state["workspaceBytes"] == PAGE and state["nativePreviousSha256"] == prior and
                          drive.image == previous, "history continuation changed the predecessor")
                    suite.absent(self.seed)
                elif prior:
                    check(state["nativeXid"] == 2 and state["nativeGeneration"] == 1 and
                          state["workspaceBytes"] >= 3 * PAGE and state["nativePreviousSha256"] == prior and
                          len({previous.volume, previous.container, drive.image.volume, drive.image.container,
                               UUID(state["nativeContainerId"]), UUID(state["nativeVolumeId"])}) == 6,
                          "missing imported generation or reused UUID")
                elif drive.work:
                    check(state["nativeXid"] == 1 and state["nativeGeneration"] == 0 and
                          state["workspaceBytes"] == PAGE and state["nativeFreeBytes"] > 0, "wrong initial XID or budget")
            check(row["volumeSerialNumber"] not in self.serials, "reused serial")
            self.serials.add(row["volumeSerialNumber"])
            return drive

        def current(self, drive, *, between_hashes=False):
            check(self.owned.get(drive.letter) is drive and drive.handle and UUID(drive.session) in self.seen and
                  drive.work == self.work and drive.image is self.images["seed"], "unowned native drive")
            return drive.verify(self.exe, self.rows(), between_hashes=between_hashes)

        def refuse_save(self, drive):
            path = self.cwd / "unexpected.apfs"
            suite.absent(path)
            before = self.current(drive)
            check(before["openReadHandles"] == before["activeReads"] == 0, "busy before save refusal")
            args = [self.exe, "detach", "--drive", drive.letter, "--session", drive.session,
                    "--save-image", str(path), "--json", "--quiet"]
            child = sp.Popen(args, cwd=self.cwd, stdin=sp.DEVNULL, stdout=sp.PIPE, stderr=sp.PIPE,
                             creationflags=sp.CREATE_NO_WINDOW)
            out, err = child.communicate(timeout=self.command_timeout("detach"))
            check(child.returncode == 1 and not out and err, "native detach --save-image not refused")
            suite.absent(path)
            after = self.current(drive)
            check(after["nativeXid"] == 1 and after["workspaceGeneration"] == 0, "save refusal changed state")
            self.emit("save-refused", session=drive.session, diagnostic=err[:512].decode("utf-8", "replace"))

        def quota(self, drive, ws, pin, live, marker, active):
            """Use the one proven private handle. No mutable path reopens."""
            c = live.c
            query = client.api(client.kernel, "GetDiskFreeSpaceExW", client.w.BOOL,
                               client.w.LPCWSTR, client.P, client.P, client.P)

            def space(expected):
                ws.verify()
                free, total, volume = c.c_uint64(), c.c_uint64(), c.c_uint64()
                check(query(ws.path, c.byref(free), c.byref(total), c.byref(volume)), "space query failed")
                check((free.value, volume.value, total.value) ==
                      (expected, expected, active["nativeCapacityBytes"]),
                      f"wrong Windows volume budget {(free.value, volume.value, total.value)} vs {expected}")

            def length(size, full=False):
                ws.verify()
                eof = c.c_int64(size)
                # FILE_INFO_BY_HANDLE_CLASS.FileEndOfFileInfo, same FILE_WRITE_DATA handle.
                ok = client.dispose(pin, 6, c.byref(eof), c.sizeof(eof))
                error = c.get_last_error()
                if full:
                    check(not ok and error == 112, f"must fail with ERROR_DISK_FULL, got {ok=} {error=}")
                else:
                    check(ok, f"cannot set file size {size}, {error=}")

            initial = active["nativeFreeBytes"]
            limit = active["nativeCapacityBytes"] - PAGE
            check(0 < len(marker) <= PAGE and initial == limit - PAGE and PAGE < limit < SIZE,
                  "missing per-file or content-page charge")
            space(initial)
            length(limit)
            check(live.flush(pin), "flush at quota failed")
            exact = self.current(drive)
            check(exact["nativeGeneration"] == exact["workspaceGeneration"] > active["workspaceGeneration"] and
                  exact["nativeXid"] > active["nativeXid"] and exact["nativeFreeBytes"] == 0,
                  "incorrect full-volume status")
            space(0)
            length(limit + 1, True)
            check(live.flush(pin), "clean refusal poisoned flush")
            rejected = self.current(drive)
            check(all(exact[k] == rejected[k] for k in
                      ("nativeXid", "nativeGeneration", "nativeFreeBytes", "workspaceBytes",
                       "workspaceGeneration", "errors")), "refused extension altered a commit")
            check(ws.read(pin, limit) == marker.ljust(limit, b"\0"), "full-file data or zero extension changed")
            if limit > (16 << 20):
                # A single ordinary Windows write, including a non-page-aligned start.
                # Confirm all bytes before and after truncation on the very same handle.
                ws.verify()
                size = limit - len(marker)
                pattern = bytes(range(256))
                payload = (pattern * ((size + 255) // 256))[:size]
                with client.stream(pin, "r+b") as stream:
                    stream.seek(len(marker))
                    check(stream.write(payload) == size, "large single write incomplete")
                check(live.flush(pin) and ws.read(pin, limit) == marker + payload, "large request changed data")
                wide = self.current(drive)
                check(wide["nativeXid"] > rejected["nativeXid"] and
                      wide["nativeGeneration"] == wide["workspaceGeneration"] and wide["nativeFreeBytes"] == 0,
                      "large request missing verified checkpoint")
                self.emit("single-write", bytes=size, xid=wide["nativeXid"], sha256=sha256(payload).hexdigest())
            length(len(marker))
            check(live.flush(pin), "failed to flush after shrink")
            shrunk = self.current(drive)
            space(initial)
            check(shrunk["nativeGeneration"] == shrunk["workspaceGeneration"] > rejected["workspaceGeneration"] and
                  shrunk["nativeFreeBytes"] == initial and shrunk["errors"] == 0 and
                  ws.read(pin, len(marker)) == marker, "quota did not recover")
            self.emit("quota", limit=limit, refused=limit + 1, remaining=initial, xid=shrunk["nativeXid"])
            return shrunk

        def barrier(self, drive):
            # Keep the same original handle open from FILE_CREATE through the
            # Win32 write, FlushFileBuffers, both queries and busy refusal.
            for name in ("check-cycle-client.py", "check-live-client.py"):
                suite.pin(self.held, suite.ROOT / "tools" / name)
            live = suite.companion("check-live-client.py")
            _, marker, _ = images.expected(client, self.run_id, False)
            row = self.current(drive)

            class Blank(client.Workspace):
                initialized = False

                def source(ws):
                    self.current(drive)
                    check(ws.device == drive.device and ws.root_id == 1, "wrong root")
                    if not ws.initialized:
                        check(not client.names(ws.root, empty_root=True), "new volume not empty")
                    else:
                        check(client.names(ws.root) == [client.PIN], "unexpected bootstrap file set")
                        with ws.child(ws.root, client.PIN) as pin:
                            check(ws.read(pin, len(marker)) == marker, "wrong marker after busy refusal")

            ws = Blank(drive.letter, row["volumeSerialNumber"])
            with ws.pin():
                with ws.child(ws.root, client.PIN, create=True, mutable=True, share=0) as pin:
                    written = live.base.D()
                    check(live.write(pin, marker, len(marker), live.c.byref(written), None) and
                          written.value == len(marker), "short marker write")
                    before = self.current(drive)
                    check(live.flush(pin), "FlushFileBuffers failed")
                    after = self.current(drive)
                    check(after["nativeXid"] >= before["nativeXid"] and after["nativeXid"] > 1 and
                          after["nativeGeneration"] == after["workspaceGeneration"] >= before["workspaceGeneration"] and
                          after["nativeGeneration"] > 0 and after["bytesWritten"] >= len(marker) and
                          after["openReadHandles"] >= 1 and after["errors"] == 0, "flush not acknowledged while open")
                    keys = ("nativeXid", "nativeGeneration", "workspaceGeneration", "nativeFreeBytes", "openReadHandles")
                    self.emit("flush", session=drive.session, before={k: before[k] for k in keys},
                              after={k: after[k] for k in keys})
                    host.Run.detach(self, drive, busy=True)
                    self.current(drive)
                    check(ws.read(pin, len(marker)) == marker, "busy refusal invalidated file")
                    after = self.quota(drive, ws, pin, live, marker, after)
                ws.initialized = True
            return after

        def exercise(self):
            self.target = self.cwd / (disk.name if disk else "native.apfs")
            self.seed = self.cwd / (self.target.name + ".base.apfs")
            self.work = self.cwd / (self.target.name + ".apfswork")
            rows = self.rows()
            letter = next((x for x in host.LETTERS if all(r["letter"] != x for r in rows)
                           and host.mapping(x) is None), None)
            check(letter, "need one free T-Z letter")
            drive = self.acquire(letter)
            seed = self.images["seed"]
            self.manifest(seed, [])
            self.refuse_save(drive)
            flushed = self.barrier(drive)

            # The shared application client exercises a directory rename,
            # deleted file and directory, replace-save, random writes, truncate,
            # zero extension, append and ZIP creation. Reopen for another save.
            first = self.application(drive, "write")
            last = self.application(drive, "revise")
            check(flushed["workspaceGeneration"] < first["workspaceGeneration"] < last["workspaceGeneration"] and
                  flushed["nativeXid"] < first["nativeXid"] < last["nativeXid"] and
                  last["nativeFreeBytes"] < flushed["nativeFreeBytes"], "edits did not advance live checkpoints")
            files = images.receipt(client, self.run_id, True)
            pages = 2 + sum(1 + (f["Size"] + PAGE - 1) // PAGE for f in files)
            check(last["nativeFreeBytes"] <= last["nativeCapacityBytes"] - pages * PAGE, "free budget overstated")
            ended = self.detach(drive)
            drive.source(ended)
            xid = ended["nativeXid"]
            length = suite.counter(ended, "workspaceBytes")
            check(length == suite.counter(last, "workspaceBytes") and length <= max(64 << 20, SIZE // 4),
                  "unexpected workspace receipt length")
            saved = self.logs[self.work] = suite.fingerprint(self.work, workspace_bytes=length)
            check(xid >= last["nativeXid"] and ended["errors"] == 0 and
                  ended["nativeGeneration"] == ended["workspaceGeneration"] == last["workspaceGeneration"] and
                  ended["workspaceBytes"] == saved[1] == last["workspaceBytes"] and
                  ended["workspaceSha256"].lower() == saved[2], "wrong final workspace receipt")
            # Check the collision before taking a permanent read pin on the
            # product. A sharing violation on that pin must not hide overwrite.
            completed = fingerprint(self.target, SIZE)
            expected = ended["nativeDiskSha256" if disk else "nativeSha256"]
            check(completed[1] == (ended["nativeDisk"]["diskBytes"] if disk else SIZE) and
                  completed[2] == expected.lower(), "wrong output receipt")
            self.unchanged()
            before = {p.name for p in self.cwd.iterdir()}
            self.acquire(letter, reject=True)
            self.unchanged()
            check({p.name for p in self.cwd.iterdir()} == before and fingerprint(self.target, SIZE) == completed,
                  "collision changed an existing image or left unexpected files")
            self.emit("existing-refused", target=self.target.name)
            output = self.images["output"] = self.saved_file(ended, files)
            check(output.stamp == completed and
                  output.container == UUID(ended["nativeContainerId"]) and output.volume == UUID(ended["nativeVolumeId"]),
                  "wrong native output or SHA-256")
            self.manifest(output, files)
            self.emit("detached", session=drive.session, nativeXid=xid, generation=ended["nativeGeneration"],
                      workspaceSha256=saved[2], nativeSha256=ended["nativeSha256"].lower(), sourceSha256=seed.stamp[2])
            audit = self.call("workspace-check", "--image", str(seed.path), "--workspace", str(self.work))["result"]
            check(audit["sourceBytes"] == saved[1] and audit["generation"] == ended["nativeGeneration"] and
                  audit["blocks"] > 0, "offline workspace audit mismatch")
            readonly = self.acquire(letter, readonly=xid)
            if disk:
                host.Run.detach(self, readonly, stale=drive)
            self.application(readonly, "readonly-second")
            final = self.detach(readonly)
            readonly.source(final)
            check(final.get("workspaceSha256") is None and final.get("nativeSha256") is None,
                  "read-only detach emitted a write receipt")
            self.free(letter)

    return NewDrive


def main(exe, *, disk=None):
    path = Path(__file__).absolute().with_name("check-image-drive.py")
    check(sys.flags.isolated and sys.flags.dont_write_bytecode and
          runpy.run_path(str(path.with_name("driver-lab.py")))["allowed"](path.parents[1]) and
          exe.is_absolute() and exe.drive.upper() == path.drive.upper() and ".." not in exe.parts, "expected isolated project run")
    spec = importlib.util.spec_from_file_location("new_drive_images", path)
    images = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(images)
    original = images.runner
    images.runner = lambda suite: runner(images, original(suite), suite, disk=disk)
    images.main(exe)


if __name__ == "__main__":
    if len(sys.argv) == 3 and sys.argv[2] in {"4", "16", "64", "128", "192", "512", "1024"}:
        SIZE = int(sys.argv[2]) << 20
    elif len(sys.argv) != 2:
        raise SystemExit("usage: python -I -B -X utf8 tools/check-new-drive.py ABSOLUTE_APFS_EXE [4|16|64|128|192|512|1024]")
    main(Path(sys.argv[1]))
