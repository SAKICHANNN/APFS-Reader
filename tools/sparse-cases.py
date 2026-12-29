"""Derive sparse wrappers from the known-good APFS and two-partition fixtures."""
from pathlib import Path
import hashlib
import plistlib
import stat
import struct

A=Path(__file__).resolve().parents[1]/"artifacts"
DEST=A/"sparse-cases"
BAND=65536

def save(rel,data):
    p=DEST/rel
    if not p.is_relative_to(DEST) or p.resolve()!=p:raise ValueError("Unsafe sparse test path")
    p.parent.mkdir(parents=True,exist_ok=True)
    if p.exists():
        s=p.lstat()
        if s.st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT or s.st_nlink!=1 or \
                s.st_size!=len(data) or p.read_bytes()!=data:raise ValueError("Existing sparse case differs: "+rel)
    else:
        with p.open("xb") as f:f.write(data)

def generate(source,title,sha):
    raw=(A/"sample"/source).read_bytes()
    if hashlib.sha256(raw).hexdigest()!=sha:raise ValueError("Unexpected sample "+source)
    chunks={k//BAND:raw[k:k+BAND] for k in range(0,len(raw),BAND) if any(raw[k:k+BAND])}
    header=bytearray(4096)
    struct.pack_into(">4s4I",header,0,b"sprs",3,BAND//512,1,len(raw)//512)
    struct.pack_into(">I",header,32,len(raw)//512)
    body=bytearray()
    # Non-monotonic physical slots and an unused slot filled with a trap value.
    for i,k in enumerate(sorted(chunks,reverse=True)):
        if i==1:body.extend(bytes([0xA7])*BAND)
        slot=len(body)//BAND
        struct.pack_into(">I",header,64+slot*4,k+1)
        body.extend(chunks[k])
    single=header+body
    save(title+".sparseimage",single)
    meta=plistlib.dumps({"CFBundleInfoDictionaryVersion":"6.0","band-size":BAND,
        "bundle-backingstore-version":1,"diskimage-bundle-type":"com.apple.diskimage.sparsebundle",
        "size":len(raw)})
    members={"Info.plist":meta,"Info.bckup":meta,"token":b"","lock":b""}
    for k,data in chunks.items():
        n=(len(data.rstrip(b"\0"))+511)//512*512
        members["bands/"+format(k,"x")]=data[:n]
    for key,data in members.items():save(title+".sparsebundle/"+key,data)
    print(title,len(raw),sha,"single",len(single),hashlib.sha256(single).hexdigest(),"bands",len(chunks),
          "absent",len(raw)-len(chunks)*BAND,"bundle",sum(map(len,members.values())),
          "tail zeros",sum(BAND-len(data) for name,data in members.items() if name.startswith("bands/")))
    return raw

def generate_chain(raw):
    # Independent two-page v3 writer. In the pinned timeline, the data at APFS
    # block 140 spans the last primary and first continuation slots. Put NXSB
    # in the continuation too. A physically allocated zero is not a hole.
    band=1024
    primary=[i for i in range(1009,0,-1) if i not in (560,561)]+[560]
    more=[561,0,len(raw)//band-1]
    allocated=set(primary+more)
    if len(primary)!=1008 or len(allocated)!=1011 or any(
        i not in allocated and any(raw[i*band:(i+1)*band]) for i in range(len(raw)//band)):
        raise ValueError("Bad sparse chain coverage")
    body=bytearray()
    sectors=len(raw)//512
    body+=struct.pack(">4sIIIIQQ28x",b"sprs",3,band//512,1,sectors,4096+1008*band,sectors)
    body+=struct.pack(">1008I",*(k+1 for k in primary))
    for k in primary:body+=raw[k*band:(k+1)*band]
    body+=struct.pack(">4sIIQ36x",b"sprs",0,1,0)
    body+=struct.pack(">3I",*(k+1 for k in more))+bytes((1010-3)*4)
    for k in more:body+=raw[k*band:(k+1)*band]
    save("TimelineMulti.sparseimage",body)
    print("TimelineMulti",len(body),hashlib.sha256(body).hexdigest(),"bands",len(allocated),
          "absent",len(raw)-len(allocated)*band)

if __name__=="__main__":
    timeline=generate("DemoTimeline.apfs","Timeline","f66c3127dc608c90241feaf477c80bb14ba52d1668c42ede1a6e1c2adabb26d7")
    generate_chain(timeline)
    generate("Dual.img","Dual","62c8f909370cb4382a569b3e393e3e998f973efe03ab2e89b915cf66d18fff06")
