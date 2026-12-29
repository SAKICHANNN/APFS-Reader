"""Generate small synthetic, read-only fixtures in the project only.

These exercise the on-disk records used by this reader. They deliberately omit
the allocator and journal contents needed by a writable implementation.
"""
from pathlib import Path
from struct import pack, pack_into, iter_unpack
from uuid import UUID
from zlib import compress, crc32
from datetime import datetime, timezone
import math

OUTPUT = Path(__file__).resolve().parents[1] / "artifacts/sample"
BS = 4096
APFS = UUID("7c3457ef-0000-11aa-aa11-00306543ecac")
CONTAINER = UUID("10dc214c-f376-4e71-b82f-0560800a2664")
VOL = UUID("15f1069c-a7a1-4a8d-87a2-e35d22626d64")
GPT = UUID("b161c2c7-760c-4565-beec-a38df5a77d97")
PART = UUID("08555517-2169-466f-b64f-ad78ad0adbec")
EPOCH = int(datetime(2026, 11, 13, 8, 30, tzinfo=timezone.utc).timestamp()) * 10**9
XID = 20

def finish(b):
    a = c = 0
    for (word,) in iter_unpack("<I", b[8:]):
        a = (a + word) % 0xffffffff
        c = (c + a) % 0xffffffff
    lo = 0xffffffff - (a + c) % 0xffffffff
    hi = 0xffffffff - (a + lo) % 0xffffffff
    pack_into("<II", b, 0, lo, hi)
    return b

def obj(oid, kind, subtype=0, xid=XID):
    page = bytearray(BS)
    pack_into("<QQII", page, 8, oid, xid, kind, subtype)
    return page

def page(oid, entries, level=0, root=True, total=0, count=1, omap=False, xid=XID):
    flag = int(root) + 2 * int(not level) + 4 * int(omap)
    node = obj(oid, (2 if root else 3) | (0x40000000 if omap else 0), 11 if omap else 14, xid)
    width = 4 if omap else 8
    table = (width * len(entries) + 7) & ~7
    pack_into("<HHIHH", node, 32, flag, level, len(entries), 0, table)
    kb = 56 + table
    vb = BS - (40 if root else 0)
    usedk = usedv = 0
    for j, (k, v) in enumerate(entries):
        usedv += len(v)
        if kb + usedk + len(k) > vb - usedv:
            raise ValueError("Fixture page overflow")
        node[kb+usedk:kb+usedk+len(k)] = k
        node[vb-usedv:vb-usedv+len(v)] = v
        if omap:
            pack_into("<HH", node, 56+width*j, usedk, usedv)
        else:
            pack_into("<HHHH", node, 56+width*j, usedk, len(k), usedv, len(v))
        usedk += len(k)
    pack_into("<HH", node, 44, usedk, vb-usedv-kb-usedk)
    if root:
        pack_into("<IIIIIIQQ", node, vb, 0x10 if omap else 1, BS, 16 if omap else 0, 16 if omap else 0,
                  max(len(k) for k, _ in entries), max(len(v) for _, v in entries), total or len(entries), count)
    return finish(node)

def make_map(block, mappings):
    omap = obj(block, 0x4000000b)
    pack_into("<IIQ", omap, 40, 0x40000002, 0x40000002, block + 1)
    items = [(pack("<QQ", oid, xid), pack("<IIQ", 0, BS, addr)) for oid, xid, addr in mappings]
    return finish(omap), page(block+1, items, omap=True)

def filekey(oid, tag):
    return pack("<Q", oid | (tag << 60))

def attr(oid, name, flags, contents):
    name = name.encode() + b"\0"
    return (filekey(oid, 4) + pack("<H", len(name)) + name, pack("<HH", flags, len(contents)) + contents)

def run(oid, offset, block, length):
    return (filekey(oid, 8) + pack("<Q", offset), pack("<QQQ", length, block, 0))

def inode(oid, pid, mode, size=0, holes=0, packed=False):
    val = bytearray(92)
    t = EPOCH - (oid % 47) * 155_000_000_000_000
    pack_into("<QQQQQQQ", val, 0, pid, oid, t, t, t, t, (0x200 if holes else 0) | (0x40000 if packed else 0))
    pack_into("<I", val, 56, 1)
    pack_into("<I", val, 68, 32 if packed else 0)
    pack_into("<H", val, 80, mode << 12 | 0o444)
    if packed:
        pack_into("<Q", val, 84, size)
    elif size:
        dstream = pack("<QQQQQ", size, math.ceil(size / BS) * BS, 0, size, 0)
        val.extend(pack("<HHBBH", 1 + int(bool(holes)), 40 + 8 * int(bool(holes)), 8, 0, 40))
        if holes:
            val.extend(pack("<BBH", 13, 0, 8))
        val.extend(dstream)
        if holes:
            val.extend(pack("<Q", holes))
    return filekey(oid, 3), val

def entry(pid, oid, name, mode):
    encoded = name.encode("utf-8") + b"\0"
    key = filekey(pid, 9) + pack("<H", len(encoded)) + encoded
    return key, pack("<QQH", oid, EPOCH, mode)

def build(testing=False):
    nblocks = 1024
    disk = bytearray(nblocks * BS)
    def store(addr, data):
        if not 0 < len(data) <= BS or not 0 <= addr < nblocks:
            raise ValueError("Fixture block out of bounds")
        disk[addr*BS:addr*BS+len(data)] = data
    nx = obj(1, 0x80000001)
    pack_into("<4sIQQQQ16sQQIIQQ", nx, 32, b"NXSB", BS, nblocks, 0, 0, 2, CONTAINER.bytes,
              4200, XID+1, 8, 8, 1, 9)
    pack_into("<IIIIII", nx, 128, 2, 1, 0, 2, 0, 1)
    pack_into("<Q", nx, 160, 20)
    pack_into("<IQ", nx, 180, 1, 1026)
    store(0, finish(nx))
    cp = obj(1, 0x4000000c)
    pack_into("<II", cp, 32, 1, 0)
    store(1, finish(cp))
    store(2, nx)
    a, b = make_map(20, [(1026, XID, 22)])
    store(20, a)
    store(21, b)
    entries = [inode(2, 1, 4)]
    files = folders = 0
    def add(pid, oid, name, mode, size=0, holes=0, packed=False):
        nonlocal files, folders
        entries.extend([entry(pid, oid, name, mode), inode(oid, pid, mode, size, holes, packed)])
        folders += mode == 4
        files += mode == 8
    def normal(pid, oid, name, addr, doc):
        data = doc.encode("utf-8-sig") if isinstance(doc, str) else doc
        add(pid, oid, name, 8, len(data))
        if data:
            entries.append(run(oid, 0, addr, BS))
            store(addr, data)
    add(2, 30, "旅行手记", 4)
    add(2, 31, "项目资料", 4)
    add(2, 32, "读取测试", 4)
    add(30, 33, "北海道", 4)
    normal(2, 40, "欢迎使用.txt", 130,
           "这里是 APFS 只读盘的示例卷。\r\n\r\n"
           "打开任意文件夹，试试搜索、挂载和校验复制。这个示例由程序生成，不包含个人资料。\r\n"
           "示例仅包含用于读取的目录和数据结构，不能用来格式化、修复或写入硬盘。\r\n")
    normal(30, 41, "海岸日记.txt", 131, "傍晚六点，雾从海面升起来，远处的小船只剩一点灯光。\r\n")
    normal(30, 42, "行程表.csv", 132, "日期,地点,备注\r\n11月02日,札幌,车站集合\r\n11月03日,小樽,海边散步\r\n")
    normal(33, 43, "小樽 · 晴.txt", 133, "沿运河往北走，刚好赶上一场日落。\r\n")
    normal(31, 44, "采访提纲.md", 134, "# 口述档案\r\n\r\n- 最常经过的街道\r\n- 第一次拍照的地方\r\n")
    normal(31, 45, "备忘录.txt", 135, "归档前先核对目录与总字节数，保留一份独立的副本。\r\n")
    normal(31, 46, "空文件.txt", 0, b"")
    add(32, 47, "分段数据.bin", 8, 3*BS-37)
    for index, physical in enumerate((140, 151, 143)):
        entries.append(run(47, index*BS, physical, BS))
        store(physical, bytes((i * 17 + index) % 251 for i in range(BS)))
    add(32, 48, "稀疏数据.bin", 8, 3*BS, BS)
    for i, block in enumerate((152, 0, 155)):
        entries.append(run(48, i*BS, block, BS))
        if block:
            store(block, bytes([90+i])*BS)
    for j in range(2):
        oid = 49+j
        plain = ("压缩内容能完整还原。\r\n" * (85+j)).encode("utf-8-sig")
        packed = pack("<4sIQ", b"fpmc", 3, len(plain)) + compress(plain, 9)
        add(32, oid, ("内联压缩.txt", "外部压缩.txt")[j], 8, len(plain), packed=True)
        if j:
            entries.append(attr(oid, "com.apple.decmpfs", 1, pack("<QQQQQQ", 90, len(packed), BS, 0, len(packed), 0)))
            entries.append(run(90, 0, 160, BS))
            store(160, packed)
        else:
            entries.append(attr(oid, "com.apple.decmpfs", 2, packed))
    if testing:
        add(2, 34, "边界", 4)
        for i, name in enumerate(("a", "A", "NUL.txt", "PRN", "com1.txt", "a:b", "a~003Ab",
                                  "a\\b", "空 格 .", "a\u202eb", "é", "e\u0301", "大"*260+".jpg")):
            normal(34, 60+i, name, 200+i, f"identity {i}\n")
        add(34, 80, "链接", 10)
        entries.append(attr(80, "com.apple.fs.symlink", 2, b"../external\0"))
        entries.append(entry(34, 81, "缺失记录", 8))
        add(34, 82, "撞到索引", 8, BS)
        entries.append(run(82, 0, 21, BS))
        add(34, 83, "缺少区段", 8, 2*BS)
        entries.append(run(83, 0, 245, BS))
        add(34, 84, "超出介质", 8, BS*2)
        entries.append(run(84, 0, nblocks-1, BS*2))
        add(34, 85, "伪造空洞", 8, BS)
        entries.append(run(85, 0, 0, BS))
        add(34, 86, "重复区段", 8, BS)
        entries.extend((run(86, 0, 221, BS), run(86, 0, 223, BS)))
        add(34, 87, "云端占位", 8)
        entries.append(attr(87, "com.apple.FileProvider", 2, b"stub"))
        add(34, 88, "空白大文件.bin", 8, 5 << 30, 5 << 30)
        entries.append(run(88, 0, 0, 5 << 30))
    return finish_image(entries, store, files, folders, disk)

def finish_image(entries, store, files, folders, disk):
    def order(item):
        key = item[0]
        tag = int.from_bytes(key[:8], "little")
        kind = tag >> 60
        extra = int.from_bytes(key[8:], "little") if kind == 8 else key[10:]
        return tag & ((1 << 60) - 1), kind, extra
    entries.sort(key=order)
    leaves = [[]]
    used = 56
    for k, v in entries:
        n = 8 + len(k) + len(v)
        if used + n > BS - 100:
            leaves.append([])
            used = 56
        used += n
        leaves[-1].append((k, v))
    mappings = [(1028, XID-1, 28)]
    root = []
    for i, leaf in enumerate(leaves):
        oid = 1100 + i
        xid = XID if i % 2 == 0 else XID-2
        mappings.append((oid, xid, 29+i))
        store(29+i, page(oid, leaf, root=False, xid=xid))
        root.append((leaf[0][0], pack("<Q", oid)))
    store(28, page(1028, root, level=1, total=len(entries), count=len(leaves)+1, xid=XID-1))
    a, b = make_map(23, mappings)
    store(23, a)
    store(24, b)
    vol = obj(1026, 13)
    pack_into("<4s", vol, 32, b"APSB")
    pack_into("<IIIQQ", vol, 116, 2, 0x40000002, 0x40000002, 23, 1028)
    pack_into("<QQ", vol, 184, files, folders)
    pack_into("<16sQQ", vol, 240, VOL.bytes, EPOCH, 1)
    title = "拾光档案".encode()
    vol[704:704+len(title)] = title
    store(22, finish(vol))
    return disk

def multiple_volumes(source):
    """Two independent directory roots in one synthetic current checkpoint."""
    disk=bytearray(source)
    def block(n):
        return disk[n*BS:(n+1)*BS]
    def put(n,data,used=False):
        if not used and any(block(n)):
            raise RuntimeError("overlapping volume fixture")
        disk[n*BS:n*BS+len(data)]=data
    for n in (0,2):
        head=block(n)
        pack_into("<IQQ",head,180,2,1026,2048)
        put(n,finish(head),True)
    for i,data in enumerate(make_map(20,[(1026,XID,22),(2048,XID,70)])):
        put(20+i,data,True)
    header=block(22)
    pack_into("<Q",header,8,2048)
    pack_into("<I",header,36,1)
    pack_into("<QQ",header,128,71,2049)
    pack_into("<QQ",header,184,1,0)
    pack_into("<16s",header,240,UUID("f99c84ca-8c53-40ff-b0ec-f6f820f10812").bytes)
    pack_into("<256s",header,704,"海边相册".encode())
    put(70,finish(header))
    for i,data in enumerate(make_map(71,[(2049,XID,73)])):
        put(71+i,data)
    payload="这份文件只在第二个卷中。\r\n".encode("utf-8-sig")
    records=[inode(2,1,4),entry(2,88,"海边.txt",8),inode(88,2,8,len(payload)),run(88,0,74,BS)]
    put(73,page(2049,records))
    put(74,payload)
    return disk

def application_demo(source, conflicts=False):
    """Add the allocation metadata exercised by the reader, in a separate fixture."""
    disk = bytearray(source)
    def read(block):
        return disk[block*BS:(block+1)*BS]
    def store(block, data):
        assert len(data)==BS
        disk[block*BS:(block+1)*BS]=data

    nx=read(0)
    pack_into("<Q",nx,152,3120)
    store(0,finish(nx))
    store(2,nx)
    cp=read(1)
    pack_into("<IIIIIQQQ",cp,36,1,0x80000005,0,BS,0,0,3120,9)
    store(1,finish(cp))
    active={i for i in range(20,1024) if any(read(i))}
    vol=read(22)
    pack_into("<Q",vol,88,len(active)-2)
    store(22,finish(vol))
    used=active|set(range(17))|set(range(64,86))
    free=1024-len(used)
    manager=obj(3120,0x80000005)
    pack_into("<IIIIQQIIQI",manager,32,BS,BS*8,(BS-40)//32,(BS-40)//8,1024,1,1,0,free,2568)
    pack_into("<IIQIIQQ",manager,144,1,16,6,1,16,64,80)
    pack_into("<HHIIIII",manager,320,1,15,2520,2528,2536,1,2520)
    pack_into("<QH",manager,2520,XID,0)
    pack_into("<16H",manager,2536,65535,*range(2,16),65535)
    pack_into("<Q",manager,2568,80)
    store(9,finish(manager))
    store(64,(3).to_bytes(BS,"little"))
    group=obj(80,0x40000007)
    pack_into("<IIQQIIQ",group,32,0,1,XID,0,1024,free,81)
    store(80,finish(group))
    if conflicts:
        for i,p in enumerate([130,151,155,160]):
            used.remove(p)
            used.add(900+i)
    store(81,sum(1<<i for i in used).to_bytes(BS,"little"))
    return disk

def timeline(source):
    """Add a miniature previous edition in the last two slots of the checkpoint ring."""
    disk=bytearray(source)
    def read(addr):
        return disk[addr*BS:(addr+1)*BS]
    def store(addr, data):
        assert len(data)<=BS and not any(read(addr))
        disk[addr*BS:addr*BS+len(data)]=data
    xid=16
    cp=obj(7,0x4000000c,xid=xid)
    pack_into("<II",cp,32,1,0)
    store(7,finish(cp))
    head=read(2)
    pack_into("<Q",head,16,xid)
    pack_into("<Q",head,96,xid+1)
    pack_into("<IIIIII",head,128,0,1,6,2,0,1)
    pack_into("<QQ",head,152,0,94)
    store(8,finish(head))
    for addr,identity,to in ((94,1026,96),(97,1028,99)):
        for i,page_data in enumerate(make_map(addr,[(identity,xid,to)])):
            pack_into("<Q",page_data,16,xid)
            store(addr+i,finish(page_data))
    vol=read(22)
    pack_into("<Q",vol,16,xid)
    pack_into("<Q",vol,128,97)
    pack_into("<QQ",vol,184,5,3)
    pack_into("<Q",vol,256,EPOCH-8*86400_000_000_000)
    store(96,finish(vol))
    store(102,"相机电池、两张存储卡，还有明信片。\r\n".encode("utf-8-sig"))
    store(103,"午后，海边的小镇渐渐安静下来。\r\n".encode("utf-8-sig"))
    store(104,read(132))
    records=[inode(2,1,4)]
    for parent,oid,name in [(2,30,"旅行手记"),(2,110,"随手记"),(30,33,"北海道")]:
        records.extend([entry(parent,oid,name,4),inode(oid,parent,4)])
    for parent,oid,name,addr in [(2,40,"欢迎使用.txt",130),(30,41,"海岸日记.txt",103),
                                 (30,42,"行程表.csv",104),(33,43,"小樽 · 晴.txt",133),(110,111,"出发前.txt",102)]:
        size=len(read(addr).rstrip(b"\0"))
        records.extend([entry(parent,oid,name,8),inode(oid,parent,8,size),run(oid,0,addr,BS)])
    def key(item):
        tag=int.from_bytes(item[0][:8],"little")
        return tag&((1<<60)-1),tag>>60,item[0][10:]
    store(99,page(1028,sorted(records,key=key),xid=xid))
    return disk

def gpt(image, sector):
    count = (len(image) + 2 * 1024 * 1024) // sector
    disk = bytearray(count * sector)
    first = 1024 * 1024 // sector
    last = first + len(image) // sector - 1
    disk[first*sector:(last+1)*sector] = image
    table = bytearray(128 * 128)
    pack_into("<16s16sQQQ", table, 0, APFS.bytes_le, PART.bytes_le, first, last, 0)
    label = "APFS sample".encode("utf-16le")
    table[56:56+len(label)] = label
    n = len(table) // sector
    for lba, other, address in ((1, count-1, 2), (count-1, 1, count-1-n)):
        header = bytearray(sector)
        pack_into("<8sIIIIQQQQ16sQIII", header, 0, b"EFI PART", 65536, 92, 0, 0, lba, other,
                  2+n, count-2-n, GPT.bytes_le, address, 128, 128, crc32(table))
        pack_into("<I", header, 16, crc32(header[:92]))
        disk[lba*sector:(lba+1)*sector] = header
        disk[address*sector:(address+n)*sector] = table
    disk[510:512] = b"\x55\xaa"
    return disk

def save(name, data):
    path = OUTPUT / name
    if path.exists():
        if path.read_bytes() != data:
            raise FileExistsError("Refusing to overwrite existing image " + name)
    else:
        with path.open("xb") as stream:
            stream.write(data)
    print(name, len(data))

if __name__ == "__main__":
    OUTPUT.mkdir(parents=True, exist_ok=True)
    sample = build()
    save("Demo.apfs", sample)
    save("MultipleVolumes.apfs",multiple_volumes(sample))
    save("DemoReader.apfs",application_demo(sample))
    save("DemoTimeline.apfs",timeline(application_demo(sample)))
    save("AllocationConflicts.apfs",application_demo(sample,True))
    save("Adversarial.apfs", build(True))
    for size in (512, 4096):
        save(f"Gpt{size}.img", gpt(sample, size))
