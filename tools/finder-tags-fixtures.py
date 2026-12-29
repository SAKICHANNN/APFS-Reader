"""Generate offline APFS tag fixtures. File bodies are tiny synthetic text markers."""
from hashlib import sha256
from pathlib import Path
import plistlib
import runpy
import stat
from struct import pack,pack_into
from types import SimpleNamespace

s=SimpleNamespace(**runpy.run_path(str(Path(__file__).with_name("sample.py"))))
BS=s.BS
KEY="com.apple.metadata:_kMDItemUserTags"
TAGS=["精选\n6","待修\n5","北海道 🌊\n4","归档\n0","e\u0301","蓝色","自定义\n9"]

def binary(tags):
    return plistlib.dumps(tags,fmt=plistlib.FMT_BINARY)

def fixture(damaged):
    disk=s.build()[:23*BS]+bytearray((1024-23)*BS)
    def put(block,data):
        if not 0<len(data)<=BS or not 23<=block<1024 or any(disk[block*BS:(block+1)*BS]):
            raise ValueError("unexpected sample extent")
        disk[block*BS:block*BS+len(data)]=data
    def folder(oid,parent,count):
        key,value=s.inode(oid,parent,4)
        pack_into("<i",value,56,count)
        return key,value
    rows=[s.entry(2,30,"拍摄",4),folder(30,2,1),s.attr(30,KEY,2,binary(["胶片\n3"]))]
    files=0
    def file(oid,name,tags=None,parent=2):
        nonlocal files
        files+=1
        body=f"Synthetic tag fixture {oid}. No photograph.\n".encode("ascii")
        rows.extend([s.entry(parent,oid,name,8),s.inode(oid,parent,8,len(body)),s.run(oid,0,oid+90,BS)])
        put(oid+90,body)
        if tags is not None:
            rows.append(s.attr(oid,KEY,2,tags))
    def external(oid,stream,data,blocks,name=KEY):
        length=len(data)
        allocated=(length+BS-1)//BS*BS
        rows.append(s.attr(oid,name,1,pack("<QQQQQQ",stream,length,allocated,0,length,0)))
        for i,block in enumerate(blocks):
            rows.append(s.run(stream,i*BS,block,BS))
            put(block,data[i*BS:(i+1)*BS])

    # File data starts at block 130. Resource forks and unrelated attributes
    # occupy separate blocks so tests can audit the exact read boundary.
    file(40,"精选.CR3",binary(TAGS))
    external(40,2000,b"Fork", [260],"com.apple.ResourceFork")
    external(40,2001,b"Other attribute",[261],"com.example.notes")
    external(40,2002,binary(["decoy"]),[262],KEY+"#S")
    file(41,"导出.TIF")
    xml=plistlib.dumps(TAGS,fmt=plistlib.FMT_XML)
    external(41,2003,xml.ljust(2*BS,b" "),[280,300])
    file(42,"无标签.JPG")
    rows.append(s.attr(42,"com.apple.FinderInfo",2,bytes(8)+b"\0\x0c"+bytes(22)))
    external(42,2004,binary(["wrong case"]),[263],KEY.lower())
    file(43,"空列表.txt",binary([]))
    file(44,"色码.txt",binary([f"编号{i}\n{i}" for i in range(8)]))
    file(45,"样片.NEF",parent=30)
    external(45,2005,binary(["待选\n2","原片/北","..\\旁片","待选\n2"]),[301])
    file(46,"上限.txt")
    external(46,2006,xml.ljust(65536,b" "),range(340,356))
    if damaged:
        file(50,"损坏.txt",binary(TAGS)[:-1])
        file(51,"过大.txt")
        external(51,2007,xml.ljust(65537,b" "),range(320,337))
        file(52,"缺少区段.txt")
        external(52,2008,binary(["missing"]),[])
        file(53,"无数据.txt",b"")
        file(54,"混合类型.txt",binary(["valid",True]))
        file(55,"异常颜色.txt",binary(["异常\n10"]))
        file(56,"异常方向.txt",binary(["隐藏\u202e文字"]))
    # One root folder child and one data file inside the child.
    rows.append(folder(2,1,files))
    def store(block,data):
        if block==22:
            data[704:960]="摄影标签示例".encode().ljust(256,b"\0")
            disk[22*BS:23*BS]=s.finish(data)
        else:
            put(block,data)
    s.finish_image(rows,store,files,1,disk)
    return disk

def save(name,data):
    path=s.OUTPUT/name
    if path.resolve()!=path:
        raise ValueError("Redirected sample path")
    path.parent.mkdir(parents=True,exist_ok=True)
    if path.exists():
        st=path.lstat()
        if not stat.S_ISREG(st.st_mode) or st.st_nlink!=1 or st.st_size!=len(data) or \
           getattr(st,"st_file_attributes",0)&stat.FILE_ATTRIBUTE_REPARSE_POINT or path.read_bytes()!=data:
            raise ValueError("Existing sample differs: "+name)
    else:
        with path.open("xb") as f:
            f.write(data)
    print(name,len(data),sha256(data).hexdigest())

if __name__=="__main__":
    save("FinderTags.apfs",fixture(True))
    save("FinderTagsClean.apfs",fixture(False))
