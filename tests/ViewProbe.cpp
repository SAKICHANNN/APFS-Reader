// Opt-in test host only. Never registered, opened via a Shell verb or deployed.
// The test launcher provides a fresh artifacts/view-check/<guid> working folder,
// an already mounted synthetic drive, its independently known serial, and pipes.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#define STRICT_TYPED_ITEMIDS
#define _WIN32_WINNT 0x0A00
#include <windows.h>
#include <shellapi.h>
#include <shlobj.h>
#include <shobjidl.h>
#include <propkey.h>
#include <bcrypt.h>
#include <wrl/client.h>
#include <algorithm>
#include <array>
#include <cstdio>
#include <filesystem>
#include <memory>
#include <string>
#include <vector>

using Microsoft::WRL::ComPtr;
namespace fs=std::filesystem;
struct Error { const char* stage; HRESULT hr; };
static void require(bool value,const char* stage) { if(!value)throw Error{stage,E_FAIL}; }
static void ok(HRESULT hr,const char* stage) { if(FAILED(hr))throw Error{stage,hr}; }
static void exact(HRESULT hr,const char* stage) { if(hr!=S_OK)throw Error{stage,hr}; }
struct Close { void operator()(HANDLE h) const { if(h!=INVALID_HANDLE_VALUE)CloseHandle(h); } };
using Handle=std::unique_ptr<void,Close>;
struct Free { void operator()(void* p) const { CoTaskMemFree(p); } };
using Pidl=std::unique_ptr<ITEMIDLIST_ABSOLUTE,Free>;

static void pipeMessage(DWORD which,const char* text) {
    HANDLE h=GetStdHandle(which);
    DWORD sent=0;
    if(GetFileType(h)==FILE_TYPE_PIPE)WriteFile(h,text,static_cast<DWORD>(strlen(text)),&sent,nullptr);
}

static Handle openPinned(const fs::path& path,bool folder,DWORD serial=0) {
    Handle h(CreateFileW(path.c_str(),folder?FILE_READ_ATTRIBUTES:GENERIC_READ,FILE_SHARE_READ|FILE_SHARE_WRITE,
        nullptr,OPEN_EXISTING,FILE_FLAG_OPEN_REPARSE_POINT|(folder?FILE_FLAG_BACKUP_SEMANTICS:0),nullptr));
    require(h.get()!=INVALID_HANDLE_VALUE,"input handle");
    BY_HANDLE_FILE_INFORMATION info{};
    require(GetFileInformationByHandle(h.get(),&info)!=FALSE,"file identity");
    require(((info.dwFileAttributes&FILE_ATTRIBUTE_DIRECTORY)!=0)==folder &&
        !(info.dwFileAttributes&(FILE_ATTRIBUTE_REPARSE_POINT|FILE_ATTRIBUTE_OFFLINE|FILE_ATTRIBUTE_DEVICE|
        FILE_ATTRIBUTE_RECALL_ON_OPEN|FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS)),"input type");
    if(serial)require(info.dwVolumeSerialNumber==serial && (info.dwFileAttributes&FILE_ATTRIBUTE_READONLY),
        "unexpected item volume");
    return h;
}
static void digest(const fs::path& path,DWORD serial,DWORD length,const char* expected) {
    auto h=openPinned(path,false,serial);
    LARGE_INTEGER size{};
    require(GetFileSizeEx(h.get(),&size)!=FALSE && size.QuadPart==length,"unexpected fixture size");
    std::vector<BYTE> bytes(length);
    DWORD got=0;
    require(ReadFile(h.get(),bytes.data(),length,&got,nullptr)!=FALSE && got==length,"fixture read");
    BYTE hash[32]{};
    require(BCryptHash(BCRYPT_SHA256_ALG_HANDLE,nullptr,0,bytes.data(),length,hash,32)==0,"fixture hash");
    const char* hex="0123456789abcdef";
    for(size_t i=0;i<32;++i)
        require(expected[2*i]==hex[hash[i]>>4] && expected[2*i+1]==hex[hash[i]&15],"wrong demo digest");
}

static fs::path workspace() {
    const auto cwd=fs::current_path();
    const auto run=cwd.filename().wstring();
    const auto art=cwd.parent_path().parent_path();
    require(run.size()==32 && run.find_first_not_of(L"0123456789abcdef")==std::wstring::npos &&
        cwd.parent_path().filename()==L"view-check" && art.filename()==L"artifacts" &&
        cwd.root_name().wstring().size()==2 && GetDriveTypeW(cwd.root_path().c_str())==DRIVE_FIXED,"test workspace");
    wchar_t module[32768]{};
    const DWORD n=GetModuleFileNameW(nullptr,module,32768);
    require(n>0 && n<32768 && fs::path(module)==art/L"view-lab"/L"ViewProbe.exe","test executable location");
    for(auto p=cwd;p.has_relative_path();p=p.parent_path())openPinned(p,true);
    openPinned(art/L"view-lab",true);
    openPinned(art/L"sample",true);
    require(fs::is_empty(cwd),"fresh test folder required");
    return art/L"sample"/L"DemoTimeline.apfs";
}

static void exactChildren(const fs::path& path,std::vector<std::wstring> expected) {
    WIN32_FIND_DATAW found{};
    struct End { void operator()(HANDLE h)const { if(h!=INVALID_HANDLE_VALUE)FindClose(h); } };
    std::unique_ptr<void,End> search(FindFirstFileW((path/L"*").c_str(),&found));
    require(search.get()!=INVALID_HANDLE_VALUE,"demo listing");
    int count=0;
    do {
        require(++count<=6,"demo entry limit");
        const std::wstring name=found.cFileName;
        if(name==L"." || name==L"..")continue;
        auto at=std::find(expected.begin(),expected.end(),name);
        require(at!=expected.end() && !(found.dwFileAttributes&(FILE_ATTRIBUTE_REPARSE_POINT|FILE_ATTRIBUTE_OFFLINE)),
            "unexpected demo entry");
        expected.erase(at);
    } while(FindNextFileW(search.get(),&found));
    require(GetLastError()==ERROR_NO_MORE_FILES && expected.empty(),"incomplete demo listing");
}

struct Demo {
    fs::path sample,root,travel;
    DWORD serial=0;
    bool current=false;
    Handle rootGuard,travelGuard;
    Demo(int argc,wchar_t** argv) {
        require(argc==4 && argv && (wcscmp(argv[1],L"--demo-current")==0 || wcscmp(argv[1],L"--demo-single")==0)
            && wcslen(argv[2])==1 && *argv[2]>=L'D' && *argv[2]<=L'Z',"test arguments");
        current=wcscmp(argv[1],L"--demo-current")==0;
        const std::wstring number=argv[3];
        require(!number.empty() && number.size()<=10 && number.find_first_not_of(L"0123456789")==std::wstring::npos,
            "wrong demo identity");
        serial=wcstoul(number.c_str(),nullptr,10);
        require(serial>0 && serial<0x7fffffffu && std::to_wstring(serial)==number,"wrong demo identity");
        sample=workspace();
        root=std::wstring(argv[2])+L":\\";
        travel=root/L"旅行手记";
        require(root!=sample.root_path(),"wrong demo identity");
        volume();
        rootGuard=openPinned(root,true,serial);
        travelGuard=openPinned(travel,true,serial);
        verify();
    }
    void volume() const {
        wchar_t label[100]{},type[64]{};
        DWORD actual=0,flags=0;
        require(GetVolumeInformationW(root.c_str(),label,100,&actual,nullptr,&flags,type,64)!=FALSE &&
            actual==serial && (flags&FILE_READ_ONLY_VOLUME) && wcscmp(type,L"APFS-RO")==0 &&
            wcscmp(label,current?L"当前只读 20 · 拾光档案":L"只读 · 拾光档案")==0,"wrong demo identity");
    }
    void verify() const {
        volume();
        digest(sample,0,4194304,"f66c3127dc608c90241feaf477c80bb14ba52d1668c42ede1a6e1c2adabb26d7");
        exactChildren(root,{L"旅行手记",L"项目资料",L"读取测试",L"欢迎使用.txt"});
        exactChildren(travel,{L"北海道",L"海岸日记.txt",L"行程表.csv"});
        openPinned(travel/L"北海道",true,serial);
        exactChildren(travel/L"北海道",{L"小樽 · 晴.txt"});
        digest(root/L"欢迎使用.txt",serial,269,"8b97abf8d9ecf229907c66e083eb6c596a9a3850d51c62ac2b5e30f8c8ebf042");
        digest(travel/L"海岸日记.txt",serial,80,"da1c6af1650118ffe4606fc3a6708d1107f7df3bf402cd1b5e9d3ee796a27577");
        digest(travel/L"行程表.csv",serial,89,"34f684cfb9d660dc0cbeb91db4869d484adbfdc3be88945f4ac6901b97869a58");
        digest(travel/L"北海道"/L"小樽 · 晴.txt",serial,53,
            "8edccc532c3afe259e9dc46a83284352e7da5813207c2d62c92af79383822e2f");
        volume();
    }
};

// Reject any navigation other than the one verified folder. No property bag,
// Explorer frame, travel history, preview pane, open command or clipboard use.
class Navigation final:public IExplorerBrowserEvents {
    LONG refs=1;
    Pidl allowed;
public:
    bool pending=false,created=false,complete=false,failed=false;
    explicit Navigation(PCIDLIST_ABSOLUTE path):allowed(ILCloneFull(path)) {require(allowed!=nullptr,"pin PIDL");}
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid,void** value) override {
        if(!value)return E_POINTER;
        *value=nullptr;
        if(iid!=IID_IUnknown && iid!=__uuidof(IExplorerBrowserEvents))return E_NOINTERFACE;
        *value=static_cast<IExplorerBrowserEvents*>(this);
        AddRef();return S_OK;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return static_cast<ULONG>(InterlockedIncrement(&refs)); }
    ULONG STDMETHODCALLTYPE Release() override {
        const LONG n=InterlockedDecrement(&refs);
        if(!n)delete this;
        return static_cast<ULONG>(n);
    }
    HRESULT STDMETHODCALLTYPE OnNavigationPending(PCIDLIST_ABSOLUTE target) override {
        if(pending || !target || !ILIsEqual(allowed.get(),target)){failed=true;return E_ACCESSDENIED;}
        pending=true;return S_OK;
    }
    HRESULT STDMETHODCALLTYPE OnViewCreated(IShellView* view) override {
        if(!view)failed=true;
        created=true;return S_OK;
    }
    HRESULT STDMETHODCALLTYPE OnNavigationComplete(PCIDLIST_ABSOLUTE target) override {
        if(!target || !ILIsEqual(allowed.get(),target))failed=true;
        complete=true;return S_OK;
    }
    HRESULT STDMETHODCALLTYPE OnNavigationFailed(PCIDLIST_ABSOLUTE) override {failed=true;return S_OK;}
};

static constexpr DWORD options=EBO_NAVIGATEONCE|EBO_NOTRAVELLOG|EBO_NOPERSISTVIEWSTATE;

struct Browser {
    HWND host=nullptr;
    ComPtr<IExplorerBrowser> browser;
    ComPtr<Navigation> nav;
    DWORD cookie=0;
    bool initialized=false,advised=false;
    ~Browser() { close(); }
    HRESULT close() {
        HRESULT result=S_OK;
        if(advised){advised=false;result=browser->Unadvise(cookie);}
        if(initialized){
            initialized=false;
            const auto status=browser->Destroy();
            if(FAILED(status))result=status;
        }
        browser.Reset();nav.Reset();
        if(host){
            if(!DestroyWindow(host))result=E_FAIL;
            host=nullptr;
        }
        return result;
    }
    void hidden() const {
        require(host && !IsWindowVisible(host) && GetActiveWindow()!=host,"unexpected visible host");
        require(!nav || !nav->failed,"navigation rejected");
    }
    void validateOptions() const {
        EXPLORER_BROWSER_OPTIONS flags=EBO_NONE;
        exact(browser->GetOptions(&flags),"get browser options");
        require((static_cast<DWORD>(flags)&options)==options && !(flags&EBO_SHOWFRAMES),"persistence guard");
    }
    void create(const Demo& demo) {
        PIDLIST_ABSOLUTE raw=nullptr;
        exact(SHParseDisplayName(demo.travel.c_str(),nullptr,&raw,0,nullptr),"fixed folder PIDL");
        Pidl target(raw);
        require(target!=nullptr,"null PIDL");
        nav.Attach(new Navigation(target.get()));
        demo.volume();
        host=CreateWindowExW(WS_EX_NOACTIVATE|WS_EX_TOOLWINDOW,L"STATIC",L"",WS_POPUP|WS_DISABLED|WS_CLIPCHILDREN,
            -32000,-32000,720,480,nullptr,nullptr,GetModuleHandleW(nullptr),nullptr);
        hidden();
        exact(CoCreateInstance(CLSID_ExplorerBrowser,nullptr,CLSCTX_INPROC_SERVER,IID_PPV_ARGS(&browser)),
            "create in-process browser");
        FOLDERSETTINGS settings{FVM_DETAILS,FWF_NOBROWSERVIEWSTATE|FWF_NOICONS|FWF_NOGROUPING|FWF_NOWEBVIEW|FWF_SINGLESEL};
        const RECT bounds{0,0,720,480};
        exact(browser->Initialize(host,&bounds,&settings),"initialize hidden browser");
        initialized=true;
        exact(browser->SetOptions(static_cast<EXPLORER_BROWSER_OPTIONS>(options)),"disable browser persistence");
        validateOptions();
        exact(browser->Advise(nav.Get(),&cookie),"advise navigation guard");
        advised=true;
        demo.volume();
        hidden();
        exact(browser->BrowseToIDList(target.get(),SBSP_ABSOLUTE|SBSP_SAMEBROWSER),"navigate synthetic folder");
    }

    // Pump only this STA. No accelerator translation or user-input forwarding.
    template<class Ready> void wait(Ready ready,const char* stage,DWORD settle=0) const {
        const auto start=GetTickCount64();
        ULONGLONG stable=0;
        while(GetTickCount64()-start<6500) {
            MSG msg{};
            for(int i=0;i<64 && PeekMessageW(&msg,nullptr,0,0,PM_REMOVE);++i) {
                require(msg.message!=WM_QUIT,"unexpected quit");
                if((msg.message>=WM_KEYFIRST && msg.message<=WM_KEYLAST) ||
                   (msg.message>=WM_MOUSEFIRST && msg.message<=WM_MOUSELAST))continue;
                DispatchMessageW(&msg);
            }
            hidden();
            if(ready()) {
                auto now=GetTickCount64();
                if(!stable)stable=now;
                if(now-stable>=settle)return;
            } else stable=0;
            require(MsgWaitForMultipleObjectsEx(0,nullptr,12,QS_ALLINPUT,MWMO_INPUTAVAILABLE)!=WAIT_FAILED,"message pump");
        }
        throw Error{stage,HRESULT_FROM_WIN32(ERROR_TIMEOUT)};
    }
};

static fs::path location(IShellItem* item) {
    PWSTR raw=nullptr;
    exact(item->GetDisplayName(SIGDN_FILESYSPATH,&raw),"item filesystem path");
    std::unique_ptr<wchar_t,Free> text(raw);
    require(raw!=nullptr,"null item path");
    return fs::path(raw);
}

struct NativeFolder {
    const Demo& demo;
    const Browser& site;
    ComPtr<IShellView> shell;
    ComPtr<IFolderView2> view;
    NativeFolder(const Demo& data,const Browser& host):demo(data),site(host) {
        exact(site.browser->GetCurrentView(IID_PPV_ARGS(&shell)),"current native shell view");
        exact(shell.As(&view),"IFolderView2");
        HWND child=nullptr;
        exact(shell->GetWindow(&child),"native view HWND");
        require(child && IsChild(site.host,child) && !IsWindowVisible(child),"view must belong to hidden host");
        ComPtr<IPersistFolder2> actual;
        exact(view->GetFolder(IID_PPV_ARGS(&actual)),"view folder");
        PIDLIST_ABSOLUTE path=nullptr;
        exact(actual->GetCurFolder(&path),"view current PIDL");
        Pidl current(path);
        ComPtr<IShellItem> item;
        require(current!=nullptr,"current PIDL missing");
        exact(SHCreateItemFromIDList(current.get(),IID_PPV_ARGS(&item)),"view folder item");
        require(location(item.Get())==demo.travel,"wrong view folder");
        site.validateOptions();
    }

    // Use view order, never a Win32 directory listing, for the sort assertion.
    // Folders may appear at either end depending on the Windows version.
    bool contents(int direction) const {
        int n=0;
        ok(view->ItemCount(SVGIO_ALLVIEW,&n),"view item count");
        require(n>=0 && n<=3,"unexpected native view entries");
        if(n!=3)return false;
        ComPtr<IShellItemArray> array;
        exact(view->Items(SVGIO_ALLVIEW|SVGIO_FLAG_VIEWORDER,IID_PPV_ARGS(&array)),"view-order item array");
        DWORD count=0;
        exact(array->GetCount(&count),"view-order count");
        require(count==3,"wrong view-order count");
        int coast=-1,table=-1,folder=-1;
        for(int i=0;i<3;++i) {
            ComPtr<IShellItem> item;
            exact(array->GetItemAt(static_cast<DWORD>(i),&item),"item at view index");
            const auto path=location(item.Get());
            require(path.parent_path()==demo.travel,"item outside demo");
            SFGAOF flags=0;
            ok(item->GetAttributes(SFGAO_FILESYSTEM|SFGAO_FOLDER|SFGAO_LINK,&flags),"view item flags");
            require((flags&SFGAO_FILESYSTEM) && !(flags&SFGAO_LINK),"unexpected virtual item");
            if(flags&SFGAO_FOLDER) {
                require(path.filename()==L"北海道","unexpected view directory");
                folder=i;
            } else {
                bool isCoast=path.filename()==L"海岸日记.txt";
                require(isCoast || path.filename()==L"行程表.csv","unexpected view file");
                ComPtr<IShellItem2> info;
                exact(item.As(&info),"view item properties");
                ULONGLONG size=0;
                exact(info->GetUInt64(PKEY_Size,&size),"view PKEY_Size");
                require(size==(isCoast?80ULL:89ULL),"wrong view file size");
                (isCoast?coast:table)=i;
            }
        }
        require(folder>=0 && coast>=0 && table>=0,"missing or duplicate view item");
        if(direction==0)return true;
        SORTCOLUMN sort{};
        exact(view->GetSortColumns(&sort,1),"read current sort");
        return IsEqualPropertyKey(sort.propkey,PKEY_Size) && sort.direction==direction &&
               (direction>0?coast<table:coast>table);
    }

    void sort(SORTDIRECTION direction) const {
        demo.volume();
        SORTCOLUMN requested{PKEY_Size,direction};
        exact(view->SetSortColumns(&requested,1),"set size sort");
        site.wait([&]{return contents(direction);},direction==SORT_ASCENDING?"ascending order":"descending order",100);
    }

    void select(const wchar_t* file) const {
        const fs::path expected=demo.travel/file;
        PIDLIST_ABSOLUTE raw=nullptr;
        exact(SHParseDisplayName(expected.c_str(),nullptr,&raw,0,nullptr),"selection target");
        Pidl target(raw);
        require(target!=nullptr,"missing selection target");
        auto same=[&](IShellItem* item) {
            if(location(item)!=expected)return false;
            PIDLIST_ABSOLUTE found=nullptr;
            exact(SHGetIDListFromObject(item,&found),"selected PIDL");
            Pidl result(found);
            return result && ILIsEqual(target.get(),result.get());
        };
        // Resolve the actual native view index again after every sort/refresh.
        // The small test folder may not expose filesystem enumeration order.
        int wanted=-1;
        for(int i=0;i<3;++i) {
            ComPtr<IShellItem> item;
            exact(view->GetItem(i,IID_PPV_ARGS(&item)),"read target from current view");
            if(!same(item.Get()))continue;
            require(wanted<0,"duplicate selection candidate");
            wanted=i;
        }
        require(wanted>=0,"no matching view item");
        demo.volume();
        exact(view->SelectItem(wanted,SVSI_SELECT|SVSI_DESELECTOTHERS|SVSI_NOTAKEFOCUS),"select exact view item");
        int total=-1,at=-1;
        DWORD count=0;
        HRESULT countHr=E_PENDING,indexHr=E_PENDING,arrayHr=E_PENDING;
        try {
            site.wait([&]{
                ComPtr<IShellItemArray> selected;
                total=-1;at=-1;count=0;
                countHr=view->ItemCount(SVGIO_SELECTION,&total);
                indexHr=view->GetSelectedItem(0,&at);
                arrayHr=view->GetSelection(FALSE,&selected);
                // A missing observation is never success. Allow only a bounded
                // wait for selection to settle, and record all three on failure.
                for(auto hr:{countHr,indexHr,arrayHr})
                    if(hr!=HRESULT_FROM_WIN32(ERROR_NOT_FOUND))ok(hr,"native selection observations");
                if(countHr!=S_OK || indexHr!=S_OK || arrayHr!=S_OK || !selected || total!=1 || at!=wanted)
                    return false;
                exact(selected->GetCount(&count),"selection count");
                if(count!=1)return false;
                ComPtr<IShellItem> item,byIndex;
                exact(selected->GetItemAt(0,&item),"selected item");
                exact(view->GetItem(at,IID_PPV_ARGS(&byIndex)),"view item at selected index");
                return same(item.Get()) && same(byIndex.Get());
            },"selection identity",50);
        } catch(...) {
            char line[236]{};
            sprintf_s(line,"Selection wanted=%d count=0x%08lx/%d index=0x%08lx/%d array=0x%08lx/%lu\n",
                wanted,static_cast<unsigned long>(countHr),total,static_cast<unsigned long>(indexHr),at,
                static_cast<unsigned long>(arrayHr),count);
            pipeMessage(STD_ERROR_HANDLE,line);
            throw;
        }
    }
};

static void run(const Demo& demo) {
    Browser site;
    site.create(demo);
    site.wait([&]{return site.nav->pending && site.nav->created && site.nav->complete;},"initial navigation");
    {
        NativeFolder folder(demo,site);
        site.wait([&]{return folder.contents(0);},"initial folder enumeration",150);
        folder.sort(SORT_ASCENDING);
        folder.select(L"海岸日记.txt");
        folder.sort(SORT_DESCENDING);
        folder.select(L"行程表.csv");
        demo.volume();
        exact(folder.shell->Refresh(),"native view refresh");
    }
    // Reacquire the view and inspect the actual post-refresh contents. This
    // does not assert that Windows discarded its internal directory cache.
    {
        NativeFolder refreshed(demo,site);
        site.wait([&]{return refreshed.contents(0);},"post-refresh enumeration",300);
        refreshed.sort(SORT_ASCENDING);
        refreshed.select(L"海岸日记.txt");
    }
    site.hidden();
    site.validateOptions();
    exact(site.close(),"close browser");
}

int WINAPI wWinMain(HINSTANCE,HINSTANCE,PWSTR,int) {
    SetErrorMode(SEM_FAILCRITICALERRORS|SEM_NOGPFAULTERRORBOX|SEM_NOOPENFILEERRORBOX);
    try {
        require(GetFileType(GetStdHandle(STD_OUTPUT_HANDLE))==FILE_TYPE_PIPE &&
            GetFileType(GetStdHandle(STD_ERROR_HANDLE))==FILE_TYPE_PIPE,"redirected test pipes required");
        int argc=0;
        auto argv=CommandLineToArgvW(GetCommandLineW(),&argc);
        struct Args { wchar_t** p;~Args(){if(p)LocalFree(p);} } args{argv};
        Demo demo(argc,argv);
        {
            ok(CoInitializeEx(nullptr,COINIT_APARTMENTTHREADED|COINIT_DISABLE_OLE1DDE),"initialize STA");
            struct Apartment { ~Apartment(){CoUninitialize();} } sta;
            run(demo);
        }
        demo.verify();
        pipeMessage(STD_OUTPUT_HANDLE,"{\"type\":\"explorerView\",\"hidden\":true,\"entries\":3,"
            "\"files\":2,\"folders\":1,\"fileBytes\":169,\"ascending\":true,\"descending\":true,"
            "\"selections\":3,\"refreshed\":true,\"demoRechecked\":true,\"persistViewState\":false}\n");
        return 0;
    } catch(const Error& error) {
        char line[256]{};
        sprintf_s(line,"ViewProbe: %s 0x%08lx\n",error.stage,static_cast<unsigned long>(error.hr));
        pipeMessage(STD_ERROR_HANDLE,line);
        return 1;
    } catch(...) {
        pipeMessage(STD_ERROR_HANDLE,"ViewProbe: unexpected failure\n");return 2;
    }
}
