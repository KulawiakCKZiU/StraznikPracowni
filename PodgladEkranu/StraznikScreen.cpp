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
    int w = 0, h = 0;

    void Release() { SafeRelease(staging); SafeRelease(dup); SafeRelease(ctx); SafeRelease(dev); }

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
                if (d.AttachedToDesktop && d.DesktopCoordinates.left == 0 && d.DesktopCoordinates.top == 0)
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
        if (!output) { error = "nie znaleziono ekranu głównego"; return false; }

        D3D_FEATURE_LEVEL fl;
        HRESULT hr = D3D11CreateDevice(adapter, D3D_DRIVER_TYPE_UNKNOWN, nullptr, 0, nullptr, 0, D3D11_SDK_VERSION, &dev, &fl, &ctx);
        adapter->Release();
        if (FAILED(hr)) { output->Release(); error = "D3D11CreateDevice"; return false; }

        hr = output->DuplicateOutput(dev, &dup);
        output->Release();
        if (FAILED(hr)) { char b[64]; sprintf_s(b, "DuplicateOutput 0x%08X", (unsigned)hr); error = b; return false; }

        DXGI_OUTDUPL_DESC dd;
        dup->GetDesc(&dd);
        w = (int)dd.ModeDesc.Width & ~1;
        h = (int)dd.ModeDesc.Height & ~1;

        D3D11_TEXTURE2D_DESC td = {};
        td.Width = dd.ModeDesc.Width; td.Height = dd.ModeDesc.Height; td.MipLevels = 1; td.ArraySize = 1;
        td.Format = DXGI_FORMAT_B8G8R8A8_UNORM; td.SampleDesc.Count = 1;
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
            v.vt = VT_UI4; v.ulVal = 12000000; api->SetValue(&CODECAPI_AVEncCommonMeanBitRate, &v);
            v.vt = VT_UI4; v.ulVal = 0; api->SetValue(&CODECAPI_AVEncMPVDefaultBPictureCount, &v);
            v.vt = VT_UI4; v.ulVal = 600; api->SetValue(&CODECAPI_AVEncMPVGOPSize, &v);
            v.vt = VT_UI4; v.ulVal = 0; api->SetValue(&CODECAPI_AVEncCommonQualityVsSpeed, &v); // szybkość
        }

        IMFMediaType* t = nullptr;
        MFCreateMediaType(&t);
        t->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
        t->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264);
        t->SetUINT32(MF_MT_AVG_BITRATE, 12000000);
        MFSetAttributeSize(t, MF_MT_FRAME_SIZE, w, h);
        MFSetAttributeRatio(t, MF_MT_FRAME_RATE, 60, 1);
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
        MFSetAttributeRatio(t, MF_MT_FRAME_RATE, 60, 1);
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

static int RunCapture(bool preferHardware)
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
    std::string error;
    while (!cap.Init(error)) { SendInfo("Przechwytywanie: " + error); Sleep(1000); }

    auto encPtr = std::make_unique<Encoder>();
    std::string hwError;
    if (GetEnvironmentVariableA("STRAZNIK_SCREEN_SW", nullptr, 0) > 0) preferHardware = false; // do porównań
    if (!preferHardware || !encPtr->Init(cap.w, cap.h, true, hwError))
    {
        std::string swError;
        encPtr = std::make_unique<Encoder>();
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

    for (;;)
    {
        DXGI_OUTDUPL_FRAME_INFO fi;
        IDXGIResource* res = nullptr;
        double a = NowMs();
        HRESULT hr = cap.dup->AcquireNextFrame(250, &fi, &res);
        if (hr == DXGI_ERROR_WAIT_TIMEOUT)
        {
            if (g_forceKey && haveFrame) { /* ekran stoi, a podgląd prosi o klatkę kluczową – kodujemy ostatni obraz */ }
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
        Dbg("acquire 0x%08X present=%lld mouse=%lld", (unsigned)hr, res ? fi.LastPresentTime.QuadPart : -1LL, res ? fi.LastMouseUpdateTime.QuadPart : -1LL);
        if (res)
        {
            if (fi.LastPresentTime.QuadPart != 0)
            {
                ID3D11Texture2D* tex = nullptr;
                res->QueryInterface(IID_PPV_ARGS(&tex));
                capStart = NowMs();
                cap.ctx->CopyResource(cap.staging, tex);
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
            if (fi.LastPresentTime.QuadPart == 0 && fi.LastMouseUpdateTime.QuadPart == 0 && !g_forceKey) continue;
        }
        if (!haveFrame) continue;
        float captureMs = (float)(NowMs() - capStart);

        // Kursor rysujemy na chwilę (zapamiętując piksele pod nim), konwertujemy, przywracamy.
        double c0 = NowMs();
        std::vector<BYTE> saved;
        int cw = 0, ch = 0, cx = 0, cy = 0;
        if (ptr.visible && !ptr.shape.empty())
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

// ======================================================================
//                       CZĘŚĆ NAUCZYCIELA: podgląd
// ======================================================================

struct Viewer
{
    HWND wnd = nullptr;
    std::wstring title;
    int w = 0, h = 0;

    IMFTransform* dec = nullptr;
    int planeH = 0;
    bool outputSet = false;
    DWORD outSize = 0;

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

    bool Init(HWND wnd, int width, int height)
    {
        std::lock_guard<std::recursive_mutex> g(lock);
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

static bool InitDecoder(int w, int h)
{
    MFT_REGISTER_TYPE_INFO in = { MFMediaType_Video, MFVideoFormat_H264 };
    MFT_REGISTER_TYPE_INFO out = { MFMediaType_Video, MFVideoFormat_NV12 };
    IMFActivate** acts = nullptr;
    UINT32 count = 0;
    if (FAILED(MFTEnumEx(MFT_CATEGORY_VIDEO_DECODER, MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_SORTANDFILTER, &in, &out, &acts, &count)) || !count)
        return false;
    acts[0]->ActivateObject(IID_PPV_ARGS(&g_v.dec));
    for (UINT32 i = 0; i < count; i++) acts[i]->Release();
    CoTaskMemFree(acts);
    if (!g_v.dec) return false;

    ICodecAPI* api = nullptr;
    if (SUCCEEDED(g_v.dec->QueryInterface(IID_PPV_ARGS(&api))))
    {
        VARIANT v; VariantInit(&v); v.vt = VT_UI4; v.ulVal = TRUE;
        api->SetValue(&CODECAPI_AVLowLatencyMode, &v);
        api->Release();
    }
    IMFAttributes* attrs = nullptr;
    if (SUCCEEDED(g_v.dec->GetAttributes(&attrs))) { attrs->SetUINT32(MF_LOW_LATENCY, TRUE); attrs->Release(); }

    IMFMediaType* t = nullptr;
    MFCreateMediaType(&t);
    t->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    t->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264);
    MFSetAttributeSize(t, MF_MT_FRAME_SIZE, w, h);
    t->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
    HRESULT hr = g_v.dec->SetInputType(0, t, 0);
    t->Release();
    if (FAILED(hr)) return false;
    g_v.dec->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
    g_v.dec->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
    return true;
}

static bool SetDecoderOutput()
{
    for (DWORD i = 0;; i++)
    {
        IMFMediaType* t = nullptr;
        if (FAILED(g_v.dec->GetOutputAvailableType(0, i, &t))) return false;
        GUID sub; t->GetGUID(MF_MT_SUBTYPE, &sub);
        if (sub == MFVideoFormat_NV12)
        {
            HRESULT hr = g_v.dec->SetOutputType(0, t, 0);
            UINT32 ow = 0, oh = 0;
            MFGetAttributeSize(t, MF_MT_FRAME_SIZE, &ow, &oh);
            g_v.planeH = (int)oh;
            t->Release();
            MFT_OUTPUT_STREAM_INFO osi = {};
            g_v.dec->GetOutputStreamInfo(0, &osi);
            g_v.outSize = osi.cbSize;
            g_v.outputSet = SUCCEEDED(hr);
            return g_v.outputSet;
        }
        t->Release();
    }
}

static void DecodeAndShow(const BYTE* data, DWORD size)
{
    double d0 = NowMs();
    IMFSample* s = nullptr; IMFMediaBuffer* buf = nullptr;
    MFCreateSample(&s);
    MFCreateMemoryBuffer(size, &buf);
    BYTE* p = nullptr; buf->Lock(&p, nullptr, nullptr); memcpy(p, data, size); buf->Unlock();
    buf->SetCurrentLength(size);
    s->AddBuffer(buf); buf->Release();
    HRESULT hr = g_v.dec->ProcessInput(0, s, 0);
    s->Release();
    Dbg("ProcessInput 0x%08X", (unsigned)hr);
    if (FAILED(hr)) { RequestKeyframe(); return; }

    for (;;)
    {
        if (!g_v.outputSet && !SetDecoderOutput()) return;
        MFT_OUTPUT_DATA_BUFFER ob = {};
        IMFSample* os = nullptr; IMFMediaBuffer* ob1 = nullptr;
        MFCreateSample(&os);
        MFCreateMemoryBuffer(g_v.outSize ? g_v.outSize : (DWORD)(g_v.w * g_v.planeH * 3 / 2), &ob1);
        os->AddBuffer(ob1); ob1->Release();
        ob.pSample = os;
        DWORD status = 0;
        hr = g_v.dec->ProcessOutput(0, 1, &ob, &status);
        if (ob.pEvents) ob.pEvents->Release();
        Dbg("ProcessOutput 0x%08X", (unsigned)hr);
        if (hr == MF_E_TRANSFORM_STREAM_CHANGE) { os->Release(); g_v.outputSet = false; continue; }
        if (FAILED(hr)) { os->Release(); break; }
        double d1 = NowMs();

        IMFMediaBuffer* mb = nullptr;
        os->GetBufferByIndex(0, &mb);
        IMF2DBuffer* b2 = nullptr;
        BYTE* scan = nullptr; LONG pitch = 0;
        bool locked2d = SUCCEEDED(mb->QueryInterface(IID_PPV_ARGS(&b2))) && SUCCEEDED(b2->Lock2D(&scan, &pitch));
        DWORD len = 0;
        if (!locked2d) { mb->Lock(&scan, nullptr, &len); pitch = g_v.w; }
        g_r.Upload(scan, pitch, g_v.planeH ? g_v.planeH : g_v.h);
        if (locked2d) b2->Unlock2D(); else mb->Unlock();
        SafeRelease(b2); mb->Release(); os->Release();
        double d2 = NowMs();

        // Rysuje wątek okna (DXGI nie lubi Present z innego wątku niż właściciel okna); czas mierzy on sam.
        g_presentQueued = d2;
        PostMessageW(g_v.wnd, WM_APP_PRESENT, 0, 0);

        g_v.decMs = g_v.decMs * 0.8 + (d1 - d0) * 0.2;
        g_v.cnvMs = g_v.cnvMs * 0.8 + (d2 - d1) * 0.2;
        g_v.frames++;
        d0 = NowMs();
    }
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
            if (!g_v.dec)
            {
                g_v.w = (int)g_v.last.width; g_v.h = (int)g_v.last.height;
                if (!InitDecoder(g_v.w, g_v.h)) { g_v.info = "Brak dekodera H.264"; UpdateTitle(); continue; }
                if (!SendMessageW(g_v.wnd, WM_APP_INIT, 0, 0)) { g_v.info = "Wyświetlanie: " + g_r.error; UpdateTitle(); continue; }
            }
            g_v.bytes += n;
            DecodeAndShow(body + sizeof(FrameHeader), n - (DWORD)sizeof(FrameHeader));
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
        return 0;
    case WM_MOUSEMOVE: case WM_MOUSEWHEEL: case WM_MOUSEHWHEEL:
    case WM_LBUTTONDOWN: case WM_LBUTTONUP: case WM_LBUTTONDBLCLK:
    case WM_RBUTTONDOWN: case WM_RBUTTONUP: case WM_RBUTTONDBLCLK:
    case WM_MBUTTONDOWN: case WM_MBUTTONUP: case WM_MBUTTONDBLCLK:
    case WM_XBUTTONDOWN: case WM_XBUTTONUP: case WM_XBUTTONDBLCLK:
        if (HandleMouse(h, msg, wp, lp)) return (msg >= WM_XBUTTONDOWN && msg <= WM_XBUTTONDBLCLK) ? TRUE : 0;
        break;
    case WM_SETCURSOR:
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
    ShowWindow(g_v.wnd, SW_SHOWMAXIMIZED);
    std::thread(ViewerReader).detach();
    MSG m;
    while (GetMessageW(&m, nullptr, 0, 0)) { TranslateMessage(&m); DispatchMessageW(&m); }
    ExitProcess(0);
}

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int)
{
    int argc = 0;
    LPWSTR* argv = CommandLineToArgvW(GetCommandLineW(), &argc);
    if (argc >= 2 && wcscmp(argv[1], L"capture") == 0)
        return RunCapture(argc >= 3 && wcscmp(argv[2], L"hw") == 0); // domyślnie koder programowy – w testach ma mniejsze opóźnienie
    if (argc >= 2 && wcscmp(argv[1], L"view") == 0)
        return RunViewer(argc >= 3 ? argv[2] : L"Podgląd", argc >= 4 && wcscmp(argv[3], L"control") == 0);
    MessageBoxW(nullptr, L"Ten program uruchamia Strażnik Pracowni.", L"Strażnik Pracowni", MB_ICONINFORMATION);
    return 0;
}
