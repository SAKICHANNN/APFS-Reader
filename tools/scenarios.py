"""Extended synthetic offline scenarios, kept out of the portable app."""
from pathlib import Path
from struct import pack,pack_into
from uuid import UUID
from zlib import crc32
from types import SimpleNamespace
import runpy

s=SimpleNamespace(**runpy.run_path(str(Path(__file__).with_name("sample.py"))))
BS=s.BS
SECOND=UUID("7814a877-7521-4c52-890f-c52926e982a3")
SECOND_PART=UUID("2334034d-d34f-4312-964c-d9943bed4acc")
SECOND_VOL=UUID("17f6463b-a19b-4cd9-90a5-01da48386b4a")

def block(disk,idx):
    return disk[BS*idx:BS*(idx+1)]

def put(disk,idx,data):
    if len(data)>BS or idx*BS>=len(disk):
        raise ValueError("out of fixture bounds")
    disk[BS*idx:BS*idx+len(data)]=data

def new_title(volume,name):
    b=name.encode("utf-8")
    assert len(b)<256
    volume[704:960]=b.ljust(256,b"\0")
    return s.finish(volume)

def disk_pair():
    first=s.build()
    second=s.build()
    for address in (0,2):
        header=block(second,address)
        header[72:88]=SECOND.bytes
        put(second,address,s.finish(header))
    vol=block(second,22)
    vol[240:256]=SECOND_VOL.bytes
    put(second,22,new_title(vol,"第二个分区 · 档案"))
    # The same path has different contents on the second device.
    second[130*BS+5]^=1
    sector=512
    disk=s.gpt(first+second,sector)
    sectors=len(disk)//sector
    table=disk[sector*2:sector*2+128*128]
    start=(1<<20)//sector
    middle=start+len(first)//sector
    pack_into("<Q",table,40,middle-1)
    pack_into("<16s16sQQQ",table,128,s.APFS.bytes_le,SECOND_PART.bytes_le,middle,middle+len(second)//sector-1,0)
    title="APFS backup".encode("utf-16le")
    table[184:184+len(title)]=title
    for address,entries in [(1,2),(sectors-1,sectors-33)]:
        disk[entries*sector:entries*sector+len(table)]=table
        header=disk[address*sector:(address+1)*sector]
        pack_into("<I",header,88,crc32(table))
        pack_into("<I",header,16,0)
        pack_into("<I",header,16,crc32(header[:92]))
        disk[address*sector:(address+1)*sector]=header
    return disk

def collection():
    disk=s.build()
    for address in (0,2):
        h=block(disk,address)
        pack_into("<IQQ",h,180,2,1026,1027)
        put(disk,address,s.finish(h))
    a,b=s.make_map(20,[(1026,s.XID,22),(1027,s.XID,48)])
    put(disk,20,a);put(disk,21,b)
    head=block(disk,22)
    pack_into("<Q",head,8,1027)
    head[240:256]=SECOND_VOL.bytes
    pack_into("<QQ",head,128,50,2028)
    pack_into("<QQ",head,184,1,0)
    put(disk,48,new_title(head,"摄影工作卷 · 数据"))
    a,b=s.make_map(50,[(2028,s.XID,52)])
    put(disk,50,a);put(disk,51,b)
    data="第二个卷的独立内容。\r\n".encode()
    put(disk,55,data)
    put(disk,52,s.page(2028,[s.inode(2,1,4),s.entry(2,3001,"打开我.txt",8),
                                s.inode(3001,2,8,len(data)),s.run(3001,0,55,BS)]))
    return disk

def references():
    """Same Volume 2 with independently checksummed extent-reference pages."""
    disk=collection()
    header=block(disk,48)
    pack_into("<I",header,120,0x40000002)
    pack_into("<Q",header,144,72)
    pack_into("<Q",header,184,5)
    put(disk,48,new_title(header,"区段归属检查"))
    data="第二个卷的独立内容。\r\n".encode()
    files=[(3001,"打开我.txt",len(data),55,1),(3002,"二段.bin",BS*2,56,2),
           (3003,"共享.bin",148,59,1),(3004,"克隆.bin",275,60,1),(3005,"空文件.txt",0,0,0)]
    records=[s.inode(2,1,4)]+[s.entry(2,n,name,8) for n,name,*_ in files]
    for oid,_,size,start,length in files:
        k,v=s.inode(oid,2,8,size)
        if oid==3004:pack_into("<Q",v,48,16)
        records.append((k,v))
        if oid==3001:
            records.append(s.attr(oid,"com.apple.ResourceFork",1,pack("<QQQQQQ",3050,8,BS,0,8,0)))
        if length:
            records.append(s.run(oid,0,start,length*BS))
            if start!=55:put(disk,start,bytes([start])*BS)
    records.append(s.run(3050,0,68,BS))
    put(disk,68,b"Mac data")
    put(disk,52,s.page(2028,records))
    def key(start):
        return s.filekey(start,2)
    def segment(start,owner,refs=1):
        return key(start),pack("<QQi",(1<<60)+1,owner,refs)
    def physical(idx,items,root=False):
        node=s.page(idx,items,level=int(root),root=root,total=6,count=3)
        pack_into("<II",node,24,0x40000002 if root else 0x40000003,15)
        put(disk,idx,s.finish(node))
    # The physical order of the pages is the reverse of their key order.
    physical(72,[(key(55),pack("<Q",74)),(key(59),pack("<Q",73))],True)
    physical(73,[segment(59,4003,2),segment(60,4004),segment(68,3001)])
    physical(74,[segment(55,3001),segment(56,3002),segment(57,3002)])
    return disk

def groups(rows,omap=False):
    remain=BS-176
    current=[]
    for key,value in rows:
        size=len(key)+len(value)+(4 if omap else 8)
        if size>remain:
            if not current:raise ValueError("record too large")
            yield current
            remain=BS-176
            current=[]
        current.append((key,value))
        remain-=size
    if current:yield current

def gaps():
    """A lost directory leaf, detached records and conflicting evidence."""
    disk=s.build()
    def folder(oid,parent,count):
        key,value=s.inode(oid,parent,4)
        pack_into("<i",value,56,count)
        return key,value
    hidden=[(100+i,chr(65+i)+".txt") for i in range(1,12)]
    first=[folder(2,1,2),s.entry(2,31,"其他",4),s.entry(2,30,"相片",4),
           folder(30,2,len(hidden)+2),s.entry(30,100,"A.txt",8)]
    lost=[s.entry(30,oid,name,8) for oid,name in hidden]
    rest=[s.entry(30,120,"Z.txt",8),folder(31,2,1),s.entry(31,121,"B.txt",8)]
    indices=[]
    files=[(100,"A.txt"),*hidden,(114,"E.txt"),(120,"Z.txt"),(121,"B.txt")]
    for oid,name in files:
        body=f"payload {oid}\n".encode()
        k,v=s.inode(oid,31 if oid==121 else 30,8,len(body))
        if oid==107:pack_into("<I",v,68,0x40000000)
        if oid==109:pack_into("<I",v,56,2)
        if oid==111:pack_into("<Q",v,48,0x400)
        if oid!=110:
            encoded=name.encode()+b"\0"
            aligned=(len(encoded)+7)&~7
            v=v[:92]+pack("<HHBBH",2,40+aligned,4,0,len(encoded))+v[96:100]+encoded.ljust(aligned,b"\0")+v[100:]
        indices.append((k,v))
        physical={105:28,106:300}.get(oid,200+oid)
        if oid!=108:indices.append(s.run(oid,0,physical,BS))
        if physical==200+oid:put(disk,physical,body)
    nodes=[first,lost,rest,*groups(indices)]
    mapping=[(1028,s.XID,28)]
    root=[]
    for n,group in enumerate(nodes):
        oid=1100+n
        page=s.page(oid,group,root=False)
        if n==1:page[100]^=1
        put(disk,29+n,page)
        mapping.append((oid,s.XID,29+n))
        root.append((group[0][0],pack("<Q",oid)))
    put(disk,28,s.page(1028,root,level=1,total=sum(map(len,nodes)),count=len(nodes)+1))
    a,b=s.make_map(23,mapping)
    put(disk,23,a);put(disk,24,b)
    vol=block(disk,22)
    pack_into("<QQ",vol,184,len(files),2)
    put(disk,22,new_title(vol,"目录缺口测试"))
    return disk

def file_metadata():
    """Four different timestamps, three names, and an independent byte-identical file."""
    disk=s.build()[:23*BS]+bytearray((1024-23)*BS)
    def data(n,b):put(disk,n,b)
    body=b"Two objects can store the same bytes.\n"
    def item(oid,pid,mode,count,size=0):
        k,v=s.inode(oid,pid,mode,size)
        uid,gid=501,20
        words=(1609459200123456789,1640995201987654321,1672531202111222333,1704067203999888777)
        if oid==63:words=(0,0,0,0)
        if oid==64:words=((-1)&((1<<64)-1),99,100,101)
        pack_into("<QQQQ",v,16,*words)
        pack_into("<i",v,56,count)
        pack_into("<IIIIH",v,64,0x89abcdef,0x00008000,uid,gid,mode<<12|(0o755 if mode==4 else 0o644))
        return k,v
    rows=[item(2,1,4,6),item(30,2,4,1),item(31,2,4,1),
          s.entry(2,30,"拍摄",4),s.entry(2,31,"精选",4),
          s.entry(30,61,"母片.raw",8),s.entry(31,61,"入选.raw",8),s.entry(2,61,"原片.raw",8),
          s.entry(2,62,"相同内容.raw",8),s.entry(2,63,"无时间.txt",8),s.entry(2,64,"观察.txt",8),
          item(61,30,8,3,len(body)),s.run(61,0,64,BS),item(62,2,8,1,len(body)),s.run(62,0,65,BS),
          item(63,2,8,1),item(64,2,8,4)]
    data(64,body);data(65,body)
    s.finish_image(rows,data,4,2,disk)
    put(disk,22,new_title(block(disk,22),"文件属性示例"))
    return disk

def identity_warnings():
    """Two crossed targets, two one-sided warnings and two healthy controls."""
    disk=s.build()[:22*BS]+bytearray(18*BS)
    for address in (0,2):
        nx=block(disk,address)
        pack_into("<Q",nx,40,len(disk)//BS)
        nx[72:88]=UUID("ba6eca49-f11c-4271-aaf6-f3b7b8bd3040").bytes
        put(disk,address,s.finish(nx))
    rows=[]
    for oid,parent,name,count in ((2,1,"",4),(30,2,"受影响",3),(31,30,"导入",1),(32,2,"正常",1)):
        key,val=s.inode(oid,parent,4)
        pack_into("<i",val,56,count)
        rows.append((key,val))
        if name:rows.append(s.entry(parent,oid,name,4))
    # The first two directory targets are reversed. The warnings disagree
    # only about the parent, with no competing claim on another real name.
    # Keep the six payload blocks apart from all metadata for read tracing.
    files=[(61,2,2,62,"冲突甲.txt",b"isolated-A\n"),
           (62,30,30,61,"冲突乙.txt",b"isolated-B\n"),
           (63,30,2,63,"待核对.txt",b"review-root\n"),
           (64,30,31,64,"单向警告.txt",b"review-nested\n"),
           (65,30,30,65,"正常同级.txt",b"healthy-peer\n"),
           (66,32,32,66,"可读.txt",b"healthy-folder\n")]
    for addr,(oid,parent,directory,target,name,data) in enumerate(files,34):
        key,val=s.inode(oid,parent,8,len(data))
        encoded=name.encode("utf-8")+b"\0"
        width=(len(encoded)+7)&~7
        val=val[:92]+pack("<HHBBH",2,width+40,4,0,len(encoded))+val[96:100]+encoded.ljust(width,b"\0")+val[100:]
        rows.extend([s.entry(directory,target,name,8),(key,val),s.run(oid,0,addr,BS)])
        put(disk,addr,data)
    rows.extend([s.attr(61,"com.apple.ResourceFork",2,b"isolated-attribute\n"),
                 s.attr(63,"com.apple.ResourceFork",2,b"review-attribute\n")])
    def metadata(addr,data):
        if addr>=34:raise ValueError("Unexpected metadata/payload overlap")
        put(disk,addr,data)
    s.finish_image(rows,metadata,len(files),3,disk)
    vol=block(disk,22)
    vol[240:256]=UUID("88bb586c-6a4d-4c55-942b-c45ade0b9355").bytes
    put(disk,22,new_title(vol,"归属核对测试"))
    return disk

def crowded(count=100_000):
    """A 100k-entry single folder with names, UTF-8 and a multi-level physical object map."""
    disk=s.build()[:25*BS]
    def add(data):
        n=len(disk)//BS
        disk.extend(data)
        return n
    def entries():
        yield s.inode(2,1,4)
        for i in range(count):
            yield s.entry(2,2000000+i,f"相片 {i:06d} · 档案 "+(".dng" if i%4==0 else ".jpg"),8)
        for i in range(count):yield s.inode(2000000+i,2,8)
    mapping=[]
    def level(rows,depth,root=False):
        parents=[]
        for group in groups(rows):
            oid=1028 if root else 5000+len(mapping)
            idx=add(s.page(oid,group,level=depth,root=root,total=count*2+1,count=len(mapping)+1))
            mapping.append((oid,s.XID,idx))
            parents.append((group[0][0],pack("<Q",oid)))
        return parents
    children=level(entries(),0)
    depth=1
    while len(list(groups(children)))>1:
        children=level(children,depth)
        depth+=1
    assert len(level(children,depth,True))==1
    keys=[(pack("<QQ",oid,xid),pack("<IIQ",0,BS,addr)) for oid,xid,addr in sorted(mapping)]
    parents=[]
    for group in groups(keys,True):
        idx=len(disk)//BS
        add(s.page(idx,group,root=False,omap=True))
        parents.append((group[0][0],pack("<Q",idx)))
    put(disk,24,s.page(24,parents,level=1,omap=True,total=len(keys),count=1+len(parents)))
    for address in (0,2):
        head=block(disk,address)
        pack_into("<Q",head,40,len(disk)//BS)
        pack_into("<Q",head,88,3_000_000)
        put(disk,address,s.finish(head))
    vol=block(disk,22)
    pack_into("<QQ",vol,184,count,0)
    put(disk,22,new_title(vol,"十万项目录测试"))
    return disk

def crossed_index():
    """An old diary points to the first leaf of the later directory. Its own map is consistent."""
    disk=s.timeline(s.application_demo(s.build()))
    leaf=block(disk,99)
    data=s.run(41,0,103,BS)[1]
    assert leaf.count(data)==1
    leaf=leaf.replace(data,s.run(41,0,29,BS)[1])
    put(disk,99,s.finish(leaf))
    return disk

def crossed_history():
    """Only the middle of three versions uses the old diary range as an index page."""
    disk=crossed_index()
    xid=22
    cp=s.obj(3,0x4000000c,xid=xid)
    pack_into("<II",cp,32,1,0)
    put(disk,3,s.finish(cp))
    head=block(disk,8)
    pack_into("<Q",head,16,xid)
    pack_into("<Q",head,96,xid+1)
    pack_into("<IIII",head,128,4,1,2,2)
    pack_into("<Q",head,160,110)
    put(disk,4,s.finish(head))
    put(disk,0,head)
    for addr,identity,to in ((110,1026,112),(113,1028,115)):
        for i,page in enumerate(s.make_map(addr,[(identity,xid,to)])):
            assert not any(block(disk,addr+i))
            pack_into("<Q",page,16,xid)
            put(disk,addr+i,s.finish(page))
    vol=block(disk,96)
    pack_into("<Q",vol,16,xid)
    pack_into("<Q",vol,128,113)
    put(disk,112,s.finish(vol))
    leaf=block(disk,99)
    pack_into("<Q",leaf,16,xid)
    leaf=leaf.replace(s.run(41,0,29,BS)[1],s.run(41,0,103,BS)[1])
    put(disk,115,s.finish(leaf))
    return disk

def crowded_versions(tree):
    """A new container checkpoint without changes to this volume."""
    disk=bytearray(tree)
    cp=block(disk,1)
    pack_into("<QQ",cp,8,3,s.XID+1)
    put(disk,3,s.finish(cp))
    header=block(disk,2)
    pack_into("<Q",header,16,s.XID+1)
    pack_into("<Q",header,96,s.XID+2)
    pack_into("<IIII",header,128,4,1,2,2)
    put(disk,4,s.finish(header))
    put(disk,0,header)
    return disk

if __name__=="__main__":
    s.OUTPUT.mkdir(parents=True,exist_ok=True)
    s.save("Dual.img",disk_pair())
    s.save("Volumes.apfs",collection())
    s.save("References.apfs",references())
    s.save("Gaps.apfs",gaps())
    s.save("Metadata.apfs",file_metadata())
    s.save("IdentityWarnings.apfs",identity_warnings())
    s.save("CrossedIndex.apfs",crossed_index())
    s.save("CrossedHistory.apfs",crossed_history())
    many=crowded()
    s.save("Crowded.apfs",many)
    s.save("CrowdedVersions.apfs",crowded_versions(many))
