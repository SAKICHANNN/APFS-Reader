// Synthetic lab only. MediaProbe.exe jpeg|mp4 X:\path\to\file [--fresh]
// One JSON object, no path in the output. Exit 0 complete, 1 failed,
// 2 explicit decoder-not-found, 3 property absent. No icon fallback.
// Use the ShellProbe.cpp build flags plus gdi32.lib and bcrypt.lib. Never ship with the app.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <bcrypt.h>
#include <thumbcache.h>
#include <shobjidl.h>
#include <shlobj.h>
#include <propkey.h>
#include <mferror.h>
#include <vfwmsgs.h>
#include <wrl/client.h>
#include <cstdio>
#include <cstring>
#include <memory>
#include <string>
#include <vector>

using Microsoft::WRL::ComPtr;
using Handle=std::unique_ptr<void,decltype(&CloseHandle)>;
struct Failure {const char* stage; HRESULT hr;};
static void check(HRESULT hr,const char* stage) { if(FAILED(hr))throw Failure{stage,hr}; }
static void require(bool valid,const char* stage) { if(!valid)throw Failure{stage,E_INVALIDARG}; }
static HRESULT lastError() {
    const DWORD error=GetLastError();
    return error?HRESULT_FROM_WIN32(error):E_FAIL;
}

enum class State {ok,failed,no_decoder,missing};
static const char* name(State s) {
    switch(s) {
        case State::ok:return "ok";
        case State::missing:return "missing";
        case State::no_decoder:return "no_decoder";
        default:return "failed";
    }
}
static State errorState(HRESULT hr) {
    // Extraction failure, an unregistered handler and an unknown format are
    // not enough to conclude that a decoder is missing.
    return hr==MF_E_TOPO_CODEC_NOT_FOUND || hr==VFW_E_NO_DECOMPRESSOR ? State::no_decoder : State::failed;
}

// Pin the entire local path including the file until both Shell calls return.
// Neither the Shell namespace nor a directory supplies the name to be opened.
struct Input {
    std::vector<Handle> pins;
    DWORD bytes=0;
    Input(const std::wstring& path,bool jpeg) {
        require(path.size()>3 && path.size()<MAX_PATH && path[1]==L':' && path[2]==L'\\' &&
            ((path[0]>=L'A' && path[0]<=L'Z') || (path[0]>=L'a' && path[0]<=L'z')) &&
            path.find_first_of(L":/*?\"<>|",2)==std::wstring::npos,"absolute_path");
        for(wchar_t ch:path)require(ch>=32,"path_character");
        const auto dot=path.rfind(L'.');
        require(dot!=std::wstring::npos,"extension");
        auto ext=path.c_str()+dot;
        require(jpeg?(_wcsicmp(ext,L".jpg")==0 || _wcsicmp(ext,L".jpeg")==0):_wcsicmp(ext,L".mp4")==0,"kind_extension");
        const auto type=GetDriveTypeW(path.substr(0,3).c_str());
        require(type==DRIVE_FIXED || type==DRIVE_REMOVABLE,"local_drive");
        for(size_t at=3;;) {
            const auto end=path.find(L'\\',at);
            const auto part=path.substr(at,end-at);
            const bool file=end==std::wstring::npos;
            require(!part.empty() && part.back()!=L'.' && part.back()!=L' ',"path_component");
            const auto target=L"\\\\?\\"+path.substr(0,end);
            const auto access=file?GENERIC_READ:FILE_READ_ATTRIBUTES;
            const auto share=file?FILE_SHARE_READ:FILE_SHARE_READ|FILE_SHARE_WRITE;
            const DWORD flags=FILE_FLAG_OPEN_REPARSE_POINT|FILE_FLAG_OPEN_NO_RECALL|
                (file?0u:FILE_FLAG_BACKUP_SEMANTICS);
            HANDLE raw=CreateFileW(target.c_str(),access,share,nullptr,OPEN_EXISTING,flags,nullptr);
            if(raw==INVALID_HANDLE_VALUE)throw Failure{"open_input",lastError()};
            Handle pin(raw,CloseHandle);
            BY_HANDLE_FILE_INFORMATION info{};
            if(!GetFileInformationByHandle(raw,&info))throw Failure{"input_info",lastError()};
            constexpr DWORD denied=FILE_ATTRIBUTE_REPARSE_POINT|FILE_ATTRIBUTE_DEVICE|FILE_ATTRIBUTE_OFFLINE|
                FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS|FILE_ATTRIBUTE_RECALL_ON_OPEN;
            require(GetFileType(raw)==FILE_TYPE_DISK && (info.dwFileAttributes&denied)==0 &&
                ((info.dwFileAttributes&FILE_ATTRIBUTE_DIRECTORY)==0)==file,"local_item");
            pins.push_back(std::move(pin));
            if(file) {
                require(info.nFileSizeHigh==0 && info.nFileSizeLow>=12 && info.nFileSizeLow<=64*1024*1024,"fixture_size");
                bytes=info.nFileSizeLow;
                break;
            }
            at=end+1;
        }
        BYTE header[12]{};
        DWORD got=0;
        if(!ReadFile(pins.back().get(),header,sizeof(header),&got,nullptr))throw Failure{"input_header",lastError()};
        require(got==sizeof(header) && (jpeg?std::memcmp(header,"\xff\xd8\xff",3)==0:
            std::memcmp(header+4,"ftyp",4)==0),"container_signature");
    }
};

struct Property {
    PROPVARIANT data{};
    HRESULT hr;
    State state;
    Property(IShellItem2* item,REFPROPERTYKEY key,VARENUM expected) {
        hr=item->GetProperty(key,&data);
        if(hr==HRESULT_FROM_WIN32(ERROR_NOT_FOUND) || (SUCCEEDED(hr) && (data.vt==VT_EMPTY || data.vt==VT_NULL)))
            state=State::missing;
        else if(FAILED(hr))state=errorState(hr);
        else state=(hr==S_OK && data.vt==expected)?State::ok:State::failed;
    }
    Property(const Property&)=delete;
    ~Property(){PropVariantClear(&data);}
    DWORD dimension() {
        if(state==State::ok && !data.ulVal)state=State::failed;
        return state==State::ok?data.ulVal:0;
    }
};

static std::string iso(const SYSTEMTIME& t) {
    char buf[40]{};
    std::snprintf(buf,sizeof(buf),"\"%04u-%02u-%02uT%02u:%02u:%02u\"",unsigned(t.wYear),unsigned(t.wMonth),
        unsigned(t.wDay),unsigned(t.wHour),unsigned(t.wMinute),unsigned(t.wSecond));
    return buf;
}

struct Color {
    unsigned red=0,green=0,blue=0,count=0;
    void add(const RGBQUAD& p) {red+=p.rgbRed;green+=p.rgbGreen;blue+=p.rgbBlue;++count;}
    std::string rgb() const {
        if(!count)return "null";
        auto avg=[this](unsigned sum){return std::to_string((sum+count/2)/count);};
        return "["+avg(red)+","+avg(green)+","+avg(blue)+"]";
    }
};

struct Thumbnail {
    State state=State::failed;
    HRESULT hr=E_FAIL;
    const char* stage="thumbnail";
    LONG width=0,height=0;
    Color all,center,quadrants[4]{};
    void read(IShellItem2* item) {
        ComPtr<IShellItemImageFactory> factory;
        check(item->QueryInterface(IID_PPV_ARGS(&factory)),"image_factory");
        HBITMAP raw=nullptr;
        // GetImage may use a cached thumbnail. Do not infer a fresh decode.
        const HRESULT result=factory->GetImage({256,256},SIIGBF_THUMBNAILONLY,&raw);
        std::unique_ptr<void,decltype(&DeleteObject)> bitmap(raw,DeleteObject);
        check(result,"get_thumbnail");
        require(result==S_OK && raw,"thumbnail_handle");
        measure(raw);
    }
    void measure(HBITMAP raw) {
        BITMAP bm{};
        require(GetObjectW(raw,sizeof(bm),&bm)==sizeof(bm) && bm.bmWidth>=2 && bm.bmHeight>=2 &&
            bm.bmWidth<=2048 && bm.bmHeight<=2048,"thumbnail_geometry");
        BITMAPINFO format{};
        auto& header=format.bmiHeader;
        header.biSize=sizeof(header);
        header.biWidth=bm.bmWidth;
        header.biHeight=-bm.bmHeight; // top-down BGRX; the fourth byte is deliberately ignored
        header.biPlanes=1;
        header.biBitCount=32;
        header.biCompression=BI_RGB;
        std::vector<RGBQUAD> pixels(static_cast<size_t>(bm.bmWidth)*bm.bmHeight);
        HDC mem=CreateCompatibleDC(nullptr);
        if(!mem)throw Failure{"create_dc",E_FAIL};
        const int lines=GetDIBits(mem,raw,0,static_cast<UINT>(bm.bmHeight),pixels.data(),&format,DIB_RGB_COLORS);
        DeleteDC(mem);
        if(lines!=bm.bmHeight)throw Failure{"dib_scanlines",E_FAIL};
        width=bm.bmWidth;
        height=bm.bmHeight;
        for(LONG y=0;y<height;++y)for(LONG x=0;x<width;++x) {
            const auto& pixel=pixels[static_cast<size_t>(y)*width+x];
            all.add(pixel);
            quadrants[(y>=height/2?2:0)+(x>=width/2?1:0)].add(pixel);
            if(x>=width/4 && x<width-width/4 && y>=height/4 && y<height-height/4)center.add(pixel);
        }
        state=State::ok;hr=S_OK;stage="ok";
    }
};

template<size_t N> static std::string hexBytes(const BYTE (&bytes)[N]) {
    static constexpr char digits[]="0123456789abcdef";
    std::string result;
    for(BYTE b:bytes){result+=digits[b>>4];result+=digits[b&15];}
    return result;
}

static DWORD fixtureVolume(const std::wstring& path,bool jpeg) {
    require(path.size()>3 && path[0]>=L'D' && path[0]<=L'Z' &&
        path.substr(1)==(jpeg?L":\\DCIM\\Photo.jpg":L":\\DCIM\\Clip.mp4"),"audit_path");
    const auto root=path.substr(0,3);
    require(GetDriveTypeW(root.c_str())==DRIVE_FIXED,"audit_drive");
    WCHAR type[64]{};
    DWORD flags=0,serial=0;
    if(!GetVolumeInformationW(root.c_str(),nullptr,0,&serial,nullptr,&flags,type,64))
        throw Failure{"audit_volume_info",lastError()};
    require(serial && (flags&FILE_READ_ONLY_VOLUME) && wcscmp(type,L"APFS-RO")==0,"audit_read_only_volume");
    return serial;
}

static void stillMounted(const Input& input,const std::wstring& path,bool jpeg,DWORD serial) {
    for(const auto& pin:input.pins) {
        BY_HANDLE_FILE_INFORMATION info{};
        if(!GetFileInformationByHandle(pin.get(),&info))throw Failure{"audit_handle",lastError()};
        require(info.dwVolumeSerialNumber==serial && (info.dwFileAttributes&FILE_ATTRIBUTE_READONLY),"audit_handle_identity");
    }
    require(fixtureVolume(path,jpeg)==serial,"audit_mount_changed");
}

// Fixed original file bytes from the Blue and Orange synthetic manifests.
// Never derive the allowlist from argument data or the mounted volume.
static std::string fixtureDigest(const Input& input,bool jpeg) {
    require(input.bytes==(jpeg?32768u:65536u),"audit_length");
    const HANDLE file=input.pins.back().get();
    if(!SetFilePointerEx(file,{},nullptr,FILE_BEGIN))throw Failure{"audit_seek",lastError()};
    std::vector<BYTE> bytes(input.bytes);
    DWORD got=0;
    if(!ReadFile(file,bytes.data(),input.bytes,&got,nullptr))throw Failure{"audit_read",lastError()};
    require(got==input.bytes,"audit_short_read");
    BYTE hash[32]{};
    const auto result=BCryptHash(BCRYPT_SHA256_ALG_HANDLE,nullptr,0,bytes.data(),got,hash,sizeof(hash));
    if(!BCRYPT_SUCCESS(result))throw Failure{"audit_hash",HRESULT_FROM_NT(result)};
    const std::string sha=hexBytes(hash);
    const bool approved=jpeg?
        (sha=="dbfedee76465fd7c8a9c7de4c5743851319b24d4133c8ce6adedee8c0a13b32c" ||
         sha=="275b065875fc5d1e5683f68982da4b7ec6b937e50bba5a5bcb98b3dc6259a02a"):
        (sha=="27f7c60f96663b5552b4334c2da46ebbff9c3eb99ebbb52174583d96e2c08384" ||
         sha=="a71922eec529927d84a143e0b20872dc6cc2708e2973405cf3978a2b752a7921");
    require(approved,"audit_file_not_allowlisted");
    return sha;
}

static std::string hrText(HRESULT hr) {
    char text[16]{};
    std::snprintf(text,sizeof(text),"\"0x%08lX\"",DWORD(hr));
    return text;
}

// Copy out statistics and release the shared object before the next request.
// GetThumbnail's HRESULT and flags are separate from conversion failures.
static std::string inspectCache(IThumbnailCache* cache,IShellItem* item,WTS_FLAGS mode) {
    WTS_CACHEFLAGS flags=WTS_DEFAULT;
    WTS_THUMBNAILID id{};
    ComPtr<ISharedBitmap> shared;
    const HRESULT hr=cache->GetThumbnail(item,256,mode,&shared,&flags,&id);
    const bool returned=hr==S_OK && shared;
    Thumbnail t;
    t.hr=hr;t.stage=mode==WTS_INCACHEONLY?"cache_only":mode==WTS_EXTRACTDONOTCACHE?"extract_do_not_cache":"force_extraction";t.state=errorState(hr);
    if(returned) {
        try {
            HBITMAP borrowed=nullptr;
            check(shared->GetSharedBitmap(&borrowed),"shared_bitmap");
            require(borrowed!=nullptr,"shared_handle");
            t.measure(borrowed);
        }
        catch(const Failure& err){t.hr=err.hr;t.stage=err.stage;t.state=errorState(t.hr);}
    }
    auto flag=[&](WTS_CACHEFLAGS mask){return !returned?"null":(flags&mask)?"true":"false";};
    return std::string("{\"status\":\"")+name(t.state)+"\",\"stage\":\""+t.stage+
        "\",\"hr\":"+hrText(hr)+",\"bitmapHr\":"+(returned?hrText(t.hr):"null")+
        ",\"flags\":"+(returned?std::to_string(unsigned(flags)):"null")+
        ",\"cached\":"+flag(WTS_CACHED)+",\"lowQuality\":"+flag(WTS_LOWQUALITY)+
        ",\"id\":"+(returned?"\""+hexBytes(id.rgbKey)+"\"":"null")+
        ",\"width\":"+std::to_string(t.width)+",\"height\":"+std::to_string(t.height)+
        ",\"meanRgb\":"+t.all.rgb()+",\"centerRgb\":"+t.center.rgb()+"}";
}

static std::string auditCache(IShellItem* item,const Input& input,const std::wstring& path,
                              bool jpeg,DWORD serial,const std::string& sha) {
    ComPtr<IThumbnailCache> cache;
    const auto hr=CoCreateInstance(CLSID_LocalThumbnailCache,nullptr,CLSCTX_INPROC_SERVER,IID_PPV_ARGS(&cache));
    std::string before="null",isolated="null",afterIsolated="null",forced="null";
    if(hr==S_OK && cache) {
        stillMounted(input,path,jpeg,serial);
        before=inspectCache(cache.Get(),item,WTS_INCACHEONLY);
        // Capture the result and re-query the entry before any explicit
        // refresh. Do not assume that "do not add" means "do not read".
        stillMounted(input,path,jpeg,serial);
        isolated=inspectCache(cache.Get(),item,WTS_EXTRACTDONOTCACHE);
        stillMounted(input,path,jpeg,serial);
        afterIsolated=inspectCache(cache.Get(),item,WTS_INCACHEONLY);
        // This request can refresh the one fixture's cached thumbnail.
        // Never invalidate a cache directory or extract a non-allowlisted file.
        stillMounted(input,path,jpeg,serial);
        forced=inspectCache(cache.Get(),item,WTS_FORCEEXTRACTION);
    }
    stillMounted(input,path,jpeg,serial);
    return ",\"audit\":{\"sha256\":\""+sha+"\",\"serial\":"+std::to_string(serial)+
        ",\"cacheHr\":"+hrText(hr)+",\"before\":"+before+
        ",\"isolated\":"+isolated+",\"afterIsolated\":"+afterIsolated+",\"forced\":"+forced+"}";
}

static int probe(int argc,wchar_t** argv) {
    const bool fresh=argc==4 && wcscmp(argv[3],L"--fresh")==0;
    require(argc==3 || fresh,"arguments");
    const bool jpeg=wcscmp(argv[1],L"jpeg")==0;
    require(jpeg || wcscmp(argv[1],L"mp4")==0,"kind");
    const std::wstring path=argv[2];
    const DWORD serial=fresh?fixtureVolume(path,jpeg):0;
    const Input input(path,jpeg);
    std::string digest,audit;
    if(fresh) {
        stillMounted(input,path,jpeg,serial);
        digest=fixtureDigest(input,jpeg);
    }
    ComPtr<IShellItem2> item;
    check(SHCreateItemFromParsingName(path.c_str(),nullptr,IID_PPV_ARGS(&item)),"shell_item");
    PWSTR actual=nullptr;
    const auto resolved=item->GetDisplayName(SIGDN_FILESYSPATH,&actual);
    std::unique_ptr<void,decltype(&CoTaskMemFree)> freeName(actual,CoTaskMemFree);
    check(resolved,"shell_path");
    require(actual && _wcsicmp(actual,path.c_str())==0,"shell_identity");
    SFGAOF attrs=0;
    check(item->GetAttributes(SFGAO_FILESYSTEM|SFGAO_FOLDER|SFGAO_LINK,&attrs),"shell_attributes");
    require((attrs&(SFGAO_FILESYSTEM|SFGAO_FOLDER|SFGAO_LINK))==SFGAO_FILESYSTEM,"shell_file");
    if(fresh)audit=auditCache(item.Get(),input,path,jpeg,serial,digest);
    Property w(item.Get(),jpeg?PKEY_Image_HorizontalSize:PKEY_Video_FrameWidth,VT_UI4);
    Property h(item.Get(),jpeg?PKEY_Image_VerticalSize:PKEY_Video_FrameHeight,VT_UI4);
    Property p(item.Get(),jpeg?PKEY_Photo_DateTaken:PKEY_Media_Duration,jpeg?VT_FILETIME:VT_UI8);
    const auto width=w.dimension(),height=h.dimension();
    std::string ticks="null",utc="null",local="null",duration="null";
    if(p.state==State::ok && jpeg) {
        const auto time=p.data.filetime;
        SYSTEMTIME inUtc{},inLocal{};
        const auto value=(ULONGLONG(time.dwHighDateTime)<<32)|time.dwLowDateTime;
        ticks="\""+std::to_string(value)+"\"";
        if(value && FileTimeToSystemTime(&time,&inUtc) && SystemTimeToTzSpecificLocalTimeEx(nullptr,&inUtc,&inLocal)) {
            utc=iso(inUtc);
            local=iso(inLocal);
        } else p.state=State::failed;
    } else if(p.state==State::ok) {
        if(!p.data.uhVal.QuadPart)p.state=State::failed;
        else duration=std::to_string(p.data.uhVal.QuadPart);
    }
    Thumbnail t;
    if(fresh)stillMounted(input,path,jpeg,serial);
    try{t.read(item.Get());}
    catch(const Failure& failure){t.stage=failure.stage;t.hr=failure.hr;t.state=errorState(t.hr);}
    if(fresh)stillMounted(input,path,jpeg,serial);
    // An unrelated hard failure must not be hidden behind an absent property.
    State overall=State::ok;
    const char* stage="ok";
    for(auto level:{State::failed,State::no_decoder,State::missing}) {
        if(t.state==level)stage=t.stage;
        else if(p.state==level)stage=jpeg?"date_taken":"duration";
        else if(w.state==level)stage="width";
        else if(h.state==level)stage="height";
        else continue;
        overall=level;break;
    }
    std::printf("{\"status\":\"%s\",\"stage\":\"%s\",\"kind\":\"%s\",\"bytes\":%lu,"
        "\"width\":%lu,\"height\":%lu,\"widthHr\":\"0x%08lX\",\"heightHr\":\"0x%08lX\","
        "\"widthStatus\":\"%s\",\"heightStatus\":\"%s\","
        "\"propertyStatus\":\"%s\",\"propertyHr\":\"0x%08lX\",\"dateTakenFileTime\":%s,"
        "\"dateTakenUtc\":%s,\"dateTakenLocal\":%s,\"duration100ns\":%s,"
        "\"thumbnailStatus\":\"%s\",\"thumbnailStage\":\"%s\",\"thumbnailHr\":\"0x%08lX\","
        "\"thumbnailWidth\":%ld,\"thumbnailHeight\":%ld,"
        "\"meanRgb\":%s,\"centerRgb\":%s,\"quadrantsRgb\":[%s,%s,%s,%s]%s}\n",
        name(overall),stage,jpeg?"jpeg":"mp4",input.bytes,width,height,DWORD(w.hr),DWORD(h.hr),
        name(w.state),name(h.state),name(p.state),DWORD(p.hr),ticks.c_str(),utc.c_str(),local.c_str(),duration.c_str(),
        name(t.state),t.stage,DWORD(t.hr),t.width,t.height,t.all.rgb().c_str(),t.center.rgb().c_str(),
        t.quadrants[0].rgb().c_str(),t.quadrants[1].rgb().c_str(),t.quadrants[2].rgb().c_str(),t.quadrants[3].rgb().c_str(),
        audit.c_str());
    return static_cast<int>(overall);
}

int wmain(int argc,wchar_t** argv) {
    const HRESULT init=CoInitializeEx(nullptr,COINIT_APARTMENTTHREADED|COINIT_DISABLE_OLE1DDE);
    int result=1;
    try {check(init,"com_init");result=probe(argc,argv);}
    catch(const Failure& err) {
        std::printf("{\"status\":\"failed\",\"stage\":\"%s\",\"hr\":\"0x%08lX\"}\n",err.stage,DWORD(err.hr));
    }
    catch(...){std::puts("{\"status\":\"failed\",\"stage\":\"unexpected\"}");}
    if(SUCCEEDED(init))CoUninitialize();
    return result;
}
