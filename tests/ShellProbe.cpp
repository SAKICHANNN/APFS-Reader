// Ordinary STA client of the Windows Shell. Synthetic APFS volumes only.
// No global shell registration, elevation, deletion, undo records, or user paths.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shellapi.h>
#include <shlobj.h>
#include <shobjidl.h>
#include <propkey.h>
#include <wrl/client.h>
#include <wrl/implements.h>
#include <algorithm>
#include <cstdio>
#include <cstdint>
#include <filesystem>
#include <string>
#include <vector>

using Microsoft::WRL::ComPtr;
namespace fs=std::filesystem;

struct Error { const char* stage; HRESULT hr; };
static void ok(HRESULT hr,const char* stage) { if(FAILED(hr))throw Error{stage,hr}; }
static void require(bool valid,const char* stage) { if(!valid)throw Error{stage,E_FAIL}; }

static ComPtr<IShellItem2> item(const fs::path& path) {
    ComPtr<IShellItem2> entry;
    ok(SHCreateItemFromParsingName(path.c_str(),nullptr,IID_PPV_ARGS(&entry)),"shell item");
    return entry;
}

static fs::path location(IShellItem* entry) {
    PWSTR raw=nullptr;
    ok(entry->GetDisplayName(SIGDN_FILESYSPATH,&raw),"item path");
    fs::path p(raw);
    CoTaskMemFree(raw);
    require(p.is_absolute() && p==p.lexically_normal(),"unexpected shell path");
    return p;
}

static void folder(const fs::path& path) {
    DWORD attr=GetFileAttributesW(path.c_str());
    require(attr!=INVALID_FILE_ATTRIBUTES && (attr&FILE_ATTRIBUTE_DIRECTORY)!=0 &&
            (attr&FILE_ATTRIBUTE_REPARSE_POINT)==0,"target location");
}

struct View {
    fs::path root;
    std::wstring label;
    DWORD serial;
    int folders=0,files=0;
    uint64_t bytes=0;
    std::vector<ComPtr<IShellItem2>> children;
    View(const wchar_t* letter,const wchar_t* expected,const wchar_t* expectedSerial):label(expected) {
        require(wcslen(letter)==1 && *letter>=L'D' && *letter<=L'Z',"drive letter");
        root=std::wstring(letter)+L":\\";
        serial=wcstoul(expectedSerial,nullptr,10);
        check();
    }
    void check() const {
        WCHAR name[100]{},type[64]{};
        DWORD number=0,flags=0;
        require(GetVolumeInformationW(root.c_str(),name,100,&number,nullptr,&flags,type,64) &&
                std::wstring(type)==L"APFS-RO" && serial!=0 && serial==number && (flags&FILE_READ_ONLY_VOLUME) &&
                label==name,"wrong demo identity");
    }

    void browse(IShellItem2* parent,const fs::path& dir,int depth=0) {
        require(depth<=3,"depth");
        ComPtr<IEnumShellItems> iterator;
        ok(parent->BindToHandler(nullptr,BHID_EnumItems,IID_PPV_ARGS(&iterator)),"shell enumeration");
        for(;;) {
            ULONG count=0;
            ComPtr<IShellItem> entry;
            auto status=iterator->Next(1,&entry,&count);
            ok(status,"enumerator next");
            if(status==S_FALSE && count==0)break;
            require(status==S_OK && count==1 && entry && files+folders<16,"bounded enumeration");
            const auto path=location(entry.Get());
            require(path.parent_path()==dir && path.root_path()==root,"unexpected child");
            ComPtr<IShellItem2> info;
            ok(entry.As(&info),"shell item 2");
            SFGAOF attributes=0;
            ok(info->GetAttributes(SFGAO_FILESYSTEM|SFGAO_FOLDER|SFGAO_LINK|SFGAO_CANCOPY,&attributes),"attributes");
            require((attributes&SFGAO_FILESYSTEM)!=0 && (attributes&SFGAO_CANCOPY)!=0 &&
                    (attributes&SFGAO_LINK)==0,"unexpected item flags");
            DWORD attr=GetFileAttributesW(path.c_str());
            require(attr!=INVALID_FILE_ATTRIBUTES && (attr&FILE_ATTRIBUTE_REPARSE_POINT)==0,"link or missing");
            if(depth==0)children.push_back(info);
            if((attributes&SFGAO_FOLDER)!=0) {
                require((attr&FILE_ATTRIBUTE_DIRECTORY)!=0,"shell type");
                ++folders;
                browse(info.Get(),path,depth+1);
            } else {
                ULONGLONG size=0;
                ok(info->GetUInt64(PKEY_Size,&size),"PKEY_Size");
                require(size<=65536,"unexpected file size");
                WIN32_FILE_ATTRIBUTE_DATA metadata{};
                require(GetFileAttributesExW(path.c_str(),GetFileExInfoStandard,&metadata) &&
                    metadata.nFileSizeHigh==0 && metadata.nFileSizeLow==size,"Shell size differs from Windows");
                ++files;
                bytes+=size;
                // The Shell stream must also support real reads and seeks (including EOF).
                ComPtr<IStream> stream;
                ok(info->BindToHandler(nullptr,BHID_Stream,IID_PPV_ARGS(&stream)),"shell stream");
                LARGE_INTEGER offset{};
                offset.QuadPart=static_cast<LONGLONG>(size/2);
                ULARGE_INTEGER pos{};
                ok(stream->Seek(offset,STREAM_SEEK_SET,&pos),"shell seek");
                require(pos.QuadPart==size/2,"stream offset");
                BYTE data[17]{};
                ULONG got=0;
                ok(stream->Read(data,sizeof(data),&got),"shell read");
                require(got==(std::min)(size-size/2,static_cast<ULONGLONG>(sizeof(data))),"stream length");
                const auto file=CreateFileW(path.c_str(),GENERIC_READ,FILE_SHARE_READ|FILE_SHARE_WRITE|FILE_SHARE_DELETE,
                    nullptr,OPEN_EXISTING,FILE_FLAG_OPEN_REPARSE_POINT,nullptr);
                require(file!=INVALID_HANDLE_VALUE,"win32 reference stream");
                BYTE compare[17]{};
                DWORD read=0;
                bool good=SetFilePointerEx(file,offset,nullptr,FILE_BEGIN)!=0 &&
                    ReadFile(file,compare,sizeof(compare),&read,nullptr)!=0;
                CloseHandle(file);
                require(good && read==got && memcmp(compare,data,got)==0,"unexpected data after Shell seek");
            }
        }
    }

    void copyTo(const fs::path& dest,int expectedFiles,int expectedFolders) {
        check();
        require(files==expectedFiles && folders==expectedFolders,"shell did not enumerate the entire demo");
        folder(dest);
        require(fs::is_empty(dest),"destination is not fresh");
        auto target=item(dest);
        require(location(target.Get())==dest,"unexpected destination path");
        ComPtr<IFileOperation> operation;
        ok(CoCreateInstance(CLSID_FileOperation,nullptr,CLSCTX_INPROC_SERVER,IID_PPV_ARGS(&operation)),"file operation");
        ok(operation->SetOperationFlags(FOF_NO_UI|FOF_NO_CONNECTED_ELEMENTS|FOF_RENAMEONCOLLISION|
            FOF_NOCOPYSECURITYATTRIBS|FOFX_EARLYFAILURE|FOFX_NOCOPYHOOKS),"operation flags");
        for(const auto& child:children) {
            require(location(child.Get()).parent_path()==root,"source outside volume");
            ok(operation->CopyItem(child.Get(),target.Get(),nullptr,nullptr),"queue copy");
        }
        check();
        auto result=operation->PerformOperations();
        BOOL aborted=TRUE;
        ok(operation->GetAnyOperationsAborted(&aborted),"check abort");
        ok(result,"perform shell copy");
        require(!aborted,"shell copy aborted");
        check();
        std::printf("PASS  shell tree, properties, stream seeks and copy: %d folders, %d files, %llu bytes\n",folders,files,bytes);
    }
};

#include "ShellCopyOutcomes.h"
#include "ShellRoundTrip.h"

static void run(int argc,wchar_t** argv) {
    if(argc==6 && (wcscmp(argv[1],L"--copy-in")==0 || wcscmp(argv[1],L"--copy-out")==0)) {
        require(wcscmp(argv[5],L"synthetic-shell-test")==0,"test marker");
        TransferCheck::transfer(wcscmp(argv[1],L"--copy-out")==0,argv[2],argv[3],argv[4]);
        return;
    }
    if(argc==5 && wcscmp(argv[1],L"--outcome")==0) {
        observeCopy(argv[2],argv[3],argv[4]);
        return;
    }
    require(argc==5,"two synthetic drive identities required");
    const auto base=fs::current_path();
    require(base.parent_path().filename()==L"shell-check" &&
        base.parent_path().parent_path().filename()==L"artifacts" && base.filename().wstring().size()==32 &&
        GetDriveTypeW(base.root_path().c_str())==DRIVE_FIXED,"test workspace");
    for(auto path=base;path.has_relative_path();path=path.parent_path())folder(path);
    View left(argv[1],L"当前只读 20 · 拾光档案",argv[2]);
    View right(argv[3],L"对照旧版 16 · 拾光档案",argv[4]);
    require(left.root!=right.root,"distinct letters");
    left.browse(item(left.root).Get(),left.root);
    right.browse(item(right.root).Get(),right.root);
    left.copyTo(base/L"current",11,4);
    right.copyTo(base/L"reference",5,3);
}

int wmain(int argc,wchar_t** argv) {
    if(FAILED(CoInitializeEx(nullptr,COINIT_APARTMENTTHREADED|COINIT_DISABLE_OLE1DDE)))return 2;
    int result=0;
    try {run(argc,argv);}
    catch(const Error& err){std::fprintf(stderr,"Shell: %s 0x%08lx\n",err.stage,static_cast<unsigned long>(err.hr));result=1;}
    catch(...){std::fprintf(stderr,"Shell: unexpected failure\n");result=3;}
    CoUninitialize();
    return result;
}
