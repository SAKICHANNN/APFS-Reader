"""Acquire the small paired LZBITMAP test vectors. Not part of the shipped binaries."""
from concurrent.futures import ThreadPoolExecutor
import hashlib
import runpy
import struct
from types import SimpleNamespace
import zlib
from pathlib import Path
from urllib.request import urlopen
import os

COMMIT="2fcb0809f5879697c6f97df8058e9f7b1df96e0d"
BASE="https://raw.githubusercontent.com/eafer/libzbitmap/"+COMMIT+"/test/files/"
OUTPUT=Path(__file__).resolve().parents[1]/"artifacts/bitmap-tests"
PINS={
    "001-compressed": "4b479096cb6e7950b6b0e1623670a841c6a669ad55868d488bc31842e393b1c3",
    "001-original": "8c929efb5fd28b5b82385b67b408f5e775a4756d7cc6373eebddb8668343ad40",
    "002-compressed": "09e4dee9996fbee35a2f09d0746eeaf92f42b21e57cdca347ff6b7e95b9b0343",
    "002-original": "ef56118ff333a8bfeffc346c4987a1a178762570b3eb1d704a2c1e9b3a877561",
    "003-compressed": "940a00f6f5e6ee7e89bc3a0c798b03539c0607da77c30248325eddd80140b3d7",
    "003-original": "c2a9473f981296bd77c1bbedd61062ed36d517bc8a5131769202b2331d41637d",
    "004-compressed": "26b097ae75147741b87d4ccd25c6f3ee60e6b1de1fde19c071a9df500178c1a0",
    "004-original": "70330110469f5b57ab962780de197d8185e0df729b6d865361b5e0817d0df79e",
    "005-compressed": "1892df5d295074286d9b4b00b86702a8040f8728ac3f422e0c7a18bfab30dd24",
    "005-original": "1b67b7b723bf48462765948e468678354dd9592c6d25ef6a37970201f65566c6",
    "006-compressed": "fe52e09566eebe2eab56d09589198d962d26d24443d04512b913b78521cfae7e",
    "006-original": "859175752b6b4f7a2a34e16c9f2eeccba7a6efa0845e10340eddebcc2d23e203",
    "007-compressed": "438247df59d15fe8a415232ad7ec62ba4e7c42a664c86dc9919c27be221f4a20",
    "007-original": "420599508953f2793f4980a9a6fd0c44f5557fe2c8c38a41e87e9e9e15a6e9c9",
    "008-compressed": "9e22fdc53c5e3558a2e10222c455c7eaedbf2fd0d8b2216783dd2e57b49a055e",
    "008-original": "d30948b527e3f74ba152746cdad6107709cb7c6bff47ee3cb06963027029dfc9",
    "009-compressed": "b2509a6f65ff5f6a7710c181ffc0b2cc16f313eb8504a8ac86b6140eaff55846",
    "009-original": "5968c805945046c61b18688f2a24efcfbfddc40de2dba127cf6287a94cb8bffc",
    "010-compressed": "040ae83cac2074d2d94b8ec407138f9f59c28ae9317b821df9bcc9a41a7d0bb6",
    "010-original": "47806f030e3dfe114ee55a6b741dab6d286a9514e046f98e745d731bc5eb776e",
    "011-compressed": "40bfc0743a1b93a9111a4534cecd5d1f49927728712b709df0480f5232ca028f",
    "011-original": "a6bdd9a9957787290370780ff5bcc6a05b62d8551e5dd8247ba4467cbf3db8d0",
    "012-compressed": "77f2c6f0f8bdbd0717aa3b1f693ab3fc31ef2bb30bdc362ab62d00e4301f96eb",
    "012-original": "3a3ed164e42500a1c5b2d0093f0a813d27dc50d038f330cc100a7e70ece2e6e4",
    "013-compressed": "c70b7a7bcd45ff49c0539b594d91546d746deb4c58bea2b7f6897a9dc1ec575c",
    "013-original": "bcb1f017f749b867bcc9b2225e186181083463626ee55b6789c13e515dc38275",
    "014-compressed": "c705a8e2b0156fade91c0ddea58f1385c3b4c7910682a1c897158c0efa14da70",
    "014-original": "454bb6413c632e1d63ed35335051de9cd88112f36da8db6ecdaa8349ed732fa3",
    "015-compressed": "31c83859e37821dfdd06096cd1614c8903ea16d057d4cb52b73a428a7380e891",
    "015-original": "bb6d2e0f0ac25051c76ae9dd9b0100508281feb004d53641b94ae5455ba8be47",
    "016-compressed": "9ada4a4589790ca90e5447e9dbbd113b76ff2960804da3bd94db008f7255757e",
    "016-original": "e199aa1fdec02ad99866f348447cad7023a8e2865e25ca20677443ab48afc061",
    "019-compressed": "84580ff403ccdc759afdd0ef51eb96f691209c7b4498c64cabbeb262aee35958",
    "019-original": "859175752b6b4f7a2a34e16c9f2eeccba7a6efa0845e10340eddebcc2d23e203"
}

def retrieve(name):
    path=OUTPUT/name
    if path.is_file():
        if path.is_symlink() or path.stat().st_size>100_000:
            raise ValueError("Unexpected file "+name)
        data=path.read_bytes()
    else:
        if os.getenv("APFS_BUILD_OFFLINE")=="1":
            raise RuntimeError("Missing offline LZBITMAP fixture "+name+". Use --fetch to obtain pinned fixtures.")
        with urlopen(BASE+name,timeout=45) as response:
            data=response.read(100_001)
    if hashlib.sha256(data).hexdigest()!=PINS[name]:
        raise ValueError("Unexpected data "+name)
    if not path.exists():
        with path.open("xb") as stream:
            stream.write(data)

def sample_volume():
    s=SimpleNamespace(**runpy.run_path(str(Path(__file__).with_name("sample.py"))))
    disk=s.build()
    nodes=[s.inode(2,1,4)]
    cursor=192
    cases=0
    def put(at,data):
        begin=at*s.BS
        if not data or begin+len(data)>len(disk):
            raise ValueError("Out of range")
        disk[begin:begin+len(data)]=data
    def stream_attr(file,key,contents):
        nonlocal cursor
        oid=600+file
        allocation=(len(contents)+s.BS-1)//s.BS*s.BS
        value=struct.pack("<QQQQQQ",oid,len(contents),allocation,0,len(contents),0)
        nodes.append(s.attr(file,key,1,value))
        # A gap between physical runs, sometimes in the middle of a member.
        cut=min(s.BS,allocation)
        for pos,length in [(0,cut),(cut,allocation-cut)]:
            if not length:continue
            nodes.append(s.run(oid,pos,cursor,length))
            put(cursor,contents[pos:pos+length])
            cursor+=length//s.BS+2
    def add(name,codec,plain,packed,external=False):
        nonlocal cases
        oid=300+cases
        cases+=1
        nodes.extend([s.entry(2,oid,name,8),s.inode(oid,2,8,len(plain),packed=True)])
        x=struct.pack("<4sIQ",b"fpmc",codec,len(plain))
        if codec%2:x+=packed
        else:stream_attr(oid,"com.apple.ResourceFork",packed)
        if external:stream_attr(oid,"com.apple.decmpfs",x)
        else:nodes.append(s.attr(oid,"com.apple.decmpfs",2,x))
        target=OUTPUT/("expect-"+name)
        if target.exists():
            if target.read_bytes()!=plain:raise ValueError(name)
        else:
            with target.open("xb") as f:f.write(plain)
    def vector(index):
        return [(OUTPUT/f"{index:03}-{suffix}").read_bytes() for suffix in ("original","compressed")]
    def offsets(chunks):
        start=4*(len(chunks)+1)
        table=[start]
        for chunk in chunks:table.append(table[-1]+len(chunk))
        return struct.pack(f"<{len(table)}I",*table)+b"".join(chunks)
    a,sa=vector(6)
    add("inline-1.bin",1,a,a)
    add("inline-9.bin",9,a,b"\xcc"+a)
    add("inline-13.bin",13,a,sa)
    add("stream-13.bin",13,*vector(7),external=True)
    b,sb=vector(12)
    c,sc=vector(16)
    first=4+int.from_bytes(sb[4:7],"little")
    second=first+int.from_bytes(sb[first:first+3],"little")
    member=sb[:second]+sb[-6:]
    add("fork-14.bin",14,b[:65536]+c,offsets([member,sc]))
    pattern=bytes(range(256))*256
    logical=pattern+pattern[::-1]+c
    parts=[logical[i:i+65536] for i in range(0,len(logical),65536)]
    add("fork-10.bin",10,logical,offsets([b"\xcc"+p for p in parts]))
    add("mixed-14.bin",14,pattern+c,offsets([b"\xff"+pattern,sc]))
    for kind,flag in ((8,6),(12,255)):
        add(f"marker-{kind}.bin",kind,logical,offsets([bytes([flag])+p for p in parts]))
    chunks=[zlib.compress(p) for p in parts]
    base=4+8*len(chunks)
    descriptors=bytearray(struct.pack("<I",len(chunks)))
    for payload in chunks:
        descriptors.extend(struct.pack("<II",base,len(payload)))
        base+=len(payload)
    fork=struct.pack(">IIII",256,260+base,base+4,0)+bytes(240)+struct.pack(">I",base)
    add("fork-4.bin",4,logical,fork+descriptors+b"".join(chunks))
    s.finish_image(nodes,put,cases,0,disk)
    s.OUTPUT.mkdir(exist_ok=True,parents=True)
    s.save("MacCompression.apfs",disk)

if __name__=="__main__":
    OUTPUT.mkdir(exist_ok=True,parents=True)
    with ThreadPoolExecutor(4) as pool:
        list(pool.map(retrieve,PINS))
    print("PASS  17 LZBITMAP pairs, 34 SHA-256 checks")
    sample_volume()
