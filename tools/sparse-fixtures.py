"""Pinned unencrypted Keramics test inputs. HFS+ content is opaque to this APFS reader."""
import base64
from concurrent.futures import ThreadPoolExecutor
import gzip
import hashlib
import io
import json
import os
from pathlib import Path
import stat
from urllib.request import Request,urlopen

ROOT=Path(__file__).resolve().parents[1]
OUT=ROOT/"artifacts"/"sparse-tests"
REV="b920ff315359d30a539ab8b92be4006a05d1ba79"
API="https://api.github.com/repos/keramics/keramics/git/blobs/"
PREFIX="sparsebundle/hfsplus.sparsebundle/"
META=(494,"f16b7670f04b87dad28df799f2186e62a73c7a10","c56a469358ffcc17f1a91acf448fb1bfb0a126085fc7e8b64328b1c2b5270607")
EMPTY=(0,"e69de29bb2d1d6434b8b29ae775ad8c2e48c5391","e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855")
BAND=(4194304,"62659ab12392f63363624a5f1aa594732338bb4d","cb48bcbc19635f7b8c0ccc58da376eac0a309cc12c83c9e2a942acbaf20418c3")
SINGLE=(4198400,"7cb0ee8f8640338ef6834528eb8d2223c9cb9a86","7f4b3c7300e3aa742dd7d6160540897604c500ba5b9eb2e1efa42c0ca7e692b9")
FIX={PREFIX+"Info.plist":META,PREFIX+"Info.bckup":META,PREFIX+"token":EMPTY,PREFIX+"lock":EMPTY,
     PREFIX+"bands/0":BAND,"sparseimage/hfsplus.sparseimage":SINGLE}

def checked(data,spec):
    size,blob,digest=spec
    if len(data)!=size or hashlib.sha256(data).hexdigest()!=digest or \
            hashlib.sha1(b"blob "+str(size).encode()+bytes(1)+data).hexdigest()!=blob:
        raise ValueError("Unexpected public sparse-image fixture "+blob)
    return data

def fetch(spec):
    size,blob,_=spec
    if size==0:return checked(b"",spec)
    req=Request(API+blob,headers={"User-Agent":"APFSReader-public-fixtures","Accept-Encoding":"gzip"})
    limit=8<<20
    with urlopen(req,timeout=60) as response:
        data=response.read(limit+1)
        if len(data)>limit:raise ValueError("Response too large")
        if response.headers.get("Content-Encoding")=="gzip":
            with gzip.GzipFile(fileobj=io.BytesIO(data)) as stream:data=stream.read(limit+1)
    if len(data)>limit:raise ValueError("Decoded response too large")
    info=json.loads(data)
    if info["sha"]!=blob or info["size"]!=size or info["encoding"]!="base64":
        raise ValueError("Unexpected fixture metadata")
    return checked(base64.b64decode(info["content"]),spec)

def stage(name):
    p=OUT/name
    spec=FIX[name]
    for folder in reversed([d for d in p.parents if d.is_relative_to(ROOT) and d!=ROOT]):
        folder.mkdir(exist_ok=True)
        if folder.lstat().st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT:
            raise ValueError("Redirected fixture directory")
    if not p.exists():
        if os.getenv("APFS_BUILD_OFFLINE")=="1":
            raise RuntimeError("Missing offline sparse input "+name+". Use --fetch to obtain pinned fixtures.")
        data=fetch(spec)
        with p.open("xb") as out:out.write(data)
    meta=p.lstat()
    if not stat.S_ISREG(meta.st_mode) or meta.st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT or \
        meta.st_nlink!=1 or meta.st_size!=spec[0]:
        raise ValueError("Unexpected fixture type "+name)
    checked(p.read_bytes(),spec)
    print("verified",name,spec[-1],flush=True)

if __name__=="__main__":
    with ThreadPoolExecutor(3) as pool:
        list(pool.map(stage,FIX))
