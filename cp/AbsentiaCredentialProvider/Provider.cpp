// Absentia Credential Provider
// 在 Winlogon 桌面注册一个「Absentia 人脸解锁」磁贴。
// 与密码提供者共存：即使本组件出错，用户仍可用密码进入。
#include <windows.h>
#include <credentialprovider.h>
#include <shlwapi.h>
#include <new>
#include <cstdio>
#include <cstdarg>

#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "shlwapi.lib")

// {8E4B2A1F-3C5D-4E6A-9B7F-1D2C3A4B5E6F}
static const CLSID CLSID_AbsentiaProvider =
{ 0x8e4b2a1f, 0x3c5d, 0x4e6a, { 0x9b, 0x7f, 0x1d, 0x2c, 0x3a, 0x4b, 0x5e, 0x6f } };

enum FIELD_ID
{
    FI_USERNAME = 0,
    FI_STATUS,
    FI_SUBMIT,
    FI_COUNT
};

static const CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR g_fieldDescriptors[FI_COUNT] =
{
    { FI_USERNAME, CPFT_EDIT_TEXT,   L"UserName" },
    { FI_STATUS,   CPFT_LARGE_TEXT,  L"Status"   },
    { FI_SUBMIT,   CPFT_SUBMIT_BUTTON, L"Submit" },
};

// 诊断日志（Winlogon 桌面上没有控制台，只能落文件）
static void LogLine(const char* fmt, ...)
{
    FILE* f = nullptr;
    if (fopen_s(&f, "C:\\ProgramData\\Absentia\\cp.log", "a") != 0 || f == nullptr)
        return;

    SYSTEMTIME st;
    GetLocalTime(&st);
    fprintf(f, "%04d-%02d-%02d %02d:%02d:%02d ", st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond);

    va_list args;
    va_start(args, fmt);
    vfprintf(f, fmt, args);
    va_end(args);

    fputc('\n', f);
    fclose(f);
}

static HRESULT DuplicateString(PCWSTR src, PWSTR* dst)
{
    if (dst == nullptr)
        return E_INVALIDARG;
    *dst = nullptr;
    if (src == nullptr)
        return S_FALSE;
    const size_t len = wcslen(src) + 1;
    *dst = static_cast<PWSTR>(CoTaskMemAlloc(len * sizeof(WCHAR)));
    if (*dst == nullptr)
        return E_OUTOFMEMORY;
    wcscpy_s(*dst, len, src);
    return S_OK;
}

// ---------------------------------------------------------------- Credential
class CCredential : public ICredentialProviderCredential2
{
public:
    CCredential() : _cRef(1), _pcpce(nullptr), _selected(FALSE) {}

    // IUnknown
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (ppv == nullptr)
            return E_INVALIDARG;
        *ppv = nullptr;

        if (riid == IID_IUnknown || riid == IID_ICredentialProviderCredential || riid == IID_ICredentialProviderCredential2)
        {
            *ppv = static_cast<ICredentialProviderCredential2*>(this);
            AddRef();
            return S_OK;
        }
        return E_NOINTERFACE;
    }

    IFACEMETHODIMP_(ULONG) AddRef() override
    {
        return InterlockedIncrement(&_cRef);
    }

    IFACEMETHODIMP_(ULONG) Release() override
    {
        const ULONG c = InterlockedDecrement(&_cRef);
        if (c == 0)
            delete this;
        return c;
    }

    // ICredentialProviderCredential
    IFACEMETHODIMP Advise(ICredentialProviderCredentialEvents* pcpce) override
    {
        _pcpce = pcpce;
        if (_pcpce)
            _pcpce->AddRef();
        return S_OK;
    }

    IFACEMETHODIMP UnAdvise() override
    {
        if (_pcpce)
        {
            _pcpce->Release();
            _pcpce = nullptr;
        }
        return S_OK;
    }

    IFACEMETHODIMP SetSelected(BOOL* pbAutoLogon) override
    {
        _selected = TRUE;
        if (pbAutoLogon)
            *pbAutoLogon = FALSE;   // 不自动提交，等用户点击
        return S_OK;
    }

    IFACEMETHODIMP SetDeselected() override
    {
        _selected = FALSE;
        return S_OK;
    }

    IFACEMETHODIMP GetFieldState(DWORD dwFieldID,
        CREDENTIAL_PROVIDER_FIELD_STATE* pcpfs,
        CREDENTIAL_PROVIDER_FIELD_INTERACTIVE_STATE* pcpfis) override
    {
        if (dwFieldID >= FI_COUNT || pcpfs == nullptr || pcpfis == nullptr)
            return E_INVALIDARG;

        *pcpfis = CPFIS_NONE;
        switch (dwFieldID)
        {
        case FI_SUBMIT: *pcpfs = CPFS_DISPLAY_IN_BOTH; break;
        default:        *pcpfs = CPFS_DISPLAY_IN_SELECTED_TILE; break;
        }
        return S_OK;
    }

    IFACEMETHODIMP GetStringValue(DWORD dwFieldID, PWSTR* ppsz) override
    {
        if (ppsz == nullptr)
            return E_INVALIDARG;

        switch (dwFieldID)
        {
        case FI_USERNAME:
        {
            return DuplicateString(L"登录用户", ppsz);
        }
        case FI_STATUS:
        {
            return DuplicateString(L"点击下方按钮，或直接输入密码", ppsz);
        }
        default:
            *ppsz = nullptr;
            return E_INVALIDARG;
        }
    }

    IFACEMETHODIMP GetBitmapValue(DWORD, HBITMAP* phbmp) override
    {
        if (phbmp)
            *phbmp = nullptr;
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
        if (pdwAdjacentTo == nullptr)
            return E_INVALIDARG;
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

    // 最小可用版本：不提交任何凭据，保证登录流程一定回退到密码
    IFACEMETHODIMP GetSerialization(CREDENTIAL_PROVIDER_GET_SERIALIZATION_RESPONSE* pcpgsr,
        CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION* pcpcs,
        PWSTR* ppszOptionalStatusText,
        CREDENTIAL_PROVIDER_STATUS_ICON* pcpsiOptionalStatusIcon) override
    {
        if (pcpgsr == nullptr || pcpcs == nullptr)
            return E_INVALIDARG;

        *pcpgsr = CPGSR_NO_CREDENTIAL_NOT_FINISHED;
        ZeroMemory(pcpcs, sizeof(*pcpcs));
        if (ppszOptionalStatusText)
            DuplicateString(L"自动解锁尚未启用，请使用密码登录", ppszOptionalStatusText);
        if (pcpsiOptionalStatusIcon)
            *pcpsiOptionalStatusIcon = CPSI_NONE;
        return S_OK;
    }

    IFACEMETHODIMP ReportResult(NTSTATUS, NTSTATUS, PWSTR*, CREDENTIAL_PROVIDER_STATUS_ICON*) override
    {
        return S_OK;
    }

    // ICredentialProviderCredential2
    IFACEMETHODIMP GetUserSid(PWSTR* ppszSid) override
    {
        if (ppszSid)
            *ppszSid = nullptr;
        return E_NOTIMPL;
    }

private:
    LONG _cRef;
    ICredentialProviderCredentialEvents* _pcpce;
    BOOL _selected;
};

// ------------------------------------------------------------------ Provider
class CProvider : public ICredentialProvider
{
public:
    CProvider() : _cRef(1), _pcpe(nullptr), _upAdviseContext(0), _cpus(CPUS_INVALID) {}

    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (ppv == nullptr)
            return E_INVALIDARG;
        *ppv = nullptr;

        if (riid == IID_IUnknown || riid == IID_ICredentialProvider)
        {
            *ppv = static_cast<ICredentialProvider*>(this);
            AddRef();
            return S_OK;
        }
        return E_NOINTERFACE;
    }

    IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&_cRef); }

    IFACEMETHODIMP_(ULONG) Release() override
    {
        const ULONG c = InterlockedDecrement(&_cRef);
        if (c == 0)
            delete this;
        return c;
    }

    IFACEMETHODIMP SetUsageScenario(CREDENTIAL_PROVIDER_USAGE_SCENARIO cpus, DWORD) override
    {
        _cpus = cpus;
        LogLine("SetUsageScenario=%d", (int)cpus);
        // 只在正常登录 / 解锁场景出现
        return (cpus == CPUS_LOGON || cpus == CPUS_UNLOCK_WORKSTATION) ? S_OK : E_NOTIMPL;
    }

    IFACEMETHODIMP SetSerialization(const CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION*) override
    {
        return E_NOTIMPL;
    }

    IFACEMETHODIMP Advise(ICredentialProviderEvents* pcpe, UINT_PTR upAdviseContext) override
    {
        _pcpe = pcpe;
        if (_pcpe)
            _pcpe->AddRef();
        _upAdviseContext = upAdviseContext;
        return S_OK;
    }

    IFACEMETHODIMP UnAdvise() override
    {
        if (_pcpe)
        {
            _pcpe->Release();
            _pcpe = nullptr;
        }
        return S_OK;
    }

    IFACEMETHODIMP GetFieldDescriptorCount(DWORD* pdwCount) override
    {
        if (pdwCount == nullptr)
            return E_INVALIDARG;
        *pdwCount = FI_COUNT;
        return S_OK;
    }

    IFACEMETHODIMP GetFieldDescriptorAt(DWORD dwIndex, CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR** ppcpfd) override
    {
        if (ppcpfd == nullptr || dwIndex >= FI_COUNT)
            return E_INVALIDARG;

        *ppcpfd = static_cast<CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR*>(CoTaskMemAlloc(sizeof(CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR)));
        if (*ppcpfd == nullptr)
            return E_OUTOFMEMORY;

        **ppcpfd = g_fieldDescriptors[dwIndex];
        if (g_fieldDescriptors[dwIndex].pszLabel)
            DuplicateString(g_fieldDescriptors[dwIndex].pszLabel, &(*ppcpfd)->pszLabel);
        return S_OK;
    }

    IFACEMETHODIMP GetCredentialCount(DWORD* pdwCount, DWORD* pdwDefault, BOOL* pbAutoLogonWithDefault) override
    {
        if (pdwCount == nullptr || pdwDefault == nullptr || pbAutoLogonWithDefault == nullptr)
            return E_INVALIDARG;

        LogLine("GetCredentialCount called");
        *pdwCount = 1;
        *pdwDefault = 0;
        *pbAutoLogonWithDefault = FALSE;
        return S_OK;
    }

    IFACEMETHODIMP GetCredentialAt(DWORD dwIndex, ICredentialProviderCredential** ppcpc) override
    {
        if (ppcpc == nullptr || dwIndex != 0)
            return E_INVALIDARG;

        auto* cred = new (std::nothrow) CCredential();
        if (cred == nullptr)
            return E_OUTOFMEMORY;

        *ppcpc = static_cast<ICredentialProviderCredential*>(cred);
        return S_OK;
    }

private:
    LONG _cRef;
    ICredentialProviderEvents* _pcpe;
    UINT_PTR _upAdviseContext;
    CREDENTIAL_PROVIDER_USAGE_SCENARIO _cpus;
};

// --------------------------------------------------------------- class factory
class CClassFactory : public IClassFactory
{
public:
    CClassFactory() : _cRef(1) {}

    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (ppv == nullptr)
            return E_INVALIDARG;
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
        if (c == 0)
            delete this;
        return c;
    }

    IFACEMETHODIMP CreateInstance(IUnknown* punkOuter, REFIID riid, void** ppv) override
    {
        if (punkOuter != nullptr)
            return CLASS_E_NOAGGREGATION;

        auto* provider = new (std::nothrow) CProvider();
        if (provider == nullptr)
            return E_OUTOFMEMORY;

        const HRESULT hr = provider->QueryInterface(riid, ppv);
        provider->Release();
        return hr;
    }

    IFACEMETHODIMP LockServer(BOOL) override { return S_OK; }

private:
    LONG _cRef;
};

// --------------------------------------------------------------------- exports
STDAPI DllGetClassObject(REFCLSID rclsid, REFIID riid, void** ppv)
{
    if (ppv == nullptr)
        return E_INVALIDARG;
    *ppv = nullptr;

    LogLine("DllGetClassObject called");

    if (!IsEqualCLSID(rclsid, CLSID_AbsentiaProvider))
        return CLASS_E_CLASSNOTAVAILABLE;

    auto* factory = new (std::nothrow) CClassFactory();
    if (factory == nullptr)
        return E_OUTOFMEMORY;

    const HRESULT hr = factory->QueryInterface(riid, ppv);
    factory->Release();
    return hr;
}

STDAPI DllCanUnloadNow()
{
    return S_OK;
}

// ---------------------------------------------------------------------- DllMain
BOOL APIENTRY DllMain(HMODULE, DWORD, LPVOID)
{
    return TRUE;
}
