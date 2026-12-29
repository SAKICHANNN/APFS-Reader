// Windows Shell into a new private APFS-LOCAL folder, then from the saved
// APFS-RO image to a new NTFS folder. No arbitrary names, delete, undo, move,
// registration, prompts or writable reopen. The parent process pins the host,
// the local source files and both destination directories during the copy.
#pragma once

namespace TransferCheck {
struct Pin {
    HANDLE file;
    Pin(const fs::path& path) {
        folder(path);
        file=CreateFileW(path.c_str(),FILE_LIST_DIRECTORY|FILE_READ_ATTRIBUTES|SYNCHRONIZE,
            FILE_SHARE_READ|FILE_SHARE_WRITE,nullptr,OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS|FILE_FLAG_OPEN_REPARSE_POINT,nullptr);
        if(file==INVALID_HANDLE_VALUE)throw Error{"folder pin",HRESULT_FROM_WIN32(GetLastError())};
    }
    Pin(const Pin&)=delete;
    Pin& operator=(const Pin&)=delete;
    ~Pin(){CloseHandle(file);}
    void verify(DWORD serial,const wchar_t* expected,bool readOnly) const {
        DWORD found=0,flags=0;
        WCHAR type[64]{};
        BY_HANDLE_FILE_INFORMATION info{};
        require(GetFileInformationByHandle(file,&info) &&
            (info.dwFileAttributes&(FILE_ATTRIBUTE_DIRECTORY|FILE_ATTRIBUTE_REPARSE_POINT|FILE_ATTRIBUTE_OFFLINE))==FILE_ATTRIBUTE_DIRECTORY &&
            (info.nFileIndexHigh||info.nFileIndexLow) && info.dwVolumeSerialNumber==serial &&
            GetVolumeInformationByHandleW(file,nullptr,0,&found,nullptr,&flags,type,64) &&
            found==serial && wcscmp(type,expected)==0 &&
            ((flags&FILE_READ_ONLY_VOLUME)!=0)==readOnly,"pinned directory identity");
    }
};

static void exactFiles(const fs::path& album) {
    folder(album);
    folder(album/L"周六");
    folder(album/L"收藏");
    require(fs::is_empty(album/L"收藏"),"expected empty folder");
    for(const auto& p:{album/L"封面.png",album/L"空文件.txt",album/L"周六"/L"日记 📝.txt",album/L"周六"/L"片段.bin"}) {
        const DWORD attr=GetFileAttributesW(p.c_str());
        require(attr!=INVALID_FILE_ATTRIBUTES && (attr&(FILE_ATTRIBUTE_DIRECTORY|FILE_ATTRIBUTE_REPARSE_POINT|
            FILE_ATTRIBUTE_OFFLINE|FILE_ATTRIBUTE_DEVICE))==0,"source file type");
    }
    auto count=[](const fs::path& parent){
        size_t n=0;
        for(const auto& unused:fs::directory_iterator(parent)){(void)unused;++n;}
        return n;
    };
    require(count(album)==4 && count(album/L"周六")==2,"unexpected copy payload");
}

static void transfer(bool exporting,const std::wstring& letter,const std::wstring& serialText,
                     const std::wstring& token) {
    require(token.size()==32 && token.find_first_not_of(L"0123456789abcdef")==std::wstring::npos &&
        token[12]==L'4' && std::wstring(L"89ab").find(token[16])!=std::wstring::npos,"private directory");
    require(letter.size()==1 && letter[0]>=L'T' && letter[0]<=L'Z',"test drive");
    const DWORD serial=wcstoul(serialText.c_str(),nullptr,10);
    require(serial && serialText==std::to_wstring(serial),"serial");
    const auto base=fs::current_path(),scratch=base.parent_path(),art=scratch.parent_path();
    WCHAR executable[32768]{};
    WCHAR selected[32768]{}, offline[3]{};
    auto length=GetEnvironmentVariableW(L"APFS_LAB_CHECKOUT",selected,32768);
    auto mode=GetEnvironmentVariableW(L"APFS_BUILD_OFFLINE",offline,3);
    require(length && length<32768 && mode==1 && offline[0]==L'1' &&
        fs::path(selected)==art.parent_path() && fs::path(selected).is_absolute() &&
        fs::is_regular_file(art.parent_path()/L"ApfsReader.slnx") &&
        fs::is_regular_file(art.parent_path()/L"Directory.Build.props"),"offline checkout only");
    auto n=GetModuleFileNameW(nullptr,executable,32768);
    require(n && n<32768 && fs::path(executable)==art/L"shell-lab"/L"ShellProbe.exe" &&
        art.filename()==L"artifacts" && scratch.filename()==L"scratch" &&
        base.filename()==L"fresh-apfs-"+token && base.root_name().native().size()==2 &&
        GetDriveTypeW(base.root_path().c_str())==DRIVE_FIXED,"project shell lab only");
    for(auto dir=base;dir.has_relative_path();dir=dir.parent_path())folder(dir);
    const fs::path root=letter+L":\\";
    DWORD localId=0;
    require(GetVolumeInformationW(base.root_path().c_str(),nullptr,0,&localId,nullptr,nullptr,nullptr,0) &&
        localId && localId!=serial,"distinct local destination");
    const auto local=base/(exporting?L"copy-out":L"copy-in");
    const auto remote=root/(L"Shell-"+token);
    Pin disk(remote),ntfs(local);
    const auto from=(exporting?remote:local)/L"假日 相册";
    const auto to=exporting?local:remote;
    auto validate=[&](){
        disk.verify(serial,exporting?L"APFS-RO":L"APFS-LOCAL",exporting);
        ntfs.verify(localId,L"NTFS",false);
        DWORD current=0;
        require(GetVolumeInformationW(root.c_str(),nullptr,0,&current,nullptr,nullptr,nullptr,0) &&
                current==serial,"changed drive");
        exactFiles(from);
    };
    validate();
    require(fs::is_empty(to),"destination not new");
    auto source=item(from),dest=item(to);
    require(location(source.Get())==from && location(dest.Get())==to,"redirected shell item");
    ComPtr<IFileOperation> op;
    ok(CoCreateInstance(CLSID_FileOperation,nullptr,CLSCTX_INPROC_SERVER,IID_PPV_ARGS(&op)),"shell engine");
    ok(op->SetOperationFlags(FOF_NO_UI|FOF_RENAMEONCOLLISION|FOF_NO_CONNECTED_ELEMENTS|
        FOF_NOCOPYSECURITYATTRIBS|FOFX_EARLYFAILURE|FOFX_NOCOPYHOOKS),"copy flags");
    ok(op->CopyItem(source.Get(),dest.Get(),nullptr,nullptr),"queue private folder");
    validate();
    require(fs::is_empty(to),"late collision");
    HRESULT result=op->PerformOperations();
    BOOL aborted=TRUE;
    ok(op->GetAnyOperationsAborted(&aborted),"copy abort status");
    ok(result,"copy result");
    require(!aborted,"copy aborted");
    validate();
    exactFiles(to/from.filename());
    std::printf("PASS  IFileOperation %s 4 files 3 directories\n",exporting?"out":"in");
}
}
