"""Only public inert test images, never part of the delivered software."""
from pathlib import Path
from concurrent.futures import ThreadPoolExecutor
from urllib.request import urlopen
import os
import hashlib

ROOT=Path(__file__).resolve().parents[1]/"artifacts/udif-tests"
GO="https://raw.githubusercontent.com/blacktop/go-apfs/7e14860bbd134cef6e249461342a30f0c9ccf298/testdata/"
NODE="https://raw.githubusercontent.com/mikalv/node-udif/330511021f453080196ecb943a73a117e93b21b4/test/data/"
PINS={
    "test":"2f2dd76cc552082824d42823d076c0d01924ebdb2e0dc5a0a6e5280a17a14613",
    "compression-raw":"49ca88d074f91d543a81ab6cecd4966358641ea42debadfc913a29963fa602a7",
    "compression-zlib":"1955b25df934d08c541ca18bcbbe8a9715f3a51815522285727cb465a5234807",
    "compression-lzfse":"695196b325eeb9178c2e36c0bddc1b40d279650a9dac99904043ea464c237dab",
    "compression-adc":"eda4d109ca08bd8f17e5b53f1a0ab908df77583f6dfe9d84390e1b8cd1dc2ca5",
    "compression-bz2":"8671b36d7e31072f628dd55abd4272375c60e28b9ae35d73a57ad5f550d63b74",
    "gpt":"8189bea9edd4d789de11bc979dfecfa8ef82830fbf28c88404d458f00bb77e6a",
    "raw":"558530643eeb4e9b809c4e2a7bb36926e47a94f318ca775d513af3fc79b12d59",
    "zlib-compressed":"7c0027084acdc5dc76e0f03d5a81602e92663b02fd574f75f50195e4c7b8caf6"
}

def get(name):
    filename=name+".dmg"
    dest=ROOT/filename
    if dest.exists():
        if dest.is_symlink() or dest.stat().st_size>2**21:
            raise ValueError("Not a fixture: "+name)
        data=dest.read_bytes()
    else:
        if os.getenv("APFS_BUILD_OFFLINE")=="1":
            raise RuntimeError("Missing offline DMG fixture "+name+". Use --fetch to obtain pinned fixtures.")
        with urlopen((GO if name=="test" else NODE)+filename,timeout=60) as r:
            data=r.read(2**21)
    if hashlib.sha256(data).hexdigest()!=PINS[name]:
        raise ValueError("Unexpected fixture bytes: "+name)
    if not dest.exists():
        with dest.open("xb") as out:
            out.write(data)
    print(name,len(data),flush=True)

if __name__=="__main__":
    ROOT.mkdir(parents=True,exist_ok=True)
    with ThreadPoolExecutor(max_workers=3) as pool:
        list(pool.map(get,PINS))
