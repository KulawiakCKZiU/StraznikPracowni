// Strażnik Pracowni – dostawca poświadczeń (Credential Provider) do zdalnego logowania.
//
// Biblioteka jest ładowana przez ekran logowania Windows (LogonUI, konto systemowe). Zwykle jest NIEWIDOCZNA:
// nie pokazuje żadnego kafelka. Agent Strażnika (usługa, konto systemowe) łączy się z lokalnym potokiem
// \\.\pipe\StraznikPracowniLogon (dostęp ma tylko konto SYSTEM) i przekazuje konto + hasło. Wtedy dostawca
// zgłasza jeden kafelek z „automatycznym logowaniem” – Windows od razu loguje wskazane konto.
// Działa też na ekranie blokady (sesja zablokowana po bezczynności) – wtedy odblokowuje sesję tego konta.
// Hasło jest trzymane w pamięci najwyżej 60 s i zerowane zaraz po przekazaniu Windowsowi.
//
// Kompilacja: build.cmd (MSVC x64). Wynik: StraznikCP.dll – wbudowywany w StraznikPracowni.exe.

#define WIN32_LEAN_AND_MEAN
#define SECURITY_WIN32
#include <windows.h>
#include <ntsecapi.h>
#include <security.h>
#include <credentialprovider.h>
#include <wincred.h>
#include <sddl.h>
#include <new>
#include <string>
#include <memory>

#pragma comment(lib, "secur32.lib")
#pragma comment(lib, "advapi32.lib")
#pragma comment(lib, "credui.lib")
#pragma comment(lib, "ole32.lib")

// {408FC9E9-281B-40A3-B097-F5927981BA91}
static const CLSID CLSID_StraznikCP = { 0x408fc9e9, 0x281b, 0x40a3, { 0xb0, 0x97, 0xf5, 0x92, 0x79, 0x81, 0xba, 0x91 } };

static LONG g_dllRefs = 0;
static HINSTANCE g_instance = nullptr;
static const wchar_t* PipeName = L"\\\\.\\pipe\\StraznikPracowniLogon";
static const ULONGLONG PendingLifetimeMs = 60 * 1000;

static void DllAddRef() { InterlockedIncrement(&g_dllRefs); }
static void DllRelease() { InterlockedDecrement(&g_dllRefs); }

static void Wipe(std::wstring& s)
{
    if (!s.empty()) SecureZeroMemory(&s[0], s.size() * sizeof(wchar_t));
    s.clear();
}

static HRESULT DupString(const wchar_t* s, PWSTR* out)
{
    size_t bytes = (wcslen(s) + 1) * sizeof(wchar_t);
    *out = static_cast<PWSTR>(CoTaskMemAlloc(bytes));
    if (!*out) return E_OUTOFMEMORY;
    memcpy(*out, s, bytes);
    return S_OK;
}

// ---------- Zlecenie logowania (wspólne dla dostawcy i kafelka) ----------

struct Pending
{
    CRITICAL_SECTION lock;
    bool active = false;
    std::wstring user, password;
    ULONGLONG since = 0;

    Pending() { InitializeCriticalSection(&lock); }
    ~Pending() { Clear(); DeleteCriticalSection(&lock); }

    void Set(const std::wstring& u, const std::wstring& p)
    {
        EnterCriticalSection(&lock);
        Wipe(user); Wipe(password);
        user = u; password = p; active = true; since = GetTickCount64();
        LeaveCriticalSection(&lock);
    }

    bool IsActive()
    {
        EnterCriticalSection(&lock);
        if (active && GetTickCount64() - since > PendingLifetimeMs) { active = false; Wipe(user); Wipe(password); }
        bool a = active;
        LeaveCriticalSection(&lock);
        return a;
    }

    // Zabiera dane (i czyści je w zleceniu).
    bool Take(std::wstring& u, std::wstring& p)
    {
        EnterCriticalSection(&lock);
        bool ok = active && GetTickCount64() - since <= PendingLifetimeMs;
        if (ok) { u = user; p = password; }
        active = false; Wipe(user); Wipe(password);
        LeaveCriticalSection(&lock);
        return ok;
    }

    void Clear()
    {
        EnterCriticalSection(&lock);
        active = false; Wipe(user); Wipe(password);
        LeaveCriticalSection(&lock);
    }
};

// ---------- Serializacja poświadczeń (KERB_INTERACTIVE_UNLOCK_LOGON, jak w przykładach Microsoftu) ----------

static HRESULT PackLogon(const std::wstring& domain, const std::wstring& user, const std::wstring& password,
                         bool unlock, BYTE** outBuffer, DWORD* outSize)
{
    USHORT cbDomain = (USHORT)(domain.size() * sizeof(wchar_t));
    USHORT cbUser = (USHORT)(user.size() * sizeof(wchar_t));
    USHORT cbPassword = (USHORT)(password.size() * sizeof(wchar_t));
    DWORD size = sizeof(KERB_INTERACTIVE_UNLOCK_LOGON) + cbDomain + cbUser + cbPassword;

    BYTE* buffer = static_cast<BYTE*>(CoTaskMemAlloc(size));
    if (!buffer) return E_OUTOFMEMORY;
    ZeroMemory(buffer, size);

    auto* kiul = reinterpret_cast<KERB_INTERACTIVE_UNLOCK_LOGON*>(buffer);
    KERB_INTERACTIVE_LOGON* kil = &kiul->Logon;
    kil->MessageType = unlock ? KerbWorkstationUnlockLogon : KerbInteractiveLogon;

    // Napisy leżą za strukturą; w polach Buffer zapisujemy przesunięcia względem początku bufora.
    BYTE* p = buffer + sizeof(KERB_INTERACTIVE_UNLOCK_LOGON);
    auto put = [&](UNICODE_STRING& us, const std::wstring& s, USHORT cb)
    {
        us.Length = cb;
        us.MaximumLength = cb;
        us.Buffer = reinterpret_cast<PWSTR>(p - buffer);
        if (cb) memcpy(p, s.data(), cb);
        p += cb;
    };
    put(kil->LogonDomainName, domain, cbDomain);
    put(kil->UserName, user, cbUser);
    put(kil->Password, password, cbPassword);

    *outBuffer = buffer;
    *outSize = size;
    return S_OK;
}

static HRESULT NegotiatePackage(ULONG* package)
{
    HANDLE lsa;
    if (LsaConnectUntrusted(&lsa) != 0) return E_FAIL;
    LSA_STRING name;
    name.Buffer = const_cast<PCHAR>(NEGOSSP_NAME_A);
    name.Length = (USHORT)strlen(name.Buffer);
    name.MaximumLength = name.Length + 1;
    NTSTATUS status = LsaLookupAuthenticationPackage(lsa, &name, package);
    LsaDeregisterLogonProcess(lsa);
    return status == 0 ? S_OK : E_FAIL;
}

// ---------- Kafelek (jedyne poświadczenie) ----------

class Credential : public ICredentialProviderCredential
{
public:
    explicit Credential(std::shared_ptr<Pending> pending) : _refs(1), _pending(std::move(pending)) { DllAddRef(); }
    bool unlock = false; // ekran blokady (CPUS_UNLOCK_WORKSTATION)
    ~Credential() { DllRelease(); }

    IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&_refs); }
    IFACEMETHODIMP_(ULONG) Release() override
    {
        LONG r = InterlockedDecrement(&_refs);
        if (!r) delete this;
        return r;
    }
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_ICredentialProviderCredential)
        {
            *ppv = static_cast<ICredentialProviderCredential*>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }

    IFACEMETHODIMP Advise(ICredentialProviderCredentialEvents*) override { return S_OK; }
    IFACEMETHODIMP UnAdvise() override { return S_OK; }
    IFACEMETHODIMP SetSelected(BOOL* autoLogon) override { *autoLogon = _pending->IsActive(); return S_OK; }
    IFACEMETHODIMP SetDeselected() override { return S_OK; }

    IFACEMETHODIMP GetFieldState(DWORD field, CREDENTIAL_PROVIDER_FIELD_STATE* state,
                                 CREDENTIAL_PROVIDER_FIELD_INTERACTIVE_STATE* interactive) override
    {
        if (field != 0 || !state || !interactive) return E_INVALIDARG;
        *state = CPFS_DISPLAY_IN_BOTH;
        *interactive = CPFIS_NONE;
        return S_OK;
    }
    IFACEMETHODIMP GetStringValue(DWORD field, PWSTR* value) override
    {
        if (field != 0 || !value) return E_INVALIDARG;
        return DupString(L"Strażnik Pracowni – logowanie…", value);
    }
    IFACEMETHODIMP GetBitmapValue(DWORD, HBITMAP*) override { return E_NOTIMPL; }
    IFACEMETHODIMP GetCheckboxValue(DWORD, BOOL*, PWSTR*) override { return E_NOTIMPL; }
    IFACEMETHODIMP GetSubmitButtonValue(DWORD, DWORD*) override { return E_NOTIMPL; }
    IFACEMETHODIMP GetComboBoxValueCount(DWORD, DWORD*, DWORD*) override { return E_NOTIMPL; }
    IFACEMETHODIMP GetComboBoxValueAt(DWORD, DWORD, PWSTR*) override { return E_NOTIMPL; }
    IFACEMETHODIMP SetStringValue(DWORD, PCWSTR) override { return E_NOTIMPL; }
    IFACEMETHODIMP SetCheckboxValue(DWORD, BOOL) override { return E_NOTIMPL; }
    IFACEMETHODIMP SetComboBoxSelectedValue(DWORD, DWORD) override { return E_NOTIMPL; }
    IFACEMETHODIMP CommandLinkClicked(DWORD) override { return E_NOTIMPL; }

    IFACEMETHODIMP GetSerialization(CREDENTIAL_PROVIDER_GET_SERIALIZATION_RESPONSE* response,
                                    CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION* serialization,
                                    PWSTR* statusText, CREDENTIAL_PROVIDER_STATUS_ICON* statusIcon) override
    {
        *statusText = nullptr;
        *statusIcon = CPSI_NONE;
        *response = CPGSR_NO_CREDENTIAL_NOT_FINISHED;
        ZeroMemory(serialization, sizeof(*serialization));

        std::wstring user, password;
        if (!_pending->Take(user, password)) return S_OK; // nic nie zlecono (albo zlecenie wygasło)

        wchar_t computer[MAX_COMPUTERNAME_LENGTH + 1];
        DWORD len = ARRAYSIZE(computer);
        if (!GetComputerNameW(computer, &len)) { Wipe(password); return HRESULT_FROM_WIN32(GetLastError()); }

        // Hasło zaszyfrowane dla bieżącego kontekstu (jak robi to zwykły dostawca hasła Windows).
        std::wstring secret = password;
        if (!password.empty())
        {
            DWORD needed = 0;
            CredProtectW(FALSE, &password[0], (DWORD)password.size() + 1, nullptr, &needed, nullptr);
            if (needed)
            {
                std::wstring prot(needed, L'\0');
                if (CredProtectW(FALSE, &password[0], (DWORD)password.size() + 1, &prot[0], &needed, nullptr))
                {
                    prot.resize(needed > 0 ? needed - 1 : 0);
                    Wipe(secret);
                    secret = prot;
                }
                Wipe(prot);
            }
        }

        BYTE* buffer = nullptr;
        DWORD size = 0;
        HRESULT hr = PackLogon(computer, user, secret, unlock, &buffer, &size);
        Wipe(password);
        Wipe(secret);
        if (FAILED(hr)) return hr;

        ULONG package = 0;
        hr = NegotiatePackage(&package);
        if (FAILED(hr)) { SecureZeroMemory(buffer, size); CoTaskMemFree(buffer); return hr; }

        serialization->ulAuthenticationPackage = package;
        serialization->clsidCredentialProvider = CLSID_StraznikCP;
        serialization->rgbSerialization = buffer; // zwalnia (i zeruje) Windows
        serialization->cbSerialization = size;
        *response = CPGSR_RETURN_CREDENTIAL_FINISHED;
        return S_OK;
    }

    IFACEMETHODIMP ReportResult(NTSTATUS, NTSTATUS, PWSTR* statusText, CREDENTIAL_PROVIDER_STATUS_ICON* statusIcon) override
    {
        *statusText = nullptr;
        *statusIcon = CPSI_NONE;
        _pending->Clear();
        return S_OK;
    }

private:
    LONG _refs;
    std::shared_ptr<Pending> _pending;
};

// ---------- Dostawca ----------

class Provider : public ICredentialProvider
{
public:
    Provider() : _refs(1), _pending(std::make_shared<Pending>()) { DllAddRef(); }
    ~Provider() { StopListening(); if (_credential) _credential->Release(); DllRelease(); }

    IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&_refs); }
    IFACEMETHODIMP_(ULONG) Release() override
    {
        LONG r = InterlockedDecrement(&_refs);
        if (!r) delete this;
        return r;
    }
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_ICredentialProvider)
        {
            *ppv = static_cast<ICredentialProvider*>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }

    IFACEMETHODIMP SetUsageScenario(CREDENTIAL_PROVIDER_USAGE_SCENARIO scenario, DWORD) override
    {
        // Ekran logowania i ekran blokady. „Uruchom jako”, zmiana hasła itp. – bez nas.
        if (scenario != CPUS_LOGON && scenario != CPUS_UNLOCK_WORKSTATION) return E_NOTIMPL;
        if (!_pending) return E_OUTOFMEMORY;
        if (!_credential) _credential = new (std::nothrow) Credential(_pending);
        if (!_credential) return E_OUTOFMEMORY;
        _credential->unlock = scenario == CPUS_UNLOCK_WORKSTATION;
        StartListening();
        return S_OK;
    }
    IFACEMETHODIMP SetSerialization(const CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION*) override { return E_NOTIMPL; }

    IFACEMETHODIMP Advise(ICredentialProviderEvents* events, UINT_PTR context) override
    {
        EnterCriticalSection(&_pending->lock);
        if (_events) _events->Release();
        _events = events;
        if (_events) _events->AddRef();
        _context = context;
        LeaveCriticalSection(&_pending->lock);
        return S_OK;
    }
    IFACEMETHODIMP UnAdvise() override
    {
        EnterCriticalSection(&_pending->lock);
        if (_events) { _events->Release(); _events = nullptr; }
        LeaveCriticalSection(&_pending->lock);
        return S_OK;
    }

    IFACEMETHODIMP GetFieldDescriptorCount(DWORD* count) override { *count = 1; return S_OK; }
    IFACEMETHODIMP GetFieldDescriptorAt(DWORD index, CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR** descriptor) override
    {
        if (index != 0 || !descriptor) return E_INVALIDARG;
        auto* d = static_cast<CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR*>(CoTaskMemAlloc(sizeof(CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR)));
        if (!d) return E_OUTOFMEMORY;
        ZeroMemory(d, sizeof(*d));
        d->dwFieldID = 0;
        d->cpft = CPFT_LARGE_TEXT;
        HRESULT hr = DupString(L"Strażnik Pracowni", &d->pszLabel);
        if (FAILED(hr)) { CoTaskMemFree(d); return hr; }
        *descriptor = d;
        return S_OK;
    }

    IFACEMETHODIMP GetCredentialCount(DWORD* count, DWORD* defaultIndex, BOOL* autoLogonWithDefault) override
    {
        // Bez zlecenia od agenta – żadnego kafelka (ekran logowania wygląda jak zwykle).
        bool active = _pending->IsActive();
        *count = active ? 1 : 0;
        *defaultIndex = active ? 0 : CREDENTIAL_PROVIDER_NO_DEFAULT;
        *autoLogonWithDefault = active ? TRUE : FALSE;
        return S_OK;
    }
    IFACEMETHODIMP GetCredentialAt(DWORD index, ICredentialProviderCredential** credential) override
    {
        if (index != 0 || !credential || !_credential) return E_INVALIDARG;
        return _credential->QueryInterface(IID_ICredentialProviderCredential, reinterpret_cast<void**>(credential));
    }

private:
    // ---------- Potok od agenta ----------

    void StartListening()
    {
        if (_thread) return;
        _stop = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        if (!_stop) return;
        DllAddRef();
        _thread = CreateThread(nullptr, 0, &Provider::ListenThread, this, 0, nullptr);
        if (!_thread) { DllRelease(); CloseHandle(_stop); _stop = nullptr; }
    }

    void StopListening()
    {
        if (_thread)
        {
            SetEvent(_stop);
            WaitForSingleObject(_thread, 5000);
            CloseHandle(_thread);
            _thread = nullptr;
            DllRelease();
        }
        if (_stop) { CloseHandle(_stop); _stop = nullptr; }
        UnAdvise();
        _pending->Clear();
    }

    static DWORD WINAPI ListenThread(LPVOID self) { static_cast<Provider*>(self)->Listen(); return 0; }

    void Listen()
    {
        // Dostęp do potoku ma wyłącznie konto SYSTEM (agent).
        PSECURITY_DESCRIPTOR sd = nullptr;
#ifdef STRAZNIK_TEST
        const wchar_t* sddl = L"D:P(A;;GA;;;SY)(A;;GA;;;IU)"; // tylko kompilacja testowa: także zalogowany użytkownik
#else
        const wchar_t* sddl = L"D:P(A;;GA;;;SY)";
#endif
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, SDDL_REVISION_1, &sd, nullptr)) return;
        SECURITY_ATTRIBUTES sa = { sizeof(sa), sd, FALSE };
        HANDLE ioEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);

        while (ioEvent && WaitForSingleObject(_stop, 0) != WAIT_OBJECT_0)
        {
            HANDLE pipe = CreateNamedPipeW(PipeName, PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED | FILE_FLAG_FIRST_PIPE_INSTANCE,
                PIPE_TYPE_MESSAGE | PIPE_READMODE_MESSAGE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS, 1, 4096, 4096, 0, &sa);
            if (pipe == INVALID_HANDLE_VALUE)
            {
                if (WaitForSingleObject(_stop, 2000) == WAIT_OBJECT_0) break;
                continue;
            }

            if (WaitIo(pipe, ioEvent, [&](OVERLAPPED* ov) { return ConnectNamedPipe(pipe, ov); }, INFINITE, true))
            {
                wchar_t buffer[1024] = {};
                DWORD read = 0;
                bool ok = WaitIo(pipe, ioEvent, [&](OVERLAPPED* ov) {
                    return ReadFile(pipe, buffer, sizeof(buffer) - sizeof(wchar_t), nullptr, ov); }, 5000, false, &read);
                const wchar_t* reply = L"ERR";
                if (ok && read >= sizeof(wchar_t))
                {
                    // Wiadomość: LOGON\n<konto>\n<hasło>
                    std::wstring msg(buffer, read / sizeof(wchar_t));
                    size_t a = msg.find(L'\n'), b = a == std::wstring::npos ? a : msg.find(L'\n', a + 1);
                    if (a != std::wstring::npos && b != std::wstring::npos && msg.compare(0, a, L"LOGON") == 0 && b > a + 1)
                    {
                        std::wstring user = msg.substr(a + 1, b - a - 1), password = msg.substr(b + 1);
                        _pending->Set(user, password);
                        Wipe(user); Wipe(password);
                        reply = L"OK";
                    }
                    else if (msg == L"PING") reply = L"OK";
                    Wipe(msg);
                }
                SecureZeroMemory(buffer, sizeof(buffer));
                DWORD written = 0;
                WaitIo(pipe, ioEvent, [&](OVERLAPPED* ov) {
                    return WriteFile(pipe, reply, (DWORD)(wcslen(reply) * sizeof(wchar_t)), nullptr, ov); }, 2000, false, &written);
                FlushFileBuffers(pipe);
                DisconnectNamedPipe(pipe);

                if (wcscmp(reply, L"OK") == 0) NotifyChanged();
            }
            CloseHandle(pipe);
        }
        if (ioEvent) CloseHandle(ioEvent);
        LocalFree(sd);
    }

    template <typename F>
    bool WaitIo(HANDLE pipe, HANDLE ioEvent, F start, DWORD timeoutMs, bool isConnect, DWORD* transferred = nullptr)
    {
        OVERLAPPED ov = {};
        ResetEvent(ioEvent);
        ov.hEvent = ioEvent;
        if (start(&ov))
        {
            if (transferred) GetOverlappedResult(pipe, &ov, transferred, FALSE);
            return true;
        }
        DWORD err = GetLastError();
        if (isConnect && err == ERROR_PIPE_CONNECTED) return true;
        if (err != ERROR_IO_PENDING) return false;

        HANDLE waits[2] = { ioEvent, _stop };
        DWORD w = WaitForMultipleObjects(2, waits, FALSE, timeoutMs);
        if (w != WAIT_OBJECT_0)
        {
            CancelIoEx(pipe, &ov);
            DWORD ignored;
            GetOverlappedResult(pipe, &ov, &ignored, TRUE);
            return false;
        }
        DWORD n = 0;
        if (!GetOverlappedResult(pipe, &ov, &n, FALSE)) return false;
        if (transferred) *transferred = n;
        return true;
    }

    void NotifyChanged()
    {
        ICredentialProviderEvents* events = nullptr;
        UINT_PTR context = 0;
        EnterCriticalSection(&_pending->lock);
        if (_events) { events = _events; events->AddRef(); context = _context; }
        LeaveCriticalSection(&_pending->lock);
        if (events) { events->CredentialsChanged(context); events->Release(); }
    }

    LONG _refs;
    std::shared_ptr<Pending> _pending;
    Credential* _credential = nullptr;
    ICredentialProviderEvents* _events = nullptr;
    UINT_PTR _context = 0;
    HANDLE _thread = nullptr, _stop = nullptr;
};

// ---------- Fabryka COM i eksporty ----------

class Factory : public IClassFactory
{
public:
    IFACEMETHODIMP_(ULONG) AddRef() override { return 2; }
    IFACEMETHODIMP_(ULONG) Release() override { return 1; }
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IClassFactory) { *ppv = static_cast<IClassFactory*>(this); return S_OK; }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }
    IFACEMETHODIMP CreateInstance(IUnknown* outer, REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        *ppv = nullptr;
        if (outer) return CLASS_E_NOAGGREGATION;
        auto* provider = new (std::nothrow) Provider();
        if (!provider) return E_OUTOFMEMORY;
        HRESULT hr = provider->QueryInterface(riid, ppv);
        provider->Release();
        return hr;
    }
    IFACEMETHODIMP LockServer(BOOL lock) override { if (lock) DllAddRef(); else DllRelease(); return S_OK; }
};

static Factory g_factory;

STDAPI DllCanUnloadNow() { return g_dllRefs > 0 ? S_FALSE : S_OK; }

STDAPI DllGetClassObject(REFCLSID clsid, REFIID riid, void** ppv)
{
    if (!ppv) return E_POINTER;
    *ppv = nullptr;
    if (clsid != CLSID_StraznikCP) return CLASS_E_CLASSNOTAVAILABLE;
    return g_factory.QueryInterface(riid, ppv);
}

BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH) { g_instance = instance; DisableThreadLibraryCalls(instance); }
    return TRUE;
}
