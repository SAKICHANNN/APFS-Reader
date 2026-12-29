"""Fetch public test volumes only. No runtime or package dependency on these images."""
from concurrent.futures import ThreadPoolExecutor
import gzip
import hashlib
import os
from pathlib import Path
from urllib.request import urlopen

REV = "69323d3be2e21624fdd9f424cf70b8810f50c7da"
URL = "https://media.githubusercontent.com/media/fox-it/dissect.apfs/" + REV + "/tests/_data/"
OUT = Path(__file__).resolve().parents[1] / "artifacts/fixtures"
HASHES = {
    "case_sensitive": "0c2cf324cf6cd8d7b8e1f75e3c1c0f70a107479f30cfc601ebe0d4e357f7d019",
    "case_insensitive": "b1cc269e341686385a3db2a8d839783ba7515d1ca231933acd36fce2f515aa6a",
    "snapshot": "63dedb8142c17e6ab6709c9fe2c37c695f1caa617946bc8d499087c5299dcf2b",
    "corrupt": "672c556cb370c4ae547e69b822d1896a2327fcb392eeba19f3d73414382cc80f",
    "jhfs_converted": "6dbdee95aa9ca69ee4401aa1fdd16b27e4ec31b30115c5e496f2b59f66f5e4c4",
    "case_sensitive_beta": "799c576e71c02219448ba7e2888eca6b5c426e80603b93d7fd29bd7c808a510a",
    "case_insensitive_beta": "a03b2ffedb0fed538e920f668520646a9689c8744e0537554c332c2aefdf8231",
    "encrypted": "9780647470fd4a818c0c7ae86f70f2b7d39c48a5ccf2f89f0f2bd47d35915f1d",
    "jhfs_encrypted": "cedae5d6f9a22e73b748ef9713b672071fb63a58a7a9ad58691e70a83e22d8aa",
    "large": "ecf496f87a0d4de13f9085c4a0ffa20a849f13cb2c313a659aa95a64ab3e56fb",
}

def download(name):
    packed = OUT / (name + ".bin.gz")
    image = OUT / (name + ".img")
    if packed.exists():
        if not packed.is_file() or packed.is_symlink() or packed.stat().st_size>32<<20:
            raise ValueError("Unexpected fixture archive "+name)
        data = packed.read_bytes()
    else:
        if os.getenv("APFS_BUILD_OFFLINE")=="1":
            raise RuntimeError("Missing offline test volume "+name+". Use --fetch to obtain pinned fixtures.")
        with urlopen(URL + packed.name, timeout=60) as reply:
            data = reply.read(32 << 20)
    if hashlib.sha256(data).hexdigest() != HASHES[name]:
        raise ValueError("Unrecognized fixture " + name)
    if not packed.exists():
        with packed.open("xb") as stream:
            stream.write(data)
    size = 0
    sha = hashlib.sha256()
    with gzip.open(packed, "rb") as src, image.open("rb" if image.exists() else "xb") as dst:
        while part := src.read(1 << 20):
            size += len(part)
            if size > 2 << 30:
                raise ValueError("Fixture too large")
            if dst.readable():
                if dst.read(len(part)) != part:
                    raise ValueError("Unrecognized local image " + name)
            else:
                dst.write(part)
            sha.update(part)
        if dst.readable() and dst.read(1):
            raise ValueError("Local image too long " + name)
    print(name, size, sha.hexdigest(), flush=True)

if __name__ == "__main__":
    OUT.mkdir(parents=True, exist_ok=True)
    with ThreadPoolExecutor(max_workers=4) as pool:
        list(pool.map(download, HASHES))
