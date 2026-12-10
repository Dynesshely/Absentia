// Absentia Credential Provider
// 在 Winlogon 桌面注册一个 Credential Provider：
//   1. 后台轮询 \\.\pipe\AbsentiaState，状态变为 present 时通知 LogonUI 刷新凭据
//   2. GetSerialization 里读出 TPM 封装的账户密码，构造 KERB_INTERACTIVE_LOGON 自动提交
//   3. 任何一步失败都回退，密码磁贴始终可用
#include <windows.h>
#include <credentialprovider.h>
#include <ncrypt.h>
#include <ntsecapi.h>
#include <wtsapi32.h>
#include <sddl.h>
#include <new>
#include <cstdio>
#include <cstdarg>
#include <string>
#include <vector>
#include <thread>
#include <atomic>

#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "shlwapi.lib")
#pragma comment(lib, "ncrypt.lib")
#pragma comment(lib, "advapi32.lib")
#pragma comment(lib, "wtsapi32.lib")

// {8E4B2A1F-3C5D-4E6A-9B7F-1D2C3A4B5E6F}
static const CLSID CLSID_AbsentiaProvider =
{ 0x8e4b2a1f, 0x3c5d, 0x4e6a, { 0x9b, 0x7f, 0x1d, 0x2c, 0x3a, 0x4b, 0x5e, 0x6f } };

static const wchar_t* PIPE_NAME = L"\\\\.\\pipe\\AbsentiaState";
static const wchar_t* TPM_KEY_NAME = L"AbsentiaPwd";
static const wchar_t* PWD_FILE = L"C:\\ProgramData\\Absentia\\pwd.bin";

enum FIELD_ID { FI_USERNAME = 0, FI_STATUS, FI_SUBMIT, FI_COUNT };

static const CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR g_fieldDescriptors[FI_COUNT] =
{
    { FI_USERNAME, CPFT_EDIT_TEXT,     L"UserName" },
    { FI_STATUS,   CPFT_LARGE_TEXT,    L"Status"   },
    { FI_SUBMIT,   CPFT_SUBMIT_BUTTON, L"Submit"   },
};

static void LogLine(const char* fmt, ...)
{
    FILE* f = nullptr;
    if (fopen_s(&f, "C:\\ProgramData\\Absentia\\cp.log", "a") != 0 || !f) return;
    SYSTEMTIME st; GetLocalTime(&st);
    fprintf(f, "%04d-%02d-%02d %02d:%02d:%02d ", st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond);
    va_list a; va_start(a, fmt); vfprintf(f, fmt, a); va_end(a);
    fputc('\n', f); fclose(f);
}

// ---------------------------------------------------------------- supervisor
static std::string QuerySupervisorState()
{
    HANDLE pipe = CreateFileW(PIPE_NAME, GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING, 0, nullptr);
    if (pipe == INVALID_HANDLE_VALUE)
        return "offline";

    const char* req = "QUERY\n";
    DWORD written = 0;
    WriteFile(pipe, req, (DWORD)strlen(req), &written, nullptr);
    FlushFileBuffers(pipe);

    char buf[256] = {};
    DWORD got = 0;
    std::string reply;
    if (ReadFile(pipe, buf, sizeof(buf) - 1, &got, nullptr) && got > 0)
        reply.assign(buf, got);
    CloseHandle(pipe);

    const size_t p = reply.find('|');
    return p == std::string::npos ? reply : reply.substr(0, p);
}

// --------------------------------------------------------------------- TPM
static bool ReadBytes(const wchar_t* path, std::vector<BYTE>& out)
{
    FILE* f = nullptr;
    if (_wfopen_s(&f, path, L"rb") != 0 || !f) return false;
    fseek(f, 0, SEEK_END);
    long n = ftell(f);
    fseek(f, 0, SEEK_SET);
    out.resize(n > 0 ? (size_t)n : 0);
    if (n > 0) fread(out.data(), 1, (size_t)n, f);
    fclose(f);
    return true;
}

static bool DecryptPassword(std::wstring& password)
{
    NCRYPT_PROV_HANDLE prov = 0;
    if (NCryptOpenStorageProvider(&prov, MS_PLATFORM_CRYPTO_PROVIDER, 0) != ERROR_SUCCESS)
    {
        LogLine("TPM provider open failed");
        return false;
    }

    NCRYPT_KEY_HANDLE key = 0;
    SECURITY_STATUS st = NCryptOpenKey(prov, &key, TPM_KEY_NAME, 0, NCRYPT_MACHINE_KEY_FLAG);
    if (st != ERROR_SUCCESS)
    {
        LogLine("TPM key open failed 0x%08X", st);
        NCryptFreeObject(prov);
        return false;
    }

    std::vector<BYTE> cipher;
    bool ok = false;
    if (ReadBytes(PWD_FILE, cipher) && !cipher.empty())
    {
        DWORD outLen = 0;
        st = NCryptDecrypt(key, cipher.data(), (DWORD)cipher.size(), nullptr, nullptr, 0, &outLen, NCRYPT_PAD_PKCS1_FLAG);
        if (st == ERROR_SUCCESS && outLen > 0)
        {
            std::vector<BYTE> plain(outLen + 2, 0);
            st = NCryptDecrypt(key, cipher.data(), (DWORD)cipher.size(), nullptr, plain.data(), outLen, &outLen, NCRYPT_PAD_PKCS1_FLAG);
            if (st == ERROR_SUCCESS)
            {
                password.assign(reinterpret_cast<const wchar_t*>(plain.data()), outLen / sizeof(wchar_t));
                ok = true;
                LogLine("TPM decrypt ok, %u bytes", (unsigned)outLen);
            }
        }
    }

    if (!ok) LogLine("TPM decrypt failed 0x%08X", st);
    NCryptFreeObject(key);
    NCryptFreeObject(prov);
    return ok;
}

// -------------------------------------------------------------- IAT hook
// 在 LogonUI 主模块的导入表里替换 LsaLogonUser，记录它真实传入的参数
typedef NTSTATUS(WINAPI* LsaLogonUserFn)(HANDLE, PLSA_STRING, SECURITY_LOGON_TYPE, ULONG,
    PVOID, ULONG, PTOKEN_GROUPS, PTOKEN_SOURCE, PVOID*, PULONG, PLUID, PHANDLE,
    PQUOTA_LIMITS, PNTSTATUS);

static LsaLogonUserFn g_realLsaLogonUser = nullptr;
static bool g_hookInstalled = false;

static NTSTATUS WINAPI HookedLsaLogonUser(HANDLE LsaHandle, PLSA_STRING OriginName,
    SECURITY_LOGON_TYPE LogonType, ULONG AuthenticationPackage, PVOID AuthInfo,
    ULONG AuthInfoLength, PTOKEN_GROUPS LocalGroups, PTOKEN_SOURCE SourceContext,
    PVOID* ProfileBuffer, PULONG ProfileBufferLength, PLUID LogonId, PHANDLE Token,
    PQUOTA_LIMITS Quotas, PNTSTATUS SubStatus)
{
    BYTE b0 = 0, b1 = 0, b2 = 0, b3 = 0;
    if (AuthInfo && AuthInfoLength >= 4)
    {
        const BYTE* p = (const BYTE*)AuthInfo;
        b0 = p[0]; b1 = p[1]; b2 = p[2]; b3 = p[3];
    }
    LogLine("HOOK LsaLogonUser: LogonType=%d pkg=%u len=%u head=%02X %02X %02X %02X",
        (int)LogonType, AuthenticationPackage, AuthInfoLength, b0, b1, b2, b3);

    return g_realLsaLogonUser(LsaHandle, OriginName, LogonType, AuthenticationPackage,
        AuthInfo, AuthInfoLength, LocalGroups, SourceContext, ProfileBuffer,
        ProfileBufferLength, LogonId, Token, Quotas, SubStatus);
}

static void InstallLsaHook()
{
    if (g_hookInstalled) return;
    HMODULE main = GetModuleHandleW(nullptr);
    if (!main) return;

    auto* base = (BYTE*)main;
    auto* dos = (IMAGE_DOS_HEADER*)base;
    if (dos->e_magic != IMAGE_DOS_SIGNATURE) return;
    auto* nt = (IMAGE_NT_HEADERS*)(base + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE) return;

    auto& importDir = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT];
    if (importDir.VirtualAddress == 0) return;

    auto* desc = (IMAGE_IMPORT_DESCRIPTOR*)(base + importDir.VirtualAddress);
    for (; desc->Name; desc++)
    {
        auto* thunk = (IMAGE_THUNK_DATA*)(base + (desc->OriginalFirstThunk ? desc->OriginalFirstThunk : desc->FirstThunk));
        auto* iat = (IMAGE_THUNK_DATA*)(base + desc->FirstThunk);
        for (int i = 0; thunk[i].u1.AddressOfData; i++)
        {
            if (thunk[i].u1.Ordinal & IMAGE_ORDINAL_FLAG) continue;
            auto* name = (IMAGE_IMPORT_BY_NAME*)(base + thunk[i].u1.AddressOfData);
            if (strcmp((const char*)name->Name, "LsaLogonUser") != 0) continue;

            DWORD old = 0;
            if (!VirtualProtect(&iat[i].u1.Function, sizeof(void*), PAGE_READWRITE, &old)) continue;
            g_realLsaLogonUser = (LsaLogonUserFn)iat[i].u1.Function;
            iat[i].u1.Function = (ULONG_PTR)HookedLsaLogonUser;
            VirtualProtect(&iat[i].u1.Function, sizeof(void*), old, &old);
            g_hookInstalled = true;
            LogLine("IAT hook installed on LsaLogonUser (main module), real=%p", (void*)g_realLsaLogonUser);
            return;
        }
    }
    LogLine("IAT hook: LsaLogonUser import not found in main module");
}

// -------------------------------------------------------------- serialization
static std::wstring g_currentUserSid;

static PCWSTR CurrentUserSid()
{
    return g_currentUserSid.c_str();
}

static ULONG g_authPackage = 0;

static LUID GetLogonIdForSid(PCWSTR sidString)
{
    LUID zero = {};
    if (!sidString || !*sidString)
        return zero;

    PSID targetSid = nullptr;
    if (!ConvertStringSidToSidW(sidString, &targetSid))
        return zero;

    DWORD sessionId = 0;
    ProcessIdToSessionId(GetCurrentProcessId(), &sessionId);
    LogLine("looking for logon session: sid=%ls session=%lu", sidString, sessionId);

    PLUID sessions = nullptr;
    ULONG count = 0;
    if (LsaEnumerateLogonSessions(&count, &sessions) != 0)
    {
        LocalFree(targetSid);
        return zero;
    }

    LUID result = zero;
    for (ULONG i = 0; i < count; i++)
    {
        PSECURITY_LOGON_SESSION_DATA data = nullptr;
        if (LsaGetLogonSessionData(&sessions[i], &data) == 0 && data)
        {
            const bool sidMatch = data->Sid && EqualSid(data->Sid, targetSid);
            LogLine("  session candidate id=%u:%d type=%lu session=%lu sidMatch=%d",
                (unsigned)data->LogonId.HighPart, data->LogonId.LowPart,
                (unsigned)data->LogonType, (unsigned)data->Session, (int)sidMatch);

            if (sidMatch
                && data->LogonType == Interactive
                && data->Session == sessionId)
            {
                result = data->LogonId;
                LsaFreeReturnBuffer(data);
                break;
            }
            LsaFreeReturnBuffer(data);
        }
    }

    LsaFreeReturnBuffer(sessions);
    LocalFree(targetSid);
    return result;
}

static LUID GetSessionLogonId()
{
    return GetLogonIdForSid(CurrentUserSid());
}

static bool EnsureAuthPackage()
{
    if (g_authPackage != 0) return true;

    LSA_STRING name = {};
    name.Buffer = const_cast<char*>("Negotiate");
    name.Length = (USHORT)strlen("Negotiate");
    name.MaximumLength = name.Length + 1;

    LSA_HANDLE lsa = nullptr;
    if (LsaConnectUntrusted(&lsa) != 0) return false;
    const ULONG ok = LsaLookupAuthenticationPackage(lsa, &name, &g_authPackage) == 0;
    LsaClose(lsa);
    return ok;
}

static HRESULT BuildSerialization(const std::wstring& domain, const std::wstring& user,
    const std::wstring& password, bool unlock, CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION* pcpcs)
{
    if (!EnsureAuthPackage())
    {
        LogLine("auth package lookup failed");
        return E_FAIL;
    }

    const DWORD domainBytes = (DWORD)((domain.size() + 1) * sizeof(WCHAR));
    const DWORD userBytes = (DWORD)((user.size() + 1) * sizeof(WCHAR));
    const DWORD passBytes = (DWORD)((password.size() + 1) * sizeof(WCHAR));
    const DWORD headerSize = unlock ? (DWORD)sizeof(KERB_INTERACTIVE_UNLOCK_LOGON) : (DWORD)sizeof(KERB_INTERACTIVE_LOGON);
    const DWORD total = headerSize + domainBytes + userBytes + passBytes;

    BYTE* buffer = (BYTE*)CoTaskMemAlloc(total);
    if (!buffer) return E_OUTOFMEMORY;
    ZeroMemory(buffer, total);

    KERB_INTERACTIVE_LOGON* logon = nullptr;
    if (unlock)
    {
        auto* unlockLogon = (KERB_INTERACTIVE_UNLOCK_LOGON*)buffer;
        unlockLogon->Logon.MessageType = KerbWorkstationUnlockLogon;
        unlockLogon->LogonId = GetSessionLogonId();
        logon = &unlockLogon->Logon;
        LogLine("unlock logon id = %u:%d", (unsigned)unlockLogon->LogonId.HighPart, unlockLogon->LogonId.LowPart);
    }
    else
    {
        logon = (KERB_INTERACTIVE_LOGON*)buffer;
        logon->MessageType = KerbInteractiveLogon;
    }

    BYTE* p = buffer + headerSize;
    if (domainBytes > sizeof(WCHAR))
    {
        memcpy(p, domain.c_str(), domainBytes);
        logon->LogonDomainName.Length = (USHORT)(domain.size() * sizeof(WCHAR));
        logon->LogonDomainName.MaximumLength = (USHORT)domainBytes;
        logon->LogonDomainName.Buffer = (PWSTR)p;
        p += domainBytes;
    }
    else
    {
        logon->LogonDomainName.Length = 0;
        logon->LogonDomainName.MaximumLength = 0;
    }

    memcpy(p, user.c_str(), userBytes);
    logon->UserName.Length = (USHORT)(user.size() * sizeof(WCHAR));
    logon->UserName.MaximumLength = (USHORT)userBytes;
    logon->UserName.Buffer = (PWSTR)p;
    p += userBytes;

    memcpy(p, password.c_str(), passBytes);
    logon->Password.Length = (USHORT)(password.size() * sizeof(WCHAR));
    logon->Password.MaximumLength = (USHORT)passBytes;
    logon->Password.Buffer = (PWSTR)p;

    pcpcs->cbSerialization = total;
    pcpcs->rgbSerialization = buffer;
    pcpcs->ulAuthenticationPackage = g_authPackage;
    pcpcs->clsidCredentialProvider = CLSID_AbsentiaProvider;

    // 诊断：把 CP 实际交给 LogonUI 的序列化字节落盘，便于与隔离测试逐字节对比
    FILE* dump = nullptr;
    if (fopen_s(&dump, "C:\\ProgramData\\Absentia\\cp-serial.bin", "wb") == 0 && dump)
    {
        fwrite(buffer, 1, total, dump);
        fclose(dump);
        LogLine("dumped serialization %u bytes", total);
    }

    // 自测：在 LogonUI 进程内用同样的 buffer 直接调 LsaLogonUser
    // 若这里成功而 LogonUI 的调用失败，说明差异在 LogonUI 传的其它参数
    {
        LSA_HANDLE lsa = nullptr;
        if (LsaConnectUntrusted(&lsa) == 0)
        {
            TOKEN_SOURCE sc = {};
            strcpy_s(sc.SourceName, sizeof(sc.SourceName), "ABSENT");
            sc.SourceIdentifier.LowPart = 0x4142534E;

            LSA_STRING org = {};
            org.Buffer = const_cast<char*>("Absentia");
            org.Length = (USHORT)strlen("Absentia");
            org.MaximumLength = org.Length + 1;

            void* profile = nullptr;
            ULONG plen = 0;
            LUID lid = {};
            HANDLE tok = nullptr;
            QUOTA_LIMITS q = {};
            NTSTATUS sub = 0;

            const NTSTATUS st = LsaLogonUser(lsa, &org, Interactive, g_authPackage,
                buffer, total, nullptr, &sc, &profile, &plen, &lid, &tok, &q, &sub);
            LogLine("SELF-TEST LsaLogonUser status=0x%08X sub=0x%08X", (unsigned)st, (unsigned)sub);
            if (tok) CloseHandle(tok);
            if (profile) LsaFreeReturnBuffer(profile);
            LsaClose(lsa);
        }
        else
        {
            LogLine("SELF-TEST LsaConnectUntrusted failed");
        }
    }

    return S_OK;
}

static HRESULT DuplicateString(PCWSTR src, PWSTR* dst)
{
    if (!dst) return E_INVALIDARG;
    *dst = nullptr;
    if (!src) return S_FALSE;
    const size_t len = wcslen(src) + 1;
    *dst = (PWSTR)CoTaskMemAlloc(len * sizeof(WCHAR));
    if (!*dst) return E_OUTOFMEMORY;
    wcscpy_s(*dst, len, src);
    return S_OK;
}

static bool SplitAccount(PCWSTR sidString, std::wstring& domain, std::wstring& user)
{
    if (!sidString) return false;

    PSID sid = nullptr;
    if (!ConvertStringSidToSidW(sidString, &sid)) return false;

    wchar_t name[256] = {}; DWORD nameLen = 256;
    wchar_t dom[256] = {}; DWORD domLen = 256;
    SID_NAME_USE use;
    const bool ok = LookupAccountSidW(nullptr, sid, name, &nameLen, dom, &domLen, &use) != FALSE;
    LocalFree(sid);

    if (!ok) return false;
    domain = dom;
    user = name;
    return !user.empty();
}

// ------------------------------------------------------------------ Credential
class CCredential : public ICredentialProviderCredential2
{
public:
    CCredential() : _cRef(1), _pcpce(nullptr), _unlock(false) {}

    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_INVALIDARG;
        *ppv = nullptr;
        if (riid == IID_IUnknown || riid == IID_ICredentialProviderCredential || riid == IID_ICredentialProviderCredential2)
        {
            *ppv = static_cast<ICredentialProviderCredential2*>(this);
            AddRef();
            return S_OK;
        }
        return E_NOINTERFACE;
    }

    IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&_cRef); }

    IFACEMETHODIMP_(ULONG) Release() override
    {
        const ULONG c = InterlockedDecrement(&_cRef);
        if (c == 0) delete this;
        return c;
    }

    IFACEMETHODIMP Advise(ICredentialProviderCredentialEvents* pcpce) override
    {
        _pcpce = pcpce;
        if (_pcpce) _pcpce->AddRef();
        return S_OK;
    }

    IFACEMETHODIMP UnAdvise() override
    {
        if (_pcpce) { _pcpce->Release(); _pcpce = nullptr; }
        return S_OK;
    }

    IFACEMETHODIMP SetSelected(BOOL* pbAutoLogon) override
    {
        if (pbAutoLogon) *pbAutoLogon = TRUE;
        return S_OK;
    }

    IFACEMETHODIMP SetDeselected() override { return S_OK; }

    IFACEMETHODIMP GetFieldState(DWORD dwFieldID, CREDENTIAL_PROVIDER_FIELD_STATE* pcpfs,
        CREDENTIAL_PROVIDER_FIELD_INTERACTIVE_STATE* pcpfis) override
    {
        if (dwFieldID >= FI_COUNT || !pcpfs || !pcpfis) return E_INVALIDARG;
        *pcpfis = CPFIS_NONE;
        switch (dwFieldID)
        {
        case FI_SUBMIT: *pcpfs = CPFS_DISPLAY_IN_BOTH; break;
        case FI_STATUS: *pcpfs = CPFS_DISPLAY_IN_BOTH; break;
        default:        *pcpfs = CPFS_DISPLAY_IN_SELECTED_TILE; break;
        }
        return S_OK;
    }

    void SetUserSid(PCWSTR sid)
    {
        _userSid = sid ? sid : L"";
    }

    void SetUnlock(bool unlock) { _unlock = unlock; }

    IFACEMETHODIMP GetStringValue(DWORD dwFieldID, PWSTR* ppsz) override
    {
        if (!ppsz) return E_INVALIDARG;
        switch (dwFieldID)
        {
        case FI_USERNAME: return DuplicateString(L"Absentia 人脸解锁", ppsz);
        case FI_STATUS:   return DuplicateString(L"检测到主人后自动解锁", ppsz);
        default: *ppsz = nullptr; return E_INVALIDARG;
        }
    }

    IFACEMETHODIMP GetBitmapValue(DWORD, HBITMAP* phbmp) override
    {
        if (phbmp) *phbmp = nullptr;
        return E_NOTIMPL;
    }

    IFACEMETHODIMP GetCheckboxValue(DWORD, BOOL* pbChecked, PWSTR* ppszLabel) override
    {
        if (pbChecked) *pbChecked = FALSE;
        if (ppszLabel) *ppszLabel = nullptr;
        return E_NOTIMPL;
    }

    IFACEMETHODIMP GetSubmitButtonValue(DWORD dwFieldID, DWORD* pdwAdjacentTo) override
    {
        if (!pdwAdjacentTo) return E_INVALIDARG;
        *pdwAdjacentTo = (dwFieldID == FI_SUBMIT) ? FI_STATUS : FI_SUBMIT;
        return S_OK;
    }

    IFACEMETHODIMP GetComboBoxValueCount(DWORD, DWORD* pcItems, DWORD* pdwSelectedItem) override
    {
        if (pcItems) *pcItems = 0;
        if (pdwSelectedItem) *pdwSelectedItem = 0;
        return E_NOTIMPL;
    }

    IFACEMETHODIMP GetComboBoxValueAt(DWORD, DWORD, PWSTR* ppszItem) override
    {
        if (ppszItem) *ppszItem = nullptr;
        return E_NOTIMPL;
    }

    IFACEMETHODIMP SetStringValue(DWORD, LPCWSTR) override { return E_NOTIMPL; }
    IFACEMETHODIMP SetCheckboxValue(DWORD, BOOL) override { return E_NOTIMPL; }
    IFACEMETHODIMP SetComboBoxSelectedValue(DWORD, DWORD) override { return E_NOTIMPL; }
    IFACEMETHODIMP CommandLinkClicked(DWORD) override { return E_NOTIMPL; }

    IFACEMETHODIMP GetSerialization(CREDENTIAL_PROVIDER_GET_SERIALIZATION_RESPONSE* pcpgsr,
        CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION* pcpcs,
        PWSTR* ppszOptionalStatusText,
        CREDENTIAL_PROVIDER_STATUS_ICON* pcpsiOptionalStatusIcon) override
    {
        if (!pcpgsr || !pcpcs) return E_INVALIDARG;
        ZeroMemory(pcpcs, sizeof(*pcpcs));
        *pcpgsr = CPGSR_NO_CREDENTIAL_NOT_FINISHED;
        if (pcpsiOptionalStatusIcon) *pcpsiOptionalStatusIcon = CPSI_NONE;

        const std::string state = QuerySupervisorState();
        LogLine("GetSerialization state=%s", state.c_str());

        std::wstring domain, user;
        if (!SplitAccount(_userSid.c_str(), domain, user))
        {
            LogLine("account lookup failed for sid=%ls", _userSid.c_str());
            if (ppszOptionalStatusText) DuplicateString(L"无法确定账户，请使用密码登录", ppszOptionalStatusText);
            return S_OK;
        }

        if (state != "present")
        {
            if (ppszOptionalStatusText) DuplicateString(L"未检测到主人，请正对摄像头或使用密码登录", ppszOptionalStatusText);
            return S_OK;
        }

        std::wstring password;
        if (!DecryptPassword(password))
        {
            if (ppszOptionalStatusText) DuplicateString(L"无法读取保存的凭据，请使用密码登录", ppszOptionalStatusText);
            return S_OK;
        }

        // 本地账户用 "." 表示本机；LookupAccountSid 返回的计算机名在 KERB_INTERACTIVE_LOGON 里可能被当作域
        const std::wstring logonDomain = L".";
        const HRESULT hr = BuildSerialization(logonDomain, user, password, true, pcpcs);
        SecureZeroMemory(password.data(), password.size() * sizeof(WCHAR));

        if (SUCCEEDED(hr))
        {
            *pcpgsr = CPGSR_RETURN_CREDENTIAL_FINISHED;
            LogLine("serialization built for %ls\\%ls (%u bytes)", domain.c_str(), user.c_str(), pcpcs->cbSerialization);
        }
        return S_OK;
    }

    IFACEMETHODIMP ReportResult(NTSTATUS ntsStatus, NTSTATUS ntsSubstatus,
        PWSTR*, CREDENTIAL_PROVIDER_STATUS_ICON*) override
    {
        LogLine("ReportResult status=0x%08X substatus=0x%08X", (unsigned)ntsStatus, (unsigned)ntsSubstatus);
        return S_OK;
    }

    IFACEMETHODIMP GetUserSid(PWSTR* ppszSid) override
    {
        return DuplicateString(_userSid.c_str(), ppszSid);
    }

private:
    LONG _cRef;
    ICredentialProviderCredentialEvents* _pcpce;
    std::wstring _userSid;
    bool _unlock;
};

// ------------------------------------------------------------------- Provider
class CProvider : public ICredentialProvider, public ICredentialProviderSetUserArray
{
public:
    CProvider() : _cRef(1), _pcpe(nullptr), _upAdviseContext(0), _watchStop(false) {}
    ~CProvider() { StopWatch(); }

    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_INVALIDARG;
        *ppv = nullptr;
        if (riid == IID_IUnknown || riid == IID_ICredentialProvider)
        {
            *ppv = static_cast<ICredentialProvider*>(this);
            AddRef();
            return S_OK;
        }
        if (riid == IID_ICredentialProviderSetUserArray)
        {
            *ppv = static_cast<ICredentialProviderSetUserArray*>(this);
            AddRef();
            return S_OK;
        }
        return E_NOINTERFACE;
    }

    IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&_cRef); }

    IFACEMETHODIMP_(ULONG) Release() override
    {
        const ULONG c = InterlockedDecrement(&_cRef);
        if (c == 0) delete this;
        return c;
    }

    IFACEMETHODIMP SetUsageScenario(CREDENTIAL_PROVIDER_USAGE_SCENARIO cpus, DWORD) override
    {
        LogLine("SetUsageScenario=%d", (int)cpus);
        _cpus = cpus;
        InstallLsaHook();
        return (cpus == CPUS_LOGON || cpus == CPUS_UNLOCK_WORKSTATION) ? S_OK : E_NOTIMPL;
    }

    IFACEMETHODIMP SetSerialization(const CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION*) override { return E_NOTIMPL; }

    IFACEMETHODIMP Advise(ICredentialProviderEvents* pcpe, UINT_PTR upAdviseContext) override
    {
        _pcpe = pcpe;
        if (_pcpe) _pcpe->AddRef();
        _upAdviseContext = upAdviseContext;
        StartWatch();
        return S_OK;
    }

    IFACEMETHODIMP UnAdvise() override
    {
        StopWatch();
        if (_pcpe) { _pcpe->Release(); _pcpe = nullptr; }
        return S_OK;
    }

    IFACEMETHODIMP GetFieldDescriptorCount(DWORD* pdwCount) override
    {
        if (!pdwCount) return E_INVALIDARG;
        *pdwCount = FI_COUNT;
        return S_OK;
    }

    IFACEMETHODIMP GetFieldDescriptorAt(DWORD dwIndex, CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR** ppcpfd) override
    {
        if (!ppcpfd || dwIndex >= FI_COUNT) return E_INVALIDARG;
        *ppcpfd = (CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR*)CoTaskMemAlloc(sizeof(CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR));
        if (!*ppcpfd) return E_OUTOFMEMORY;
        **ppcpfd = g_fieldDescriptors[dwIndex];
        if (g_fieldDescriptors[dwIndex].pszLabel)
            DuplicateString(g_fieldDescriptors[dwIndex].pszLabel, &(*ppcpfd)->pszLabel);
        return S_OK;
    }

    IFACEMETHODIMP GetCredentialCount(DWORD* pdwCount, DWORD* pdwDefault, BOOL* pbAutoLogonWithDefault) override
    {
        if (!pdwCount || !pdwDefault || !pbAutoLogonWithDefault) return E_INVALIDARG;
        LogLine("GetCredentialCount called");
        *pdwCount = 1;
        *pdwDefault = 0;
        *pbAutoLogonWithDefault = TRUE;
        return S_OK;
    }

    IFACEMETHODIMP GetCredentialAt(DWORD dwIndex, ICredentialProviderCredential** ppcpc) override
    {
        if (!ppcpc || dwIndex != 0) return E_INVALIDARG;
        auto* cred = new (std::nothrow) CCredential();
        if (!cred) return E_OUTOFMEMORY;
        cred->SetUserSid(_userSid.c_str());
        cred->SetUnlock(_cpus == CPUS_UNLOCK_WORKSTATION);
        *ppcpc = static_cast<ICredentialProviderCredential*>(cred);
        return S_OK;
    }

    // ICredentialProviderSetUserArray
    IFACEMETHODIMP SetUserArray(ICredentialProviderUserArray* users) override
    {
        _userSid.clear();
        if (users)
        {
            DWORD count = 0;
            if (SUCCEEDED(users->GetCount(&count)) && count > 0)
            {
                ICredentialProviderUser* user = nullptr;
                if (SUCCEEDED(users->GetAt(0, &user)) && user)
                {
                    PWSTR sid = nullptr;
                    if (SUCCEEDED(user->GetSid(&sid)) && sid)
                    {
                        _userSid = sid;
                        CoTaskMemFree(sid);
                    }
                    user->Release();
                }
            }
        }
        g_currentUserSid = _userSid;
        LogLine("SetUserArray sid=%ls", _userSid.c_str());
        return S_OK;
    }

private:
    void StartWatch()
    {
        _watchStop = false;
        _watch = std::thread([this]()
        {
            std::string last = QuerySupervisorState();
            while (!_watchStop)
            {
                Sleep(500);
                const std::string now = QuerySupervisorState();
                if (now != last)
                {
                    LogLine("supervisor state %s -> %s", last.c_str(), now.c_str());
                    last = now;
                    if (now == "present" && _pcpe)
                    {
                        LogLine("notify CredentialsChanged");
                        _pcpe->CredentialsChanged(_upAdviseContext);
                    }
                }
            }
        });
    }

    void StopWatch()
    {
        _watchStop = true;
        if (_watch.joinable()) _watch.join();
    }

    LONG _cRef;
    ICredentialProviderEvents* _pcpe;
    UINT_PTR _upAdviseContext;
    std::wstring _userSid;
    CREDENTIAL_PROVIDER_USAGE_SCENARIO _cpus = CPUS_INVALID;
    std::thread _watch;
    std::atomic<bool> _watchStop;
};

// --------------------------------------------------------------- class factory
class CClassFactory : public IClassFactory
{
public:
    CClassFactory() : _cRef(1) {}

    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_INVALIDARG;
        *ppv = nullptr;
        if (riid == IID_IUnknown || riid == IID_IClassFactory)
        {
            *ppv = static_cast<IClassFactory*>(this);
            AddRef();
            return S_OK;
        }
        return E_NOINTERFACE;
    }

    IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&_cRef); }

    IFACEMETHODIMP_(ULONG) Release() override
    {
        const ULONG c = InterlockedDecrement(&_cRef);
        if (c == 0) delete this;
        return c;
    }

    IFACEMETHODIMP CreateInstance(IUnknown* punkOuter, REFIID riid, void** ppv) override
    {
        if (punkOuter) return CLASS_E_NOAGGREGATION;
        auto* provider = new (std::nothrow) CProvider();
        if (!provider) return E_OUTOFMEMORY;
        const HRESULT hr = provider->QueryInterface(riid, ppv);
        provider->Release();
        return hr;
    }

    IFACEMETHODIMP LockServer(BOOL) override { return S_OK; }

private:
    LONG _cRef;
};

STDAPI DllGetClassObject(REFCLSID rclsid, REFIID riid, void** ppv)
{
    if (!ppv) return E_INVALIDARG;
    *ppv = nullptr;
    LogLine("DllGetClassObject called");

    if (!IsEqualCLSID(rclsid, CLSID_AbsentiaProvider))
        return CLASS_E_CLASSNOTAVAILABLE;

    auto* factory = new (std::nothrow) CClassFactory();
    if (!factory) return E_OUTOFMEMORY;
    const HRESULT hr = factory->QueryInterface(riid, ppv);
    factory->Release();
    return hr;
}

STDAPI DllCanUnloadNow() { return S_OK; }

BOOL APIENTRY DllMain(HMODULE, DWORD, LPVOID) { return TRUE; }
