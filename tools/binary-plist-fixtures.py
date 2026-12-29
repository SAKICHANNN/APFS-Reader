"""Offline XML and binary wrappers for the fixed synthetic APFS timeline."""
from datetime import datetime
from hashlib import sha256
from pathlib import Path
import plistlib
import stat
import struct
import zlib

ARTIFACTS=Path(__file__).resolve().parents[1]/"artifacts"
OUT=ARTIFACTS/"binary-plist"
LOGICAL="f66c3127dc608c90241feaf477c80bb14ba52d1668c42ede1a6e1c2adabb26d7"
BAND=65536
XML=plistlib.FMT_XML
BINARY=plistlib.FMT_BINARY

def save(name,data):
    path=OUT/name
    if path.resolve()!=path or not path.is_relative_to(OUT):
        raise ValueError("Redirected fixture path")
    path.parent.mkdir(parents=True,exist_ok=True)
    if path.exists():
        s=path.lstat()
        if not stat.S_ISREG(s.st_mode) or s.st_nlink!=1 or s.st_size!=len(data) or \
           getattr(s,"st_file_attributes",0)&stat.FILE_ATTRIBUTE_REPARSE_POINT or path.read_bytes()!=data:
            raise ValueError("Existing fixture differs: "+name)
    else:
        with path.open("xb") as stream:
            stream.write(data)

def binary(value):
    return plistlib.dumps(value,fmt=BINARY)

def crc(block,offset,raw):
    struct.pack_into(">III",block,offset,2,32,zlib.crc32(raw))

def udif(raw):
    # Two independently compressed runs. Each table carries a different
    # base within the data fork, with a checksum over the original sectors.
    fork=bytearray()
    rows=[]
    split=6*BAND
    for start,part in ((0,raw[:split]),(split,raw[split:])):
        packed=zlib.compress(part)
        table=bytearray(284)
        sectors=len(part)//512
        struct.pack_into(">4sIQQQI",table,0,b"mish",1,start//512,sectors,len(fork),sectors)
        crc(table,64,part)
        struct.pack_into(">I",table,200,2)
        struct.pack_into(">IIQQQQ",table,204,0x80000005,0,0,sectors,0,len(packed))
        struct.pack_into(">IIQQQQ",table,244,0xffffffff,0,sectors,0,0,0)
        rows.append({"Data":bytes(table),"Name":"分区 🌊","ID":len(rows)})
        fork.extend(packed)
    trailer=bytearray(512)
    struct.pack_into(">4sIIIQQQ",trailer,0,b"koly",4,512,1,0,0,len(fork))
    struct.pack_into(">II",trailer,56,1,1)
    struct.pack_into(">IQ",trailer,488,1,len(raw)//512)
    crc(trailer,80,fork)
    crc(trailer,352,b"".join(r["Data"][72:76] for r in rows))
    # The extra keys exercise shared objects, wide offsets/references,
    # non-BMP text, and values outside the exact resource-fork/blkx path.
    shared={"Data":b"ignored","range":list(range(280)),"label":"元数据 🌊",
            "when":datetime(2001,1,2),"flags":[True,False,-7,2.5]}
    doc={"resource-fork":{"blkx":rows,"other":shared},"extra":shared,"Data":bytes(65536)}
    for name,fmt in (("binary",BINARY),("xml",XML)):
        metadata=plistlib.dumps(doc,fmt=fmt)
        if plistlib.loads(metadata)!=doc:
            raise ValueError("plistlib round-trip failed")
        struct.pack_into(">QQ",trailer,216,len(fork),len(metadata))
        data=fork+metadata+trailer
        save(name+".dmg",data)
        print(name+".dmg",len(data),sha256(data).hexdigest())

def bundles(raw):
    cfg={"CFBundleInfoDictionaryVersion":"6.0","band-size":BAND,
         "bundle-backingstore-version":1,"diskimage-bundle-type":"com.apple.diskimage.sparsebundle",
         "size":len(raw)}
    for name,fmt,backup in (("binary",BINARY,XML),("xml",XML,BINARY)):
        members={"Info.plist":plistlib.dumps(cfg,fmt=fmt),"Info.bckup":plistlib.dumps(cfg,fmt=backup),
                 "token":b"","lock":b""}
        for i in range(0,len(raw),BAND):
            data=raw[i:i+BAND].rstrip(b"\0")
            if data:
                members["bands/"+format(i//BAND,"x")]=data
        digest=sha256(b"APFS Reader sparsebundle v1\n")
        for member,data in members.items():
            save(name+".sparsebundle/"+member,data)
            digest.update(f"{member}\0{len(data)}\0{sha256(data).hexdigest()}\n".encode("ascii"))
        save(name+".sha256",digest.hexdigest().encode("ascii"))
        print(name+".sparsebundle",sum(map(len,members.values())),digest.hexdigest())

    # Small independent semantic cases. The C# tests forge malformed object
    # boundaries, impossible offsets, cycles and duplicate keys separately.
    for name,patch in {
        "largest":{"size":(1<<63)-512,"band-size":1<<31},
        "shared":{"size":32768,"band-size":32768},
        "negative":{"size":-512},"overflow":{"size":1<<63},"partial":{"band-size":513},
        "wrong-version":{"bundle-backingstore-version":2},"bool":{"bundle-backingstore-version":True},
        "float":{"band-size":512.0},"text":{"size":"512"},"nested":{"size":[512]},
        "flags":{"encryption":True},"path":{"bands":"../outside"},"wrong-type":{"diskimage-bundle-type":"other"}
    }.items():
        save(name+".plist",binary(cfg|patch))
    conflict=binary(cfg|{"size":len(raw)+BAND})
    for name in ("conflict","locked"):
        prefix=name+".sparsebundle/"
        save(prefix+"Info.plist",binary(cfg))
        save(prefix+"Info.bckup",conflict if name=="conflict" else binary(cfg))
        save(prefix+"bands/0",b"x")
        if name=="locked":
            save(prefix+"token",b"x")

if __name__=="__main__":
    p=ARTIFACTS/"sample"/"DemoTimeline.apfs"
    if p.resolve()!=p or not p.is_file() or p.stat().st_size!=4*1024*1024:
        raise ValueError("Expected the local DemoTimeline.apfs sample")
    raw=p.read_bytes()
    if sha256(raw).hexdigest()!=LOGICAL:
        raise ValueError("Unexpected synthetic timeline")
    udif(raw)
    bundles(raw)
