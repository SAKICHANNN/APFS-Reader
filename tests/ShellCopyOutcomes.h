// Included by the synthetic ShellProbe client. One operation, one allowlisted
// file, one fresh directory. The managed verifier checks the bytes independently.
struct CopyObserver final : Microsoft::WRL::RuntimeClass<
    Microsoft::WRL::RuntimeClassFlags<Microsoft::WRL::ClassicCom>,IFileOperationProgressSink> {
    fs::path from,to;
    unsigned before=0,after=0;
    DWORD preFlags=0,postFlags=0;
    HRESULT copied=E_PENDING;
    bool valid=true,created=false;

    bool matches(IShellItem* source,IShellItem* dest,LPCWSTR name) const {
        return source && dest && location(source)==from && location(dest)==to &&
            (!name || !*name || from.filename()==name);
    }
    HRESULT veto() { valid=false; return E_ABORT; }
    IFACEMETHODIMP PreCopyItem(DWORD flags,IShellItem* source,IShellItem* dest,LPCWSTR name) override {
        preFlags=flags;
        try {
            if(++before!=1 || (flags&(TSF_OVERWRITE_EXIST|TSF_MOVE_AS_COPY_DELETE|TSF_COPY_HARD_LINK)) ||
                !matches(source,dest,name) || !fs::is_empty(to))return veto();
            return S_OK;
        } catch(...) {return veto();}
    }
    IFACEMETHODIMP PostCopyItem(DWORD flags,IShellItem* source,IShellItem* dest,LPCWSTR name,
        HRESULT result,IShellItem* output) override {
        postFlags=flags;
        copied=result;
        created=output!=nullptr;
        try {
            if(++after!=1 || !matches(source,dest,name) ||
                (output && location(output)!=to/from.filename()))return veto();
            return S_OK;
        } catch(...) {return veto();}
    }
    IFACEMETHODIMP PreRenameItem(DWORD,IShellItem*,LPCWSTR) override {return veto();}
    IFACEMETHODIMP PostRenameItem(DWORD,IShellItem*,LPCWSTR,HRESULT,IShellItem*) override {return veto();}
    IFACEMETHODIMP PreMoveItem(DWORD,IShellItem*,IShellItem*,LPCWSTR) override {return veto();}
    IFACEMETHODIMP PostMoveItem(DWORD,IShellItem*,IShellItem*,LPCWSTR,HRESULT,IShellItem*) override {return veto();}
    IFACEMETHODIMP PreDeleteItem(DWORD,IShellItem*) override {return veto();}
    IFACEMETHODIMP PostDeleteItem(DWORD,IShellItem*,HRESULT,IShellItem*) override {return veto();}
    IFACEMETHODIMP PreNewItem(DWORD,IShellItem*,LPCWSTR) override {return veto();}
    IFACEMETHODIMP PostNewItem(DWORD,IShellItem*,LPCWSTR,LPCWSTR,DWORD,HRESULT,IShellItem*) override {return veto();}
    IFACEMETHODIMP StartOperations() override {return S_OK;}
    IFACEMETHODIMP FinishOperations(HRESULT) override {return S_OK;}
    IFACEMETHODIMP UpdateProgress(UINT,UINT) override {return S_OK;}
    IFACEMETHODIMP ResetTimer() override {return S_OK;}
    IFACEMETHODIMP PauseTimer() override {return S_OK;}
    IFACEMETHODIMP ResumeTimer() override {return S_OK;}
};

static void observeCopy(const wchar_t* letter,const wchar_t* serial,const wchar_t* key) {
    const auto dest=fs::current_path();
    const auto run=dest.parent_path();
    const auto token=run.filename().wstring();
    const auto artifacts=run.parent_path();
    wchar_t module[MAX_PATH]{};
    const auto n=GetModuleFileNameW(nullptr,module,MAX_PATH);
    require(n>0 && n<MAX_PATH && fs::path(module)==artifacts/L"shell-lab"/L"ShellProbe.exe" &&
        artifacts.filename()==L"artifacts" && run.filename().wstring().size()==32 &&
        token.find_first_not_of(L"0123456789abcdef")==std::wstring::npos && dest.filename()==key &&
        GetDriveTypeW(dest.root_path().c_str())==DRIVE_FIXED,"isolated outcome directory");
    for(auto p=dest;p.has_relative_path();p=p.parent_path())folder(p);
    require(fs::is_empty(dest),"nonempty outcome directory");
    const std::wstring kind(key);
    const bool allocation=kind==L"allocation";
    require(allocation || kind==L"normal" || kind==L"notice" || kind==L"ambiguous","unknown fixture");
    View view(letter,allocation?L"部分 · 拾光档案":L"部分 · 归属核对测试",serial);
    const auto src=view.root/(allocation?L"欢迎使用.txt":kind==L"normal"?L"正常\\可读.txt":
        kind==L"notice"?L"待核对.txt":L"冲突甲.txt");
    const bool blocked=allocation || kind==L"ambiguous";
    WIN32_FILE_ATTRIBUTE_DATA info{};
    require(GetFileAttributesExW(src.c_str(),GetFileExInfoStandard,&info) &&
        !(info.dwFileAttributes&(FILE_ATTRIBUTE_DIRECTORY|FILE_ATTRIBUTE_REPARSE_POINT)) &&
        (info.dwFileAttributes&FILE_ATTRIBUTE_READONLY) &&
        ((info.dwFileAttributes&FILE_ATTRIBUTE_OFFLINE)!=0)==blocked &&
        info.nFileSizeHigh==0 && info.nFileSizeLow<4096 &&
        (allocation?info.nFileSizeLow>0:info.nFileSizeLow==(kind==L"normal"?15u:kind==L"notice"?12u:0u)),
        "unexpected fixture metadata");
    auto source=item(src),target=item(dest);
    require(location(source.Get())==src && location(target.Get())==dest,"shell path mismatch");
    auto observer=Microsoft::WRL::Make<CopyObserver>();
    require(observer!=nullptr,"observer allocation");
    observer->from=src;
    observer->to=dest;
    ComPtr<IFileOperation> op;
    ok(CoCreateInstance(CLSID_FileOperation,nullptr,CLSCTX_INPROC_SERVER,IID_PPV_ARGS(&op)),"file operation");
    // Do not use FOF_NO_UI here: it includes FOF_NOCONFIRMATION (Yes to All).
    // Never request elevation. Refuse collisions before the transfer and do
    // not allow automatic overwrites even if a late name appears.
    ok(op->SetOperationFlags(FOF_SILENT|FOF_NOERRORUI|FOFX_EARLYFAILURE|FOFX_NOCOPYHOOKS|
        FOF_NO_CONNECTED_ELEMENTS|FOF_NOCOPYSECURITYATTRIBS|FOF_RENAMEONCOLLISION|FOF_NORECURSION),"operation flags");
    ok(op->CopyItem(source.Get(),target.Get(),nullptr,observer.Get()),"queue one outcome");
    view.check();
    require(fs::is_empty(dest),"output changed after queue");
    const HRESULT performed=op->PerformOperations();
    BOOL aborted=TRUE;
    const HRESULT queried=op->GetAnyOperationsAborted(&aborted);
    std::printf("OUTCOME %u %u %08lX %08lX %08lX %u %u %u %08lX %08lX\n",
        observer->before,observer->after,static_cast<DWORD>(observer->copied),
        static_cast<DWORD>(performed),static_cast<DWORD>(queried),aborted?1u:0u,
        observer->created?1u:0u,observer->valid?1u:0u,observer->preFlags,observer->postFlags);
    view.check();
}
