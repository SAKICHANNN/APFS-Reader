// Minimal, short-lived, read-only bridge. No service, driver, privilege adjustment,
// volume lock, arbitrary file name, caller-defined IOCTL or write-to-disk operation.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#define _WIN32_WINNT 0x0A00
#include <windows.h>
#include <winioctl.h>
#include <cfgmgr32.h>
#include <cstdint>
#include <cwchar>
#include <cstring>
#include <algorithm>
#include <memory>
#include <cstddef>
#include <set>
#include <vector>
#include <array>

namespace {
using u64 = uint64_t;
using u32 = uint32_t;
constexpr DWORD MAX_CHUNK = 1024 * 1024;
constexpr DWORD DEVICE_TIMEOUT = 45000;
constexpr u32 PROTOCOL = 0x31524f41;
constexpr GUID APFS = {0x7c3457ef,0,0x11aa,{0xaa,0x11,0,0x30,0x65,0x43,0xec,0xac}};
constexpr GUID EMPTY = {};
bool same(const GUID& a, const GUID& b) { return !memcmp(&a, &b, 16); }
bool sectorValid(DWORD n) { return n == 512 || n == 4096; }

struct Handle {
    HANDLE value = INVALID_HANDLE_VALUE;
    Handle() = default;
    explicit Handle(HANDLE h) : value(h) {}
    void close() { if(valid()) {CloseHandle(value);value=INVALID_HANDLE_VALUE;} }
    ~Handle() { close(); }
    Handle(const Handle&) = delete;
    Handle& operator=(const Handle&) = delete;
    bool valid() const { return value && value != INVALID_HANDLE_VALUE; }
};
struct PageMemory {
    BYTE *p;
    explicit PageMemory(size_t n) : p(static_cast<BYTE*>(VirtualAlloc(nullptr,n,MEM_COMMIT|MEM_RESERVE,PAGE_READWRITE))) {}
    ~PageMemory() { if(p) VirtualFree(p,0,MEM_RELEASE); }
    PageMemory(const PageMemory&) = delete;
};

#pragma pack(push,1)
struct Identity {
    u32 protocol, job, index, sector;
    u64 bytes, offset, length;
    GUID disk, partition;
    u32 number, reserved;
    bool valid() const {
        return protocol == PROTOCOL && job == 1 && index <= 65535 && sectorValid(sector) &&
               bytes <= INT64_MAX && bytes >= 6ULL * sector && bytes % sector == 0 &&
               length >= 4096 && length < bytes && length % sector == 0 && offset >= 2ULL * sector &&
               offset % sector == 0 && offset <= bytes - length - sector &&
               !same(disk,EMPTY) && !same(partition,EMPTY) && number > 0 && number <= 16384 && !reserved;
    }
};
struct Response {
    u32 protocol = PROTOCOL;
    u32 code = 0, size = 0, id = 0;
};
struct Request { u64 off; u32 size, id; };
struct GptHeader {
    char signature[8];
    u32 revision, size, crc, reserved;
    u64 here, other, first, last;
    GUID disk;
    u64 array;
    u32 entries, stride, checksum;
};
struct GptItem { GUID type, id; u64 first, last; };
#pragma pack(pop)
static_assert(sizeof(Identity) == 80 && sizeof(Response) == 16 && sizeof(Request) == 16);
static_assert(sizeof(GptHeader) == 92 && sizeof(GptItem) == 48);

struct Operation {
    Handle signal{CreateEventW(nullptr,TRUE,FALSE,nullptr)};
    OVERLAPPED ov{};
    Operation() { ov.hEvent = signal.value; }
    DWORD finish(HANDLE h,BOOL started,HANDLE parent,HANDLE removed,DWORD timeout,DWORD& n) {
        if(!started) {
            DWORD e=GetLastError();
            if(e!=ERROR_IO_PENDING)return e;
            HANDLE events[]={parent,removed,signal.value};
            DWORD done=WaitForMultipleObjects(3,events,FALSE,timeout);
            if(done!=WAIT_OBJECT_0+2) {
                // Do not return while the OS still holds our stack and buffer.
                CancelIoEx(h,&ov);
                GetOverlappedResult(h,&ov,&n,TRUE);
                return done==WAIT_TIMEOUT?ERROR_TIMEOUT:done==WAIT_OBJECT_0+1?ERROR_DEVICE_NOT_CONNECTED:ERROR_OPERATION_ABORTED;
            }
        }
        return GetOverlappedResult(h,&ov,&n,FALSE)?ERROR_SUCCESS:GetLastError();
    }
};

class Channel {
    Handle pipe;
    HANDLE parent,removed;
public:
    Channel(const wchar_t* name,HANDLE p,HANDLE r) :
        pipe(CreateFileW(name,GENERIC_READ|GENERIC_WRITE,0,nullptr,OPEN_EXISTING,
             FILE_FLAG_OVERLAPPED|SECURITY_SQOS_PRESENT|SECURITY_IDENTIFICATION,nullptr)),parent(p),removed(r) {}
    bool owns(DWORD pid) {
        ULONG server=0;
        return pipe.valid() && GetFileType(pipe.value)==FILE_TYPE_PIPE &&
            GetNamedPipeServerProcessId(pipe.value,&server) && server==pid;
    }
    bool transfer(void* ptr,DWORD count,bool send,DWORD timeout=DEVICE_TIMEOUT) {
        auto *p=static_cast<BYTE*>(ptr);
        while(count) {
            if(WaitForSingleObject(removed,0)!=WAIT_TIMEOUT)return false;
            Operation io;
            if(!io.signal.valid())return false;
            DWORD n=0;
            BOOL started=send?WriteFile(pipe.value,p,count,nullptr,&io.ov):
                              ReadFile(pipe.value,p,count,nullptr,&io.ov);
            DWORD e=io.finish(pipe.value,started,parent,removed,timeout,n);
            if(e || !n || n>count)return false;
            count-=n;p+=n;
        }
        return true;
    }
};

class Source {
    Handle device;
    HANDLE parent,removed;
    u64 bytes=0;
    DWORD sector=0;
    SRWLOCK gate=SRWLOCK_INIT;
    struct Access {
        SRWLOCK* lock;
        explicit Access(SRWLOCK* l):lock(l){AcquireSRWLockExclusive(l);}
        ~Access(){ReleaseSRWLockExclusive(lock);}
        Access(const Access&)=delete;
    };
#ifndef APFS_LAB
    HCMNOTIFICATION registration=nullptr;
    static DWORD CALLBACK notify(HCMNOTIFICATION,void* context,CM_NOTIFY_ACTION action,PCM_NOTIFY_EVENT_DATA,DWORD) {
        if(action==CM_NOTIFY_ACTION_DEVICEQUERYREMOVE || action==CM_NOTIFY_ACTION_DEVICEREMOVEPENDING ||
           action==CM_NOTIFY_ACTION_DEVICEREMOVECOMPLETE) {
            auto self=static_cast<Source*>(context);
            // No I/O or wait in a Plug and Play callback. An idle device is
            // closed immediately. The serving thread cancels any pending I/O
            // and keeps its OVERLAPPED storage alive until the OS is done.
            SetEvent(self->removed);
            if(TryAcquireSRWLockExclusive(&self->gate)) {
                self->device.close();
                ReleaseSRWLockExclusive(&self->gate);
            }
        }
        return ERROR_SUCCESS;
    }
    DWORD query(DWORD code, void* data, DWORD size,DWORD minimum,DWORD* returned=nullptr) {
        Access guard(&gate);
        if(WaitForSingleObject(removed,0)!=WAIT_TIMEOUT || !device.valid())return ERROR_DEVICE_NOT_CONNECTED;
        Operation io;
        if(!io.signal.valid())return ERROR_NOT_ENOUGH_MEMORY;
        DWORD length=0;
        BOOL ok=DeviceIoControl(device.value,code,nullptr,0,data,size,nullptr,&io.ov);
        DWORD err=io.finish(device.value,ok,parent,removed,DEVICE_TIMEOUT,length);
        if(err)return err;
        if(returned)*returned=length;
        return length>=minimum && length<=size?ERROR_SUCCESS:ERROR_BAD_LENGTH;
    }
#endif
public:
    explicit Source(HANDLE p,HANDLE r):parent(p),removed(r){}
    ~Source(){
#ifndef APFS_LAB
        // Unregister outside the callback and before destroying its context.
        if(registration)CM_Unregister_Notification(registration);
#endif
    }
    DWORD open(const Identity& target) {
#ifdef APFS_LAB
        // A separate non-elevated executable. Only test images in its fixed working directory.
        const bool wide=target.index==62544;
        if((target.index!=62543 && !wide) || target.number!=1)return ERROR_INVALID_PARAMETER;
        const wchar_t* path=wide?L"GptWide.tmp":target.sector==512?L"Gpt512.img":L"Gpt4096.img";
        // Wide image is exclusively created by the lab with DELETE_ON_CLOSE.
        DWORD share=wide?(FILE_SHARE_READ|FILE_SHARE_WRITE|FILE_SHARE_DELETE):FILE_SHARE_READ;
        device.value=CreateFileW(path,GENERIC_READ,share,nullptr,OPEN_EXISTING,FILE_FLAG_OVERLAPPED,nullptr);
        if(!device.valid())return GetLastError();
        LARGE_INTEGER size{};
        if(!GetFileSizeEx(device.value,&size))return GetLastError();
        bytes=size.QuadPart;sector=target.sector;
#else
        wchar_t path[64];
        if(swprintf_s(path,L"\\\\.\\PhysicalDrive%u",target.index)<0)return ERROR_INVALID_PARAMETER;
        device.value=CreateFileW(path,GENERIC_READ,FILE_SHARE_READ|FILE_SHARE_WRITE,nullptr,OPEN_EXISTING,
                                 FILE_FLAG_OVERLAPPED|FILE_FLAG_RANDOM_ACCESS,nullptr);
        if(!device.valid())return GetLastError();
        CM_NOTIFY_FILTER filter{};
        filter.cbSize=sizeof(filter);
        filter.FilterType=CM_NOTIFY_FILTER_TYPE_DEVICEHANDLE;
        filter.u.DeviceHandle.hTarget=device.value;
        if(CM_Register_Notification(&filter,this,notify,&registration)!=CR_SUCCESS)return ERROR_NOT_SUPPORTED;
        STORAGE_DEVICE_NUMBER number{};
        DWORD err=query(IOCTL_STORAGE_GET_DEVICE_NUMBER,&number,sizeof(number),sizeof(number));
        if(err)return err;
        if(number.DeviceType!=FILE_DEVICE_DISK || number.DeviceNumber!=target.index)return ERROR_WRONG_DISK;
        GET_LENGTH_INFORMATION length{};
        err=query(IOCTL_DISK_GET_LENGTH_INFO,&length,sizeof(length),sizeof(length));
        if(err)return err;
        bytes=length.Length.QuadPart;
        alignas(DISK_GEOMETRY_EX) BYTE geometry[1024]{};
        err=query(IOCTL_DISK_GET_DRIVE_GEOMETRY_EX,geometry,sizeof(geometry),sizeof(DISK_GEOMETRY));
        if(err)return err;
        sector=reinterpret_cast<DISK_GEOMETRY_EX*>(geometry)->Geometry.BytesPerSector;
        if(bytes!=target.bytes || sector!=target.sector)return ERROR_WRONG_DISK;
        constexpr DWORD maxParts=16384;
        constexpr DWORD head=offsetof(DRIVE_LAYOUT_INFORMATION_EX,PartitionEntry);
        constexpr DWORD output=head+maxParts*sizeof(PARTITION_INFORMATION_EX);
        PageMemory list(output);
        if(!list.p)return ERROR_NOT_ENOUGH_MEMORY;
        DWORD received=0;
        err=query(IOCTL_DISK_GET_DRIVE_LAYOUT_EX,list.p,output,head,&received);
        if(err)return err;
        auto layout=reinterpret_cast<DRIVE_LAYOUT_INFORMATION_EX*>(list.p);
        if(layout->PartitionStyle!=PARTITION_STYLE_GPT || !same(layout->Gpt.DiskId,target.disk) ||
           layout->PartitionCount>maxParts || layout->PartitionCount>(received-head)/sizeof(PARTITION_INFORMATION_EX))
            return ERROR_WRONG_DISK;
        unsigned found=0;
        for(DWORD i=0;i<layout->PartitionCount;i++) {
            const auto& e=layout->PartitionEntry[i];
            if(e.PartitionStyle==PARTITION_STYLE_GPT && e.PartitionNumber==target.number &&
                same(e.Gpt.PartitionType,APFS) && same(e.Gpt.PartitionId,target.partition) &&
                e.StartingOffset.QuadPart==static_cast<LONGLONG>(target.offset) &&
                e.PartitionLength.QuadPart==static_cast<LONGLONG>(target.length))found++;
        }
        if(found!=1)return ERROR_WRONG_DISK;
#endif
        return bytes==target.bytes && sector==target.sector ? ERROR_SUCCESS : ERROR_WRONG_DISK;
    }
    DWORD read(u64 at,DWORD length,BYTE* buffer) {
        Access guard(&gate);
        if(WaitForSingleObject(removed,0)!=WAIT_TIMEOUT || !device.valid())return ERROR_DEVICE_NOT_CONNECTED;
        if(!length || !sectorValid(sector) || at%sector || length%sector ||
           length>bytes || at>bytes-length)return ERROR_INVALID_PARAMETER;
        Operation io;
        if(!io.signal.valid())return ERROR_NOT_ENOUGH_MEMORY;
        io.ov.Offset=static_cast<DWORD>(at);
        io.ov.OffsetHigh=static_cast<DWORD>(at>>32);
        DWORD n=0;
        BOOL ok=ReadFile(device.value,buffer,length,nullptr,&io.ov);
        DWORD e=io.finish(device.value,ok,parent,removed,DEVICE_TIMEOUT,n);
        if(e)return e;
        return n==length?ERROR_SUCCESS:ERROR_HANDLE_EOF;
    }
};

u32 crc32(const BYTE* bytes,size_t length) {
    u32 value=UINT32_MAX;
    for(size_t i=0;i<length;i++) {
        value^=bytes[i];
        for(int b=0;b<8;b++)value=(value>>1)^((value&1)?0xedb88320U:0u);
    }
    return ~value;
}

struct Table {
    GptHeader h{};
    std::vector<BYTE> entries;
    DWORD load(Source& source,const Identity& t,bool primary) {
        u64 sectors=t.bytes/t.sector;
        u64 here=primary?1:sectors-1,other=primary?sectors-1:1;
        PageMemory block(t.sector);
        if(!block.p)return ERROR_NOT_ENOUGH_MEMORY;
        DWORD e=source.read(here*t.sector,t.sector,block.p);
        if(e)return e;
        memcpy(&h,block.p,sizeof(h));
        if(memcmp(h.signature,"EFI PART",8) || h.size<sizeof(h) || h.size>t.sector ||
            h.revision!=0x10000 || h.reserved || h.here!=here || h.other!=other ||
            !same(h.disk,t.disk) || h.first<2 || h.last<h.first || h.last>=sectors-1 ||
            !h.entries || h.entries>16384 || h.stride<128 || h.stride>1024 || h.stride%8 ||
            h.array<2 || h.array>=sectors)return ERROR_BAD_FORMAT;
        memset(block.p+16,0,4);
        if(crc32(block.p,h.size)!=h.crc)return ERROR_CRC;
        DWORD used=h.entries*h.stride;
        DWORD length=(used+t.sector-1)/t.sector*t.sector;
        u64 end=h.array+length/t.sector;
        if(primary ? end>h.first : (h.array<=h.last || end>here))return ERROR_BAD_FORMAT;
        PageMemory bytes(length);
        if(!bytes.p)return ERROR_NOT_ENOUGH_MEMORY;
        e=source.read(h.array*t.sector,length,bytes.p);
        if(e)return e;
        if(crc32(bytes.p,used)!=h.checksum)return ERROR_CRC;
        entries.assign(bytes.p,bytes.p+used);
        return ERROR_SUCCESS;
    }
};

DWORD checkSource(Source& src,const Identity& target) {
    if(!target.valid())return ERROR_INVALID_PARAMETER;
    DWORD err=src.open(target);
    if(err)return err;
    Table primary,backup;
    err=primary.load(src,target,true);
    if(err)return err;
    err=backup.load(src,target,false);
    if(err)return err;
    const auto& a=primary.h;
    const auto& b=backup.h;
    if(a.first!=b.first || a.last!=b.last || a.entries!=b.entries ||
        a.stride!=b.stride || primary.entries!=backup.entries)return ERROR_CRC;
    std::vector<std::pair<u64,u64>> intervals;
    std::set<std::array<BYTE,16>> ids;
    unsigned matches=0;
    for(u32 i=0;i<a.entries;i++) {
        GptItem p{};
        memcpy(&p,primary.entries.data()+i*a.stride,sizeof(p));
        if(same(p.type,EMPTY))continue;
        std::array<BYTE,16> gid{};
        memcpy(gid.data(),&p.id,sizeof(p.id));
        if(same(p.id,EMPTY) || !ids.insert(gid).second ||
            p.first<a.first || p.last<p.first || p.last>a.last)return ERROR_BAD_FORMAT;
        intervals.emplace_back(p.first,p.last);
        if(same(p.type,APFS) && same(p.id,target.partition) &&
           p.first*target.sector==target.offset && (p.last-p.first+1)*target.sector==target.length)
            matches++;
    }
    if(matches!=1)return ERROR_WRONG_DISK;
    std::sort(intervals.begin(),intervals.end());
    for(size_t i=1;i<intervals.size();i++)if(intervals[i].first<=intervals[i-1].second)return ERROR_BAD_FORMAT;
    PageMemory header(4096);
    if(!header.p)return ERROR_NOT_ENOUGH_MEMORY;
    err=src.read(target.offset,4096,header.p);
    if(err)return err;
    if(memcmp(header.p+32,"NXSB",4))return ERROR_UNRECOGNIZED_VOLUME;
    u32 block=0;
    u64 count=0;
    memcpy(&block,header.p+36,4);memcpy(&count,header.p+40,8);
    if(block<4096 || block>65536 || (block&(block-1)) || !count ||
       count>target.length/block)return ERROR_BAD_LENGTH;
    return ERROR_SUCCESS;
}

bool ownerMatches(HANDLE parent) {
    Handle parentToken,selfToken;
    if(!OpenProcessToken(parent,TOKEN_QUERY,&parentToken.value) ||
       !OpenProcessToken(GetCurrentProcess(),TOKEN_QUERY,&selfToken.value))return false;
    alignas(TOKEN_USER) BYTE first[sizeof(TOKEN_USER)+SECURITY_MAX_SID_SIZE]{};
    alignas(TOKEN_USER) BYTE second[sizeof(TOKEN_USER)+SECURITY_MAX_SID_SIZE]{};
    DWORD n=0;
    if(!GetTokenInformation(parentToken.value,TokenUser,first,sizeof(first),&n) ||
       !GetTokenInformation(selfToken.value,TokenUser,second,sizeof(second),&n))return false;
    return !!EqualSid(reinterpret_cast<TOKEN_USER*>(first)->User.Sid,
                      reinterpret_cast<TOKEN_USER*>(second)->User.Sid);
}

int serve(DWORD parentId,const wchar_t* token) {
    DWORD selfSession=0,parentSession=0;
    Handle parent(OpenProcess(SYNCHRONIZE|PROCESS_QUERY_LIMITED_INFORMATION,FALSE,parentId));
    if(!parent.valid() || !ProcessIdToSessionId(parentId,&parentSession) ||
       !ProcessIdToSessionId(GetCurrentProcessId(),&selfSession) || parentSession!=selfSession ||
       !ownerMatches(parent.value) || WaitForSingleObject(parent.value,0)!=WAIT_TIMEOUT)return ERROR_ACCESS_DENIED;
    wchar_t name[96];
    if(swprintf_s(name,L"\\\\.\\pipe\\ApfsReader-%s",token)<0)return ERROR_INVALID_PARAMETER;
#ifdef APFS_LAB
    wchar_t testEvent[96];
    if(swprintf_s(testEvent,L"Local\\ApfsReader-Unplug-%u",parentId)<0)return ERROR_INVALID_PARAMETER;
    Handle removed(CreateEventW(nullptr,TRUE,FALSE,testEvent));
#else
    Handle removed(CreateEventW(nullptr,TRUE,FALSE,nullptr));
#endif
    if(!removed.valid())return GetLastError();
    Channel channel(name,parent.value,removed.value);
    if(!channel.owns(parentId))return ERROR_ACCESS_DENIED;
    Identity target{};
    if(!channel.transfer(&target,sizeof(target),false,15000))return ERROR_BROKEN_PIPE;
    Source src(parent.value,removed.value);
    Response greeting{};
    greeting.code=checkSource(src,target);
    if(!channel.transfer(&greeting,sizeof(greeting),true))return ERROR_BROKEN_PIPE;
    if(greeting.code)return static_cast<int>(greeting.code);
    PageMemory buffer(MAX_CHUNK+8192);
    if(!buffer.p)return ERROR_NOT_ENOUGH_MEMORY;
    for(u32 sequence=1;sequence;sequence++) {
        Request request{};
        if(!channel.transfer(&request,sizeof(request),false,INFINITE))return 0;
        Response response{};
        response.id=request.id;
        if(!request.size || request.size>MAX_CHUNK || request.id!=sequence ||
           request.size>target.length || request.off>target.length-request.size) {
            response.code=ERROR_INVALID_PARAMETER;
            channel.transfer(&response,sizeof(response),true);
            return ERROR_INVALID_PARAMETER;
        }
        DWORD skip=static_cast<DWORD>(request.off%target.sector);
        DWORD padded=(request.size+skip+target.sector-1)/target.sector*target.sector;
        u64 base=request.off-skip;
        if(padded>target.length || base>target.length-padded)return ERROR_INVALID_PARAMETER;
        response.code=src.read(target.offset+base,padded,buffer.p);
        if(!response.code)response.size=request.size;
        if(!channel.transfer(&response,sizeof(response),true))return ERROR_BROKEN_PIPE;
        if(response.code)return static_cast<int>(response.code);
        if(!channel.transfer(buffer.p+skip,request.size,true))return ERROR_BROKEN_PIPE;
    }
    return ERROR_ARITHMETIC_OVERFLOW;
}
}

int wmain(int argc,wchar_t** argv) {
    SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32);
    SetErrorMode(SEM_FAILCRITICALERRORS|SEM_NOOPENFILEERRORBOX);
    if(argc!=3 || wcslen(argv[1])>10 || wcslen(argv[2])!=32 ||
       wcsspn(argv[1],L"0123456789")!=wcslen(argv[1]) ||
       wcsspn(argv[2],L"0123456789abcdef")!=32)return ERROR_INVALID_PARAMETER;
    auto pid=_wcstoui64(argv[1],nullptr,10);
    if(!pid || pid>MAXDWORD)return ERROR_INVALID_PARAMETER;
    try { return serve(static_cast<DWORD>(pid),argv[2]); }
    catch(...) {return ERROR_INVALID_DATA;}
}
