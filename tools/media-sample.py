"""Make two read-only APFS samples for testing media metadata and stale thumbnails.

Requires Python, ffmpeg (mjpeg and libx264) and ffprobe on PATH. No input media.
Output is private to artifacts/media-sample. Re-running checks the existing set.
Different encoder versions can produce different bytes. Keep each manifest with
its own samples. The APFS structures have the same limitations as sample.py.
"""
import argparse
from datetime import datetime, timezone
from hashlib import sha256
import json
import os
from pathlib import Path
import runpy
from shutil import which
import stat
from struct import pack, pack_into
import subprocess as sp
from types import SimpleNamespace
from uuid import UUID

SAMPLE = SimpleNamespace(**runpy.run_path(str(Path(__file__).with_name("sample.py"))))
BS = SAMPLE.BS
OUT = Path(__file__).absolute().parents[1]/"artifacts/media-sample"
MANIFEST = OUT/"manifest.json"
PHOTO, CLIP = "Photo.jpg", "Clip.mp4"
MTIME = datetime.fromtimestamp(SAMPLE.EPOCH // 10**9, timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
CASES = {
    "Blue": ("2025:05:06 11:22:33", "7cd0481a-8989-40e7-801d-c34895966b00", "7d1e1fa7-654f-47c5-b61d-7400fbab4206"),
    "Orange": ("2026:07:08 13:24:35", "cadff135-9964-4346-a330-a360be84fe26", "4b5ba527-fc16-49d8-84f8-b26d953dfdaf"),
}
# width, height, frames, length, first allocation block
MEDIA = {PHOTO: (960, 640, 1, 32768, 128), CLIP: (640, 360, 48, 65536, 160)}


def require(ok, message):
    if not ok:
        raise ValueError(message)


def check(path, folder=False):
    info = path.lstat()
    reparse = getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT
    require(not reparse and path.resolve(strict=True) == path, f"Redirected path: {path}")
    require(stat.S_ISDIR(info.st_mode) if folder else stat.S_ISREG(info.st_mode) and info.st_nlink == 1,
            f"Unexpected file type: {path}")
    return info


def write(path, data):
    with path.open("xb") as stream:
        stream.write(data)


def codec(tool, args, data):
    proc = sp.run([tool, "-v", "error", *args], cwd=OUT, input=data, capture_output=True, timeout=60)
    require(not proc.returncode and not proc.stderr, f"{tool}: {proc.stderr.decode('utf-8','replace')[:500]}")
    return proc.stdout


def frames(name, width, height, count):
    # A bright diamond crosses broad blue vertical or orange horizontal bands.
    blue = name == "Blue"
    palette = (b"\x08\x38\x9c", b"\x10\x85\xf2") if blue else (b"\xd7\x42\x08", b"\xff\x9d\x0e")
    stripes = b"".join(palette[(x*8//width) % 2] for x in range(width))
    base = b"".join(stripes if blue else palette[(y*6//height) % 2]*width for y in range(height))
    radius = height//5
    for i in range(count):
        cx = width//2 if count == 1 else width//4 + i*width//(2*(count-1))
        frame = bytearray(base)
        for dy in range(-radius, radius):
            half = radius - abs(dy)
            at = ((height//2+dy)*width + cx-half)*3
            frame[at:at+half*6] = b"\xff\xf9\xe8"*(half*2)
        yield frame


def exif(date):
    # APP1 / IFD0 / ExifIFD / 36867 is the WIC DateTaken lookup.
    stamp = date.encode("ascii") + b"\0"
    sub = 8 + 2 + 3*12 + 4
    offset = sub + 2 + 3*12 + 4
    tiff = (b"II" + pack("<HIH", 42, 8, 3)
            + pack("<HHII", 0x112, 3, 1, 1)
            + pack("<HHII", 0x132, 2, 20, offset)
            + pack("<HHII", 0x8769, 4, 1, sub)
            + pack("<IH", 0, 3)
            + pack("<HHI4s", 0x9000, 7, 4, b"0232")
            + pack("<HHII", 0x9003, 2, 20, offset)
            + pack("<HHII", 0x9004, 2, 20, offset)
            + pack("<I", 0) + stamp)
    return b"\xff\xe1" + pack(">H", 8+len(tiff)) + b"Exif\0\0" + tiff


def utc(date):
    return datetime.strptime(date, "%Y:%m:%d %H:%M:%S").strftime("%Y-%m-%dT%H:%M:%SZ")


def make_media(name, file, path):
    width, height, count, size, _ = MEDIA[file]
    date = CASES[name][0]
    raw = b"".join(frames(name, width, height, count))
    args = ["-n", "-filter_threads", "1", "-f", "rawvideo", "-pixel_format", "rgb24",
            "-video_size", f"{width}x{height}", "-framerate", "24", "-i", "pipe:0",
            "-map_metadata", "-1", "-an", "-threads", "1"]
    # Use a JPEG APP15 segment and a top-level MP4 free box to equalize lengths.
    # Nonzero filler keeps the sample allocator's block accounting consistent.
    if file == PHOTO:
        jpg = codec("ffmpeg", args + ["-c:v", "mjpeg", "-pix_fmt", "yuvj420p", "-q:v", "3",
                                     "-frames:v", "1", "-f", "image2pipe", "pipe:1"], raw)
        require(jpg[:2] == b"\xff\xd8" and jpg[-2:] == b"\xff\xd9", "Unexpected JPEG")
        app = exif(date)
        pad = size-len(jpg)-len(app)
        require(4 <= pad <= 65537, "JPEG padding out of range")
        write(path, jpg[:2] + app + b"\xff\xef" + pack(">H", pad-2) + b" "*(pad-4) + jpg[2:])
    else:
        codec("ffmpeg", args + ["-c:v", "libx264", "-profile:v", "baseline", "-pix_fmt", "yuv420p",
                                "-crf", "17", "-g", "24", "-metadata", "creation_time="+utc(date),
                                "-movflags", "+faststart", "-f", "mp4", str(path)], raw)
        pad = size-check(path).st_size
        require(pad >= 8, "MP4 padding out of range")
        with path.open("ab") as stream:
            stream.write(pack(">I4s", pad, b"free") + b" "*(pad-8))
    os.utime(path, ns=(SAMPLE.EPOCH, SAMPLE.EPOCH))


def verify_media(name, file, data):
    width, height, count, _, _ = MEDIA[file]
    photo = file == PHOTO
    args = ["-protocol_whitelist", "pipe", "-f", "mjpeg" if photo else "mov", "-i", "pipe:0"]
    info = json.loads(codec("ffprobe", [*args, "-show_streams", "-show_format", "-count_frames",
                                       *(["-show_frames"] if photo else []), "-of", "json"], data))
    stream, = info["streams"]  # Exactly one video stream, no audio or cover art.
    require(stream["codec_type"] == "video" and stream["codec_name"] == ("mjpeg" if photo else "h264")
            and (stream["width"], stream["height"], int(stream["nb_read_frames"])) == (width, height, count),
            f"Unexpected streams in {name} {file}")
    date = CASES[name][0]
    if photo:
        tags = info["frames"][0]["tags"]
        require(tags.get("ExifIFD/DateTimeOriginal", tags.get("DateTimeOriginal")) == date, "EXIF date mismatch")
    else:
        stamp = info["format"]["tags"]["creation_time"]
        require(datetime.fromisoformat(stamp.replace("Z", "+00:00")).astimezone(timezone.utc)
                == datetime.fromisoformat(utc(date).replace("Z", "+00:00")), "MP4 date mismatch")
        require(stream["avg_frame_rate"] == "24/1" and float(stream["duration"]) == 2.0, "Video timing")
    pixels = codec("ffmpeg", [*args, "-filter_threads", "1", "-vf", "scale=32:18:flags=area",
                              "-pix_fmt", "rgb24", "-f", "rawvideo", "pipe:1"], data)
    frame_size = 32*18*3
    require(len(pixels) == count*frame_size, "Unexpected decoded frame count")
    decoded = [pixels[i:i+frame_size] for i in range(0, len(pixels), frame_size)]
    require(len(set(decoded)) == count, "Missing motion")
    for frame in decoded:
        contrast = (sum(frame[2::3]) - sum(frame[0::3])) / (32*18)
        require(contrast > 100 if name == "Blue" else contrast < -100, f"Wrong palette: {name} {file}")


def filesystem(name, contents):
    s = SAMPLE
    # Keep only sample.py's container, checkpoint and container object map.
    disk = s.build()
    disk[22*BS:] = bytes(len(disk)-22*BS)

    def store(index, data):
        require(index >= 22 and len(data) and index*BS+len(data) <= len(disk), "Extent bounds")
        disk[index*BS:index*BS+len(data)] = data

    def inode(oid, parent, mode, size=0, children=1):
        key, value = s.inode(oid, parent, mode, size)
        pack_into("<4Q", value, 16, *([s.EPOCH]*4))
        pack_into("<I", value, 56, children)
        return key, value

    entries = [inode(2, 1, 4), s.entry(2, 30, "DCIM", 4), inode(30, 2, 4, children=len(contents))]
    for oid, (file, data) in enumerate(contents.items(), 40):
        start = MEDIA[file][4]
        store(start, data)
        entries.extend([s.entry(30, oid, file, 8), inode(oid, 30, 8, len(data)), s.run(oid, 0, start, len(data))])
    s.finish_image(entries, store, len(contents), 1, disk)
    _, container, volume = CASES[name]
    for index, offset, identity in ((0, 72, container), (2, 72, container), (22, 240, volume)):
        page = disk[index*BS:(index+1)*BS]
        page[offset:offset+16] = UUID(identity).bytes
        if index == 22:
            page[704:960] = b"Media sample".ljust(256, b"\0")
        disk[index*BS:(index+1)*BS] = s.finish(page)
    return s.application_demo(disk)


def sample(name, create):
    date, container, volume = CASES[name]
    files, contents = [], {}
    folder = OUT/name/"DCIM"
    for parent in (folder.parent, folder):
        if create:
            parent.mkdir()
        check(parent, True)
    for file, (width, height, count, size, block) in MEDIA.items():
        path = folder/file
        if create:
            make_media(name, file, path)
        info = check(path)
        require(info.st_size == size and info.st_mtime_ns == SAMPLE.EPOCH, f"Size or mtime: {path}")
        data = contents[file] = path.read_bytes()
        verify_media(name, file, data)
        row = dict(path="/DCIM/"+file, reference=path.relative_to(OUT).as_posix(), bytes=size,
                   sha256=sha256(data).hexdigest(), modifiedUtc=MTIME, width=width, height=height,
                   dominant=name.lower(), offset=block*BS)
        if file == PHOTO:
            row.update(dateTaken=date)
        else:
            row.update(durationMs=2000, frames=count, fps=24, audioTracks=0, creationTimeUtc=utc(date))
        files.append(row)
    image = OUT/(name+".apfs")
    expected = filesystem(name, contents)
    if create:
        write(image, expected)
        os.utime(image, ns=(SAMPLE.EPOCH, SAMPLE.EPOCH))
    info = check(image)
    require(info.st_size == len(expected) and info.st_mtime_ns == SAMPLE.EPOCH, "Unexpected APFS length or mtime")
    disk = image.read_bytes()
    require(disk == expected, f"APFS bytes: {image}")
    for row, body in zip(files, contents.values()):
        require(disk[row["offset"]:row["offset"]+len(body)] == body, "APFS content mismatch")
    return dict(name=name, image=image.name, containerId=container, volumeId=volume,
                bytes=len(disk), sha256=sha256(disk).hexdigest(), files=files)


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--verify", action="store_true", help="read and verify existing samples only")
    args = parser.parse_args()
    require(which("ffmpeg") and which("ffprobe"), "Need ffmpeg and ffprobe on PATH")
    for parent in reversed(OUT.parent.parents):
        check(parent, True)
    if not args.verify:
        OUT.parent.mkdir(exist_ok=True)
    check(OUT.parent, True)
    create = False
    try:
        check(OUT, True)
    except FileNotFoundError:
        require(not args.verify, "Missing media-sample folder")
        OUT.mkdir()
        check(OUT, True)
        create = True
    if not create:
        require(check(MANIFEST).st_size <= 16384, "Oversized media manifest")
    images = [sample(name, create) for name in CASES]
    for a, b in zip(*(image["files"] for image in images)):
        require(all(a[k] == b[k] for k in ("path", "bytes", "modifiedUtc")) and a["sha256"] != b["sha256"],
                "Expected a same-name, same-size, same-mtime pair with different bytes")
    report = (json.dumps(dict(images=images), indent=2)+"\n").encode("ascii")
    if create:
        write(MANIFEST, report)
    require(check(MANIFEST).st_size == len(report) and MANIFEST.read_bytes() == report, "Manifest mismatch")
    print(report.decode("ascii"), end="")


if __name__ == "__main__":
    try:
        main()
    except (ValueError, OSError, sp.TimeoutExpired, KeyError) as error:
        raise SystemExit(f"Media sample: {error}") from None
