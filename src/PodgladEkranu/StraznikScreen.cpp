// Strażnik Pracowni – podgląd ekranu na żywo (prototyp).
//
//   StraznikScreen.exe capture   – na komputerze ucznia (uruchamia agent, konto SYSTEM, sesja przy monitorze):
//                                  Desktop Duplication -> BGRA -> NV12 -> koder H.264 (sprzętowy Intel/NVIDIA/AMD,
//                                  zapasowo programowy Windows) -> pakiety na stdout. Polecenia na stdin.
//   StraznikScreen.exe view "tytuł" – na komputerze nauczyciela (uruchamia konsola): pakiety na stdin ->
//                                  dekoder H.264 -> okno; prośby o klatkę kluczową na stdout.
//
// Pakiet: [u32 długość (big-endian) = 1 + dane][u8 typ][dane]
//   1 VIDEO  : FrameHeader + strumień H.264 (Annex B)
//   4 INFO   : tekst UTF-8 (np. nazwa kodera, błąd)
//   5 STAT   : double RTT sieci w ms (dokłada konsola)
// stdin pomocnika ucznia: bajt 'K' = wymuś klatkę kluczową.
// stdout podglądu: bajt 'K' = poproś o klatkę kluczową.
//
// Kompilacja: build.cmd (MSVC x64).

#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <unknwn.h>
#include <shellapi.h>
#include <windowsx.h>
#include <d3d11.h>
#include <dxgi1_2.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mftransform.h>
#include <mferror.h>
#include <strmif.h>
#include <initguid.h>
#include <codecapi.h>
#include <algorithm>
#include <atomic>
#include <condition_variable>
#include <cstdint>
#include <cstdio>
#include <cstdarg>
#include <functional>
#include <map>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#pragma comment(lib, "d3d11.lib")
#include <d3d10.h>
#pragma comment(lib, "dxgi.lib")
#pragma comment(lib, "mfplat.lib")
#pragma comment(lib, "mfuuid.lib")
#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "user32.lib")
#pragma comment(lib, "gdi32.lib")
#pragma comment(lib, "shell32.lib")
#pragma comment(lib, "oleaut32.lib")
#include <d2d1.h>
#include <dwrite.h>
#pragma comment(lib, "d2d1.lib")
#pragma comment(lib, "dwrite.lib")
#include <wincodec.h>
#include <dwmapi.h>
#pragma comment(lib, "dwmapi.lib")
#include <mfreadwrite.h>
#pragma comment(lib, "mfreadwrite.lib")
#include <shlobj.h>
#include <KnownFolders.h>
#include <commctrl.h>
#pragma comment(lib, "comctl32.lib")
#pragma comment(lib, "windowscodecs.lib")
// Przechwytywanie jednego okna (Windows.Graphics.Capture, Windows 10 1903+)
#define _SILENCE_EXPERIMENTAL_COROUTINE_DEPRECATION_WARNINGS // C++/WinRT z SDK 19041
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>
#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>
#pragma comment(lib, "windowsapp.lib")

template <class T> static void SafeRelease(T*& p) { if (p) { p->Release(); p = nullptr; } }

static double NowMs()
{
    static LARGE_INTEGER freq = [] { LARGE_INTEGER f; QueryPerformanceFrequency(&f); return f; }();
    LARGE_INTEGER t; QueryPerformanceCounter(&t);
    return (double)t.QuadPart * 1000.0 / (double)freq.QuadPart;
}

// Dziennik diagnostyczny: tylko gdy ustawiono zmienną STRAZNIK_SCREEN_DEBUG (plik w %TEMP%).
static void Dbg(const char* fmt, ...)
{
    static bool on = GetEnvironmentVariableA("STRAZNIK_SCREEN_DEBUG", nullptr, 0) > 0;
    if (!on) return;
    static std::mutex lock;
    std::lock_guard<std::mutex> g(lock);
    char path[MAX_PATH]; GetTempPathA(MAX_PATH, path); strcat_s(path, "StraznikScreen-debug.log");
    FILE* f = nullptr;
    if (fopen_s(&f, path, "a") || !f) return;
    fprintf(f, "%10.1f [%5lu] ", NowMs(), GetCurrentThreadId());
    va_list a; va_start(a, fmt); vfprintf(f, fmt, a); va_end(a);
    fputc(10, f);
    fclose(f);
}

#pragma pack(push, 1)
struct FrameHeader
{
    uint32_t width, height, flags;     // flags: 1 = klatka kluczowa
    float captureMs, convertMs, encodeMs;
    uint32_t fps;                       // klatki/s po stronie ucznia (ostatnia sekunda)
    float cpu;                          // zużycie procesora ucznia przez podgląd, % całego procesora
};
#pragma pack(pop)

enum PacketType : uint8_t { PkVideo = 1, PkPing = 2, PkPong = 3, PkInfo = 4, PkStat = 5, PkKeyFrame = 6, PkInput = 7 };

// Zdarzenie myszy/klawiatury od nauczyciela (pakiet PkInput). Współrzędne 0..65535 = cały ekran główny ucznia.
#pragma pack(push, 1)
struct InputEvent
{
    uint8_t kind;    // 1 ruch, 2 przycisk (wheel = 1 lewy, 2 prawy, 3 środkowy, 4 X1, 5 X2), 3 kółko, 4 kółko poziome, 5 klawisz
    uint8_t flags;   // bit 0 = wciśnięty, bit 1 = klawisz rozszerzony
    uint16_t x, y;
    int16_t wheel;
    uint16_t scan, vk;
};
#pragma pack(pop)
enum : uint8_t { InMove = 1, InButton = 2, InWheel = 3, InHWheel = 4, InKey = 5 };

// ---------- Wyjście pakietów (stdout) ----------

static std::mutex g_outLock;
static HANDLE g_out = INVALID_HANDLE_VALUE;

static bool WriteAll(HANDLE h, const void* data, DWORD size)
{
    const BYTE* p = static_cast<const BYTE*>(data);
    while (size)
    {
        DWORD n = 0;
        if (!WriteFile(h, p, size, &n, nullptr) || n == 0) return false;
        p += n; size -= n;
    }
    return true;
}

static bool ReadAll(HANDLE h, void* data, DWORD size)
{
    BYTE* p = static_cast<BYTE*>(data);
    while (size)
    {
        DWORD n = 0;
        if (!ReadFile(h, p, size, &n, nullptr) || n == 0) return false;
        p += n; size -= n;
    }
    return true;
}

// Czyta pakiet [u32 długość][typ][dane]; false = koniec potoku.
// first = pierwszy pakiet z potoku: .NET (Process z przekierowanym wejściem) dopisuje na początku znacznik UTF-8 EF BB BF.
static bool ReadPacket(HANDLE h, uint8_t& type, std::vector<BYTE>& data, bool* first = nullptr)
{
    BYTE head[4];
    if (!ReadAll(h, head, 4)) return false;
    if (first && *first)
    {
        *first = false;
        if (head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF)
        {
            head[0] = head[3];
            if (!ReadAll(h, head + 1, 3)) return false;
        }
    }
    DWORD len = ((DWORD)head[0] << 24) | ((DWORD)head[1] << 16) | ((DWORD)head[2] << 8) | head[3];
    if (len == 0 || len > 1024 * 1024) return false;
    data.resize(len);
    if (!ReadAll(h, data.data(), len)) return false;
    type = data[0];
    data.erase(data.begin());
    return true;
}

static void SendPacket(uint8_t type, const void* a, DWORD na, const void* b = nullptr, DWORD nb = 0)
{
    std::lock_guard<std::mutex> g(g_outLock);
    DWORD len = 1 + na + nb;
    BYTE head[5] = { (BYTE)(len >> 24), (BYTE)(len >> 16), (BYTE)(len >> 8), (BYTE)len, type };
    if (!WriteAll(g_out, head, 5) || (na && !WriteAll(g_out, a, na)) || (nb && !WriteAll(g_out, b, nb)))
        ExitProcess(0); // druga strona zamknęła potok
}

static void SendInfo(const std::string& text) { SendPacket(PkInfo, text.data(), (DWORD)text.size()); }

static std::string Utf8(const std::wstring& w)
{
    if (w.empty()) return {};
    int n = WideCharToMultiByte(CP_UTF8, 0, w.data(), (int)w.size(), nullptr, 0, nullptr, nullptr);
    std::string s(n, '\0');
    WideCharToMultiByte(CP_UTF8, 0, w.data(), (int)w.size(), &s[0], n, nullptr, nullptr);
    return s;
}

static std::wstring Wide(const std::string& s)
{
    if (s.empty()) return {};
    int n = MultiByteToWideChar(CP_UTF8, 0, s.data(), (int)s.size(), nullptr, 0);
    std::wstring w(n, L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s.data(), (int)s.size(), &w[0], n);
    return w;
}

// ---------- Konwersje kolorów (BT.601, zakres ograniczony) ----------

static void ParallelRows(int rows, const std::function<void(int, int)>& work)
{
    const int parts = 4;
    std::thread t[parts - 1];
    int step = (rows + parts - 1) / parts;
    for (int i = 1; i < parts; i++)
    {
        int a = i * step, b = std::min(rows, a + step);
        t[i - 1] = std::thread([&, a, b] { if (a < b) work(a, b); });
    }
    work(0, std::min(rows, step));
    for (auto& x : t) x.join();
}

// BGRA (w x h, pitch) -> NV12 (Y: w x h, UV: w x h/2); w i h parzyste.
static void BgraToNv12(const BYTE* src, int pitch, int w, int h, BYTE* y, BYTE* uv)
{
    ParallelRows(h / 2, [&](int r0, int r1)
    {
        for (int r = r0; r < r1; r++)
        {
            const BYTE* s0 = src + (size_t)(2 * r) * pitch;
            const BYTE* s1 = s0 + pitch;
            BYTE* y0 = y + (size_t)(2 * r) * w;
            BYTE* y1 = y0 + w;
            BYTE* c = uv + (size_t)r * w;
            for (int x = 0; x < w; x += 2)
            {
                int sr = 0, sg = 0, sb = 0;
                const BYTE* px[4] = { s0 + x * 4, s0 + x * 4 + 4, s1 + x * 4, s1 + x * 4 + 4 };
                BYTE* py[4] = { y0 + x, y0 + x + 1, y1 + x, y1 + x + 1 };
                for (int k = 0; k < 4; k++)
                {
                    int b = px[k][0], g = px[k][1], rr = px[k][2];
                    *py[k] = (BYTE)(((66 * rr + 129 * g + 25 * b + 128) >> 8) + 16);
                    sr += rr; sg += g; sb += b;
                }
                sr >>= 2; sg >>= 2; sb >>= 2;
                c[x] = (BYTE)(((-38 * sr - 74 * sg + 112 * sb + 128) >> 8) + 128);
                c[x + 1] = (BYTE)(((112 * sr - 94 * sg - 18 * sb + 128) >> 8) + 128);
            }
        }
    });
}

// ======================================================================
//                          CZĘŚĆ UCZNIA: przechwytywanie
// ======================================================================

struct Capture
{
    ID3D11Device* dev = nullptr;
    ID3D11DeviceContext* ctx = nullptr;
    IDXGIOutputDuplication* dup = nullptr;
    ID3D11Texture2D* staging = nullptr;
    ID3D11Texture2D* mips = nullptr;            // tryb miniatury: zmniejszanie kartą (mipmapy)
    ID3D11ShaderResourceView* mipsView = nullptr;
    int w = 0, h = 0;
    int shift = 0;                              // 0 = pełny obraz, 2 = 1/4 szerokości i wysokości
    LONG originX = 0, originY = 0;              // który monitor: lewy górny róg na pulpicie (0,0 = główny)

    void Release() { SafeRelease(mipsView); SafeRelease(mips); SafeRelease(staging); SafeRelease(dup); SafeRelease(ctx); SafeRelease(dev); }

    // Klatka z pulpitu -> tekstura do odczytu (w trybie miniatury najpierw zmniejszona na karcie).
    void Grab(ID3D11Texture2D* tex)
    {
        if (!shift) { ctx->CopyResource(staging, tex); return; }
        ctx->CopySubresourceRegion(mips, 0, 0, 0, 0, tex, 0, nullptr);
        ctx->GenerateMips(mipsView);
        ctx->CopySubresourceRegion(staging, 0, 0, 0, 0, mips, (UINT)shift, nullptr);
    }

    // Ekran główny (współrzędne 0,0) na karcie, do której jest podłączony.
    bool Init(std::string& error)
    {
        Release();
        HDESK desk = OpenInputDesktop(0, FALSE, GENERIC_ALL); // pulpit ucznia, ekran blokady albo okno UAC
        if (desk) { SetThreadDesktop(desk); CloseDesktop(desk); }

        IDXGIFactory1* factory = nullptr;
        if (FAILED(CreateDXGIFactory1(__uuidof(IDXGIFactory1), (void**)&factory))) { error = "DXGI niedostępne"; return false; }
        IDXGIAdapter1* adapter = nullptr;
        IDXGIOutput1* output = nullptr;
        for (UINT a = 0; !output && factory->EnumAdapters1(a, &adapter) != DXGI_ERROR_NOT_FOUND; a++)
        {
            IDXGIOutput* o = nullptr;
            for (UINT i = 0; adapter->EnumOutputs(i, &o) != DXGI_ERROR_NOT_FOUND; i++)
            {
                DXGI_OUTPUT_DESC d;
                o->GetDesc(&d);
                if (d.AttachedToDesktop && d.DesktopCoordinates.left == originX && d.DesktopCoordinates.top == originY)
                {
                    o->QueryInterface(__uuidof(IDXGIOutput1), (void**)&output);
                    o->Release();
                    break;
                }
                o->Release();
            }
            if (!output) SafeRelease(adapter);
        }
        factory->Release();
        if (!output) { error = originX || originY ? "nie znaleziono wybranego monitora" : "nie znaleziono ekranu głównego"; return false; }

        D3D_FEATURE_LEVEL fl;
        HRESULT hr = D3D11CreateDevice(adapter, D3D_DRIVER_TYPE_UNKNOWN, nullptr, 0, nullptr, 0, D3D11_SDK_VERSION, &dev, &fl, &ctx);
        adapter->Release();
        if (FAILED(hr)) { output->Release(); error = "D3D11CreateDevice"; return false; }

        hr = output->DuplicateOutput(dev, &dup);
        output->Release();
        if (FAILED(hr)) { char b[64]; sprintf_s(b, "DuplicateOutput 0x%08X", (unsigned)hr); error = b; return false; }

        DXGI_OUTDUPL_DESC dd;
        dup->GetDesc(&dd);
        UINT fw = dd.ModeDesc.Width, fh = dd.ModeDesc.Height;
        w = (int)(fw >> shift) & ~1;
        h = (int)(fh >> shift) & ~1;

        D3D11_TEXTURE2D_DESC td = {};
        td.ArraySize = 1; td.Format = DXGI_FORMAT_B8G8R8A8_UNORM; td.SampleDesc.Count = 1;
        if (shift)
        {
            td.Width = fw; td.Height = fh; td.MipLevels = shift + 1;
            td.Usage = D3D11_USAGE_DEFAULT;
            td.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
            td.MiscFlags = D3D11_RESOURCE_MISC_GENERATE_MIPS;
            if (FAILED(dev->CreateTexture2D(&td, nullptr, &mips)) || FAILED(dev->CreateShaderResourceView(mips, nullptr, &mipsView)))
            { error = "tekstura miniatury"; return false; }
            td.BindFlags = 0; td.MiscFlags = 0;
        }
        td.Width = fw >> shift; td.Height = fh >> shift; td.MipLevels = 1;
        td.Usage = D3D11_USAGE_STAGING; td.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        if (FAILED(dev->CreateTexture2D(&td, nullptr, &staging))) { error = "CreateTexture2D"; return false; }
        return true;
    }
};

struct Pointer
{
    bool visible = false;
    int x = 0, y = 0;
    std::vector<BYTE> shape;
    DXGI_OUTDUPL_POINTER_SHAPE_INFO info = {};
};

// Rysuje kursor na kopii ekranu (Desktop Duplication oddaje obraz bez kursora).
static void DrawPointer(BYTE* img, int pitch, int w, int h, const Pointer& p)
{
    if (!p.visible || p.shape.empty()) return;
    const auto& si = p.info;
    int ph = si.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MONOCHROME ? (int)si.Height / 2 : (int)si.Height;
    for (int r = 0; r < ph; r++)
    {
        int yy = p.y + r;
        if (yy < 0 || yy >= h) continue;
        for (int c = 0; c < (int)si.Width; c++)
        {
            int xx = p.x + c;
            if (xx < 0 || xx >= w) continue;
            BYTE* d = img + (size_t)yy * pitch + xx * 4;
            if (si.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MONOCHROME)
            {
                BYTE andBit = (p.shape[r * si.Pitch + c / 8] >> (7 - c % 8)) & 1;
                BYTE xorBit = (p.shape[(r + ph) * si.Pitch + c / 8] >> (7 - c % 8)) & 1;
                for (int k = 0; k < 3; k++)
                {
                    BYTE v = andBit ? d[k] : 0;
                    d[k] = xorBit ? (BYTE)(v ^ 0xFF) : v;
                }
            }
            else
            {
                const BYTE* s = &p.shape[r * si.Pitch + c * 4];
                if (si.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_COLOR)
                {
                    int a = s[3];
                    for (int k = 0; k < 3; k++) d[k] = (BYTE)((s[k] * a + d[k] * (255 - a)) / 255);
                }
                else // MASKED_COLOR: maska 0xFF = XOR, 0 = zastąp
                {
                    for (int k = 0; k < 3; k++) d[k] = s[3] ? (BYTE)(d[k] ^ s[k]) : s[k];
                }
            }
        }
    }
}

// ---------- Koder H.264 (Media Foundation) ----------

struct Encoder
{
    IMFTransform* mft = nullptr;
    IMFMediaEventGenerator* events = nullptr;
    ICodecAPI* api = nullptr;
    bool async = false, providesSamples = false;
    DWORD outSize = 0;
    std::wstring name;
    bool hardware = false;
    std::mutex callLock;

    // Czas wejścia klatki -> (czas przechwycenia, konwersji, start kodowania)
    struct Timing { float capture, convert; double start; };
    std::mutex timingLock;
    std::map<LONGLONG, Timing> timings;

    std::atomic<int> credits{ 0 };
    std::mutex creditLock;
    std::condition_variable creditCv;
    std::function<void(IMFSample*, const Timing&, bool)> onOutput;

    UINT32 bitrate = 12000000, fps = 60;

    bool Init(int w, int h, bool hw, std::string& error)
    {
        MFT_REGISTER_TYPE_INFO in = { MFMediaType_Video, MFVideoFormat_NV12 };
        MFT_REGISTER_TYPE_INFO out = { MFMediaType_Video, MFVideoFormat_H264 };
        IMFActivate** acts = nullptr;
        UINT32 count = 0;
        UINT32 flags = (hw ? MFT_ENUM_FLAG_HARDWARE : MFT_ENUM_FLAG_SYNCMFT) | MFT_ENUM_FLAG_SORTANDFILTER;
        if (FAILED(MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER, flags, &in, &out, &acts, &count)) || count == 0)
        {
            error = hw ? "brak sprzętowego kodera" : "brak kodera programowego";
            return false;
        }
        for (UINT32 i = 0; i < count && !mft; i++)
        {
            if (SUCCEEDED(acts[i]->ActivateObject(IID_PPV_ARGS(&mft))))
            {
                WCHAR* fn = nullptr; UINT32 len = 0;
                if (SUCCEEDED(acts[i]->GetAllocatedString(MFT_FRIENDLY_NAME_Attribute, &fn, &len))) { name = fn; CoTaskMemFree(fn); }
                if (!Configure(w, h, error)) { SafeRelease(mft); SafeRelease(api); SafeRelease(events); }
            }
        }
        for (UINT32 i = 0; i < count; i++) acts[i]->Release();
        CoTaskMemFree(acts);
        if (!mft) { if (error.empty()) error = "koder nie dał się uruchomić"; return false; }
        hardware = hw;
        return true;
    }

    bool Configure(int w, int h, std::string& error)
    {
        IMFAttributes* attrs = nullptr;
        if (SUCCEEDED(mft->GetAttributes(&attrs)))
        {
            UINT32 isAsync = 0;
            if (SUCCEEDED(attrs->GetUINT32(MF_TRANSFORM_ASYNC, &isAsync)) && isAsync)
            {
                async = true;
                attrs->SetUINT32(MF_TRANSFORM_ASYNC_UNLOCK, TRUE);
            }
            attrs->SetUINT32(MF_LOW_LATENCY, TRUE);
            attrs->Release();
        }
        if (async && FAILED(mft->QueryInterface(IID_PPV_ARGS(&events)))) { error = "brak zdarzeń kodera"; return false; }

        DWORD ni = 0, no = 0;
        DWORD inIds[1] = { 0 }, outIds[1] = { 0 };
        mft->GetStreamCount(&ni, &no);
        if (mft->GetStreamIDs(1, inIds, 1, outIds) == S_OK && (inIds[0] != 0 || outIds[0] != 0)) { error = "nietypowe strumienie kodera"; return false; }

        if (SUCCEEDED(mft->QueryInterface(IID_PPV_ARGS(&api))))
        {
            VARIANT v; VariantInit(&v);
            v.vt = VT_BOOL; v.boolVal = VARIANT_TRUE; api->SetValue(&CODECAPI_AVLowLatencyMode, &v);
            v.vt = VT_UI4; v.ulVal = eAVEncCommonRateControlMode_CBR; api->SetValue(&CODECAPI_AVEncCommonRateControlMode, &v);
            v.vt = VT_UI4; v.ulVal = bitrate; api->SetValue(&CODECAPI_AVEncCommonMeanBitRate, &v);
            v.vt = VT_UI4; v.ulVal = 0; api->SetValue(&CODECAPI_AVEncMPVDefaultBPictureCount, &v);
            v.vt = VT_UI4; v.ulVal = 600; api->SetValue(&CODECAPI_AVEncMPVGOPSize, &v);
            v.vt = VT_UI4; v.ulVal = 0; api->SetValue(&CODECAPI_AVEncCommonQualityVsSpeed, &v); // szybkość
        }

        IMFMediaType* t = nullptr;
        MFCreateMediaType(&t);
        t->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
        t->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264);
        t->SetUINT32(MF_MT_AVG_BITRATE, bitrate);
        MFSetAttributeSize(t, MF_MT_FRAME_SIZE, w, h);
        MFSetAttributeRatio(t, MF_MT_FRAME_RATE, fps, 1);
        MFSetAttributeRatio(t, MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
        t->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
        t->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_Main);
        HRESULT hr = mft->SetOutputType(0, t, 0);
        t->Release();
        if (FAILED(hr)) { char b[64]; sprintf_s(b, "SetOutputType 0x%08X", (unsigned)hr); error = b; return false; }

        MFCreateMediaType(&t);
        t->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
        t->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_NV12);
        MFSetAttributeSize(t, MF_MT_FRAME_SIZE, w, h);
        MFSetAttributeRatio(t, MF_MT_FRAME_RATE, fps, 1);
        MFSetAttributeRatio(t, MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
        t->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
        hr = mft->SetInputType(0, t, 0);
        t->Release();
        if (FAILED(hr)) { char b[64]; sprintf_s(b, "SetInputType 0x%08X", (unsigned)hr); error = b; return false; }

        MFT_OUTPUT_STREAM_INFO osi = {};
        mft->GetOutputStreamInfo(0, &osi);
        providesSamples = (osi.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;
        outSize = osi.cbSize ? osi.cbSize : (DWORD)(w * h * 2);

        mft->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
        mft->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
        if (async) std::thread([this] { EventLoop(); }).detach();
        return true;
    }

    void EventLoop()
    {
        for (;;)
        {
            IMFMediaEvent* e = nullptr;
            HRESULT ge = events->GetEvent(0, &e);
            if (FAILED(ge)) { char b[64]; sprintf_s(b, "GetEvent 0x%08X", (unsigned)ge); SendInfo(b); return; }
            MediaEventType type; e->GetType(&type);
            e->Release();
            if (type == METransformNeedInput)
            {
                { std::lock_guard<std::mutex> g(creditLock); credits++; }
                creditCv.notify_one();
            }
            else if (type == METransformHaveOutput) DrainOne();
        }
    }

    // Pobiera jedną gotową próbkę z kodera. false = koder potrzebuje kolejnej klatki.
    bool DrainOne()
    {
        MFT_OUTPUT_DATA_BUFFER ob = {};
        IMFSample* own = nullptr;
        if (!providesSamples)
        {
            IMFMediaBuffer* buf = nullptr;
            MFCreateSample(&own);
            MFCreateMemoryBuffer(outSize, &buf);
            own->AddBuffer(buf);
            buf->Release();
            ob.pSample = own;
        }
        DWORD status = 0;
        HRESULT hr;
        { std::lock_guard<std::mutex> g(callLock); hr = mft->ProcessOutput(0, 1, &ob, &status); }
        if (hr == MF_E_TRANSFORM_STREAM_CHANGE)
        {
            // Koder (np. Intel) potwierdza format wyjściowy – przyjmujemy go i odbieramy dalej.
            if (ob.pEvents) ob.pEvents->Release();
            if (ob.pSample && ob.pSample != own) ob.pSample->Release();
            SafeRelease(own);
            IMFMediaType* t = nullptr;
            {
                std::lock_guard<std::mutex> g(callLock);
                if (SUCCEEDED(mft->GetOutputAvailableType(0, 0, &t))) { mft->SetOutputType(0, t, 0); t->Release(); }
                MFT_OUTPUT_STREAM_INFO osi = {};
                mft->GetOutputStreamInfo(0, &osi);
                providesSamples = (osi.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;
                if (osi.cbSize) outSize = osi.cbSize;
            }
            return async ? true : DrainOne(); // koder asynchroniczny sam zgłosi kolejną gotową próbkę
        }
        if (FAILED(hr) && hr != MF_E_TRANSFORM_NEED_MORE_INPUT) { char b[64]; sprintf_s(b, "ProcessOutput 0x%08X", (unsigned)hr); SendInfo(b); }
        if (SUCCEEDED(hr) && ob.pSample)
        {
            LONGLONG time = 0;
            ob.pSample->GetSampleTime(&time);
            Timing tm = {};
            {
                std::lock_guard<std::mutex> g(timingLock);
                auto it = timings.find(time);
                if (it != timings.end()) { tm = it->second; timings.erase(it); }
                while (timings.size() > 120) timings.erase(timings.begin());
            }
            UINT32 clean = 0;
            ob.pSample->GetUINT32(MFSampleExtension_CleanPoint, &clean);
            onOutput(ob.pSample, tm, clean != 0);
        }
        if (ob.pEvents) ob.pEvents->Release();
        if (ob.pSample && ob.pSample != own) ob.pSample->Release();
        SafeRelease(own);
        return SUCCEEDED(hr);
    }

    void Encode(const BYTE* nv12, DWORD size, LONGLONG time, Timing tm, bool keyframe)
    {
        IMFSample* s = nullptr;
        IMFMediaBuffer* buf = nullptr;
        MFCreateSample(&s);
        MFCreateMemoryBuffer(size, &buf);
        BYTE* p = nullptr;
        buf->Lock(&p, nullptr, nullptr);
        memcpy(p, nv12, size);
        buf->Unlock();
        buf->SetCurrentLength(size);
        s->AddBuffer(buf);
        buf->Release();
        s->SetSampleTime(time);
        s->SetSampleDuration(166667);

        if (async)
        {
            std::unique_lock<std::mutex> lk(creditLock);
            if (!creditCv.wait_for(lk, std::chrono::seconds(2), [this] { return credits > 0; })) { SendInfo("koder nie prosi o klatki"); s->Release(); return; }
            credits--;
        }
        if (keyframe && api)
        {
            VARIANT v; VariantInit(&v); v.vt = VT_UI4; v.ulVal = 1;
            api->SetValue(&CODECAPI_AVEncVideoForceKeyFrame, &v);
        }
        tm.start = NowMs();
        { std::lock_guard<std::mutex> g(timingLock); timings[time] = tm; }
        HRESULT hr;
        { std::lock_guard<std::mutex> g(callLock); hr = mft->ProcessInput(0, s, 0); }
        s->Release();
        if (FAILED(hr)) { char b[64]; sprintf_s(b, "ProcessInput 0x%08X", (unsigned)hr); SendInfo(b); return; }
        if (async) return;
        while (DrainOne()) {} // koder synchroniczny: od razu odbieramy wynik
    }
};

// ---------- Sterowanie: wstrzykiwanie myszy i klawiatury u ucznia ----------

struct Injector
{
    HDESK desk = nullptr;
    double lastSync = 0;
    std::vector<std::pair<uint16_t, bool>> keysDown; // (scan, rozszerzony) – do puszczenia przy rozłączeniu
    DWORD buttonsDown = 0;

    // Wątek musi być na pulpicie, który właśnie przyjmuje wejście (pulpit ucznia, ekran blokady, okno UAC).
    void SyncDesktop(bool force)
    {
        double now = NowMs();
        if (!force && now - lastSync < 500) return;
        lastSync = now;
        HDESK in = OpenInputDesktop(0, FALSE, GENERIC_ALL);
        if (!in) return;
        wchar_t a[64] = {}, b[64] = {};
        GetUserObjectInformationW(in, UOI_NAME, a, sizeof(a), nullptr);
        if (desk) GetUserObjectInformationW(desk, UOI_NAME, b, sizeof(b), nullptr);
        if (desk && wcscmp(a, b) == 0) { CloseDesktop(in); return; }
        if (SetThreadDesktop(in)) { if (desk) CloseDesktop(desk); desk = in; }
        else CloseDesktop(in);
    }

    void Send(INPUT* in, UINT n)
    {
        SyncDesktop(false);
        if (SendInput(n, in, sizeof(INPUT)) != n) { SyncDesktop(true); SendInput(n, in, sizeof(INPUT)); }
    }

    static INPUT Mouse(DWORD flags, int x, int y, DWORD data = 0)
    {
        INPUT i = {};
        i.type = INPUT_MOUSE;
        i.mi.dx = x; i.mi.dy = y;
        i.mi.dwFlags = flags | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_MOVE;
        i.mi.mouseData = data;
        return i;
    }

    void Key(uint16_t scan, uint16_t vk, bool ext, bool down)
    {
        INPUT i = {};
        i.type = INPUT_KEYBOARD;
        if (scan) { i.ki.wScan = scan; i.ki.dwFlags = KEYEVENTF_SCANCODE; }
        else i.ki.wVk = vk;
        if (ext) i.ki.dwFlags |= KEYEVENTF_EXTENDEDKEY;
        if (!down) i.ki.dwFlags |= KEYEVENTF_KEYUP;
        Send(&i, 1);
    }

    void Apply(const InputEvent& e)
    {
        bool down = (e.flags & 1) != 0;
        switch (e.kind)
        {
        case InMove: { INPUT i = Mouse(0, e.x, e.y); Send(&i, 1); break; }
        case InButton:
        {
            static const DWORD dn[] = { 0, MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_XDOWN, MOUSEEVENTF_XDOWN };
            static const DWORD up[] = { 0, MOUSEEVENTF_LEFTUP, MOUSEEVENTF_RIGHTUP, MOUSEEVENTF_MIDDLEUP, MOUSEEVENTF_XUP, MOUSEEVENTF_XUP };
            int b = e.wheel;
            if (b < 1 || b > 5) break;
            INPUT i = Mouse(down ? dn[b] : up[b], e.x, e.y, b == 4 ? XBUTTON1 : b == 5 ? XBUTTON2 : 0);
            Send(&i, 1);
            if (down) buttonsDown |= 1u << b; else buttonsDown &= ~(1u << b);
            break;
        }
        case InWheel: case InHWheel:
        {
            INPUT i = Mouse(e.kind == InWheel ? MOUSEEVENTF_WHEEL : MOUSEEVENTF_HWHEEL, e.x, e.y, (DWORD)(int)e.wheel);
            Send(&i, 1);
            break;
        }
        case InKey:
        {
            bool ext = (e.flags & 2) != 0;
            Key(e.scan, e.vk, ext, down);
            auto k = std::make_pair(e.scan, ext);
            auto it = std::find(keysDown.begin(), keysDown.end(), k);
            if (down && it == keysDown.end() && e.scan) keysDown.push_back(k);
            if (!down && it != keysDown.end()) keysDown.erase(it);
            break;
        }
        }
    }

    // Połączenie zerwane w trakcie – nie zostawiamy u ucznia wciśniętego Ctrl ani przycisku myszy.
    void ReleaseAll()
    {
        for (auto& k : keysDown) Key(k.first, 0, k.second, false);
        keysDown.clear();
        static const DWORD up[] = { 0, MOUSEEVENTF_LEFTUP, MOUSEEVENTF_RIGHTUP, MOUSEEVENTF_MIDDLEUP, MOUSEEVENTF_XUP, MOUSEEVENTF_XUP };
        for (int b = 1; b <= 5; b++)
            if (buttonsDown & (1u << b))
            {
                INPUT i = {};
                i.type = INPUT_MOUSE;
                i.mi.dwFlags = up[b];
                i.mi.mouseData = b == 4 ? XBUTTON1 : b == 5 ? XBUTTON2 : 0;
                Send(&i, 1);
            }
        buttonsDown = 0;
    }
};

static std::atomic<bool> g_forceKey{ true };

static int RunCapture(bool preferHardware, bool thumb, LONG originX = 0, LONG originY = 0)
{
    g_out = GetStdHandle(STD_OUTPUT_HANDLE);
    HANDLE in = GetStdHandle(STD_INPUT_HANDLE);
    std::thread([in]
    {
        Injector inj;
        uint8_t type;
        std::vector<BYTE> data;
        bool first = true;
        while (ReadPacket(in, type, data, &first))
        {
            if (type == PkKeyFrame) g_forceKey = true;
            else if (type == PkInput && data.size() >= sizeof(InputEvent))
                inj.Apply(*reinterpret_cast<const InputEvent*>(data.data()));
        }
        inj.ReleaseAll();
        ExitProcess(0); // agent zamknął połączenie
    }).detach();

    CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    MFStartup(MF_VERSION, MFSTARTUP_LITE);
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_ABOVE_NORMAL);

    Capture cap;
    cap.shift = thumb ? 2 : 0; // miniatura: 1920x1080 -> 480x270
    cap.originX = originX; cap.originY = originY;
    std::string error;
    while (!cap.Init(error)) { SendInfo("Przechwytywanie: " + error); Sleep(1000); }

    auto newEncoder = [thumb]
    {
        auto e = std::make_unique<Encoder>();
        if (thumb) { e->bitrate = 400000; e->fps = 10; }
        return e;
    };
    auto encPtr = newEncoder();
    std::string hwError;
    if (GetEnvironmentVariableA("STRAZNIK_SCREEN_SW", nullptr, 0) > 0) preferHardware = false; // do porównań
    if (!preferHardware || !encPtr->Init(cap.w, cap.h, true, hwError))
    {
        std::string swError;
        encPtr = newEncoder();
        if (!encPtr->Init(cap.w, cap.h, false, swError)) { SendInfo("Koder H.264 niedostępny: " + hwError + "; " + swError); return 1; }
    }
    Encoder& enc = *encPtr;
    SendInfo(Utf8(L"koder: " + enc.name) + (enc.hardware ? u8" (sprzętowy)" : u8" (programowy)"));

    int w = cap.w, h = cap.h;
    std::atomic<uint32_t> fpsNow{ 0 };
    std::atomic<float> cpuNow{ 0 };
    SYSTEM_INFO si; GetSystemInfo(&si);
    auto cpuTime = [] { FILETIME c, e, k, u; GetProcessTimes(GetCurrentProcess(), &c, &e, &k, &u);
        return (double)(((ULONGLONG)k.dwHighDateTime << 32 | k.dwLowDateTime) + ((ULONGLONG)u.dwHighDateTime << 32 | u.dwLowDateTime)) / 1e4; };
    double cpuLast = cpuTime();
    uint32_t framesThisSecond = 0;
    double secondStart = NowMs();

    enc.onOutput = [&](IMFSample* s, const Encoder::Timing& tm, bool key)
    {
        IMFMediaBuffer* buf = nullptr;
        if (FAILED(s->ConvertToContiguousBuffer(&buf))) return;
        BYTE* p = nullptr; DWORD len = 0;
        buf->Lock(&p, nullptr, &len);
        Dbg("encoded %lu bytes key=%d", len, key ? 1 : 0);
        FrameHeader fh = { (uint32_t)w, (uint32_t)h, key ? 1u : 0u, tm.capture, tm.convert,
                           tm.start > 0 ? (float)(NowMs() - tm.start) : 0.f, fpsNow.load(), cpuNow.load() };
        SendPacket(PkVideo, &fh, sizeof(fh), p, len);
        buf->Unlock();
        buf->Release();
    };

    std::vector<BYTE> frame((size_t)w * h * 4), nv12((size_t)w * h * 3 / 2);
    Pointer ptr;
    bool haveFrame = false;
    LONGLONG t0 = 0;
    // Miniatura: najwyżej 10 klatek/s; zmiana między klatkami czeka i trafia do najbliższej.
    const double minInterval = thumb ? 100 : 0;
    double lastEncode = 0;
    bool pending = false;

    for (;;)
    {
        DXGI_OUTDUPL_FRAME_INFO fi;
        IDXGIResource* res = nullptr;
        double a = NowMs();
        UINT wait = pending ? (UINT)std::max(1.0, minInterval - (a - lastEncode)) : 250;
        HRESULT hr = cap.dup->AcquireNextFrame(wait, &fi, &res);
        if (hr == DXGI_ERROR_WAIT_TIMEOUT)
        {
            if (g_forceKey && haveFrame) { /* ekran stoi, a podgląd prosi o klatkę kluczową – kodujemy ostatni obraz */ }
            else if (pending && NowMs() - lastEncode >= minInterval) { /* zaległa zmiana z miniatury */ }
            else continue;
        }
        else if (FAILED(hr))
        {
            // Zmiana pulpitu (UAC, ekran blokady), zmiana rozdzielczości – tworzymy przechwytywanie od nowa.
            Sleep(50);
            while (!cap.Init(error)) Sleep(500);
            if (cap.w != w || cap.h != h) { SendInfo("Zmieniono rozdzielczość ekranu – otwórz podgląd ponownie."); return 0; }
            g_forceKey = true;
            continue;
        }

        double capStart = a;
        if (res)
        {
            if (fi.LastPresentTime.QuadPart != 0)
            {
                ID3D11Texture2D* tex = nullptr;
                res->QueryInterface(IID_PPV_ARGS(&tex));
                capStart = NowMs();
                cap.Grab(tex);
                D3D11_MAPPED_SUBRESOURCE m;
                if (SUCCEEDED(cap.ctx->Map(cap.staging, 0, D3D11_MAP_READ, 0, &m)))
                {
                    for (int r = 0; r < h; r++)
                        memcpy(&frame[(size_t)r * w * 4], (BYTE*)m.pData + (size_t)r * m.RowPitch, (size_t)w * 4);
                    cap.ctx->Unmap(cap.staging, 0);
                    haveFrame = true;
                }
                tex->Release();
            }
            if (fi.LastMouseUpdateTime.QuadPart != 0)
            {
                ptr.visible = fi.PointerPosition.Visible != 0;
                ptr.x = fi.PointerPosition.Position.x;
                ptr.y = fi.PointerPosition.Position.y;
            }
            if (fi.PointerShapeBufferSize > 0)
            {
                ptr.shape.resize(fi.PointerShapeBufferSize);
                UINT need = 0;
                if (FAILED(cap.dup->GetFramePointerShape(fi.PointerShapeBufferSize, ptr.shape.data(), &need, &ptr.info))) ptr.shape.clear();
            }
            res->Release();
            cap.dup->ReleaseFrame();
            if (fi.LastPresentTime.QuadPart == 0 && fi.LastMouseUpdateTime.QuadPart == 0 && !g_forceKey && !pending) continue;
        }
        if (!haveFrame) continue;
        if (thumb && hr == S_OK && fi.LastPresentTime.QuadPart == 0 && !g_forceKey && !pending) continue; // sam ruch myszy – miniatura jest bez kursora
        if (minInterval > 0 && !g_forceKey && NowMs() - lastEncode < minInterval) { pending = true; continue; }
        pending = false;
        lastEncode = NowMs();
        float captureMs = (float)(NowMs() - capStart);

        // Kursor rysujemy na chwilę (zapamiętując piksele pod nim), konwertujemy, przywracamy.
        double c0 = NowMs();
        std::vector<BYTE> saved;
        int cw = 0, ch = 0, cx = 0, cy = 0;
        if (!thumb && ptr.visible && !ptr.shape.empty())
        {
            cx = std::max(0, ptr.x); cy = std::max(0, ptr.y);
            cw = std::min((int)ptr.info.Width, w - cx);
            int sh = ptr.info.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MONOCHROME ? (int)ptr.info.Height / 2 : (int)ptr.info.Height;
            ch = std::min(sh, h - cy);
            if (cw > 0 && ch > 0)
            {
                saved.resize((size_t)cw * ch * 4);
                for (int r = 0; r < ch; r++) memcpy(&saved[(size_t)r * cw * 4], &frame[((size_t)(cy + r) * w + cx) * 4], (size_t)cw * 4);
            }
            DrawPointer(frame.data(), w * 4, w, h, ptr);
        }
        BgraToNv12(frame.data(), w * 4, w, h, nv12.data(), nv12.data() + (size_t)w * h);
        for (int r = 0; r < ch && cw > 0; r++) memcpy(&frame[((size_t)(cy + r) * w + cx) * 4], &saved[(size_t)r * cw * 4], (size_t)cw * 4);
        float convertMs = (float)(NowMs() - c0);

        framesThisSecond++;
        if (NowMs() - secondStart >= 1000)
        {
            double now = NowMs(), cpu = cpuTime();
            cpuNow = (float)((cpu - cpuLast) / (now - secondStart) / si.dwNumberOfProcessors * 100);
            cpuLast = cpu;
            fpsNow = framesThisSecond; framesThisSecond = 0; secondStart = now;
        }

        bool key = g_forceKey.exchange(false);
        t0 += 166667;
        enc.Encode(nv12.data(), (DWORD)nv12.size(), t0, { captureMs, convertMs, 0 }, key);
    }
}

// ---------- Prezentacja jednego okna (Windows.Graphics.Capture) ----------
//
// Okno jest przechwytywane nawet wtedy, gdy coś je zasłania. Karta graficzna skaluje je (z zachowaniem proporcji,
// czarne pasy) do stałego obrazu 1920x1080, więc zmiana rozmiaru okna nie wymaga nowego kodera.

namespace wgc = winrt::Windows::Graphics::Capture;
namespace wd3d = winrt::Windows::Graphics::DirectX::Direct3D11;

struct WindowCapture
{
    // Rozmiar obrazu wynikowego. 0 = taki jak pierwsza klatka okna (zrzut i nagranie podglądu), z ograniczeniem
    // do maxW (większe okno jest zmniejszane z zachowaniem proporcji).
    int W = 1920, H = 1080, maxW = 1920;
    ID3D11Device* dev = nullptr;
    ID3D11DeviceContext* ctx = nullptr;
    ID3D11VideoDevice* vdev = nullptr;
    ID3D11VideoContext* vctx = nullptr;
    ID3D11VideoProcessorEnumerator* venum = nullptr;
    ID3D11VideoProcessor* vp = nullptr;
    ID3D11Texture2D* src = nullptr;      // kopia klatki okna (rozmiar puli)
    ID3D11VideoProcessorInputView* srcView = nullptr;
    ID3D11Texture2D* out = nullptr;      // obraz 1920x1080
    ID3D11VideoProcessorOutputView* outView = nullptr;
    ID3D11Texture2D* staging = nullptr;
    int srcW = 0, srcH = 0;

    wd3d::IDirect3DDevice rtDevice{ nullptr };
    wgc::GraphicsCaptureItem item{ nullptr };
    wgc::Direct3D11CaptureFramePool pool{ nullptr };
    wgc::GraphicsCaptureSession session{ nullptr };
    winrt::Windows::Graphics::SizeInt32 poolSize{};
    HANDLE frameEvent = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    std::atomic<bool> closed{ false };

    ~WindowCapture()
    {
        try { if (session) session.Close(); if (pool) pool.Close(); } catch (...) {}
        SafeRelease(srcView); SafeRelease(outView); SafeRelease(vp); SafeRelease(venum); SafeRelease(src);
        SafeRelease(staging); SafeRelease(out); SafeRelease(vctx); SafeRelease(vdev); SafeRelease(ctx); SafeRelease(dev);
        CloseHandle(frameEvent);
    }

    // Tekstury obrazu wynikowego W x H (przy W = 0 – dopiero przy pierwszej klatce).
    bool CreateOutput()
    {
        D3D11_TEXTURE2D_DESC td = {};
        td.Width = W; td.Height = H; td.MipLevels = 1; td.ArraySize = 1; td.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        td.SampleDesc.Count = 1; td.Usage = D3D11_USAGE_DEFAULT; td.BindFlags = D3D11_BIND_RENDER_TARGET;
        if (FAILED(dev->CreateTexture2D(&td, nullptr, &out))) return false;
        td.BindFlags = 0; td.Usage = D3D11_USAGE_STAGING; td.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        return SUCCEEDED(dev->CreateTexture2D(&td, nullptr, &staging));
    }

    bool Init(HWND hwnd, std::string& error, bool cursor = true)
    {
        D3D_FEATURE_LEVEL fl;
        if (FAILED(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                                     nullptr, 0, D3D11_SDK_VERSION, &dev, &fl, &ctx)))
        { error = "D3D11CreateDevice"; return false; }
        if (FAILED(dev->QueryInterface(IID_PPV_ARGS(&vdev))) || FAILED(ctx->QueryInterface(IID_PPV_ARGS(&vctx))))
        { error = "procesor wideo niedostępny"; return false; }
        if (W > 0 && !CreateOutput()) { error = "tekstura obrazu"; return false; }

        try
        {
            IDXGIDevice* dxgi = nullptr;
            dev->QueryInterface(IID_PPV_ARGS(&dxgi));
            winrt::com_ptr<::IInspectable> insp;
            HRESULT hr = CreateDirect3D11DeviceFromDXGIDevice(dxgi, insp.put());
            dxgi->Release();
            winrt::check_hresult(hr);
            rtDevice = insp.as<wd3d::IDirect3DDevice>();

            auto interop = winrt::get_activation_factory<wgc::GraphicsCaptureItem, IGraphicsCaptureItemInterop>();
            winrt::check_hresult(interop->CreateForWindow(hwnd, winrt::guid_of<wgc::GraphicsCaptureItem>(),
                                                          winrt::put_abi(item)));
            poolSize = item.Size();
            pool = wgc::Direct3D11CaptureFramePool::CreateFreeThreaded(rtDevice,
                winrt::Windows::Graphics::DirectX::DirectXPixelFormat::B8G8R8A8UIntNormalized, 2, poolSize);
            pool.FrameArrived([this](auto&&, auto&&) { SetEvent(frameEvent); });
            item.Closed([this](auto&&, auto&&) { closed = true; SetEvent(frameEvent); });
            session = pool.CreateCaptureSession(item);
            session.IsCursorCaptureEnabled(cursor);
            session.StartCapture();
        }
        catch (const winrt::hresult_error& e)
        {
            char b[96]; sprintf_s(b, "przechwytywanie okna niedostępne (0x%08X)", (unsigned)e.code());
            error = b;
            return false;
        }
        return true;
    }

    // Procesor wideo dla bieżącego rozmiaru okna (tworzony od nowa, gdy okno zmieni rozmiar).
    bool Prepare(int w, int h)
    {
        if (vp && w == srcW && h == srcH) return true;
        SafeRelease(srcView); SafeRelease(outView); SafeRelease(vp); SafeRelease(venum); SafeRelease(src);
        srcW = w; srcH = h;
        D3D11_TEXTURE2D_DESC td = {};
        td.Width = (UINT)w; td.Height = (UINT)h; td.MipLevels = 1; td.ArraySize = 1; td.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        td.SampleDesc.Count = 1; td.Usage = D3D11_USAGE_DEFAULT; td.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
        if (FAILED(dev->CreateTexture2D(&td, nullptr, &src))) return false;

        D3D11_VIDEO_PROCESSOR_CONTENT_DESC cd = {};
        cd.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
        cd.InputWidth = (UINT)w; cd.InputHeight = (UINT)h; cd.OutputWidth = W; cd.OutputHeight = H;
        cd.InputFrameRate = { 60, 1 }; cd.OutputFrameRate = { 60, 1 };
        cd.Usage = D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;
        if (FAILED(vdev->CreateVideoProcessorEnumerator(&cd, &venum))) return false;
        if (FAILED(vdev->CreateVideoProcessor(venum, 0, &vp))) return false;
        D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC iv = {};
        iv.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
        if (FAILED(vdev->CreateVideoProcessorInputView(src, venum, &iv, &srcView))) return false;
        D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC ov = {};
        ov.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
        if (FAILED(vdev->CreateVideoProcessorOutputView(out, venum, &ov, &outView))) return false;

        // Proporcje okna zachowane, reszta czarna.
        double sc = std::min((double)W / w, (double)H / h);
        int dw = std::max(2, (int)(w * sc)), dh = std::max(2, (int)(h * sc));
        RECT dst = { (W - dw) / 2, (H - dh) / 2, (W - dw) / 2 + dw, (H - dh) / 2 + dh };
        RECT srcRect = { 0, 0, w, h };
        D3D11_VIDEO_COLOR black = {}; black.RGBA.A = 1;
        vctx->VideoProcessorSetOutputBackgroundColor(vp, FALSE, &black);
        vctx->VideoProcessorSetStreamFrameFormat(vp, 0, D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);
        vctx->VideoProcessorSetStreamSourceRect(vp, 0, TRUE, &srcRect);
        vctx->VideoProcessorSetStreamDestRect(vp, 0, TRUE, &dst);
        return true;
    }

    // Najnowsza klatka okna -> obraz BGRA 1920x1080 w pamięci. false = nie było nowej klatki.
    bool Next(std::vector<BYTE>& frame, std::string& error)
    {
        wgc::Direct3D11CaptureFrame f{ nullptr };
        for (auto n = pool.TryGetNextFrame(); n; n = pool.TryGetNextFrame()) { if (f) f.Close(); f = n; } // tylko najnowsza
        if (!f) return false;
        auto size = f.ContentSize();
        if (size.Width != poolSize.Width || size.Height != poolSize.Height)
        {
            poolSize = size; // okno zmieniło rozmiar – następne klatki w nowym rozmiarze
            pool.Recreate(rtDevice, winrt::Windows::Graphics::DirectX::DirectXPixelFormat::B8G8R8A8UIntNormalized, 2, size);
        }
        auto access = f.Surface().as<::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess>();
        winrt::com_ptr<ID3D11Texture2D> tex;
        winrt::check_hresult(access->GetInterface(IID_PPV_ARGS(tex.put())));
        D3D11_TEXTURE2D_DESC d;
        tex->GetDesc(&d);
        int w = std::min((int)d.Width, (int)size.Width) & ~1, h = std::min((int)d.Height, (int)size.Height) & ~1;
        if (w < 2 || h < 2) { f.Close(); return false; } // okno zminimalizowane
        if (W == 0)
        {
            double k = w > maxW ? (double)maxW / w : 1.0;
            W = (int)(w * k) & ~1; H = (int)(h * k) & ~1;
            frame.resize((size_t)W * H * 4);
            if (!CreateOutput()) { f.Close(); error = "tekstura obrazu"; return false; }
        }
        if (!Prepare(w, h)) { f.Close(); error = "skalowanie obrazu okna niedostępne"; return false; }
        D3D11_BOX box = { 0, 0, 0, (UINT)w, (UINT)h, 1 };
        ctx->CopySubresourceRegion(src, 0, 0, 0, 0, tex.get(), 0, &box);
        f.Close();

        D3D11_VIDEO_PROCESSOR_STREAM st = {};
        st.Enable = TRUE;
        st.pInputSurface = srcView;
        if (FAILED(vctx->VideoProcessorBlt(vp, outView, 0, 1, &st))) { error = "skalowanie obrazu okna"; return false; }
        ctx->CopyResource(staging, out);
        D3D11_MAPPED_SUBRESOURCE m;
        if (FAILED(ctx->Map(staging, 0, D3D11_MAP_READ, 0, &m))) return false;
        for (int r = 0; r < H; r++) memcpy(&frame[(size_t)r * W * 4], (BYTE*)m.pData + (size_t)r * m.RowPitch, (size_t)W * 4);
        ctx->Unmap(staging, 0);
        return true;
    }
};

static int RunWindowCapture(HWND hwnd)
{
    g_out = GetStdHandle(STD_OUTPUT_HANDLE);
    HANDLE in = GetStdHandle(STD_INPUT_HANDLE);
    std::thread([in]
    {
        uint8_t type;
        std::vector<BYTE> data;
        bool first = true;
        while (ReadPacket(in, type, data, &first)) if (type == PkKeyFrame) g_forceKey = true;
        ExitProcess(0); // konsola zakończyła pokaz
    }).detach();

    winrt::init_apartment(winrt::apartment_type::multi_threaded);
    MFStartup(MF_VERSION, MFSTARTUP_LITE);
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_ABOVE_NORMAL);

    if (!IsWindow(hwnd)) { SendInfo(u8"Wybrane okno już nie istnieje."); return 1; }
    WindowCapture cap;
    std::string error;
    if (!cap.Init(hwnd, error)) { SendInfo("Przechwytywanie okna: " + error); return 1; }
    const int w = cap.W, h = cap.H;

    Encoder enc;
    std::string swError;
    if (!enc.Init(w, h, false, swError)) { SendInfo(u8"Koder H.264 niedostępny: " + swError); return 1; }
    SendInfo(Utf8(L"koder: " + enc.name) + u8" (programowy)");
    enc.onOutput = [&](IMFSample* s, const Encoder::Timing& tm, bool key)
    {
        IMFMediaBuffer* buf = nullptr;
        if (FAILED(s->ConvertToContiguousBuffer(&buf))) return;
        BYTE* p = nullptr; DWORD len = 0;
        buf->Lock(&p, nullptr, &len);
        FrameHeader fh = { (uint32_t)w, (uint32_t)h, key ? 1u : 0u, tm.capture, tm.convert,
                           tm.start > 0 ? (float)(NowMs() - tm.start) : 0.f, 0, 0 };
        SendPacket(PkVideo, &fh, sizeof(fh), p, len);
        buf->Unlock();
        buf->Release();
    };

    std::vector<BYTE> frame((size_t)w * h * 4), nv12((size_t)w * h * 3 / 2);
    bool haveFrame = false;
    LONGLONG t0 = 0;
    for (;;)
    {
        DWORD r = WaitForSingleObject(cap.frameEvent, 250);
        if (cap.closed) { SendInfo(u8"Prezentowane okno zostało zamknięte."); return 0; }
        bool got = false;
        if (r == WAIT_OBJECT_0)
        {
            double a = NowMs();
            try { got = cap.Next(frame, error); }
            catch (const winrt::hresult_error&) { got = false; }
            if (!error.empty()) { SendInfo(error); return 1; }
            if (got) haveFrame = true;
            (void)a;
        }
        if (!haveFrame) continue;
        if (!got && !g_forceKey) continue; // okno się nie zmieniło
        double c0 = NowMs();
        BgraToNv12(frame.data(), w * 4, w, h, nv12.data(), nv12.data() + (size_t)w * h);
        float convertMs = (float)(NowMs() - c0);
        bool key = g_forceKey.exchange(false);
        t0 += 166667;
        enc.Encode(nv12.data(), (DWORD)nv12.size(), t0, { 0, convertMs, 0 }, key);
    }
}

// ======================================================================
//                       CZĘŚĆ NAUCZYCIELA: podgląd
// ======================================================================

// ---------- Dekoder H.264 (Media Foundation, małe opóźnienie) ----------
// Z urządzeniem Direct3D 11 dekoduje na karcie graficznej (DXVA): klatka zostaje w pamięci karty, bez kopiowania
// przez procesor. Bez niego, albo gdy karta nie umie – dekodowanie programowe jak dotąd.

struct H264Decoder
{
    IMFTransform* dec = nullptr;
    IMFDXGIDeviceManager* mgr = nullptr;
    int w = 0, h = 0, planeH = 0;
    bool outputSet = false;
    bool hw = false;            // dekodowanie na karcie graficznej
    bool hwBroken = false;      // karta zawiodła w trakcie – trzeba przejść na programowe
    bool provides = false;      // dekoder sam daje próbki wyjściowe (tryb sprzętowy)
    DWORD outSize = 0;

    void Release() { SafeRelease(dec); SafeRelease(mgr); outputSet = false; hw = false; hwBroken = false; provides = false; }

    bool Init(int width, int height, ID3D11Device* device = nullptr)
    {
        Release();
        w = width; h = height; planeH = height;
        MFT_REGISTER_TYPE_INFO in = { MFMediaType_Video, MFVideoFormat_H264 };
        MFT_REGISTER_TYPE_INFO out = { MFMediaType_Video, MFVideoFormat_NV12 };
        IMFActivate** acts = nullptr;
        UINT32 count = 0;
        if (FAILED(MFTEnumEx(MFT_CATEGORY_VIDEO_DECODER, MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_SORTANDFILTER, &in, &out, &acts, &count)) || !count)
            return false;
        acts[0]->ActivateObject(IID_PPV_ARGS(&dec));
        for (UINT32 i = 0; i < count; i++) acts[i]->Release();
        CoTaskMemFree(acts);
        if (!dec) return false;

        ICodecAPI* api = nullptr;
        if (SUCCEEDED(dec->QueryInterface(IID_PPV_ARGS(&api))))
        {
            VARIANT v; VariantInit(&v); v.vt = VT_UI4; v.ulVal = TRUE;
            api->SetValue(&CODECAPI_AVLowLatencyMode, &v);
            api->Release();
        }
        IMFAttributes* attrs = nullptr;
        if (SUCCEEDED(dec->GetAttributes(&attrs)))
        {
            attrs->SetUINT32(MF_LOW_LATENCY, TRUE);
            UINT32 aware = 0;
            UINT token = 0;
            if (device && SUCCEEDED(attrs->GetUINT32(MF_SA_D3D11_AWARE, &aware)) && aware &&
                SUCCEEDED(MFCreateDXGIDeviceManager(&token, &mgr)) && SUCCEEDED(mgr->ResetDevice(device, token)) &&
                SUCCEEDED(dec->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, (ULONG_PTR)mgr)))
                hw = true;
            else
                SafeRelease(mgr);
            attrs->Release();
        }

        IMFMediaType* t = nullptr;
        MFCreateMediaType(&t);
        t->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
        t->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264);
        MFSetAttributeSize(t, MF_MT_FRAME_SIZE, w, h);
        t->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
        HRESULT hr = dec->SetInputType(0, t, 0);
        t->Release();
        if (FAILED(hr) && hw)
        {
            // Karta nie przyjmuje tego strumienia – od nowa, programowo.
            return Init(width, height, nullptr);
        }
        if (FAILED(hr)) { Release(); return false; }
        dec->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
        dec->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
        return true;
    }

    bool SetOutput()
    {
        for (DWORD i = 0;; i++)
        {
            IMFMediaType* t = nullptr;
            if (FAILED(dec->GetOutputAvailableType(0, i, &t))) return false;
            GUID sub; t->GetGUID(MF_MT_SUBTYPE, &sub);
            if (sub == MFVideoFormat_NV12)
            {
                HRESULT hr = dec->SetOutputType(0, t, 0);
                UINT32 ow = 0, oh = 0;
                MFGetAttributeSize(t, MF_MT_FRAME_SIZE, &ow, &oh);
                planeH = (int)oh;
                t->Release();
                MFT_OUTPUT_STREAM_INFO osi = {};
                dec->GetOutputStreamInfo(0, &osi);
                outSize = osi.cbSize;
                provides = (osi.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;
                outputSet = SUCCEEDED(hr);
                return outputSet;
            }
            t->Release();
        }
    }

    // Dekoduje jedną porcję; dla każdej gotowej klatki NV12: onFrame(scan, pitch, wysokość płaszczyzny Y) w trybie
    // programowym albo onTexture(tekstura, podzasób) w sprzętowym. false = dekoder odrzucił dane (poprosić o klatkę kluczową).
    bool Decode(const BYTE* data, DWORD size, const std::function<void(const BYTE*, LONG, int)>& onFrame,
                const std::function<void(ID3D11Texture2D*, UINT)>& onTexture = nullptr)
    {
        IMFSample* s = nullptr; IMFMediaBuffer* buf = nullptr;
        MFCreateSample(&s);
        MFCreateMemoryBuffer(size, &buf);
        BYTE* p = nullptr; buf->Lock(&p, nullptr, nullptr); memcpy(p, data, size); buf->Unlock();
        buf->SetCurrentLength(size);
        s->AddBuffer(buf); buf->Release();
        HRESULT hr = dec->ProcessInput(0, s, 0);
        s->Release();
        Dbg("ProcessInput 0x%08X", (unsigned)hr);
        if (FAILED(hr)) return false;

        for (;;)
        {
            if (!outputSet && !SetOutput()) return true;
            MFT_OUTPUT_DATA_BUFFER ob = {};
            IMFSample* os = nullptr;
            if (!provides)
            {
                IMFMediaBuffer* ob1 = nullptr;
                MFCreateSample(&os);
                MFCreateMemoryBuffer(outSize ? outSize : (DWORD)(w * planeH * 3 / 2), &ob1);
                os->AddBuffer(ob1); ob1->Release();
                ob.pSample = os;
            }
            DWORD status = 0;
            hr = dec->ProcessOutput(0, 1, &ob, &status);
            if (ob.pEvents) ob.pEvents->Release();
            if (provides) os = ob.pSample; // próbkę dał dekoder
            Dbg("ProcessOutput 0x%08X", (unsigned)hr);
            if (hr == MF_E_TRANSFORM_STREAM_CHANGE) { SafeRelease(os); outputSet = false; continue; }
            if (FAILED(hr) || !os)
            {
                SafeRelease(os);
                if (hw && hr != MF_E_TRANSFORM_NEED_MORE_INPUT) hwBroken = true;
                return true;
            }

            IMFMediaBuffer* mb = nullptr;
            os->GetBufferByIndex(0, &mb);
            IMFDXGIBuffer* db = nullptr;
            if (hw && SUCCEEDED(mb->QueryInterface(IID_PPV_ARGS(&db))))
            {
                ID3D11Texture2D* t = nullptr;
                UINT sub = 0;
                if (SUCCEEDED(db->GetResource(IID_PPV_ARGS(&t))) && SUCCEEDED(db->GetSubresourceIndex(&sub)))
                { if (onTexture) onTexture(t, sub); }
                else hwBroken = true;
                SafeRelease(t); db->Release(); mb->Release(); os->Release();
                continue;
            }
            IMF2DBuffer* b2 = nullptr;
            BYTE* scan = nullptr; LONG pitch = 0;
            bool locked2d = SUCCEEDED(mb->QueryInterface(IID_PPV_ARGS(&b2))) && SUCCEEDED(b2->Lock2D(&scan, &pitch));
            DWORD len = 0;
            if (!locked2d) { mb->Lock(&scan, nullptr, &len); pitch = w; }
            onFrame(scan, pitch, planeH ? planeH : h);
            if (locked2d) b2->Unlock2D(); else mb->Unlock();
            SafeRelease(b2); mb->Release(); os->Release();
        }
    }
};

struct Viewer
{
    HWND wnd = nullptr;
    std::wstring title;
    int w = 0, h = 0;

    H264Decoder dec;

    // Statystyki
    std::string info;
    FrameHeader last = {};
    double rtt = -1;
    double decMs = 0, cnvMs = 0, drawMs = 0;
    uint64_t bytes = 0;
    uint32_t frames = 0;
    double statStart = 0;
    double lastFps = 0, lastMbps = 0;
};

static Viewer g_v;

static void RequestKeyframe() { SendPacket(PkKeyFrame, nullptr, 0); }

// ---------- Wyświetlanie: Direct3D 11, procesor wideo karty (NV12 -> RGB + skalowanie w jednym kroku) ----------

struct Renderer
{
    ID3D11Device* dev = nullptr;
    ID3D11DeviceContext* ctx = nullptr;
    IDXGISwapChain1* sc = nullptr;
    ID3D11VideoDevice* vdev = nullptr;
    ID3D11VideoContext* vctx = nullptr;
    ID3D11VideoProcessorEnumerator* en = nullptr;
    ID3D11VideoProcessor* vp = nullptr;
    ID3D11Texture2D* tex = nullptr;
    ID3D11Texture2D* staging = nullptr;
    ID3D11VideoProcessorInputView* inView = nullptr;
    ID3D11VideoProcessorOutputView* outView = nullptr;
    int w = 0, h = 0, bw = 0, bh = 0;
    RECT image = {};   // gdzie w oknie leży obraz (do przeliczania pozycji myszy)
    bool ready = false, haveImage = false;
    std::recursive_mutex lock;
    std::string error;

    void Release()
    {
        SafeRelease(outView); SafeRelease(inView); SafeRelease(staging); SafeRelease(tex);
        SafeRelease(vp); SafeRelease(en); SafeRelease(vctx); SafeRelease(vdev); SafeRelease(sc);
        if (ctx) ctx->ClearState();
        SafeRelease(ctx); SafeRelease(dev);
        bw = bh = 0; ready = haveImage = false; error.clear();
    }

    bool Init(HWND wnd, int width, int height)
    {
        std::lock_guard<std::recursive_mutex> g(lock);
        Release(); // np. zmiana rozdzielczości: wszystko od nowa (okno może mieć tylko jeden łańcuch wymiany)
        w = width; h = height;
        D3D_FEATURE_LEVEL fl;
        HRESULT hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT, nullptr, 0, D3D11_SDK_VERSION, &dev, &fl, &ctx);
        if (FAILED(hr)) { error = "D3D11CreateDevice"; return false; }
        ID3D10Multithread* mt = nullptr;
        if (SUCCEEDED(ctx->QueryInterface(IID_PPV_ARGS(&mt)))) { mt->SetMultithreadProtected(TRUE); mt->Release(); }

        IDXGIDevice* dxdev = nullptr; IDXGIAdapter* ad = nullptr; IDXGIFactory2* fac = nullptr;
        dev->QueryInterface(IID_PPV_ARGS(&dxdev));
        dxdev->GetAdapter(&ad);
        ad->GetParent(IID_PPV_ARGS(&fac));
        DXGI_SWAP_CHAIN_DESC1 d = {};
        d.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        d.SampleDesc.Count = 1;
        d.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
        d.BufferCount = 2;
        d.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
        d.Scaling = DXGI_SCALING_STRETCH;
        d.AlphaMode = DXGI_ALPHA_MODE_IGNORE;
        hr = fac->CreateSwapChainForHwnd(dev, wnd, &d, nullptr, nullptr, &sc);
        if (SUCCEEDED(hr)) fac->MakeWindowAssociation(wnd, DXGI_MWA_NO_ALT_ENTER);
        fac->Release(); ad->Release(); dxdev->Release();
        if (FAILED(hr)) { error = "CreateSwapChainForHwnd"; return false; }

        if (FAILED(dev->QueryInterface(IID_PPV_ARGS(&vdev))) || FAILED(ctx->QueryInterface(IID_PPV_ARGS(&vctx))))
        { error = "brak procesora wideo"; return false; }
        D3D11_VIDEO_PROCESSOR_CONTENT_DESC cd = {};
        cd.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
        cd.InputWidth = w; cd.InputHeight = h; cd.OutputWidth = w; cd.OutputHeight = h;
        cd.InputFrameRate = { 60, 1 }; cd.OutputFrameRate = { 60, 1 };
        cd.Usage = D3D11_VIDEO_USAGE_OPTIMAL_SPEED;
        if (FAILED(vdev->CreateVideoProcessorEnumerator(&cd, &en)) || FAILED(vdev->CreateVideoProcessor(en, 0, &vp)))
        { error = "CreateVideoProcessor"; return false; }

        D3D11_TEXTURE2D_DESC td = {};
        td.Width = w; td.Height = h; td.MipLevels = 1; td.ArraySize = 1; td.Format = DXGI_FORMAT_NV12;
        td.SampleDesc.Count = 1; td.Usage = D3D11_USAGE_DEFAULT;
        D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC iv = {};
        iv.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
        // Sterowniki różnie akceptują flagi tekstury wejściowej – próbujemy po kolei.
        const UINT binds[] = { D3D11_BIND_RENDER_TARGET, 0u, (UINT)D3D11_BIND_DECODER, D3D11_BIND_SHADER_RESOURCE };
        HRESULT last = E_FAIL;
        for (UINT bf : binds)
        {
            td.BindFlags = bf;
            SafeRelease(tex);
            if (FAILED(last = dev->CreateTexture2D(&td, nullptr, &tex))) continue;
            if (SUCCEEDED(last = vdev->CreateVideoProcessorInputView(tex, en, &iv, &inView))) break;
        }
        if (!inView) { char b[64]; sprintf_s(b, "widok wejścia 0x%08X", (unsigned)last); error = b; return false; }
        td.Usage = D3D11_USAGE_STAGING; td.BindFlags = 0; td.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
        if (FAILED(dev->CreateTexture2D(&td, nullptr, &staging))) { error = "tekstura pośrednia NV12"; return false; }

        D3D11_VIDEO_PROCESSOR_COLOR_SPACE in = {};
        in.YCbCr_Matrix = 0;            // BT.601 – tak koduje uczeń
        in.Nominal_Range = D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_16_235;
        vctx->VideoProcessorSetStreamColorSpace(vp, 0, &in);
        D3D11_VIDEO_PROCESSOR_COLOR_SPACE out = {};
        out.RGB_Range = 0;              // pełny zakres 0–255
        vctx->VideoProcessorSetOutputColorSpace(vp, &out);
        vctx->VideoProcessorSetStreamFrameFormat(vp, 0, D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);
        vctx->VideoProcessorSetStreamAutoProcessingMode(vp, 0, FALSE);
        D3D11_VIDEO_COLOR black = {}; black.RGBA.A = 1.0f;
        vctx->VideoProcessorSetOutputBackgroundColor(vp, FALSE, &black);
        ready = true;
        return true;
    }

    void Upload(const BYTE* src, int pitch, int planeH)
    {
        std::lock_guard<std::recursive_mutex> g(lock);
        D3D11_MAPPED_SUBRESOURCE m;
        if (FAILED(ctx->Map(staging, 0, D3D11_MAP_WRITE, 0, &m))) return;
        BYTE* dst = (BYTE*)m.pData;
        for (int r = 0; r < h; r++) memcpy(dst + (size_t)r * m.RowPitch, src + (size_t)r * pitch, w);
        const BYTE* uv = src + (size_t)pitch * planeH;
        BYTE* duv = dst + (size_t)m.RowPitch * h;
        for (int r = 0; r < h / 2; r++) memcpy(duv + (size_t)r * m.RowPitch, uv + (size_t)r * pitch, w);
        ctx->Unmap(staging, 0);
        ctx->CopyResource(tex, staging);
        haveImage = true;
    }

    // Klatka zdekodowana na karcie: kopia na karcie (bez procesora) do naszej tekstury NV12.
    void UploadTexture(ID3D11Texture2D* src, UINT sub)
    {
        std::lock_guard<std::recursive_mutex> g(lock);
        D3D11_BOX box = { 0, 0, 0, (UINT)w, (UINT)h, 1 };
        ctx->CopySubresourceRegion(tex, 0, 0, 0, 0, src, sub, &box);
        haveImage = true;
    }

    void Present(HWND wnd)
    {
        std::lock_guard<std::recursive_mutex> g(lock);
        if (!ready || !haveImage) return;
        RECT rc; GetClientRect(wnd, &rc);
        int cw = std::max<LONG>(rc.right, 1), ch = std::max<LONG>(rc.bottom, 1);
        if (cw != bw || ch != bh)
        {
            SafeRelease(outView);
            if (FAILED(sc->ResizeBuffers(0, cw, ch, DXGI_FORMAT_UNKNOWN, 0))) return;
            bw = cw; bh = ch;
        }
        if (!outView)
        {
            ID3D11Texture2D* back = nullptr;
            if (FAILED(sc->GetBuffer(0, IID_PPV_ARGS(&back)))) return;
            D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC ov = {};
            ov.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
            HRESULT hr = vdev->CreateVideoProcessorOutputView(back, en, &ov, &outView);
            back->Release();
            if (FAILED(hr)) return;
        }
        // Zachowujemy proporcje obrazu; reszta okna czarna.
        double s = std::min((double)cw / w, (double)ch / h);
        int dw = (int)(w * s), dh = (int)(h * s), dx = (cw - dw) / 2, dy = (ch - dh) / 2;
        RECT src = { 0, 0, w, h }, dst = { dx, dy, dx + dw, dy + dh }, all = { 0, 0, cw, ch };
        image = dst;
        vctx->VideoProcessorSetStreamSourceRect(vp, 0, TRUE, &src);
        vctx->VideoProcessorSetStreamDestRect(vp, 0, TRUE, &dst);
        vctx->VideoProcessorSetOutputTargetRect(vp, TRUE, &all);
        D3D11_VIDEO_PROCESSOR_STREAM st = {};
        st.Enable = TRUE;
        st.pInputSurface = inView;
        vctx->VideoProcessorBlt(vp, outView, 0, 1, &st);
        sc->Present(0, 0);
    }
};

static Renderer g_r;
static const UINT WM_APP_INIT = WM_APP + 1, WM_APP_PRESENT = WM_APP + 2;
static std::atomic<double> g_presentQueued{ 0 };

static std::atomic<bool> g_control{ false };
static bool g_displayMode = false; // okno ekranu nauczyciela u ucznia (tryb „display”)

static void UpdateTitle()
{
    auto& v = g_v;
    double now = NowMs();
    if (now - v.statStart < 500) return;
    double secs = (now - v.statStart) / 1000.0;
    v.lastFps = v.frames / secs;
    v.lastMbps = v.bytes * 8 / secs / 1e6;
    v.frames = 0; v.bytes = 0; v.statStart = now;

    const auto& f = v.last;
    double student = f.captureMs + f.convertMs + f.encodeMs;
    double teacher = v.decMs + v.cnvMs + v.drawMs;
    wchar_t net[32];
    if (v.rtt >= 0) swprintf_s(net, L"%.1f ms RTT", v.rtt); else wcscpy_s(net, L"…");
    wchar_t buf[600];
    swprintf_s(buf, L"%s%s  |  %.0f kl/s  |  uczeń: przechw. %.1f + konw. %.1f + kod. %.1f ms  |  sieć: %s  |  "
                    L"nauczyciel: dekod. %.1f + konw. %.1f + rys. %.1f ms  |  razem ≈ %.0f ms + monitor  |  %.1f Mb/s  |  CPU ucznia %.0f%%  |  %s",
        v.title.c_str(), g_control ? L"  |  STEROWANIE" : L"", v.lastFps, f.captureMs, f.convertMs, f.encodeMs,
        net,
        v.decMs, v.cnvMs, v.drawMs, student + (v.rtt > 0 ? v.rtt / 2 : 0) + teacher, v.lastMbps, f.cpu, Wide(v.info).c_str());
    SetWindowTextW(v.wnd, buf);
}

static double g_lastShown = 0;

// Czy w potoku czekają już następne dane – wtedy bieżącą klatkę tylko dekodujemy (H.264 tego wymaga),
// a kopiowanie i rysowanie pomijamy: obraz dogania nadawcę, zamiast zostawać w tyle. Co najmniej co 100 ms coś pokażemy.
static bool ShouldShow(HANDLE in)
{
    DWORD avail = 0;
    if (!PeekNamedPipe(in, nullptr, 0, nullptr, &avail, nullptr)) avail = 0;
    return avail == 0 || NowMs() - g_lastShown > 100;
}

/// Inicjalizacja okna i dekodera na nowy rozmiar obrazu (najpierw okno – dekoder sprzętowy używa jego karty).
static bool InitDecoding()
{
    if (!SendMessageW(g_v.wnd, WM_APP_INIT, 0, 0)) return false;
    if (g_v.dec.Init(g_v.w, g_v.h, g_r.dev)) { SendInfo(g_v.dec.hw ? "dekoder: sprzętowy (karta graficzna)" : "dekoder: programowy"); return true; }
    return false;
}

static void DecodeAndShow(const BYTE* data, DWORD size, bool show = true)
{
    double d0 = NowMs();
    auto shown = [&](double d1)
    {
        double d2 = NowMs();
        // Rysuje wątek okna (DXGI nie lubi Present z innego wątku niż właściciel okna); czas mierzy on sam.
        g_presentQueued = d2;
        g_lastShown = d2;
        PostMessageW(g_v.wnd, WM_APP_PRESENT, 0, 0);
        g_v.decMs = g_v.decMs * 0.8 + (d1 - d0) * 0.2;
        g_v.cnvMs = g_v.cnvMs * 0.8 + (d2 - d1) * 0.2;
        g_v.frames++;
        d0 = NowMs();
    };
    bool ok = g_v.dec.Decode(data, size,
        [&](const BYTE* scan, LONG pitch, int planeH)
        {
            if (!show) return;
            double d1 = NowMs();
            g_r.Upload(scan, pitch, planeH);
            shown(d1);
        },
        [&](ID3D11Texture2D* t, UINT sub)
        {
            if (!show) return;
            double d1 = NowMs();
            g_r.UploadTexture(t, sub);
            shown(d1);
        });
    if (g_v.dec.hwBroken)
    {
        // Karta zawiodła w trakcie – dalej programowo, od najbliższej klatki kluczowej.
        g_v.dec.Init(g_v.w, g_v.h, nullptr);
        SendInfo("dekoder: programowy (karta graficzna zawiodła)");
        ok = false;
    }
    if (!ok) RequestKeyframe();
}

static void ViewerReader()
{
    CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    MFStartup(MF_VERSION, MFSTARTUP_LITE);
    HANDLE in = GetStdHandle(STD_INPUT_HANDLE);
    std::vector<BYTE> pkt;
    g_v.statStart = NowMs();
    Dbg("reader start");
    RequestKeyframe();
    Dbg("keyframe requested");
    bool first = true;
    for (;;)
    {
        BYTE head[4];
        if (!ReadAll(in, head, first ? 3 : 4)) { Dbg("read head failed %lu", GetLastError()); break; }
        if (first)
        {
            // .NET (Process z przekierowanym wejściem) potrafi dopisać na początku znacznik UTF-8 (EF BB BF) – pomijamy go.
            first = false;
            if (head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF) { if (!ReadAll(in, head, 4)) break; }
            else if (!ReadAll(in, head + 3, 1)) break;
        }
        DWORD len = ((DWORD)head[0] << 24) | ((DWORD)head[1] << 16) | ((DWORD)head[2] << 8) | head[3];
        if (len == 0 || len > 64 * 1024 * 1024) { Dbg("bad len %lu", len); break; }
        pkt.resize(len);
        if (!ReadAll(in, pkt.data(), len)) { Dbg("read body failed"); break; }
        BYTE type = pkt[0];
        Dbg("packet type %d len %lu", type, len);
        const BYTE* body = pkt.data() + 1;
        DWORD n = len - 1;
        if (type == PkInfo) g_v.info.assign((const char*)body, n);
        else if (type == PkStat && n >= sizeof(double)) memcpy(&g_v.rtt, body, sizeof(double));
        else if (type == PkVideo && n > sizeof(FrameHeader))
        {
            memcpy(&g_v.last, body, sizeof(FrameHeader));
            if (!g_v.dec.dec)
            {
                g_v.w = (int)g_v.last.width; g_v.h = (int)g_v.last.height;
                if (!InitDecoding()) { g_v.info = g_r.error.empty() ? "Brak dekodera H.264" : "Wyświetlanie: " + g_r.error; UpdateTitle(); continue; }
            }
            g_v.bytes += n;
            DecodeAndShow(body + sizeof(FrameHeader), n - (DWORD)sizeof(FrameHeader), ShouldShow(in));
        }
        UpdateTitle();
    }
    SetWindowTextW(g_v.wnd, (g_v.title + L"  |  połączenie zakończone").c_str());
}

// ---------- Sterowanie (nauczyciel): mysz i klawiatura z okna podglądu ----------

static HHOOK g_kbHook = nullptr;
static bool g_full = false;
static WINDOWPLACEMENT g_place = { sizeof(WINDOWPLACEMENT) };
static DWORD g_buttons = 0;                                   // wciśnięte przyciski myszy (bity 1..5)
static std::vector<std::pair<uint16_t, uint16_t>> g_keys;     // wysłane wciśnięcia (scan|ext<<15, vk)
static bool g_ctrl = false, g_alt = false;                    // lokalnie – hak połyka klawisze
static uint16_t g_lastX = 0xFFFF, g_lastY = 0xFFFF;
static const UINT IDM_CONTROL = 0x0010, IDM_FULL = 0x0020;
static const UINT WM_APP_FULLSCREEN = WM_APP + 3;

static void SendEvent(uint8_t kind, uint8_t flags, uint16_t x, uint16_t y, int16_t wheel = 0, uint16_t scan = 0, uint16_t vk = 0)
{
    InputEvent e = { kind, flags, x, y, wheel, scan, vk };
    SendPacket(PkInput, &e, sizeof(e));
}

// Punkt okna -> współrzędne ekranu ucznia 0..65535. Poza obrazem: false (chyba że przytrzymany przycisk – wtedy przycinamy).
static bool ToRemote(int px, int py, uint16_t& x, uint16_t& y, bool clamp)
{
    RECT r;
    { std::lock_guard<std::recursive_mutex> g(g_r.lock); r = g_r.image; }
    int w = r.right - r.left, h = r.bottom - r.top;
    if (w <= 1 || h <= 1) return false;
    bool inside = px >= r.left && px < r.right && py >= r.top && py < r.bottom;
    if (!inside && !clamp) return false;
    double nx = (px - r.left) * 65535.0 / (w - 1), ny = (py - r.top) * 65535.0 / (h - 1);
    x = (uint16_t)std::min(65535.0, std::max(0.0, nx));
    y = (uint16_t)std::min(65535.0, std::max(0.0, ny));
    Dbg("mysz %d,%d obraz %ld,%ld-%ld,%ld -> %u,%u", px, py, r.left, r.top, r.right, r.bottom, x, y);
    return true;
}

// Okno straciło fokus albo wyłączono sterowanie – puszczamy u ucznia wszystko, co wcisnęliśmy.
static void ReleaseInput()
{
    for (auto& k : g_keys) SendEvent(InKey, (k.first >> 15) ? 2 : 0, 0, 0, 0, k.first & 0x7FFF, k.second);
    g_keys.clear();
    for (int b = 1; b <= 5; b++) if (g_buttons & (1u << b)) SendEvent(InButton, 0, g_lastX, g_lastY, (int16_t)b);
    g_buttons = 0;
    g_ctrl = g_alt = false;
    if (GetCapture() == g_v.wnd) ReleaseCapture();
}

static LRESULT CALLBACK KeyboardHook(int code, WPARAM wp, LPARAM lp)
{
    if (code == HC_ACTION && g_control && GetForegroundWindow() == g_v.wnd)
    {
        auto* k = reinterpret_cast<KBDLLHOOKSTRUCT*>(lp);
        if (!(k->flags & LLKHF_INJECTED))
        {
            bool up = (k->flags & LLKHF_UP) != 0, ext = (k->flags & LLKHF_EXTENDED) != 0;
            if (k->vkCode == VK_LCONTROL || k->vkCode == VK_RCONTROL || k->vkCode == VK_CONTROL) g_ctrl = !up;
            if (k->vkCode == VK_LMENU || k->vkCode == VK_RMENU || k->vkCode == VK_MENU) g_alt = !up;
            // Ctrl+Alt+Pause zostaje u nauczyciela: pełny ekran włącz/wyłącz.
            if ((k->vkCode == VK_PAUSE || k->vkCode == VK_CANCEL) && g_ctrl && g_alt)
            {
                if (!up) PostMessageW(g_v.wnd, WM_APP_FULLSCREEN, 0, 0);
                return 1;
            }
            uint16_t scan = (uint16_t)k->scanCode, vk = (uint16_t)k->vkCode;
            if (vk == VK_PAUSE || vk == VK_CANCEL || scan == 0) scan = 0; // Pause nie ma zwykłego kodu klawisza
            SendEvent(InKey, (up ? 0 : 1) | (ext ? 2 : 0), 0, 0, 0, scan, vk);
            auto key = std::make_pair((uint16_t)(scan | (ext ? 0x8000 : 0)), vk);
            auto it = std::find(g_keys.begin(), g_keys.end(), key);
            if (!up && it == g_keys.end()) g_keys.push_back(key);
            if (up && it != g_keys.end()) g_keys.erase(it);
            return 1; // klawisz (także Win, Alt+Tab) trafia tylko do ucznia
        }
    }
    return CallNextHookEx(g_kbHook, code, wp, lp);
}

static void SetControl(HWND h, bool on)
{
    if (!on) ReleaseInput();
    g_control = on;
    CheckMenuItem(GetSystemMenu(h, FALSE), IDM_CONTROL, MF_BYCOMMAND | (on ? MF_CHECKED : MF_UNCHECKED));
    UpdateTitle();
}

static void ToggleFullscreen(HWND h)
{
    DWORD style = GetWindowLongW(h, GWL_STYLE);
    if (!g_full)
    {
        MONITORINFO mi = { sizeof(mi) };
        GetWindowPlacement(h, &g_place);
        GetMonitorInfoW(MonitorFromWindow(h, MONITOR_DEFAULTTONEAREST), &mi);
        SetWindowLongW(h, GWL_STYLE, style & ~WS_OVERLAPPEDWINDOW);
        SetWindowPos(h, HWND_TOP, mi.rcMonitor.left, mi.rcMonitor.top, mi.rcMonitor.right - mi.rcMonitor.left,
                     mi.rcMonitor.bottom - mi.rcMonitor.top, SWP_NOOWNERZORDER | SWP_FRAMECHANGED);
    }
    else
    {
        SetWindowLongW(h, GWL_STYLE, style | WS_OVERLAPPEDWINDOW);
        SetWindowPlacement(h, &g_place);
        SetWindowPos(h, nullptr, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOOWNERZORDER | SWP_FRAMECHANGED);
    }
    g_full = !g_full;
    CheckMenuItem(GetSystemMenu(h, FALSE), IDM_FULL, MF_BYCOMMAND | (g_full ? MF_CHECKED : MF_UNCHECKED));
}

// Mysz w oknie: true = zdarzenie obsłużone (wysłane do ucznia).
static bool HandleMouse(HWND h, UINT msg, WPARAM wp, LPARAM lp)
{
    if (!g_control) return false;
    POINT pt = { GET_X_LPARAM(lp), GET_Y_LPARAM(lp) };
    if (msg == WM_MOUSEWHEEL || msg == WM_MOUSEHWHEEL) ScreenToClient(h, &pt);
    uint16_t x, y;
    if (!ToRemote(pt.x, pt.y, x, y, g_buttons != 0)) return msg != WM_MOUSEMOVE;
    int button = 0; bool down = false;
    switch (msg)
    {
    case WM_MOUSEMOVE:
        if (x == g_lastX && y == g_lastY) return true;
        g_lastX = x; g_lastY = y;
        SendEvent(InMove, 0, x, y);
        return true;
    case WM_MOUSEWHEEL: SendEvent(InWheel, 0, x, y, (int16_t)GET_WHEEL_DELTA_WPARAM(wp)); return true;
    case WM_MOUSEHWHEEL: SendEvent(InHWheel, 0, x, y, (int16_t)GET_WHEEL_DELTA_WPARAM(wp)); return true;
    case WM_LBUTTONDOWN: case WM_LBUTTONDBLCLK: button = 1; down = true; break;
    case WM_LBUTTONUP: button = 1; break;
    case WM_RBUTTONDOWN: case WM_RBUTTONDBLCLK: button = 2; down = true; break;
    case WM_RBUTTONUP: button = 2; break;
    case WM_MBUTTONDOWN: case WM_MBUTTONDBLCLK: button = 3; down = true; break;
    case WM_MBUTTONUP: button = 3; break;
    case WM_XBUTTONDOWN: case WM_XBUTTONDBLCLK: button = GET_XBUTTON_WPARAM(wp) == XBUTTON1 ? 4 : 5; down = true; break;
    case WM_XBUTTONUP: button = GET_XBUTTON_WPARAM(wp) == XBUTTON1 ? 4 : 5; break;
    default: return false;
    }
    g_lastX = x; g_lastY = y;
    SendEvent(InButton, down ? 1 : 0, x, y, (int16_t)button);
    if (down) { g_buttons |= 1u << button; SetCapture(h); }
    else { g_buttons &= ~(1u << button); if (!g_buttons) ReleaseCapture(); }
    return true;
}

// ---------- Zrzut i nagranie okna podglądu (razem z paskiem tytułu – widać, które to stanowisko) ----------
//
// Pasek z przyciskami to osobne małe okno nad prawym górnym rogiem obrazu: nie trafia do zrzutu ani nagrania
// (przechwytywane jest tylko okno podglądu) i nie przekazuje kliknięć uczniowi.
// Zrzut: PNG w Obrazy\Strażnik Pracowni. Nagranie: MP4 (H.264, 30 kl./s) w Wideo\Strażnik Pracowni.

static HWND g_bar = nullptr, g_barTip = nullptr;
static std::atomic<bool> g_recording{ false }, g_recStop{ false };
static std::thread g_recThread;
static std::atomic<double> g_recStart{ 0 };
static std::mutex g_statusLock;
static std::wstring g_status;
static double g_statusUntil = 0;
static int g_barHot = -1; // przycisk pod myszą: 0 – zrzut, 1 – nagrywanie
static const UINT WM_APP_BAR = WM_APP + 5;

static void BarStatus(const std::wstring& text)
{
    { std::lock_guard<std::mutex> g(g_statusLock); g_status = text; g_statusUntil = NowMs() + 3500; }
    if (g_bar) PostMessageW(g_bar, WM_APP_BAR, 0, 0);
}

// Nowy plik: <Obrazy|Wideo>\Strażnik Pracowni\<stanowisko> <data> <godzina>.<ext>
static std::wstring OutputPath(REFKNOWNFOLDERID id, const wchar_t* ext)
{
    PWSTR p = nullptr;
    std::wstring dir;
    if (SUCCEEDED(SHGetKnownFolderPath(id, KF_FLAG_CREATE, nullptr, &p))) dir = p;
    CoTaskMemFree(p);
    if (dir.empty()) return dir;
    dir += L"\\Strażnik Pracowni";
    CreateDirectoryW(dir.c_str(), nullptr);
    std::wstring name = g_v.title;
    for (auto& c : name) if (c < 32 || wcschr(L"\\/:*?\"<>|", c)) c = L'_';
    SYSTEMTIME t;
    GetLocalTime(&t);
    wchar_t stamp[64];
    swprintf_s(stamp, L" %04u-%02u-%02u %02u-%02u-%02u.", t.wYear, t.wMonth, t.wDay, t.wHour, t.wMinute, t.wSecond);
    return dir + L"\\" + name + stamp + ext;
}

static bool SavePng(int w, int h, std::vector<BYTE>& pixels, const std::wstring& path)
{
    IWICImagingFactory* wic = nullptr;
    IWICBitmap* bmp = nullptr;
    IWICStream* stream = nullptr;
    IWICBitmapEncoder* enc = nullptr;
    IWICBitmapFrameEncode* frame = nullptr;
    WICPixelFormatGUID fmt = GUID_WICPixelFormat24bppBGR;
    bool ok = SUCCEEDED(CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&wic))) &&
        SUCCEEDED(wic->CreateBitmapFromMemory(w, h, GUID_WICPixelFormat32bppBGRA, w * 4, (UINT)pixels.size(), pixels.data(), &bmp)) &&
        SUCCEEDED(wic->CreateStream(&stream)) &&
        SUCCEEDED(stream->InitializeFromFilename(path.c_str(), GENERIC_WRITE)) &&
        SUCCEEDED(wic->CreateEncoder(GUID_ContainerFormatPng, nullptr, &enc)) &&
        SUCCEEDED(enc->Initialize(stream, WICBitmapEncoderNoCache)) &&
        SUCCEEDED(enc->CreateNewFrame(&frame, nullptr)) &&
        SUCCEEDED(frame->Initialize(nullptr)) && SUCCEEDED(frame->SetSize(w, h)) && SUCCEEDED(frame->SetPixelFormat(&fmt)) &&
        SUCCEEDED(frame->WriteSource(bmp, nullptr)) && SUCCEEDED(frame->Commit()) && SUCCEEDED(enc->Commit());
    SafeRelease(frame); SafeRelease(enc); SafeRelease(stream); SafeRelease(bmp); SafeRelease(wic);
    if (!ok) DeleteFileW(path.c_str());
    return ok;
}

static void TakeScreenshot()
{
    std::thread([]
    {
        winrt::init_apartment(winrt::apartment_type::multi_threaded);
        bool ok = false;
        {
            WindowCapture cap;
            cap.W = 0; cap.maxW = 1 << 14; // rozmiar okna, bez zmniejszania
            std::string error;
            std::vector<BYTE> frame;
            if (cap.Init(g_v.wnd, error, false))
                for (int i = 0; i < 20 && !ok; i++) // pierwsza klatka przychodzi zwykle po kilkudziesięciu ms
                {
                    WaitForSingleObject(cap.frameEvent, 100);
                    if (!cap.Next(frame, error)) continue;
                    std::wstring path = OutputPath(FOLDERID_Pictures, L"png");
                    ok = !path.empty() && SavePng(cap.W, cap.H, frame, path);
                    break;
                }
        }
        BarStatus(ok ? L"Zapisano zrzut w Obrazy\\Strażnik Pracowni" : L"Nie udało się zrobić zrzutu");
        winrt::uninit_apartment();
    }).detach();
}

static bool OpenWriter(const std::wstring& path, int w, int h, IMFSinkWriter** writer, DWORD* stream)
{
    IMFAttributes* attr = nullptr;
    IMFMediaType* out = nullptr;
    IMFMediaType* in = nullptr;
    bool ok = SUCCEEDED(MFCreateAttributes(&attr, 1)) &&
        SUCCEEDED(attr->SetUINT32(MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, TRUE)) &&
        SUCCEEDED(MFCreateSinkWriterFromURL(path.c_str(), nullptr, attr, writer)) &&
        SUCCEEDED(MFCreateMediaType(&out)) &&
        SUCCEEDED(out->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video)) &&
        SUCCEEDED(out->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264)) &&
        SUCCEEDED(out->SetUINT32(MF_MT_AVG_BITRATE, (UINT32)std::max(2000000, std::min(12000000, w * h * 4)))) &&
        SUCCEEDED(out->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive)) &&
        SUCCEEDED(MFSetAttributeSize(out, MF_MT_FRAME_SIZE, w, h)) &&
        SUCCEEDED(MFSetAttributeRatio(out, MF_MT_FRAME_RATE, 30, 1)) &&
        SUCCEEDED(MFSetAttributeRatio(out, MF_MT_PIXEL_ASPECT_RATIO, 1, 1)) &&
        SUCCEEDED((*writer)->AddStream(out, stream)) &&
        SUCCEEDED(MFCreateMediaType(&in)) &&
        SUCCEEDED(in->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video)) &&
        SUCCEEDED(in->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_NV12)) &&
        SUCCEEDED(in->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive)) &&
        SUCCEEDED(in->SetUINT32(MF_MT_DEFAULT_STRIDE, (UINT32)w)) &&
        SUCCEEDED(MFSetAttributeSize(in, MF_MT_FRAME_SIZE, w, h)) &&
        SUCCEEDED(MFSetAttributeRatio(in, MF_MT_FRAME_RATE, 30, 1)) &&
        SUCCEEDED(MFSetAttributeRatio(in, MF_MT_PIXEL_ASPECT_RATIO, 1, 1)) &&
        SUCCEEDED((*writer)->SetInputMediaType(*stream, in, nullptr)) &&
        SUCCEEDED((*writer)->BeginWriting());
    SafeRelease(in); SafeRelease(out); SafeRelease(attr);
    return ok;
}

static bool WriteFrame(IMFSinkWriter* writer, DWORD stream, const std::vector<BYTE>& bgra, int w, int h, LONGLONG time, LONGLONG duration)
{
    IMFMediaBuffer* buf = nullptr;
    IMFSample* sample = nullptr;
    DWORD size = (DWORD)w * h * 3 / 2;
    BYTE* p = nullptr;
    bool ok = SUCCEEDED(MFCreateMemoryBuffer(size, &buf)) && SUCCEEDED(buf->Lock(&p, nullptr, nullptr));
    if (ok)
    {
        BgraToNv12(bgra.data(), w * 4, w, h, p, p + (size_t)w * h);
        buf->Unlock();
        ok = SUCCEEDED(buf->SetCurrentLength(size)) && SUCCEEDED(MFCreateSample(&sample)) && SUCCEEDED(sample->AddBuffer(buf)) &&
             SUCCEEDED(sample->SetSampleTime(time)) && SUCCEEDED(sample->SetSampleDuration(duration)) &&
             SUCCEEDED(writer->WriteSample(stream, sample));
    }
    SafeRelease(sample); SafeRelease(buf);
    return ok;
}

static void RecordLoop(std::wstring path)
{
    winrt::init_apartment(winrt::apartment_type::multi_threaded);
    MFStartup(MF_VERSION, MFSTARTUP_LITE);
    bool ok = false, written = false;
    {
        WindowCapture cap;
        cap.W = 0; cap.maxW = 1920; // większe okno (np. monitor 4K) – nagranie zmniejszone do szerokości 1920
        std::string error;
        std::vector<BYTE> frame;
        IMFSinkWriter* writer = nullptr;
        DWORD stream = 0;
        bool have = false;
        if (cap.Init(g_v.wnd, error, false))
            for (int i = 0; i < 30 && !have && !g_recStop; i++) { WaitForSingleObject(cap.frameEvent, 100); have = cap.Next(frame, error); }
        ok = have && OpenWriter(path, cap.W, cap.H, &writer, &stream);
        const LONGLONG step = 10000000 / 30;
        LONGLONG t = 0;
        double start = NowMs();
        g_recStart = start;
        while (ok && !g_recStop)
        {
            // Stałe 30 kl./s: gdy okno się nie zmienia, powtarzamy ostatnią klatkę.
            ok = WriteFrame(writer, stream, frame, cap.W, cap.H, t, step);
            written = written || ok;
            t += step;
            double now = NowMs();
            if (now - start > t / 10000.0 + 500) t = (LONGLONG)((now - start) * 10000) / step * step; // komputer nie nadążał – dalej od teraz
            while (!g_recStop && (now = NowMs()) < start + t / 10000.0)
                WaitForSingleObject(cap.frameEvent, (DWORD)std::max(1.0, start + t / 10000.0 - now));
            cap.Next(frame, error); // nowa klatka okna (jeśli była)
        }
        if (writer)
        {
            if (written && FAILED(writer->Finalize())) written = false;
            writer->Release();
        }
    }
    if (!written) DeleteFileW(path.c_str());
    g_recording = false;
    BarStatus(written ? L"Zapisano film w Wideo\\Strażnik Pracowni" : L"Nie udało się nagrać obrazu");
    MFShutdown();
    winrt::uninit_apartment();
}

static void ToggleRecording()
{
    if (g_recording) { g_recStop = true; return; } // wątek domknie plik i pokaże komunikat
    if (g_recThread.joinable()) g_recThread.join();
    std::wstring path = OutputPath(FOLDERID_Videos, L"mp4");
    if (path.empty()) { BarStatus(L"Brak folderu Wideo"); return; }
    g_recStop = false;
    g_recording = true;
    g_recStart = NowMs();
    g_recThread = std::thread(RecordLoop, path);
    InvalidateRect(g_bar, nullptr, FALSE);
}

static void StopRecordingAndWait()
{
    g_recStop = true;
    if (g_recThread.joinable()) g_recThread.join();
}

// Wymiary paska (w punktach 96 dpi): dwa kwadratowe przyciski z ikonami; podczas nagrywania obok „stop” licznik czasu,
// komunikat po zapisie na chwilę poszerza pasek.
static const int BarPad = 4, BarBtn = 28, BarTimer = 46, BarStatusW = 290;

static bool BarHasStatus()
{
    std::lock_guard<std::mutex> g(g_statusLock);
    return NowMs() < g_statusUntil;
}

static int BarWidthDip()
{
    if (BarHasStatus()) return BarStatusW;
    return BarPad * 3 + BarBtn * 2 + (g_recording ? BarTimer : 0);
}

static RECT BarButtonRect(int i, float sc)
{
    int pad = (int)(BarPad * sc), b = (int)(BarBtn * sc);
    int left = pad + i * (b + pad), w = b + (i == 1 && g_recording ? (int)(BarTimer * sc) : 0);
    return { left, pad, left + w, pad + b };
}

static int BarHit(HWND, int x, int y)
{
    if (BarHasStatus()) return -1;
    float sc = GetDpiForWindow(g_bar) / 96.0f;
    POINT pt = { x, y };
    for (int i = 0; i < 2; i++) { RECT b = BarButtonRect(i, sc); if (PtInRect(&b, pt)) return i; }
    return -1;
}

static void BarDraw(HWND h, HDC dc)
{
    RECT rc; GetClientRect(h, &rc);
    HDC mem = CreateCompatibleDC(dc);
    HBITMAP bmp = CreateCompatibleBitmap(dc, rc.right, rc.bottom);
    HGDIOBJ oldBmp = SelectObject(mem, bmp);
    float sc = GetDpiForWindow(h) / 96.0f;

    HBRUSH bg = CreateSolidBrush(RGB(0x17, 0x14, 0x2E));
    FillRect(mem, &rc, bg);
    DeleteObject(bg);
    HFONT icon = CreateFontW(-(int)(14 * sc), 0, 0, 0, FW_NORMAL, 0, 0, 0, DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, L"Segoe MDL2 Assets");
    HFONT text = CreateFontW(-(int)(12 * sc), 0, 0, 0, FW_SEMIBOLD, 0, 0, 0, DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, L"Segoe UI");
    HGDIOBJ oldFont = SelectObject(mem, text);
    SetBkMode(mem, TRANSPARENT);

    std::wstring status;
    { std::lock_guard<std::mutex> g(g_statusLock); if (NowMs() < g_statusUntil) status = g_status; }
    if (!status.empty())
    {
        SetTextColor(mem, RGB(0xF2, 0xF2, 0xF8));
        DrawTextW(mem, status.c_str(), (int)status.size(), &rc, DT_CENTER | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS);
    }
    else
    {
        SelectObject(mem, GetStockObject(NULL_PEN));
        for (int i = 0; i < 2; i++)
        {
            RECT b = BarButtonRect(i, sc);
            bool rec = i == 1 && g_recording;
            HBRUSH fill = CreateSolidBrush(rec ? (g_barHot == i ? RGB(0xE8, 0x34, 0x62) : RGB(0xCC, 0x22, 0x50))
                                               : (g_barHot == i ? RGB(0x3A, 0x34, 0x6E) : RGB(0x28, 0x24, 0x4E)));
            HGDIOBJ oldBrush = SelectObject(mem, fill);
            RoundRect(mem, b.left, b.top, b.right + 1, b.bottom + 1, (int)(8 * sc), (int)(8 * sc));
            SelectObject(mem, oldBrush);
            DeleteObject(fill);

            const wchar_t* glyph = i == 0 ? L"\xE722" : rec ? L"\xE71A" : L"\xE7C8"; // aparat / stop / nagrywanie
            RECT ri = { b.left, b.top, b.left + (int)(BarBtn * sc), b.bottom };
            SelectObject(mem, icon);
            SetTextColor(mem, i == 1 && !rec ? RGB(0xFF, 0x4D, 0x6D) : RGB(0xFF, 0xFF, 0xFF));
            DrawTextW(mem, glyph, 1, &ri, DT_CENTER | DT_VCENTER | DT_SINGLELINE);
            if (rec)
            {
                int secs = (int)((NowMs() - g_recStart) / 1000);
                wchar_t t[16]; swprintf_s(t, L"%02d:%02d", secs / 60, secs % 60);
                RECT rt = { ri.right - (int)(2 * sc), b.top, b.right, b.bottom };
                SelectObject(mem, text);
                SetTextColor(mem, RGB(0xFF, 0xFF, 0xFF));
                DrawTextW(mem, t, -1, &rt, DT_LEFT | DT_VCENTER | DT_SINGLELINE);
            }
        }
    }
    BitBlt(dc, 0, 0, rc.right, rc.bottom, mem, 0, 0, SRCCOPY);
    SelectObject(mem, oldFont);
    DeleteObject(icon); DeleteObject(text);
    SelectObject(mem, oldBmp);
    DeleteObject(bmp);
    DeleteDC(mem);
}

static void BarPlace();

static LRESULT CALLBACK BarProc(HWND h, UINT msg, WPARAM wp, LPARAM lp)
{
    switch (msg)
    {
    case WM_MOUSEACTIVATE: return MA_NOACTIVATE; // fokus zostaje w oknie podglądu (sterowanie klawiaturą)
    case WM_SETCURSOR: SetCursor(LoadCursor(nullptr, IDC_HAND)); return TRUE;
    case WM_MOUSEMOVE:
    {
        int hot = BarHit(h, GET_X_LPARAM(lp), GET_Y_LPARAM(lp));
        if (hot != g_barHot) { g_barHot = hot; InvalidateRect(h, nullptr, FALSE); }
        TRACKMOUSEEVENT t = { sizeof(t), TME_LEAVE, h, 0 };
        TrackMouseEvent(&t);
        return 0;
    }
    case WM_MOUSELEAVE: g_barHot = -1; InvalidateRect(h, nullptr, FALSE); return 0;
    case WM_LBUTTONUP:
    {
        int b = BarHit(h, GET_X_LPARAM(lp), GET_Y_LPARAM(lp));
        if (b == 0) TakeScreenshot();
        if (b == 1) ToggleRecording();
        return 0;
    }
    case WM_TIMER: case WM_APP_BAR: BarPlace(); InvalidateRect(h, nullptr, FALSE); return 0;
    case WM_ERASEBKGND: return 1;
    case WM_PAINT: { PAINTSTRUCT ps; HDC dc = BeginPaint(h, &ps); BarDraw(h, dc); EndPaint(h, &ps); return 0; }
    case WM_PRINTCLIENT: BarDraw(h, (HDC)wp); return 0;
    }
    return DefWindowProcW(h, msg, wp, lp);
}

// Pasek nad prawym górnym rogiem obrazu (ukryty, gdy okno podglądu jest zminimalizowane).
static void BarPlace()
{
    if (!g_bar) return;
    HWND v = g_v.wnd;
    if (IsIconic(v) || !IsWindowVisible(v)) { ShowWindow(g_bar, SW_HIDE); return; }
    RECT rc; GetClientRect(v, &rc);
    POINT p = { rc.right, 0 };
    ClientToScreen(v, &p);
    float sc = GetDpiForWindow(v) / 96.0f;
    int w = (int)(BarWidthDip() * sc), h = (int)((BarBtn + 2 * BarPad) * sc), m = (int)(10 * sc);
    RECT old; GetWindowRect(g_bar, &old);
    bool resized = old.right - old.left != w || old.bottom - old.top != h;
    if (resized) SetWindowRgn(g_bar, CreateRoundRectRgn(0, 0, w + 1, h + 1, (int)(10 * sc), (int)(10 * sc)), FALSE);
    if (resized || old.left != p.x - w - m || old.top != p.y + m || !IsWindowVisible(g_bar))
        SetWindowPos(g_bar, nullptr, p.x - w - m, p.y + m, w, h, SWP_NOACTIVATE | SWP_NOZORDER | SWP_SHOWWINDOW);
    // Dymki z opisem przycisków (pasek ma same ikony).
    for (int i = 0; i < 2 && g_barTip; i++)
    {
        TOOLINFOW ti = { sizeof(ti) };
        ti.hwnd = g_bar; ti.uId = i;
        ti.rect = BarButtonRect(i, sc);
        if (BarHasStatus()) ti.rect = {};
        ti.lpszText = const_cast<LPWSTR>(i == 0 ? L"Zrzut obrazu (PNG w folderze Obrazy)"
            : g_recording ? L"Zatrzymaj nagrywanie" : L"Nagrywaj obraz (MP4 w folderze Wideo)");
        SendMessageW(g_barTip, TTM_NEWTOOLRECTW, 0, (LPARAM)&ti);
        SendMessageW(g_barTip, TTM_UPDATETIPTEXTW, 0, (LPARAM)&ti);
    }
}

static void CreateBar(HINSTANCE inst)
{
    WNDCLASSW bc = {};
    bc.lpfnWndProc = BarProc;
    bc.hInstance = inst;
    bc.lpszClassName = L"StraznikPasekNagrywania";
    RegisterClassW(&bc);
    g_bar = CreateWindowExW(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, bc.lpszClassName, L"", WS_POPUP,
                            0, 0, 10, 10, g_v.wnd, nullptr, inst, nullptr); // właściciel = okno podglądu (zawsze nad nim)
    SetWindowDisplayAffinity(g_bar, WDA_EXCLUDEFROMCAPTURE); // nie trafia też do nagrań ekranu innymi programami
    SetTimer(g_bar, 1, 500, nullptr); // licznik czasu nagrania i znikanie komunikatów
    g_barTip = CreateWindowExW(WS_EX_TOPMOST, TOOLTIPS_CLASSW, nullptr, WS_POPUP | TTS_ALWAYSTIP | TTS_NOPREFIX,
                               CW_USEDEFAULT, CW_USEDEFAULT, CW_USEDEFAULT, CW_USEDEFAULT, g_bar, nullptr, inst, nullptr);
    for (int i = 0; i < 2 && g_barTip; i++)
    {
        TOOLINFOW ti = { sizeof(ti) };
        ti.uFlags = TTF_SUBCLASS;
        ti.hwnd = g_bar; ti.uId = i;
        ti.lpszText = const_cast<LPWSTR>(L"");
        SendMessageW(g_barTip, TTM_ADDTOOLW, 0, (LPARAM)&ti);
    }
}

static LRESULT CALLBACK ViewerProc(HWND h, UINT msg, WPARAM wp, LPARAM lp)
{
    switch (msg)
    {
    case WM_APP_INIT:
        return g_r.Init(h, g_v.w, g_v.h) ? 1 : 0;
    case WM_APP_PRESENT:
    {
        double q = g_presentQueued.load();
        g_r.Present(h);
        if (q > 0) g_v.drawMs = g_v.drawMs * 0.8 + (NowMs() - q) * 0.2;
        return 0;
    }
    case WM_PAINT:
        if (g_r.haveImage) { ValidateRect(h, nullptr); g_r.Present(h); return 0; }
        break;
    case WM_SIZE:
        if (g_r.haveImage) g_r.Present(h);
        BarPlace();
        return 0;
    case WM_MOVE: BarPlace(); break;
    case WM_MOUSEMOVE: case WM_MOUSEWHEEL: case WM_MOUSEHWHEEL:
    case WM_LBUTTONDOWN: case WM_LBUTTONUP: case WM_LBUTTONDBLCLK:
    case WM_RBUTTONDOWN: case WM_RBUTTONUP: case WM_RBUTTONDBLCLK:
    case WM_MBUTTONDOWN: case WM_MBUTTONUP: case WM_MBUTTONDBLCLK:
    case WM_XBUTTONDOWN: case WM_XBUTTONUP: case WM_XBUTTONDBLCLK:
        if (HandleMouse(h, msg, wp, lp)) return (msg >= WM_XBUTTONDOWN && msg <= WM_XBUTTONDBLCLK) ? TRUE : 0;
        break;
    case WM_SETCURSOR:
        if (g_displayMode && !(GetWindowLongW(h, GWL_STYLE) & WS_CAPTION)) { SetCursor(nullptr); return TRUE; } // prezentacja: bez kursora ucznia
        if (g_control && LOWORD(lp) == HTCLIENT)
        {
            // Nad obrazem widać kursor ucznia (jest w obrazie) – własny chowamy.
            POINT pt; GetCursorPos(&pt); ScreenToClient(h, &pt);
            uint16_t x, y;
            if (ToRemote(pt.x, pt.y, x, y, false)) { SetCursor(nullptr); return TRUE; }
        }
        break;
    case WM_KEYDOWN:
        // Bez sterowania: F11 – pełny ekran, Esc – wyjście z pełnego ekranu.
        if (!g_control && (wp == VK_F11 || (wp == VK_ESCAPE && g_full))) { ToggleFullscreen(h); return 0; }
        break;
    case WM_APP_FULLSCREEN: ToggleFullscreen(h); return 0;
    case WM_SYSCOMMAND:
        if ((wp & 0xFFF0) == IDM_CONTROL) { SetControl(h, !g_control); return 0; }
        if ((wp & 0xFFF0) == IDM_FULL) { ToggleFullscreen(h); return 0; }
        break;
    case WM_ACTIVATE:
        if (LOWORD(wp) == WA_INACTIVE) ReleaseInput();
        break;
    case WM_CANCELMODE: case WM_CAPTURECHANGED:
        if (msg == WM_CANCELMODE || (HWND)lp != h) { for (int b = 1; b <= 5; b++) if (g_buttons & (1u << b)) SendEvent(InButton, 0, g_lastX, g_lastY, (int16_t)b); g_buttons = 0; }
        break;
    case WM_CLOSE:
        if (g_displayMode) { ShowWindow(h, SW_HIDE); return 0; } // uczeń chowa okno; pokaz trwa dalej
        break;
    case WM_DESTROY: ReleaseInput(); PostQuitMessage(0); return 0;
    }
    return DefWindowProcW(h, msg, wp, lp);
}

static int RunViewer(const std::wstring& title, bool control)
{
    g_out = GetStdHandle(STD_OUTPUT_HANDLE);
    SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    g_v.title = title;
    WNDCLASSW wc = {};
    wc.lpfnWndProc = ViewerProc;
    wc.hInstance = GetModuleHandleW(nullptr);
    wc.hCursor = LoadCursor(nullptr, IDC_ARROW);
    wc.lpszClassName = L"StraznikPodglad";
    wc.style = CS_DBLCLKS;
    wc.hIcon = LoadIcon(nullptr, IDI_APPLICATION);
    wc.hbrBackground = (HBRUSH)GetStockObject(BLACK_BRUSH);
    RegisterClassW(&wc);
    g_v.wnd = CreateWindowExW(0, wc.lpszClassName, title.c_str(), WS_OVERLAPPEDWINDOW, CW_USEDEFAULT, CW_USEDEFAULT,
                              1280, 760, nullptr, nullptr, wc.hInstance, nullptr);
    HMENU sys = GetSystemMenu(g_v.wnd, FALSE);
    AppendMenuW(sys, MF_SEPARATOR, 0, nullptr);
    AppendMenuW(sys, MF_STRING, IDM_CONTROL, L"Sterowanie myszą i klawiaturą");
    AppendMenuW(sys, MF_STRING, IDM_FULL, L"Pełny ekran\tF11, przy sterowaniu Ctrl+Alt+Pause");
    g_kbHook = SetWindowsHookExW(WH_KEYBOARD_LL, KeyboardHook, GetModuleHandleW(nullptr), 0);
    SetControl(g_v.wnd, control);
    CreateBar(wc.hInstance);
    ShowWindow(g_v.wnd, SW_SHOWMAXIMIZED);
    BarPlace();
    std::thread(ViewerReader).detach();
    MSG m;
    while (GetMessageW(&m, nullptr, 0, 0)) { TranslateMessage(&m); DispatchMessageW(&m); }
    StopRecordingAndWait(); // okno zamknięte w trakcie nagrywania – plik MP4 trzeba domknąć
    ExitProcess(0);
}

// ======================================================================
//          CZĘŚĆ NAUCZYCIELA: podgląd całej pracowni (miniatury)
// ======================================================================
// Od konsoli: PkWallText [nr][pole: 0 nazwa, 1 stan][UTF-8], PkWallVideo [nr][FrameHeader][H.264].
// Do konsoli: PkKeyFrame [nr], PkWallOpen [nr][0 = podgląd, 1 = sterowanie].

enum : uint8_t { PkWallVideo = 8, PkWallText = 9, PkWallOpen = 10 };

struct WallTile
{
    std::wstring name, status;
    H264Decoder dec;                                  // tylko wątek czytający
    int w = 0, h = 0;
    ID3D11Texture2D* tex = nullptr;
    ID3D11Texture2D* staging = nullptr;
    ID3D11VideoProcessorInputView* view = nullptr;
    bool have = false;
    RECT cell = {}, image = {};                       // układ (wątek okna)

    void ReleaseGpu() { SafeRelease(view); SafeRelease(staging); SafeRelease(tex); have = false; }
};

struct Wall
{
    HWND wnd = nullptr;
    std::recursive_mutex lock;
    std::vector<std::unique_ptr<WallTile>> tiles;     // indeks = numer od konsoli
    ID3D11Device* dev = nullptr;
    ID3D11DeviceContext* ctx = nullptr;
    IDXGISwapChain1* sc = nullptr;
    ID3D11VideoDevice* vdev = nullptr;
    ID3D11VideoContext* vctx = nullptr;
    ID3D11VideoProcessorEnumerator* en = nullptr;
    ID3D11VideoProcessor* vp = nullptr;
    ID3D11VideoProcessorOutputView* outView = nullptr;
    ID2D1Factory* d2f = nullptr;
    ID2D1RenderTarget* d2 = nullptr;
    ID2D1SolidColorBrush* brush = nullptr;
    IDWriteFactory* dw = nullptr;
    IDWriteTextFormat* fName = nullptr;
    IDWriteTextFormat* fStatus = nullptr;
    int bw = 0, bh = 0;
    float scale = 1;
    int hover = -1;
    std::atomic<bool> dirty{ false };
    std::string error;
};

static Wall g_w;

static D2D1_COLOR_F Rgb(UINT32 rgb, float a = 1) { return D2D1::ColorF(rgb, a); }

static bool WallInitGpu(HWND wnd)
{
    auto& w = g_w;
    D3D_FEATURE_LEVEL fl;
    if (FAILED(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT, nullptr, 0, D3D11_SDK_VERSION, &w.dev, &fl, &w.ctx)))
    { w.error = "D3D11CreateDevice"; return false; }
    ID3D10Multithread* mt = nullptr;
    if (SUCCEEDED(w.ctx->QueryInterface(IID_PPV_ARGS(&mt)))) { mt->SetMultithreadProtected(TRUE); mt->Release(); }

    IDXGIDevice* dxdev = nullptr; IDXGIAdapter* ad = nullptr; IDXGIFactory2* fac = nullptr;
    w.dev->QueryInterface(IID_PPV_ARGS(&dxdev));
    dxdev->GetAdapter(&ad);
    ad->GetParent(IID_PPV_ARGS(&fac));
    DXGI_SWAP_CHAIN_DESC1 d = {};
    d.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    d.SampleDesc.Count = 1;
    d.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
    d.BufferCount = 2;
    d.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
    d.AlphaMode = DXGI_ALPHA_MODE_IGNORE;
    HRESULT hr = fac->CreateSwapChainForHwnd(w.dev, wnd, &d, nullptr, nullptr, &w.sc);
    if (SUCCEEDED(hr)) fac->MakeWindowAssociation(wnd, DXGI_MWA_NO_ALT_ENTER);
    fac->Release(); ad->Release(); dxdev->Release();
    if (FAILED(hr)) { w.error = "CreateSwapChainForHwnd"; return false; }

    if (FAILED(w.dev->QueryInterface(IID_PPV_ARGS(&w.vdev))) || FAILED(w.ctx->QueryInterface(IID_PPV_ARGS(&w.vctx))))
    { w.error = "brak procesora wideo"; return false; }
    D3D11_VIDEO_PROCESSOR_CONTENT_DESC cd = {};
    cd.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
    cd.InputWidth = 480; cd.InputHeight = 270; cd.OutputWidth = 1920; cd.OutputHeight = 1080;
    cd.InputFrameRate = { 10, 1 }; cd.OutputFrameRate = { 60, 1 };
    cd.Usage = D3D11_VIDEO_USAGE_OPTIMAL_SPEED;
    if (FAILED(w.vdev->CreateVideoProcessorEnumerator(&cd, &w.en)) || FAILED(w.vdev->CreateVideoProcessor(w.en, 0, &w.vp)))
    { w.error = "CreateVideoProcessor"; return false; }
    D3D11_VIDEO_PROCESSOR_COLOR_SPACE in = {};
    in.Nominal_Range = D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_16_235;   // BT.601, zakres 16–235 – tak koduje uczeń
    w.vctx->VideoProcessorSetStreamColorSpace(w.vp, 0, &in);
    D3D11_VIDEO_PROCESSOR_COLOR_SPACE out = {};
    w.vctx->VideoProcessorSetOutputColorSpace(w.vp, &out);
    w.vctx->VideoProcessorSetStreamFrameFormat(w.vp, 0, D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);
    w.vctx->VideoProcessorSetStreamAutoProcessingMode(w.vp, 0, FALSE);

    D2D1_FACTORY_OPTIONS fo = {};
    if (FAILED(D2D1CreateFactory(D2D1_FACTORY_TYPE_MULTI_THREADED, __uuidof(ID2D1Factory), &fo, (void**)&w.d2f)) ||
        FAILED(DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED, __uuidof(IDWriteFactory), (IUnknown**)&w.dw)))
    { w.error = "Direct2D"; return false; }
    w.scale = GetDpiForWindow(wnd) / 96.0f;
    w.dw->CreateTextFormat(L"Segoe UI", nullptr, DWRITE_FONT_WEIGHT_SEMI_BOLD, DWRITE_FONT_STYLE_NORMAL, DWRITE_FONT_STRETCH_NORMAL,
                           13.5f * w.scale, L"pl-pl", &w.fName);
    w.dw->CreateTextFormat(L"Segoe UI", nullptr, DWRITE_FONT_WEIGHT_NORMAL, DWRITE_FONT_STYLE_NORMAL, DWRITE_FONT_STRETCH_NORMAL,
                           12.5f * w.scale, L"pl-pl", &w.fStatus);
    for (auto* f : { w.fName, w.fStatus })
    {
        f->SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
        f->SetWordWrapping(DWRITE_WORD_WRAPPING_NO_WRAP);
        DWRITE_TRIMMING trim = { DWRITE_TRIMMING_GRANULARITY_CHARACTER, 0, 0 };
        f->SetTrimming(&trim, nullptr);
    }
    return true;
}

// Bufor okna o nowym rozmiarze: widok wyjścia dla procesora wideo i powierzchnia do rysowania napisów.
static bool WallTargets(int cw, int ch)
{
    auto& w = g_w;
    if (cw == w.bw && ch == w.bh && w.outView && w.d2) return true;
    SafeRelease(w.outView); SafeRelease(w.brush); SafeRelease(w.d2);
    if (FAILED(w.sc->ResizeBuffers(0, cw, ch, DXGI_FORMAT_UNKNOWN, 0))) return false;
    w.bw = cw; w.bh = ch;
    ID3D11Texture2D* back = nullptr;
    if (FAILED(w.sc->GetBuffer(0, IID_PPV_ARGS(&back)))) return false;
    D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC ov = {};
    ov.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
    w.vdev->CreateVideoProcessorOutputView(back, w.en, &ov, &w.outView);
    IDXGISurface* surf = nullptr;
    back->QueryInterface(IID_PPV_ARGS(&surf));
    back->Release();
    D2D1_RENDER_TARGET_PROPERTIES rp = D2D1::RenderTargetProperties(D2D1_RENDER_TARGET_TYPE_DEFAULT,
        D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_IGNORE), 96, 96);
    HRESULT hr = surf ? w.d2f->CreateDxgiSurfaceRenderTarget(surf, &rp, &w.d2) : E_FAIL;
    SafeRelease(surf);
    if (FAILED(hr)) return false;
    w.d2->CreateSolidColorBrush(Rgb(0xFFFFFF), &w.brush);
    w.d2->SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
    return w.outView != nullptr;
}

// Siatka: liczba kolumn dająca największe obrazy 16:9 w oknie.
static void WallLayout(int cw, int ch)
{
    auto& w = g_w;
    std::vector<WallTile*> list;
    for (auto& t : w.tiles) if (t && !t->name.empty()) list.push_back(t.get());
    int n = (int)list.size();
    if (!n) return;
    float pad = 10 * w.scale, label = 26 * w.scale;
    int bestCols = 1; float bestArea = -1;
    for (int c = 1; c <= n; c++)
    {
        int r = (n + c - 1) / c;
        float cellW = (cw - pad * (c + 1)) / c, imgH = (ch - pad * (r + 1)) / r - label;
        if (cellW <= 0 || imgH <= 0) continue;
        float iw = std::min(cellW, imgH * 16 / 9), ih = iw * 9 / 16;
        if (iw * ih > bestArea) { bestArea = iw * ih; bestCols = c; }
    }
    int c = bestCols, r = (n + c - 1) / c;
    float cellW = (cw - pad * (c + 1)) / c, cellH = (ch - pad * (r + 1)) / r;
    float iw = std::min(cellW, (cellH - label) * 16 / 9), ih = iw * 9 / 16;
    float tileW = iw, tileH = ih + label;
    float offX = (cw - (tileW * c + pad * (c - 1))) / 2, offY = (ch - (tileH * r + pad * (r - 1))) / 2;
    for (int i = 0; i < n; i++)
    {
        auto* t = list[i];
        float x = offX + (i % c) * (tileW + pad), y = offY + (i / c) * (tileH + pad);
        t->cell = { (LONG)x, (LONG)y, (LONG)(x + tileW), (LONG)(y + tileH) };
        // Obraz w proporcjach strumienia (zwykle 16:9), wyśrodkowany nad paskiem z nazwą.
        float aw = iw, ah = ih;
        if (t->w > 0 && t->h > 0) { float s = std::min(iw / t->w, ih / t->h); aw = t->w * s; ah = t->h * s; }
        float ix = x + (iw - aw) / 2, iy = y + (ih - ah) / 2;
        t->image = { (LONG)ix, (LONG)iy, (LONG)(ix + aw), (LONG)(iy + ah) };
    }
}

static void WallRender()
{
    auto& w = g_w;
    std::lock_guard<std::recursive_mutex> g(w.lock);
    if (!w.sc) return;
    RECT rc; GetClientRect(w.wnd, &rc);
    int cw = std::max<LONG>(rc.right, 1), ch = std::max<LONG>(rc.bottom, 1);
    if (!WallTargets(cw, ch)) return;
    WallLayout(cw, ch);

    w.d2->BeginDraw();
    w.d2->Clear(Rgb(0x12121A));
    bool any = false;
    for (size_t i = 0; i < w.tiles.size(); i++)
    {
        auto* t = w.tiles[i].get();
        if (!t || t->name.empty()) continue;
        any = true;
        D2D1_ROUNDED_RECT rr = { D2D1::RectF((float)t->cell.left, (float)t->cell.top, (float)t->cell.right, (float)t->cell.bottom), 6 * w.scale, 6 * w.scale };
        w.brush->SetColor(Rgb(0x1E1F2C));
        w.d2->FillRoundedRectangle(rr, w.brush);
        w.brush->SetColor(Rgb(0x0A0A10));
        w.d2->FillRectangle(D2D1::RectF((float)t->image.left, (float)t->image.top, (float)t->image.right, (float)t->image.bottom), w.brush);
    }
    if (!any)
    {
        w.brush->SetColor(Rgb(0x9A9AB0));
        w.d2->DrawTextW(L"Brak stanowisk", 14, w.fStatus, D2D1::RectF(0, 0, (float)cw, (float)ch), w.brush);
    }
    w.d2->EndDraw();

    for (auto& tp : w.tiles)
    {
        auto* t = tp.get();
        if (!t || t->name.empty() || !t->have || !t->view) continue;
        RECT src = { 0, 0, t->w, t->h };
        w.vctx->VideoProcessorSetStreamSourceRect(w.vp, 0, TRUE, &src);
        w.vctx->VideoProcessorSetStreamDestRect(w.vp, 0, TRUE, &t->image);
        w.vctx->VideoProcessorSetOutputTargetRect(w.vp, TRUE, &t->image);
        D3D11_VIDEO_PROCESSOR_STREAM st = {};
        st.Enable = TRUE;
        st.pInputSurface = t->view;
        w.vctx->VideoProcessorBlt(w.vp, w.outView, 0, 1, &st);
    }

    w.d2->BeginDraw();
    for (size_t i = 0; i < w.tiles.size(); i++)
    {
        auto* t = w.tiles[i].get();
        if (!t || t->name.empty()) continue;
        float x0 = (float)t->cell.left, x1 = (float)t->cell.right, yl = (float)t->image.bottom, y1 = (float)t->cell.bottom;
        float m = 8 * w.scale;
        std::wstring st = t->status;
        if (st.empty() && !t->have) st = L"łączenie…";
        w.brush->SetColor(Rgb(0xF2F2F8));
        w.d2->DrawTextW(t->name.c_str(), (UINT32)t->name.size(), w.fName, D2D1::RectF(x0 + m, yl, x1 - m, y1), w.brush);
        if (!t->have)
        {
            w.brush->SetColor(Rgb(0x9A9AB0));
            w.fStatus->SetTextAlignment(DWRITE_TEXT_ALIGNMENT_CENTER);
            w.d2->DrawTextW(st.c_str(), (UINT32)st.size(), w.fStatus,
                D2D1::RectF((float)t->image.left + m, (float)t->image.top, (float)t->image.right - m, (float)t->image.bottom), w.brush);
            w.fStatus->SetTextAlignment(DWRITE_TEXT_ALIGNMENT_LEADING);
        }
        if ((int)i == w.hover)
        {
            w.brush->SetColor(Rgb(0x8A3CFF));
            D2D1_ROUNDED_RECT rr = { D2D1::RectF(x0 + 1, (float)t->cell.top + 1, x1 - 1, y1 - 1), 6 * w.scale, 6 * w.scale };
            w.d2->DrawRoundedRectangle(rr, w.brush, 2 * w.scale);
        }
    }
    w.d2->EndDraw();
    w.sc->Present(1, 0);
}

static void WallRequestRender()
{
    if (!g_w.dirty.exchange(true)) PostMessageW(g_w.wnd, WM_APP_PRESENT, 0, 0);
}

static WallTile& WallTileAt(int idx)
{
    auto& v = g_w.tiles;
    if ((int)v.size() <= idx) v.resize(idx + 1);
    if (!v[idx]) v[idx] = std::make_unique<WallTile>();
    return *v[idx];
}

// Nowa klatka kafelka -> tekstura NV12 na karcie (wątek czytający, pod blokadą).
static void WallUpload(WallTile& t, const BYTE* src, LONG pitch, int planeH)
{
    auto& w = g_w;
    if (!t.tex)
    {
        D3D11_TEXTURE2D_DESC td = {};
        td.Width = t.w; td.Height = t.h; td.MipLevels = 1; td.ArraySize = 1; td.Format = DXGI_FORMAT_NV12;
        td.SampleDesc.Count = 1; td.Usage = D3D11_USAGE_DEFAULT;
        D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC iv = {};
        iv.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
        const UINT binds[] = { D3D11_BIND_RENDER_TARGET, 0u, (UINT)D3D11_BIND_DECODER, D3D11_BIND_SHADER_RESOURCE };
        for (UINT bf : binds)
        {
            td.BindFlags = bf;
            SafeRelease(t.tex);
            if (FAILED(w.dev->CreateTexture2D(&td, nullptr, &t.tex))) continue;
            if (SUCCEEDED(w.vdev->CreateVideoProcessorInputView(t.tex, w.en, &iv, &t.view))) break;
        }
        td.Usage = D3D11_USAGE_STAGING; td.BindFlags = 0; td.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
        if (!t.view || FAILED(w.dev->CreateTexture2D(&td, nullptr, &t.staging))) { t.ReleaseGpu(); t.status = L"błąd wyświetlania"; return; }
    }
    D3D11_MAPPED_SUBRESOURCE m;
    if (FAILED(w.ctx->Map(t.staging, 0, D3D11_MAP_WRITE, 0, &m))) return;
    BYTE* dst = (BYTE*)m.pData;
    for (int r = 0; r < t.h; r++) memcpy(dst + (size_t)r * m.RowPitch, src + (size_t)r * pitch, t.w);
    const BYTE* uv = src + (size_t)pitch * planeH;
    BYTE* duv = dst + (size_t)m.RowPitch * t.h;
    for (int r = 0; r < t.h / 2; r++) memcpy(duv + (size_t)r * m.RowPitch, uv + (size_t)r * pitch, t.w);
    w.ctx->Unmap(t.staging, 0);
    w.ctx->CopyResource(t.tex, t.staging);
    t.have = true;
}

static void WallReader()
{
    CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    MFStartup(MF_VERSION, MFSTARTUP_LITE);
    HANDLE in = GetStdHandle(STD_INPUT_HANDLE);
    uint8_t type;
    std::vector<BYTE> data;
    bool first = true;
    while (ReadPacket(in, type, data, &first))
    {
        if (data.size() < 2) continue;
        int idx = data[0];
        if (type == PkWallText)
        {
            std::string text((const char*)data.data() + 2, data.size() - 2);
            std::lock_guard<std::recursive_mutex> g(g_w.lock);
            auto& t = WallTileAt(idx);
            if (data[1] == 0) t.name = Wide(text);
            else
            {
                t.status = Wide(text);
                if (!t.status.empty()) { t.have = false; t.dec.Release(); } // rozłączony – po powrocie zaczynamy od klatki kluczowej
            }
            WallRequestRender();
        }
        else if (type == PkWallVideo && data.size() > 1 + sizeof(FrameHeader))
        {
            FrameHeader fh;
            memcpy(&fh, data.data() + 1, sizeof(fh));
            WallTile* tp;
            { std::lock_guard<std::recursive_mutex> g(g_w.lock); tp = &WallTileAt(idx); }
            auto& t = *tp;
            if (!t.dec.dec || (int)fh.width != t.w || (int)fh.height != t.h)
            {
                std::lock_guard<std::recursive_mutex> g(g_w.lock);
                t.ReleaseGpu();
                t.w = (int)fh.width; t.h = (int)fh.height;
                if (!t.dec.Init(t.w, t.h)) { t.status = L"brak dekodera H.264"; continue; }
            }
            const BYTE* h264 = data.data() + 1 + sizeof(FrameHeader);
            DWORD n = (DWORD)(data.size() - 1 - sizeof(FrameHeader));
            bool ok = t.dec.Decode(h264, n, [&](const BYTE* scan, LONG pitch, int planeH)
            {
                std::lock_guard<std::recursive_mutex> g(g_w.lock);
                WallUpload(t, scan, pitch, planeH);
                t.status.clear();
                WallRequestRender();
            });
            if (!ok) { BYTE b = (BYTE)idx; SendPacket(PkKeyFrame, &b, 1); }
        }
    }
    ExitProcess(0); // konsola zamknęła podgląd
}

static int WallHit(int x, int y)
{
    std::lock_guard<std::recursive_mutex> g(g_w.lock);
    for (size_t i = 0; i < g_w.tiles.size(); i++)
    {
        auto* t = g_w.tiles[i].get();
        if (t && !t->name.empty() && x >= t->cell.left && x < t->cell.right && y >= t->cell.top && y < t->cell.bottom) return (int)i;
    }
    return -1;
}

static void WallOpen(int idx, int mode)
{
    BYTE b[2] = { (BYTE)idx, (BYTE)mode };
    SendPacket(PkWallOpen, b, 2);
}

static LRESULT CALLBACK WallProc(HWND h, UINT msg, WPARAM wp, LPARAM lp)
{
    switch (msg)
    {
    case WM_APP_PRESENT: g_w.dirty = false; WallRender(); return 0;
    case WM_PAINT: ValidateRect(h, nullptr); WallRender(); return 0;
    case WM_SIZE: WallRender(); return 0;
    case WM_DPICHANGED:
    {
        RECT* r = (RECT*)lp;
        SetWindowPos(h, nullptr, r->left, r->top, r->right - r->left, r->bottom - r->top, SWP_NOZORDER | SWP_NOACTIVATE);
        return 0;
    }
    case WM_MOUSEMOVE:
    {
        int hit = WallHit(GET_X_LPARAM(lp), GET_Y_LPARAM(lp));
        if (hit != g_w.hover)
        {
            g_w.hover = hit;
            TRACKMOUSEEVENT tme = { sizeof(tme), TME_LEAVE, h, 0 };
            TrackMouseEvent(&tme);
            WallRequestRender();
        }
        return 0;
    }
    case WM_MOUSELEAVE: if (g_w.hover != -1) { g_w.hover = -1; WallRequestRender(); } return 0;
    case WM_LBUTTONDBLCLK:
    {
        int hit = WallHit(GET_X_LPARAM(lp), GET_Y_LPARAM(lp));
        Dbg("wall dblclk %d,%d -> %d", GET_X_LPARAM(lp), GET_Y_LPARAM(lp), hit);
        if (hit >= 0) WallOpen(hit, 0);
        return 0;
    }
    case WM_RBUTTONUP:
    {
        int hit = WallHit(GET_X_LPARAM(lp), GET_Y_LPARAM(lp));
        if (hit < 0) return 0;
        HMENU m = CreatePopupMenu();
        AppendMenuW(m, MF_STRING, 1, L"Podgląd na żywo\tdwuklik");
        AppendMenuW(m, MF_STRING, 2, L"Steruj komputerem");
        POINT pt = { GET_X_LPARAM(lp), GET_Y_LPARAM(lp) };
        ClientToScreen(h, &pt);
        int cmd = TrackPopupMenu(m, TPM_RETURNCMD | TPM_RIGHTBUTTON, pt.x, pt.y, 0, h, nullptr);
        DestroyMenu(m);
        if (cmd) WallOpen(hit, cmd - 1);
        return 0;
    }
    case WM_KEYDOWN:
        if (wp == VK_F11 || (wp == VK_ESCAPE && g_full)) { ToggleFullscreen(h); return 0; }
        break;
    case WM_SYSCOMMAND:
        if ((wp & 0xFFF0) == IDM_FULL) { ToggleFullscreen(h); return 0; }
        break;
    case WM_DESTROY: PostQuitMessage(0); return 0;
    }
    return DefWindowProcW(h, msg, wp, lp);
}

static int RunWall(const std::wstring& title)
{
    SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    g_out = GetStdHandle(STD_OUTPUT_HANDLE);
    WNDCLASSW wc = {};
    wc.lpfnWndProc = WallProc;
    wc.hInstance = GetModuleHandleW(nullptr);
    wc.hCursor = LoadCursor(nullptr, IDC_ARROW);
    wc.lpszClassName = L"StraznikPracownia";
    wc.style = CS_DBLCLKS;
    wc.hIcon = LoadIcon(nullptr, IDI_APPLICATION);
    wc.hbrBackground = CreateSolidBrush(RGB(0x12, 0x12, 0x1A));
    RegisterClassW(&wc);
    g_w.wnd = CreateWindowExW(0, wc.lpszClassName, title.c_str(), WS_OVERLAPPEDWINDOW, CW_USEDEFAULT, CW_USEDEFAULT,
                              1280, 760, nullptr, nullptr, wc.hInstance, nullptr);
    HMENU sys = GetSystemMenu(g_w.wnd, FALSE);
    AppendMenuW(sys, MF_SEPARATOR, 0, nullptr);
    AppendMenuW(sys, MF_STRING, IDM_FULL, L"Pełny ekran\tF11");
    if (!WallInitGpu(g_w.wnd))
    {
        MessageBoxW(g_w.wnd, (L"Nie udało się przygotować wyświetlania: " + Wide(g_w.error)).c_str(), title.c_str(), MB_ICONERROR);
        return 1;
    }
    ShowWindow(g_w.wnd, SW_SHOWMAXIMIZED);
    std::thread(WallReader).detach();
    MSG m;
    while (GetMessageW(&m, nullptr, 0, 0)) { TranslateMessage(&m); DispatchMessageW(&m); }
    ExitProcess(0);
}

// ======================================================================
//     CZĘŚĆ UCZNIA: ekran nauczyciela i blokada ekranu (tryb „display”)
// ======================================================================
// Od agenta: PkDisplay [tryb][blokada wejścia][UTF-8 komunikat], PkVideo (obraz ekranu nauczyciela).
// Tryby: 0 nic (okna ukryte), 1 blokada (czarny ekran z komunikatem), 2 ekran nauczyciela na pełnym ekranie,
// 3 ekran nauczyciela w zwykłym oknie. Do agenta: PkKeyFrame (prośba o klatkę kluczową).

enum : uint8_t { PkDisplay = 11 };

static HWND g_lockWnd = nullptr;
static std::mutex g_dispLock;
static int g_dispMode = 0;
static bool g_dispBlock = false;
static std::wstring g_dispMessage;
static HHOOK g_blockKb = nullptr, g_blockMouse = nullptr;
static const UINT WM_APP_DISPLAY = WM_APP + 4;

// Blokada myszy i klawiatury ucznia. Zdarzenia wstrzyknięte (np. sterowanie nauczyciela) przepuszczamy.
static LRESULT CALLBACK BlockKeyboard(int code, WPARAM wp, LPARAM lp)
{
    if (code == HC_ACTION && !(reinterpret_cast<KBDLLHOOKSTRUCT*>(lp)->flags & LLKHF_INJECTED)) return 1;
    return CallNextHookEx(g_blockKb, code, wp, lp);
}
static LRESULT CALLBACK BlockMouse(int code, WPARAM wp, LPARAM lp)
{
    if (code == HC_ACTION && !(reinterpret_cast<MSLLHOOKSTRUCT*>(lp)->flags & LLMHF_INJECTED)) return 1;
    return CallNextHookEx(g_blockMouse, code, wp, lp);
}
static void SetInputBlocked(bool on)
{
    if (on && !g_blockKb)
    {
        g_blockKb = SetWindowsHookExW(WH_KEYBOARD_LL, BlockKeyboard, GetModuleHandleW(nullptr), 0);
        g_blockMouse = SetWindowsHookExW(WH_MOUSE_LL, BlockMouse, GetModuleHandleW(nullptr), 0);
    }
    else if (!on && g_blockKb)
    {
        UnhookWindowsHookEx(g_blockKb); UnhookWindowsHookEx(g_blockMouse);
        g_blockKb = g_blockMouse = nullptr;
    }
}

static RECT PrimaryRect()
{
    MONITORINFO mi = { sizeof(mi) };
    GetMonitorInfoW(MonitorFromPoint({ 0, 0 }, MONITOR_DEFAULTTOPRIMARY), &mi);
    return mi.rcMonitor;
}

// Czy nad oknem leży jakieś widoczne okno, które je zasłania (choćby częściowo)?
static bool IsCovered(HWND w)
{
    RECT r; if (!GetWindowRect(w, &r)) return false;
    for (HWND p = GetWindow(w, GW_HWNDPREV); p; p = GetWindow(p, GW_HWNDPREV))
    {
        if (!IsWindowVisible(p) || IsIconic(p)) continue;
        BOOL cloaked = FALSE;
        DwmGetWindowAttribute(p, DWMWA_CLOAKED, &cloaked, sizeof(cloaked));
        if (cloaked) continue;
        RECT o, x;
        if (GetWindowRect(p, &o) && IntersectRect(&x, &o, &r)) return true;
    }
    return false;
}

static LRESULT CALLBACK LockProc(HWND h, UINT msg, WPARAM wp, LPARAM lp)
{
    switch (msg)
    {
    case WM_PAINT:
    {
        PAINTSTRUCT ps;
        HDC dc = BeginPaint(h, &ps);
        RECT all; GetClientRect(h, &all);
        FillRect(dc, &all, (HBRUSH)GetStockObject(BLACK_BRUSH));
        std::wstring text;
        { std::lock_guard<std::mutex> g(g_dispLock); text = g_dispMessage; }
        if (!text.empty())
        {
            // Komunikat na środku ekranu głównego (okno blokady zakrywa wszystkie monitory).
            RECT p = PrimaryRect();
            POINT o = { 0, 0 }; ClientToScreen(h, &o);
            OffsetRect(&p, -o.x, -o.y);
            float sc = GetDpiForWindow(h) / 96.0f;
            HFONT icon = CreateFontW(-(int)(64 * sc), 0, 0, 0, FW_NORMAL, 0, 0, 0, DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, L"Segoe Fluent Icons");
            HFONT font = CreateFontW(-(int)(30 * sc), 0, 0, 0, FW_SEMIBOLD, 0, 0, 0, DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, L"Segoe UI");
            SetBkMode(dc, TRANSPARENT);
            int cy = (p.top + p.bottom) / 2;
            RECT ri = { p.left, cy - (int)(120 * sc), p.right, cy - (int)(20 * sc) };
            HGDIOBJ old = SelectObject(dc, icon);
            SetTextColor(dc, RGB(0x8A, 0x3C, 0xFF));
            DrawTextW(dc, L"\xE72E", 1, &ri, DT_CENTER | DT_BOTTOM | DT_SINGLELINE);
            SelectObject(dc, font);
            SetTextColor(dc, RGB(0xF2, 0xF2, 0xF8));
            RECT rt = { p.left + (int)(60 * sc), cy + (int)(10 * sc), p.right - (int)(60 * sc), p.bottom };
            DrawTextW(dc, text.c_str(), (int)text.size(), &rt, DT_CENTER | DT_TOP | DT_WORDBREAK);
            SelectObject(dc, old);
            DeleteObject(icon); DeleteObject(font);
        }
        EndPaint(h, &ps);
        return 0;
    }
    case WM_ERASEBKGND: return 1;
    case WM_SETCURSOR: SetCursor(nullptr); return TRUE;
    case WM_CLOSE: return 0; // uczeń nie zamknie blokady
    case WM_TIMER:
    {
        // Coś „zawsze na wierzchu” mogło nas przykryć – wracamy na wierzch. Tylko gdy kolejność naprawdę się zmieniła:
        // każde przestawienie okien to dodatkowe składanie ekranu, a dawniej czarne okno blokady na chwilę
        // wskakiwało nad obraz nauczyciela (u ucznia: czarne mignięcie co jakiś czas).
        if (!IsWindowVisible(h)) return 0;
        const UINT f = SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOREDRAW;
        HWND v = g_v.wnd;
        if (g_dispMode == 2 && IsWindowVisible(v))
        {
            if (IsCovered(v)) SetWindowPos(v, HWND_TOPMOST, 0, 0, 0, 0, f);
            if (GetWindow(v, GW_HWNDNEXT) != h) SetWindowPos(h, v, 0, 0, 0, 0, f); // blokada tuż pod obrazem
        }
        else if (IsCovered(h)) SetWindowPos(h, HWND_TOPMOST, 0, 0, 0, 0, f);
        return 0;
    }
    }
    return DefWindowProcW(h, msg, wp, lp);
}

// Stan z agenta -> okna (wątek okien).
static void ApplyDisplay()
{
    int mode; bool block;
    { std::lock_guard<std::mutex> g(g_dispLock); mode = g_dispMode; block = g_dispBlock; }
    int vx = GetSystemMetrics(SM_XVIRTUALSCREEN), vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
    int vw = GetSystemMetrics(SM_CXVIRTUALSCREEN), vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);
    HWND v = g_v.wnd;
    if (mode == 1 || mode == 2)
    {
        SetWindowPos(g_lockWnd, HWND_TOPMOST, vx, vy, vw, vh, SWP_SHOWWINDOW | SWP_NOACTIVATE);
        InvalidateRect(g_lockWnd, nullptr, FALSE);
    }
    else ShowWindow(g_lockWnd, SW_HIDE);

    if (mode == 2)
    {
        RECT p = PrimaryRect();
        SetWindowLongW(v, GWL_STYLE, WS_POPUP);
        SetWindowLongW(v, GWL_EXSTYLE, WS_EX_TOOLWINDOW | WS_EX_TOPMOST);
        SetWindowPos(v, HWND_TOPMOST, p.left, p.top, p.right - p.left, p.bottom - p.top, SWP_SHOWWINDOW | SWP_FRAMECHANGED);
        SetWindowPos(g_lockWnd, v, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE); // blokada pod obrazem
    }
    else if (mode == 3)
    {
        if (!(GetWindowLongW(v, GWL_STYLE) & WS_CAPTION))
        {
            RECT p = PrimaryRect();
            int w = (p.right - p.left) * 2 / 3, h = (p.bottom - p.top) * 2 / 3;
            SetWindowLongW(v, GWL_STYLE, WS_OVERLAPPEDWINDOW);
            SetWindowLongW(v, GWL_EXSTYLE, 0);
            SetWindowPos(v, HWND_NOTOPMOST, p.left + (p.right - p.left - w) / 2, p.top + (p.bottom - p.top - h) / 2, w, h, SWP_SHOWWINDOW | SWP_FRAMECHANGED);
        }
        else ShowWindow(v, SW_SHOW);
    }
    else ShowWindow(v, SW_HIDE);
    if (mode == 2 || mode == 3) SetForegroundWindow(v);
    SetInputBlocked(block && (mode == 1 || mode == 2));
    if (mode == 1 || mode == 2)
    {
        // Kursor ucznia znika od razu: Windows pyta okno o kursor dopiero przy ruchu myszy (a mysz jest zablokowana),
        // więc przesuwamy go o piksel i z powrotem.
        POINT pt;
        GetCursorPos(&pt);
        SetCursorPos(pt.x + 1, pt.y);
        SetCursorPos(pt.x, pt.y);
        SetCursor(nullptr);
    }
}

// Przygotowanie okna i dekodera trwa (karta graficzna, ~0,2–1 s). Robimy to w osobnym wątku, a wątek czytający
// w tym czasie odbiera dalej i wyrzuca klatki – kolejka w agencie się nie zapycha. Gdy gotowe: prośba o klatkę
// kluczową i obraz od niej.
static std::atomic<int> g_dispInit{ 0 };     // 0 = trzeba przygotować, 1 = w toku, 2 = gotowe
static std::atomic<bool> g_dispWaitKey{ false };
static std::atomic<double> g_dispInitRetry{ 0 };

static void DisplayReader()
{
    CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    MFStartup(MF_VERSION, MFSTARTUP_LITE);
    HANDLE in = GetStdHandle(STD_INPUT_HANDLE);
    uint8_t type;
    std::vector<BYTE> data;
    bool first = true;
    while (ReadPacket(in, type, data, &first))
    {
        if (type == PkDisplay && data.size() >= 2)
        {
            int old;
            {
                std::lock_guard<std::mutex> g(g_dispLock);
                old = g_dispMode;
                g_dispMode = data[0];
                g_dispBlock = data[1] != 0;
                g_dispMessage = Wide(std::string((const char*)data.data() + 2, data.size() - 2));
            }
            if ((g_dispMode == 2 || g_dispMode == 3) && old != 2 && old != 3)
            {
                g_dispWaitKey = true; // obraz od pierwszej pełnej klatki
                RequestKeyframe();
            }
            PostMessageW(g_lockWnd, WM_APP_DISPLAY, 0, 0);
        }
        else if (type == PkVideo && data.size() > sizeof(FrameHeader))
        {
            FrameHeader fh;
            memcpy(&fh, data.data(), sizeof(fh));
            int state = g_dispInit.load();
            if (state == 2 && ((int)fh.width != g_v.w || (int)fh.height != g_v.h)) { g_dispInit = state = 0; } // zmieniono rozdzielczość
            if (state != 2)
            {
                if (state == 0 && NowMs() >= g_dispInitRetry)
                {
                    g_dispInit = 1;
                    g_v.w = (int)fh.width; g_v.h = (int)fh.height;
                    std::thread([]
                    {
                        CoInitializeEx(nullptr, COINIT_MULTITHREADED);
                        bool ok = InitDecoding();
                        if (!ok) g_dispInitRetry = NowMs() + 2000;
                        g_dispWaitKey = true;
                        g_dispInit = ok ? 2 : 0;
                        if (ok) RequestKeyframe();
                    }).detach();
                }
                continue; // przygotowanie w toku – klatkę wyrzucamy
            }
            if (g_dispWaitKey)
            {
                if (!(fh.flags & 1)) continue; // czekamy na klatkę kluczową
                g_dispWaitKey = false;
            }
            DecodeAndShow(data.data() + sizeof(FrameHeader), (DWORD)(data.size() - sizeof(FrameHeader)), ShouldShow(in));
        }
    }
    ExitProcess(0); // agent zakończył pokaz i zdjął blokadę
}

static LRESULT CALLBACK DisplayHostProc(HWND h, UINT msg, WPARAM wp, LPARAM lp)
{
    if (msg == WM_APP_DISPLAY) { ApplyDisplay(); return 0; }
    return LockProc(h, msg, wp, lp);
}

static int RunDisplay()
{
    SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    g_out = GetStdHandle(STD_OUTPUT_HANDLE);
    g_displayMode = true;
    HINSTANCE inst = GetModuleHandleW(nullptr);

    WNDCLASSW lc = {};
    lc.lpfnWndProc = DisplayHostProc;
    lc.hInstance = inst;
    lc.lpszClassName = L"StraznikBlokada";
    lc.hbrBackground = (HBRUSH)GetStockObject(BLACK_BRUSH);
    RegisterClassW(&lc);
    g_lockWnd = CreateWindowExW(WS_EX_TOPMOST | WS_EX_TOOLWINDOW, lc.lpszClassName, L"Strażnik Pracowni", WS_POPUP,
                                0, 0, 100, 100, nullptr, nullptr, inst, nullptr);
    SetTimer(g_lockWnd, 1, 1000, nullptr);

    WNDCLASSW vc = {};
    vc.lpfnWndProc = ViewerProc;
    vc.hInstance = inst;
    vc.hCursor = LoadCursor(nullptr, IDC_ARROW);
    vc.lpszClassName = L"StraznikEkranNauczyciela";
    vc.hIcon = LoadIcon(nullptr, IDI_APPLICATION);
    vc.hbrBackground = (HBRUSH)GetStockObject(BLACK_BRUSH);
    RegisterClassW(&vc);
    g_v.title = L"Ekran nauczyciela";
    g_v.wnd = CreateWindowExW(0, vc.lpszClassName, g_v.title.c_str(), WS_OVERLAPPEDWINDOW, CW_USEDEFAULT, CW_USEDEFAULT,
                              1280, 720, nullptr, nullptr, inst, nullptr);

    std::thread(DisplayReader).detach();
    MSG m;
    while (GetMessageW(&m, nullptr, 0, 0)) { TranslateMessage(&m); DispatchMessageW(&m); }
    ExitProcess(0);
}

// Test opóźnienia dekodera: pakiety VIDEO na stdin, na stdout PkInfo "F" po każdej zdekodowanej klatce.
// ---------- Zrzuty ekranu jako JPEG (kafelki w konsoli) ----------

enum : uint8_t { PkJpeg = 12 };

// Piksele BGRA (w x h) -> JPEG.
static bool EncodePixels(int w, int h, std::vector<BYTE>& pixels, std::vector<BYTE>& out)
{
    IWICImagingFactory* wic = nullptr;
    IWICBitmap* bmp = nullptr;
    IStream* stream = nullptr;
    IWICBitmapEncoder* enc = nullptr;
    IWICBitmapFrameEncode* frame = nullptr;
    IPropertyBag2* props = nullptr;
    bool ok = false;
    if (SUCCEEDED(CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&wic))) &&
        SUCCEEDED(wic->CreateBitmapFromMemory(w, h, GUID_WICPixelFormat32bppBGRA, w * 4, (UINT)pixels.size(), pixels.data(), &bmp)) &&
        SUCCEEDED(CreateStreamOnHGlobal(nullptr, TRUE, &stream)) &&
        SUCCEEDED(wic->CreateEncoder(GUID_ContainerFormatJpeg, nullptr, &enc)) &&
        SUCCEEDED(enc->Initialize(stream, WICBitmapEncoderNoCache)) &&
        SUCCEEDED(enc->CreateNewFrame(&frame, &props)))
    {
        PROPBAG2 opt = {};
        opt.pstrName = const_cast<LPOLESTR>(L"ImageQuality");
        VARIANT v; VariantInit(&v); v.vt = VT_R4; v.fltVal = 0.72f;
        props->Write(1, &opt, &v);
        WICPixelFormatGUID fmt = GUID_WICPixelFormat24bppBGR;
        HGLOBAL mem = nullptr;
        if (SUCCEEDED(frame->Initialize(props)) && SUCCEEDED(frame->SetSize(w, h)) && SUCCEEDED(frame->SetPixelFormat(&fmt)) &&
            SUCCEEDED(frame->WriteSource(bmp, nullptr)) && SUCCEEDED(frame->Commit()) && SUCCEEDED(enc->Commit()) &&
            SUCCEEDED(GetHGlobalFromStream(stream, &mem)))
        {
            STATSTG st = {};
            stream->Stat(&st, STATFLAG_NONAME);
            const BYTE* data = (const BYTE*)GlobalLock(mem);
            out.assign(data, data + (size_t)st.cbSize.QuadPart);
            GlobalUnlock(mem);
            ok = !out.empty();
        }
    }
    SafeRelease(props); SafeRelease(frame); SafeRelease(enc); SafeRelease(stream); SafeRelease(bmp); SafeRelease(wic);
    return ok;
}

// Zawartość tekstury pośredniej (już zmniejszonej na karcie) -> JPEG.
static bool EncodeJpeg(Capture& cap, std::vector<BYTE>& out)
{
    D3D11_MAPPED_SUBRESOURCE m;
    if (FAILED(cap.ctx->Map(cap.staging, 0, D3D11_MAP_READ, 0, &m))) return false;
    std::vector<BYTE> pixels((size_t)cap.h * cap.w * 4);
    for (int y = 0; y < cap.h; y++)
        memcpy(&pixels[(size_t)y * cap.w * 4], (const BYTE*)m.pData + (size_t)y * m.RowPitch, (size_t)cap.w * 4);
    cap.ctx->Unmap(cap.staging, 0);
    return EncodePixels(cap.w, cap.h, pixels, out);
}

// Zapas: zrzut przez GDI (ekran główny, zmniejszony do 1/4). Duplikacja ekranu nie daje obrazu, dopóki na
// nieruchomym ekranie nic się nie zmieni – GDI daje go zawsze (także na ekranie blokady: wątek jest na pulpicie aktywnym).
static bool GdiJpeg(std::vector<BYTE>& out)
{
    int sw = GetSystemMetrics(SM_CXSCREEN), sh = GetSystemMetrics(SM_CYSCREEN);
    int w = (sw / 4) & ~1, h = (sh / 4) & ~1;
    if (w <= 0 || h <= 0) return false;
    HDC scr = GetDC(nullptr);
    if (!scr) return false;
    HDC mem = CreateCompatibleDC(scr);
    BITMAPINFO bi = {};
    bi.bmiHeader.biSize = sizeof(bi.bmiHeader);
    bi.bmiHeader.biWidth = w; bi.bmiHeader.biHeight = -h; bi.bmiHeader.biPlanes = 1;
    bi.bmiHeader.biBitCount = 32; bi.bmiHeader.biCompression = BI_RGB;
    void* bits = nullptr;
    HBITMAP bmp = CreateDIBSection(scr, &bi, DIB_RGB_COLORS, &bits, nullptr, 0);
    bool ok = false;
    if (mem && bmp)
    {
        HGDIOBJ old = SelectObject(mem, bmp);
        SetStretchBltMode(mem, HALFTONE);
        SetBrushOrgEx(mem, 0, 0, nullptr);
        if (StretchBlt(mem, 0, 0, w, h, scr, 0, 0, sw, sh, SRCCOPY | CAPTUREBLT))
        {
            GdiFlush();
            std::vector<BYTE> pixels((const BYTE*)bits, (const BYTE*)bits + (size_t)w * h * 4);
            ok = EncodePixels(w, h, pixels, out);
        }
        SelectObject(mem, old);
    }
    if (bmp) DeleteObject(bmp);
    if (mem) DeleteDC(mem);
    ReleaseDC(nullptr, scr);
    return ok;
}

// Pobiera najnowszy obraz pulpitu, jeśli się zmienił (true = jest nowy obraz w teksturze pośredniej).
// Duplikacja ekranu nie kolejkuje klatek – po przerwie dostajemy od razu aktualny stan.
static HRESULT GrabIfChanged(Capture& cap, UINT timeoutMs, bool& got)
{
    got = false;
    DXGI_OUTDUPL_FRAME_INFO fi;
    IDXGIResource* res = nullptr;
    HRESULT hr = cap.dup->AcquireNextFrame(timeoutMs, &fi, &res);
    if (hr == DXGI_ERROR_WAIT_TIMEOUT) return S_OK;
    if (FAILED(hr)) return hr;
    ID3D11Texture2D* tex = nullptr;
    // Sam ruch kursora (LastPresentTime == 0) pomijamy – zrzut jest bez kursora (a taka klatka bywa pusta).
    if (fi.LastPresentTime.QuadPart != 0 && SUCCEEDED(res->QueryInterface(__uuidof(ID3D11Texture2D), (void**)&tex)))
    {
        cap.Grab(tex);
        tex->Release();
        got = true;
    }
    res->Release();
    cap.dup->ReleaseFrame();
    return S_OK;
}

// „snap” – jeden zrzut (JPEG ~480x270) na wyjście i koniec.
// „snap loop N” – działa do zamknięcia wejścia: co N ms sprawdza ekran i wysyła pakiet PkJpeg tylko wtedy, gdy obraz się zmienił.
static int RunSnap(int loopMs)
{
    SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2); // GDI: prawdziwe piksele ekranu
    CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    HANDLE out = GetStdHandle(STD_OUTPUT_HANDLE);
    if (loopMs > 0)
    {
        g_out = out;
        HANDLE in = GetStdHandle(STD_INPUT_HANDLE);
        std::thread([in]
        {
            uint8_t type; std::vector<BYTE> data; bool first = true;
            while (ReadPacket(in, type, data, &first)) {}
            ExitProcess(0); // agent zamknął połączenie
        }).detach();
    }

    Capture cap;
    cap.shift = 2;
    std::string error;
    std::vector<BYTE> jpeg;
    if (loopMs <= 0)
    {
        if (!cap.Init(error)) return 2;
        // Pierwsza klatka po DuplicateOutput zawiera cały obraz pulpitu; czekamy na nią najwyżej ~1,5 s.
        bool got = false;
        if (FAILED(GrabIfChanged(cap, 300, got))) return 3;
        if (got ? !EncodeJpeg(cap, jpeg) : !GdiJpeg(jpeg)) return 6; // nieruchomy ekran – zrzut przez GDI
        int rc = WriteAll(out, jpeg.data(), (DWORD)jpeg.size()) ? 0 : 7;
        cap.Release();
        return rc;
    }

    bool ready = false, fresh = false;
    for (;;)
    {
        if (!ready)
        {
            // Pulpit ucznia, ekran blokady albo okno UAC – po zmianie pulpitu duplikację trzeba otworzyć od nowa.
            ready = fresh = cap.Init(error);
            if (!ready) { Sleep(1000); continue; }
        }
        double start = NowMs();
        bool got = false;
        HRESULT hr = GrabIfChanged(cap, fresh ? 300 : 0, got);
        if (FAILED(hr)) { ready = false; cap.Release(); Sleep(200); continue; } // np. DXGI_ERROR_ACCESS_LOST
        // Zaraz po otwarciu (start, zmiana pulpitu) obraz wysyłamy zawsze – przy nieruchomym ekranie przez GDI.
        if (got ? EncodeJpeg(cap, jpeg) : fresh && GdiJpeg(jpeg)) SendPacket(PkJpeg, jpeg.data(), (DWORD)jpeg.size());
        fresh = false;
        double spent = NowMs() - start;
        if (spent < loopMs) Sleep((DWORD)(loopMs - spent));
    }
}

static int RunDecodeTest()
{
    g_out = GetStdHandle(STD_OUTPUT_HANDLE);
    HANDLE in = GetStdHandle(STD_INPUT_HANDLE);
    CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    MFStartup(MF_VERSION, MFSTARTUP_LITE);
    H264Decoder dec;
    uint8_t type; std::vector<BYTE> data; bool first = true;
    while (ReadPacket(in, type, data, &first))
    {
        if (type != PkVideo || data.size() <= sizeof(FrameHeader)) continue;
        FrameHeader fh; memcpy(&fh, data.data(), sizeof(fh));
        if (!dec.dec && !dec.Init((int)fh.width, (int)fh.height)) return 1;
        dec.Decode(data.data() + sizeof(fh), (DWORD)(data.size() - sizeof(fh)), [](const BYTE*, LONG, int) { SendInfo("F"); });
    }
    return 0;
}

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int)
{
    int argc = 0;
    LPWSTR* argv = CommandLineToArgvW(GetCommandLineW(), &argc);
    if (argc >= 2 && wcscmp(argv[1], L"capture") == 0)
    {
        bool hw = false, thumb = false; // domyślnie koder programowy – w testach ma mniejsze opóźnienie
        LONG ox = 0, oy = 0;
        for (int i = 2; i < argc; i++)
        {
            if (!wcscmp(argv[i], L"hw")) hw = true;
            if (!wcscmp(argv[i], L"thumb")) thumb = true;
            // monitor X Y – lewy górny róg monitora na pulpicie (piksele fizyczne)
            if (!wcscmp(argv[i], L"monitor") && i + 2 < argc) { ox = _wtol(argv[i + 1]); oy = _wtol(argv[i + 2]); i += 2; }
            // window HWND – jedno okno (Windows.Graphics.Capture)
            if (!wcscmp(argv[i], L"window") && i + 1 < argc) return RunWindowCapture((HWND)(INT_PTR)_wtoi64(argv[i + 1]));
        }
        return RunCapture(hw, thumb, ox, oy);
    }
    if (argc >= 2 && wcscmp(argv[1], L"view") == 0)
        return RunViewer(argc >= 3 ? argv[2] : L"Podgląd", argc >= 4 && wcscmp(argv[3], L"control") == 0);
    if (argc >= 2 && wcscmp(argv[1], L"display") == 0) return RunDisplay();
    if (argc >= 2 && wcscmp(argv[1], L"dectest") == 0) return RunDecodeTest();
    if (argc >= 2 && wcscmp(argv[1], L"snap") == 0)
        return RunSnap(argc >= 4 && wcscmp(argv[2], L"loop") == 0 ? std::max(100, _wtoi(argv[3])) : 0);
    if (argc >= 2 && wcscmp(argv[1], L"wall") == 0) return RunWall(argc >= 3 ? argv[2] : L"Podgląd pracowni");
    MessageBoxW(nullptr, L"Ten program uruchamia Strażnik Pracowni.", L"Strażnik Pracowni", MB_ICONINFORMATION);
    return 0;
}
