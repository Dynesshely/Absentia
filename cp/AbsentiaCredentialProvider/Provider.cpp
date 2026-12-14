// Absentia Credential Provider
// 在 Winlogon 桌面注册一个 Credential Provider：
//   1. 后台轮询 \\.\pipe\AbsentiaState，状态变为 present 时通知 LogonUI 刷新凭据
//   2. GetSerialization 里**先等 overlay 把「检测到主人」真的画到屏幕上**（有超时兜底），
//      再读出 TPM 封装的账户密码，构造 KERB_INTERACTIVE_LOGON 自动提交
//   3. 任何一步失败都回退，密码磁贴始终可用
#include <windows.h>
#include <credentialprovider.h>
#include <ncrypt.h>
#include <ntsecapi.h>
#include <wtsapi32.h>
#include <psapi.h>
#define SECURITY_WIN32
#include <sspi.h>
#include <wincred.h>
#include <sddl.h>
#include <wincodec.h>
#include <new>
#include <cstdio>
#include <cstdlib>
#include <cstdarg>
#include <cstring>
#include <string>
#include <vector>
#include <thread>
#include <atomic>

// 磁贴图标：PNG 以 C 数组编进 DLL（TileImageData.h 由 assets/render-icons.py 生成），
// 运行时用 WIC 解码，不依赖 Shell API、不读外部文件。
#include "TileImageData.h"

#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "windowscodecs.lib")
#pragma comment(lib, "shlwapi.lib")
#pragma comment(lib, "ncrypt.lib")
#pragma comment(lib, "advapi32.lib")
#pragma comment(lib, "wtsapi32.lib")
#pragma comment(lib, "psapi.lib")
#pragma comment(lib, "credui.lib")

// {8E4B2A1F-3C5D-4E6A-9B7F-1D2C3A4B5E6F}
static const CLSID CLSID_AbsentiaProvider =
{ 0x8e4b2a1f, 0x3c5d, 0x4e6a, { 0x9b, 0x7f, 0x1d, 0x2c, 0x3a, 0x4b, 0x5e, 0x6f } };

static const wchar_t* PIPE_NAME = L"\\\\.\\pipe\\AbsentiaState";
static const wchar_t* TPM_KEY_NAME = L"AbsentiaPwd";
static const wchar_t* PWD_FILE = L"C:\\ProgramData\\Absentia\\pwd.bin";

// FI_TILE_IMAGE 追加在末尾：LogonUI 按字段类型把 CPFT_TILE_IMAGE 画在磁贴图标位，
// 与它在描述符里的下标无关，所以不动已有字段的序号更安全。
enum FIELD_ID { FI_USERNAME = 0, FI_STATUS, FI_SUBMIT, FI_TILE_IMAGE, FI_COUNT };

static const CREDENTIAL_PROVIDER_FIELD_DESCRIPTOR g_fieldDescriptors[FI_COUNT] =
{
    // 字段类型决定 LogonUI 的排版：
    //   LARGE_TEXT 是磁贴主标题，与右侧 CPFT_SUBMIT_BUTTON 同为垂直居中 ->
    //     两者才会落在同一条水平线上；
    //   EDIT_TEXT 会渲染成可输入的编辑框（位置固定在标题上方），
    //     和按钮必然错位 —— 而且我们本来就不允许编辑（SetStringValue 是 E_NOTIMPL），
    //     留着输入框只会让用户点进去发现打不了字。所以改成两个只读文本。
    { FI_USERNAME,   CPFT_LARGE_TEXT,    L"UserName"   },
    { FI_STATUS,     CPFT_SMALL_TEXT,    L"Status"     },
    { FI_SUBMIT,     CPFT_SUBMIT_BUTTON, L"Submit"     },
    { FI_TILE_IMAGE, CPFT_TILE_IMAGE,    L"Tile image" },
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
static bool HasSealedPassword()
{
    const DWORD attr = GetFileAttributesW(L"C:\\ProgramData\\Absentia\\pwd.bin");
    return attr != INVALID_FILE_ATTRIBUTES && !(attr & FILE_ATTRIBUTE_DIRECTORY);
}

// QUERY 的应答（SupervisorSvc 的 Protocol 扩展）：<state>|<sim>|<age>|<shownAge>
//   shownAge = 「overlay 已经把 present 那一帧真的画到屏幕上」这件事距今多少毫秒；
//              -1 = 本轮 present 还没有确认（overlay 没在跑 / 还没画完）。
//   老版 SupervisorSvc 不带第 4 段，那时 hasShownField=false —— 调用方要退化成旧行为。
struct SupervisorReply
{
    std::string state = "offline";
    long long shownAgeMs = -1;
    bool hasShownField = false;
};

static SupervisorReply QuerySupervisor()
{
    SupervisorReply out;

    HANDLE pipe = CreateFileW(PIPE_NAME, GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING, 0, nullptr);
    if (pipe == INVALID_HANDLE_VALUE)
        return out;   // 服务没起：state 保持 "offline"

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

    while (!reply.empty() && (reply.back() == '\r' || reply.back() == '\n'))
        reply.pop_back();
    if (reply.empty())
        return out;

    std::vector<std::string> parts;
    size_t start = 0;
    for (;;)
    {
        const size_t pos = reply.find('|', start);
        if (pos == std::string::npos)
        {
            parts.push_back(reply.substr(start));
            break;
        }
        parts.push_back(reply.substr(start, pos - start));
        start = pos + 1;
    }

    out.state = parts[0];
    if (parts.size() >= 4)
    {
        out.shownAgeMs = _atoi64(parts[3].c_str());
        out.hasShownField = true;
    }
    return out;
}

// 只关心状态的调用点（磁贴默认项 / 自动提交标志 / 状态变化通知）用它。
static std::string QuerySupervisorState()
{
    return QuerySupervisor().state;
}

// ------------------------------------------------------- 解锁前的「渲染确认」等待
//
// 用户反馈：overlay 还没把「检测到主人」显示出来，锁屏就已经解锁了。
// 原因是 CP 只要读到 present 就立刻提交凭据，而「LSA 登录 + 切换桌面」比 overlay
// 画出那一帧快得多。
//
// 现在的规则：present 之外还要等 overlay 自己报告「present 已经画到屏幕上了」
// （QUERY 第 4 段 >= 0）。但**绝不能变成硬依赖**：overlay 可能根本没在跑
// （轻量遮罩 / 启动失败 / 崩了），那时永远等不到确认；用户已经通过人脸了，
// 锁着不动是比早解锁更大的故障。所以等不到就最多等 kOverlayShownWaitMs 后照常解锁。
static const DWORD kOverlayShownWaitMs = 2500;   // 等渲染确认的上限（兜底解冻时间）
static const DWORD kOverlayShownPollMs = 50;     // 轮询间隔
static const DWORD kPresenceGraceMs = 800;       // 状态短暂抖动（30s 心跳会周期性报 absent）的宽限

// 返回 true = 可以提交凭据；false = 人已经不在（present 断了），不要提交。
static bool WaitForOverlayShown()
{
    const ULONGLONG start = GetTickCount64();
    ULONGLONG lastPresent = start;

    for (;;)
    {
        const SupervisorReply r = QuerySupervisor();
        const ULONGLONG now = GetTickCount64();
        const bool present = r.state == "present";
        if (present)
            lastPresent = now;

        if (present && !r.hasShownField)
        {
            // 老版 supervisor 不会报渲染确认，等下去只是白等 2.5 秒、把锁屏 UI 冻住
            LogLine("supervisor 不带 overlay 渲染确认字段（老版本？），按旧逻辑直接提交");
            return true;
        }

        if (present && r.shownAgeMs >= 0)
        {
            LogLine("overlay 已确认渲染 present（%lldms 前），共等 %llums，提交凭据",
                r.shownAgeMs, (unsigned long long)(now - start));
            return true;
        }

        if (!present && now - lastPresent >= kPresenceGraceMs)
        {
            LogLine("等待 overlay 确认期间状态离开 present 已 %llums（state=%s），放弃提交",
                (unsigned long long)(now - lastPresent), r.state.c_str());
            return false;
        }

        if (now - start >= kOverlayShownWaitMs)
        {
            // 超时兜底：人还在场（present）但没人来报渲染完成 —— 不能因此把人锁在外面
            LogLine("等 overlay 渲染确认 %llums 仍未到（overlay 没在跑？），超时兜底：照常解锁",
                (unsigned long long)(now - start));
            return present;
        }

        Sleep(kOverlayShownPollMs);
    }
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
        const BYTE* b = (const BYTE*)AuthInfo;
        b0 = b[0]; b1 = b[1]; b2 = b[2]; b3 = b[3];
    }
    LogLine("HOOK LsaLogonUser LogonType=%d pkg=%u len=%u head=%02X%02X%02X%02X",
        (int)LogonType, AuthenticationPackage, AuthInfoLength, b0, b1, b2, b3);

    return g_realLsaLogonUser(LsaHandle, OriginName, LogonType, AuthenticationPackage,
        AuthInfo, AuthInfoLength, LocalGroups, SourceContext, ProfileBuffer,
        ProfileBufferLength, LogonId, Token, Quotas, SubStatus);
}

static bool TryHookModuleIat(HMODULE module)
{
    auto* base = (BYTE*)module;
    auto* dos = (IMAGE_DOS_HEADER*)base;
    if (dos->e_magic != IMAGE_DOS_SIGNATURE) return false;
    auto* nt = (IMAGE_NT_HEADERS*)(base + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE) return false;

    auto& importDir = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT];
    if (importDir.VirtualAddress == 0) return false;

    bool hooked = false;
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
            hooked = true;
            break;
        }
        if (hooked) break;
    }
    return hooked;
}

static void InstallLsaHook()
{
    if (g_hookInstalled) return;

    HMODULE mods[512];
    DWORD needed = 0;
    if (!EnumProcessModules(GetCurrentProcess(), mods, sizeof(mods), &needed))
    {
        LogLine("EnumProcessModules failed %lu", GetLastError());
        return;
    }

    const DWORD count = needed / sizeof(HMODULE);
    int hooked = 0;
    for (DWORD i = 0; i < count; i++)
    {
        if (TryHookModuleIat(mods[i]))
        {
            hooked++;
            LogLine("IAT hook installed in module index=%lu handle=%p", i, (void*)mods[i]);
        }
    }
    g_hookInstalled = hooked > 0;
    LogLine("IAT hook: hooked %d of %lu modules", hooked, count);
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

    LSA_HANDLE lsa = nullptr;
    if (LsaConnectUntrusted(&lsa) != 0) return false;

    // 本地账户的正统包是 MICROSOFT_AUTHENTICATION_PACKAGE_V1_0（实测 ID=11），MSV1_0 查不到
    const char* candidates[] = { "MICROSOFT_AUTHENTICATION_PACKAGE_V1_0", "Negotiate" };
    bool ok = false;
    for (const char* cand : candidates)
    {
        LSA_STRING name = {};
        name.Buffer = const_cast<char*>(cand);
        name.Length = (USHORT)strlen(cand);
        name.MaximumLength = (USHORT)(name.Length + 1);

        if (LsaLookupAuthenticationPackage(lsa, &name, &g_authPackage) == 0)
        {
            LogLine("auth package %s -> id=%u", cand, g_authPackage);
            ok = true;
            break;
        }
    }

    LsaClose(lsa);
    if (!ok) LogLine("auth package lookup failed");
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

    return S_OK;
}

// SEC_WINNT_AUTH_IDENTITY_EX2：Windows 8+ 的 CredUI 格式，PackedCredentials 由 SspiMarshalAuthIdentity 生成
static HRESULT BuildEx2Serialization(const std::wstring& domain, const std::wstring& user,
    const std::wstring& password, CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION* pcpcs)
{
    if (!EnsureAuthPackage())
        return E_FAIL;

    SEC_WINNT_AUTH_IDENTITY_W identity = {};
    identity.User = (USHORT*)user.c_str();
    identity.UserLength = (ULONG)user.size();
    identity.Domain = (USHORT*)domain.c_str();
    identity.DomainLength = (ULONG)domain.size();
    identity.Password = (USHORT*)password.c_str();
    identity.PasswordLength = (ULONG)password.size();
    identity.Flags = SEC_WINNT_AUTH_IDENTITY_UNICODE;

    ULONG packedLen = 0;
    char* packed = nullptr;
    SECURITY_STATUS st = SspiMarshalAuthIdentity(&identity, &packedLen, &packed);
    if (st != SEC_E_OK || !packed || packedLen == 0)
    {
        LogLine("SspiMarshalAuthIdentity failed 0x%08X len=%u", (unsigned)st, packedLen);
        return E_FAIL;
    }

    const DWORD userBytes = (DWORD)(user.size() * sizeof(WCHAR));
    const DWORD domainBytes = (DWORD)(domain.size() * sizeof(WCHAR));
    const DWORD headerBytes = (DWORD)sizeof(SEC_WINNT_AUTH_IDENTITY_EX2);
    const DWORD total = headerBytes + userBytes + domainBytes + packedLen;

    BYTE* buffer = (BYTE*)CoTaskMemAlloc(total);
    if (!buffer)
    {
        SspiLocalFree(packed);
        return E_OUTOFMEMORY;
    }
    ZeroMemory(buffer, total);

    auto* ex2 = (SEC_WINNT_AUTH_IDENTITY_EX2*)buffer;
    ex2->Version = SEC_WINNT_AUTH_IDENTITY_VERSION_2;
    ex2->cbHeaderLength = (USHORT)headerBytes;
    ex2->cbStructureLength = (USHORT)total;

    BYTE* cur = buffer + headerBytes;
    if (userBytes > 0)
    {
        memcpy(cur, user.c_str(), userBytes);
        ex2->UserOffset = (ULONG)(cur - buffer);
        ex2->UserLength = (USHORT)userBytes;
        cur += userBytes;
    }
    if (domainBytes > 0)
    {
        memcpy(cur, domain.c_str(), domainBytes);
        ex2->DomainOffset = (ULONG)(cur - buffer);
        ex2->DomainLength = (USHORT)domainBytes;
        cur += domainBytes;
    }
    memcpy(cur, packed, packedLen);
    ex2->PackedCredentialsOffset = (ULONG)(cur - buffer);
    ex2->PackedCredentialsLength = (USHORT)packedLen;
    cur += packedLen;

    ex2->Flags = 0;
    ex2->PackageListOffset = (ULONG)(cur - buffer);
    ex2->PackageListLength = 0;

    SspiLocalFree(packed);

    pcpcs->cbSerialization = total;
    pcpcs->rgbSerialization = buffer;
    pcpcs->ulAuthenticationPackage = g_authPackage;
    pcpcs->clsidCredentialProvider = CLSID_AbsentiaProvider;

    LogLine("EX2 serialization built: total=%u user=%u domain=%u packed=%u",
        total, userBytes, domainBytes, packedLen);
    return S_OK;
}

// 用 CredPackAuthenticationBufferW 生成序列化：微软 API 输出的布局是
// KERB_INTERACTIVE_UNLOCK_LOGON（64 字节头，LogonId=0，字符串用相对偏移），
// 手搓 56 字节头 + 绝对指针会得到 0xC000000D。
static HRESULT BuildCredPackSerialization(const std::wstring& domain, const std::wstring& user,
    const std::wstring& password, CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION* pcpcs)
{
    if (!EnsureAuthPackage())
        return E_FAIL;

    const std::wstring qualified = (domain.empty() || domain == L".")
        ? user
        : (domain + L"\\" + user);

    DWORD cb = 0;
    CredPackAuthenticationBufferW(0, const_cast<LPWSTR>(qualified.c_str()),
        const_cast<LPWSTR>(password.c_str()), nullptr, &cb);
    if (GetLastError() != ERROR_INSUFFICIENT_BUFFER || cb == 0)
    {
        LogLine("CredPack size query failed %lu", GetLastError());
        return E_FAIL;
    }

    BYTE* buffer = (BYTE*)CoTaskMemAlloc(cb);
    if (!buffer) return E_OUTOFMEMORY;

    if (!CredPackAuthenticationBufferW(0, const_cast<LPWSTR>(qualified.c_str()),
        const_cast<LPWSTR>(password.c_str()), buffer, &cb))
    {
        const DWORD err = GetLastError();
        CoTaskMemFree(buffer);
        LogLine("CredPack failed %lu", err);
        return E_FAIL;
    }

    pcpcs->cbSerialization = cb;
    pcpcs->rgbSerialization = buffer;
    pcpcs->ulAuthenticationPackage = g_authPackage;
    pcpcs->clsidCredentialProvider = CLSID_AbsentiaProvider;

    LogLine("CredPack serialization %u bytes, user=%ls, pkg=%u", cb, qualified.c_str(), g_authPackage);
    return S_OK;
}

// 直接把打包后的 SEC_WINNT_AUTH_IDENTITY 作为序列化
static HRESULT BuildPackedSerialization(const std::wstring& domain, const std::wstring& user,
    const std::wstring& password, CREDENTIAL_PROVIDER_CREDENTIAL_SERIALIZATION* pcpcs)
{
    if (!EnsureAuthPackage())
        return E_FAIL;

    SEC_WINNT_AUTH_IDENTITY_W identity = {};
    identity.User = (USHORT*)user.c_str();
    identity.UserLength = (ULONG)user.size();
    identity.Domain = (USHORT*)domain.c_str();
    identity.DomainLength = (ULONG)domain.size();
    identity.Password = (USHORT*)password.c_str();
    identity.PasswordLength = (ULONG)password.size();
    identity.Flags = SEC_WINNT_AUTH_IDENTITY_UNICODE;

    ULONG packedLen = 0;
    char* packed = nullptr;
    SECURITY_STATUS st = SspiMarshalAuthIdentity(&identity, &packedLen, &packed);
    if (st != SEC_E_OK || !packed || packedLen == 0)
    {
        LogLine("SspiMarshalAuthIdentity failed 0x%08X", (unsigned)st);
        return E_FAIL;
    }

    BYTE* buffer = (BYTE*)CoTaskMemAlloc(packedLen);
    if (!buffer) { SspiLocalFree(packed); return E_OUTOFMEMORY; }
    memcpy(buffer, packed, packedLen);
    SspiLocalFree(packed);

    pcpcs->cbSerialization = packedLen;
    pcpcs->rgbSerialization = buffer;
    pcpcs->ulAuthenticationPackage = g_authPackage;
    pcpcs->clsidCredentialProvider = CLSID_AbsentiaProvider;

    LogLine("PACKED serialization built: %u bytes", packedLen);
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

// ---------------------------------------------------------------- tile image
// 锁屏磁贴图标（CPFT_TILE_IMAGE）的现状与结论（2026-12 复查）：
//
// 1) 尺寸是宿主定的，CP 不能指定。Credential Provider Technical Reference 写明
//    V2 磁贴图标是 48x48 @100% DPI，即 48 DIP -> 实际像素 = 48 * dpi / 96。
//    （Babkin 的复刻文档也强调「the size of such image is defined by the host」）
//    之前按 48/96/144 三档粗筛：本机是 150% DPI（144 dpi），宿主想要 72 而我们
//    给 96 —— 必然触发宿主缩放；GDI 的 SRCCOPY 缩放路径不认 alpha，透明区于是
//    变成黑方块。这是「修了一轮还是黑底」的直接原因之一。
//
// 2) 老接口 ICredentialProviderCredential::GetBitmapValue 只收 HBITMAP，LogonUI
//    用它绘制时 alpha 不参与合成（社区与真机都是黑底），所以那条路只能兜底：
//    把 alpha==0 的像素 RGB 填成 kTileTransparentFillBgr（图形本体的预乘平均色），
//    让方块和图形颜色一致，至少不像一块突兀的黑底。
//
// 3) Win10 起还有一个未公开的 ICredentialProviderCredential3
//    （IID 64a5010e-4363-41f8-9738-19045c20dabc），多出来的
//    GetBitmapBufferValue(dwFieldID, size, buffer) 可以直接交一段
//    「BITMAPINFOHEADER + 32bpp 像素」（CoTaskMemAlloc 分配，宿主释放）。
//    这条路径是 Windows Hello / 生物识别磁贴动画用的，alpha 会被正常合成；
//    本机 System32 里 BioCredProv / ngccredprov / facecredentialprovider /
//    fidocredprov / credprovhost 都带这个 IID（OS build 26200），确认存在。
//    宿主不支持时会自己回退到 GetBitmapValue。
//
// 所以：首选 V3 缓冲区路径（预乘 alpha、按 DPI 精确选档），老 HBITMAP 路径保留为
// 兜底。若真机上缓冲区路径表现异常，往 C:\ProgramData\Absentia\ 放一个空的
// tile-legacy.flag 即可强制回退到老路径，不用重装 DLL。

static UINT SystemDpi()
{
    // GetDpiForSystem 走 GetProcAddress，避免旧系统因导入表缺失而加载失败。
    // 注意：它返回的是「当前进程 DPI 感知上下文」下的系统 DPI —— CP 跑在
    // LogonUI 里，LogonUI 是 DPI 感知的，所以拿到的是真实系统 DPI（本机 144）。
    typedef UINT (WINAPI* GetDpiForSystemFn)();
    static GetDpiForSystemFn getDpi = reinterpret_cast<GetDpiForSystemFn>(
        GetProcAddress(GetModuleHandleW(L"user32.dll"), "GetDpiForSystem"));

    UINT dpi = 0;
    if (getDpi)
        dpi = getDpi();
    else
    {
        HDC dc = GetDC(nullptr);
        if (dc)
        {
            dpi = (UINT)GetDeviceCaps(dc, LOGPIXELSX);
            ReleaseDC(nullptr, dc);
        }
    }
    if (dpi == 0) dpi = 96;
    return dpi;
}

// 48 DIP 的磁贴图标在某个 DPI 下的像素边长（四舍五入）。
static UINT TileTargetPixelSize()
{
    const UINT px = (48 * SystemDpi() + 48) / 96;
    return px < 16 ? 16 : (px > 256 ? 256 : px);
}

// 精确匹配优先；没有精确档就取「比目标大的最小一档」；都比目标小就取最大档。
static const TilePngAsset& PickTileAsset(UINT targetPx)
{
    const TilePngAsset* smallestFit = nullptr;
    const TilePngAsset* largest = &kTilePngAssets[0];
    for (unsigned i = 0; i < kTilePngAssetCount; ++i)
    {
        const TilePngAsset& a = kTilePngAssets[i];
        if (a.size == targetPx) return a;
        if (a.size > targetPx && (!smallestFit || a.size < smallestFit->size)) smallestFit = &a;
        if (a.size > largest->size) largest = &a;
    }
    return smallestFit ? *smallestFit : *largest;
}

// 老 HBITMAP 路径兜底时，alpha==0 的像素填什么颜色由 TileImageData.h 给出
// （kTileTransparentFillBgr = 图形本体的预乘平均色，由 assets/render-icons.py 算好）。
// 之前固定填 #1A1E24：纯线稿还行，换成圆角卡片后会在卡片外侧留下一圈更亮的方框。

struct TilePixels
{
    UINT width = 0;
    UINT height = 0;
    std::vector<BYTE> bgra;     // 自上而下，非预乘
};

// PNG 字节 -> 32bpp BGRA（非预乘）。
static bool DecodeTilePng(const TilePngAsset& asset, TilePixels& out)
{
    if (!asset.data || asset.length == 0) return false;

    // LogonUI 本身是 STA 且已初始化 COM；这里做防御性初始化，失败不算致命
    const HRESULT hrInit = CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
    const bool needUninit = (hrInit == S_OK || hrInit == S_FALSE);

    IWICImagingFactory* factory = nullptr;
    IWICStream* stream = nullptr;
    IWICBitmapDecoder* decoder = nullptr;
    IWICBitmapFrameDecode* frame = nullptr;
    IWICFormatConverter* converter = nullptr;

    HRESULT hr = CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER,
        IID_PPV_ARGS(&factory));
    if (SUCCEEDED(hr)) hr = factory->CreateStream(&stream);
    if (SUCCEEDED(hr)) hr = stream->InitializeFromMemory(const_cast<BYTE*>(asset.data), asset.length);
    if (SUCCEEDED(hr))
        hr = factory->CreateDecoderFromStream(stream, nullptr, WICDecodeMetadataCacheOnDemand, &decoder);
    if (SUCCEEDED(hr)) hr = decoder->GetFrame(0, &frame);
    if (SUCCEEDED(hr)) hr = factory->CreateFormatConverter(&converter);
    if (SUCCEEDED(hr))
        hr = converter->Initialize(frame, GUID_WICPixelFormat32bppBGRA, WICBitmapDitherTypeNone,
            nullptr, 0.0, WICBitmapPaletteTypeMedianCut);

    if (SUCCEEDED(hr))
    {
        UINT w = 0, h = 0;
        if (SUCCEEDED(converter->GetSize(&w, &h)) && w > 0 && h > 0 && w <= 256 && h <= 256)
        {
            out.width = w;
            out.height = h;
            out.bgra.resize((size_t)w * h * 4);
            hr = converter->CopyPixels(nullptr, w * 4, w * 4 * h, out.bgra.data());
            if (FAILED(hr))
            {
                out.bgra.clear();
                out.width = out.height = 0;
            }
        }
        else
        {
            hr = E_FAIL;
        }
    }

    if (converter) converter->Release();
    if (frame) frame->Release();
    if (decoder) decoder->Release();
    if (stream) stream->Release();
    if (factory) factory->Release();
    if (needUninit) CoUninitialize();

    if (FAILED(hr)) LogLine("tile png decode hr=0x%08X size=%u", (unsigned)hr, asset.size);
    return SUCCEEDED(hr);
}

static void ExtendEdgesIntoTransparent(TilePixels& pixels);   // 定义在下面（老路径兜底用）

// 非预乘 BGRA -> 预乘 BGRA。
//   opaqueFallback = true  ：alpha==0 的像素填固定底色（老 SRCCOPY 路径的兜底）
//   opaqueFallback = false ：alpha==0 的像素 RGB 清零 —— AlphaBlend 语义下必须这样，
//                            否则 dst = src + dst*(1-a) 会把透明区背景整体提亮
//   premultiply    = false ：只清透明区 RGB，保留非预乘 alpha（对照实验用）
static void PremultiplyTilePixels(TilePixels& pixels, bool opaqueFallback, bool premultiply = true)
{
    BYTE* px = pixels.bgra.data();
    const size_t count = (size_t)pixels.width * pixels.height;
    BYTE minA = 255, maxA = 0;

    for (size_t i = 0; i < count; ++i)
    {
        BYTE* p = px + i * 4;
        const BYTE a = p[3];
        if (a < minA) minA = a;
        if (a > maxA) maxA = a;
        if (a == 0)
        {
            if (!opaqueFallback) p[0] = p[1] = p[2] = 0;
            continue;
        }
        if (!premultiply) continue;
        p[0] = (BYTE)((p[0] * a + 127) / 255);
        p[1] = (BYTE)((p[1] * a + 127) / 255);
        p[2] = (BYTE)((p[2] * a + 127) / 255);
    }

    // 老路径兜底：透明区的颜色由边缘向外扩散填满（见 ExtendEdgesIntoTransparent），
    // 这样 SRCCOPY 丢掉 alpha 之后也不会出现「卡片套在另一个颜色的方框里」的接缝。
    if (opaqueFallback)
        ExtendEdgesIntoTransparent(pixels);

    LogLine("tile pixels %ux%u alpha=[%u,%u] fallback=%d premul=%d fill=#%02X%02X%02X",
        pixels.width, pixels.height, (unsigned)minA, (unsigned)maxA, (int)opaqueFallback,
        (int)premultiply,
        (unsigned)kTileTransparentFillBgr[2], (unsigned)kTileTransparentFillBgr[1],
        (unsigned)kTileTransparentFillBgr[0]);
}

// 老路径（SRCCOPY，alpha 被丢弃）用：透明区统一填 kTileTransparentFillBgr。
//
// v5 图标是「白脸 + 四角扫描线」的纯白线稿，透明区占绝大多数。这里**不能**再用
// 边缘颜色扩散（v4 卡片时代的做法）：白色图形向外扩散会把整个方块刷成白色，
// 丢弃 alpha 后在锁屏上就是一块刺眼的白板。固定填深色（生成期给定，v5 回落到
// #1A1E24）时，看到的是「深灰底 + 白色图案」，在深色/浅色壁纸上都能用。
static void ExtendEdgesIntoTransparent(TilePixels& pixels)
{
    const UINT w = pixels.width, h = pixels.height;
    if (!w || !h) return;
    BYTE* px = pixels.bgra.data();
    for (size_t i = 0, n = (size_t)w * h; i < n; ++i)
    {
        if (px[i * 4 + 3] != 0) continue;
        px[i * 4 + 0] = kTileTransparentFillBgr[0];
        px[i * 4 + 1] = kTileTransparentFillBgr[1];
        px[i * 4 + 2] = kTileTransparentFillBgr[2];
    }
}

// 老接口：32bpp DIB section（top-down），透明区用边缘扩散色填满。
static HBITMAP CreateLegacyTileBitmap()
{
    const UINT target = TileTargetPixelSize();
    const TilePngAsset& asset = PickTileAsset(target);
    TilePixels pixels;
    if (!DecodeTilePng(asset, pixels)) return nullptr;
    PremultiplyTilePixels(pixels, true);

    BITMAPINFO bmi = {};
    bmi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    bmi.bmiHeader.biWidth = (LONG)pixels.width;
    bmi.bmiHeader.biHeight = -(LONG)pixels.height;   // top-down，省一次翻转
    bmi.bmiHeader.biPlanes = 1;
    bmi.bmiHeader.biBitCount = 32;
    bmi.bmiHeader.biCompression = BI_RGB;
    bmi.bmiHeader.biSizeImage = pixels.width * pixels.height * 4;

    void* bits = nullptr;
    HBITMAP hbmp = CreateDIBSection(nullptr, &bmi, DIB_RGB_COLORS, &bits, nullptr, 0);
    if (hbmp && bits)
    {
        memcpy(bits, pixels.bgra.data(), pixels.bgra.size());
    }
    else if (hbmp)
    {
        DeleteObject(hbmp);
        hbmp = nullptr;
    }

    LogLine("tile(hbmp) dpi=%u target=%u asset=%u hbmp=%p",
        SystemDpi(), target, asset.size, (void*)hbmp);
    return hbmp;
}

// 未公开的 ICredentialProviderCredential3 要的缓冲区内容：
//   BITMAPINFOHEADER + 32bpp 像素，行序自下而上（biHeight 为正），预乘 alpha。
// 这里先拼进缓存，真正交给宿主时再 CoTaskMemAlloc 一份副本 —— 缓冲区所有权
// 转移给 LogonUI（它用 CoTaskMemFree 释放），所以不能把缓存指针直接递出去；
// 而 PNG 解码结果缓存下来，避免它每次重绘都重新解一遍 WIC。
// ------------------------------------------------------------------ tile mode
// 磁贴图标路径的实验开关。改 C:\ProgramData\Absentia\tile-mode.txt 即可，
// 不用重装 DLL（LogonUI 每次锁屏都是新进程，下次锁屏读到新值）：
//
//   png          （默认）把内嵌 PNG 的**原始文件字节**交给宿主。
//                credprovhost!hasKnownImageFormat 认 PNG 魔数（89 50 4E 47），
//                已知格式原样透传、**不加** BMP 文件头；之后由 WIC 解码 PNG。
//                这是唯一可能保留 alpha 的路径（BMP 32bpp BI_RGB 的第 4 字节
//                在 BMP 语义里是保留位，解码端按惯例会当不透明处理）。
//   dib          BITMAPINFOHEADER + 32bpp 预乘像素（自下而上）—— 旧方案
//   dib-topdown  同上，但 biHeight 为负（自上而下）
//   dib-straight 同上，但像素是**非预乘** alpha
//   hbmp-only    GetBitmapBufferValue 返回 E_NOTIMPL（只走老 HBITMAP 路径）
//   buffer-only  GetBitmapValue 返回 E_NOTIMPL（buffer 给 DIB，只给 buffer）
//   png-only     GetBitmapValue 返回 E_NOTIMPL（buffer 给 PNG）——**决定性实验**：
//                只给 PNG 缓冲区时磁贴是什么样，就能判断 tile 到底走哪条路
enum class TileMode { Png, PngOnly, Dib, DibTopDown, DibStraight, HbmpOnly, BufferOnly };

static const char* TileModeName(TileMode m)
{
    switch (m)
    {
    case TileMode::Png:         return "png";
    case TileMode::PngOnly:     return "png-only";
    case TileMode::Dib:         return "dib";
    case TileMode::DibTopDown:  return "dib-topdown";
    case TileMode::DibStraight: return "dib-straight";
    case TileMode::HbmpOnly:    return "hbmp-only";
    case TileMode::BufferOnly:  return "buffer-only";
    }
    return "?";
}

static TileMode ReadTileMode()
{
    char buf[64] = {};
    FILE* f = nullptr;
    if (fopen_s(&f, "C:\\ProgramData\\Absentia\\tile-mode.txt", "r") == 0 && f)
    {
        const size_t n = fread(buf, 1, sizeof(buf) - 1, f);
        fclose(f);
        buf[n] = 0;
        char* s = buf;
        while (*s == ' ' || *s == '\t' || *s == '\r' || *s == '\n') ++s;
        for (char* t = s; *t; ++t)
            if (*t == '\r' || *t == '\n' || *t == ' ' || *t == '\t') { *t = 0; break; }

        if (!strcmp(s, "png-only"))    return TileMode::PngOnly;
        if (!strcmp(s, "dib"))         return TileMode::Dib;
        if (!strcmp(s, "dib-topdown")) return TileMode::DibTopDown;
        if (!strcmp(s, "dib-straight"))return TileMode::DibStraight;
        if (!strcmp(s, "hbmp-only"))   return TileMode::HbmpOnly;
        if (!strcmp(s, "buffer-only")) return TileMode::BufferOnly;
    }
    return TileMode::Png;
}

// 调用栈：宿主里到底是谁在调这些回调（模块+偏移），用于定位绘制链路。
// 只打 6 帧，LogonUI 一次锁屏调几次，日志量可控。
static void LogCallerStack(const char* tag)
{
    void* frames[16] = {};
    const USHORT n = CaptureStackBackTrace(1, 16, frames, nullptr);
    for (USHORT i = 0; i < n && i < 6; ++i)
    {
        HMODULE mod = nullptr;
        if (!GetModuleHandleExW(
                GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                reinterpret_cast<LPCWSTR>(frames[i]), &mod) || !mod)
            continue;
        wchar_t path[MAX_PATH] = {};
        GetModuleFileNameW(mod, path, MAX_PATH);
        const wchar_t* base = wcsrchr(path, L'\\');
        base = base ? base + 1 : path;
        LogLine("%s frame[%u] %ls+0x%llX", tag, (unsigned)i, base,
            (unsigned long long)((const BYTE*)frames[i] - (const BYTE*)mod));
    }
}

// V3 缓冲区：内嵌 PNG 的原始文件字节（不解码、不预乘 —— 由宿主按 PNG 解码）。
static bool BuildTilePngBytes(std::vector<BYTE>& out)
{
    out.clear();
    const UINT target = TileTargetPixelSize();
    const TilePngAsset& asset = PickTileAsset(target);
    if (!asset.data || asset.length < 8) return false;
    out.assign(asset.data, asset.data + asset.length);
    LogLine("tile(png) dpi=%u target=%u asset=%u bytes=%u magic=%02X%02X%02X%02X",
        SystemDpi(), target, asset.size, (unsigned)asset.length,
        asset.data[0], asset.data[1], asset.data[2], asset.data[3]);
    return true;
}

// V3 缓冲区：BITMAPINFOHEADER + 32bpp 像素（默认自下而上、预乘 alpha）。
static bool BuildTileBufferBytes(std::vector<BYTE>& out, TileMode mode)
{
    out.clear();

    const UINT target = TileTargetPixelSize();
    const TilePngAsset& asset = PickTileAsset(target);
    TilePixels pixels;
    if (!DecodeTilePng(asset, pixels)) return false;

    const bool premultiply = (mode != TileMode::DibStraight);
    PremultiplyTilePixels(pixels, false, premultiply);

    const bool topDown = (mode == TileMode::DibTopDown);
    const DWORD stride = pixels.width * 4;
    const DWORD imageBytes = stride * pixels.height;
    const DWORD total = (DWORD)sizeof(BITMAPINFOHEADER) + imageBytes;

    out.resize(total);
    BITMAPINFOHEADER* header = (BITMAPINFOHEADER*)out.data();
    header->biSize = sizeof(BITMAPINFOHEADER);
    header->biWidth = (LONG)pixels.width;
    header->biHeight = topDown ? -(LONG)pixels.height : (LONG)pixels.height;
    header->biPlanes = 1;
    header->biBitCount = 32;
    header->biCompression = BI_RGB;
    header->biSizeImage = imageBytes;

    BYTE* dst = out.data() + sizeof(BITMAPINFOHEADER);
    for (UINT y = 0; y < pixels.height; ++y)
    {
        const UINT srcRow = topDown ? y : (pixels.height - 1 - y);
        memcpy(dst + (size_t)y * stride,
               pixels.bgra.data() + (size_t)srcRow * stride, stride);
    }

    LogLine("tile(buffer) dpi=%u target=%u asset=%u bytes=%u topdown=%d premul=%d",
        SystemDpi(), target, asset.size, (unsigned)total, (int)topDown, (int)premultiply);
    return true;
}

// 真机排障开关：C:\ProgramData\Absentia\tile-legacy.flag 存在时强制走老接口
// （不用重装 DLL；LogonUI 每次锁屏都是新进程，下次锁屏即生效）。
static bool TileLegacyModeRequested()
{
    return GetFileAttributesW(L"C:\\ProgramData\\Absentia\\tile-legacy.flag")
        != INVALID_FILE_ATTRIBUTES;
}

// 未公开接口声明：放在这里而不是文件头，避免和 SDK 将来正式发布的定义冲突。
struct ICredentialProviderCredential3Absentia : public ICredentialProviderCredential2
{
    virtual HRESULT STDMETHODCALLTYPE GetBitmapBufferValue(
        DWORD dwFieldID, DWORD* pImageBufferSize, BYTE** ppImageBuffer) = 0;
};

// {64A5010E-4363-41F8-9738-19045C20DABC}
static const IID IID_ICredentialProviderCredential3Absentia =
{ 0x64a5010e, 0x4363, 0x41f8, { 0x97, 0x38, 0x19, 0x04, 0x5c, 0x20, 0xda, 0xbc } };

// ------------------------------------------------------------------ Credential
// 继承的是「ICredentialProviderCredential2 + 一个未公开虚函数」的本地声明，
// 这样 LogonUI 对 ICredentialProviderCredential3 做 QueryInterface 时拿到的
// 虚表布局与它期望的一致（Credential3 = Credential2 + GetBitmapBufferValue）。
class CCredential : public ICredentialProviderCredential3Absentia
{
public:
    CCredential() : _cRef(1), _pcpce(nullptr), _unlock(false), _hTileBmp(nullptr), _tileBmpTried(false) {}

    ~CCredential()
    {
        // 磁贴图标位图归本对象所有（LogonUI 只借用、不负责释放），随对象销毁
        if (_hTileBmp)
        {
            DeleteObject(_hTileBmp);
            _hTileBmp = nullptr;
        }
    }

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
        // 未公开的 V3：查到了就走 GetBitmapBufferValue（alpha 能保留）
        if (riid == IID_ICredentialProviderCredential3Absentia)
        {
            *ppv = static_cast<ICredentialProviderCredential3Absentia*>(this);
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
        // 关键：只有「主人在场」且「确实封装过密码」时才自动提交。
        // 否则锁屏界面会被我们的磁贴独占，用户连密码/PIN 都输不了。
        const bool canAuto = HasSealedPassword() && QuerySupervisorState() == "present";
        if (pbAutoLogon) *pbAutoLogon = canAuto ? TRUE : FALSE;
        LogLine("SetSelected autoLogon=%d (sealed=%d)", (int)canAuto, (int)HasSealedPassword());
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
        // 主标题：未选中磁贴（tile view）上也要显示，否则只有图标没有名字
        case FI_USERNAME: *pcpfs = CPFS_DISPLAY_IN_BOTH; break;
        // 副标题：只在展开后的详细视图里显示，避免 tile view 一行挤两个字
        case FI_STATUS: *pcpfs = CPFS_DISPLAY_IN_SELECTED_TILE; break;
        case FI_SUBMIT: *pcpfs = CPFS_DISPLAY_IN_BOTH; break;
        // 图标必须在「未选中磁贴」上也可见，否则锁屏上仍是一块空白磁贴，
        // 所以用 CPFS_DISPLAY_IN_BOTH 而不是 IN_SELECTED_TILE。
        case FI_TILE_IMAGE: *pcpfs = CPFS_DISPLAY_IN_BOTH; break;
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

    // 老接口（有文档）：HBITMAP。LogonUI 用它绘制时 alpha 不参与合成，
    // 透明区会连同 RGB 一起贴出来，所以位图里 alpha==0 的像素特意填了 #1A1E24。
    IFACEMETHODIMP GetBitmapValue(DWORD dwFieldID, HBITMAP* phbmp) override
    {
        if (!phbmp) return E_INVALIDARG;
        *phbmp = nullptr;
        if (dwFieldID != FI_TILE_IMAGE) return E_INVALIDARG;

        const TileMode mode = ReadTileMode();
        LogCallerStack("hbmp-caller");

        // 对照实验：只给 buffer，看老 HBITMAP 路径是不是把 alpha 丢掉的元凶
        if (mode == TileMode::BufferOnly || mode == TileMode::PngOnly)
        {
            LogLine("GetBitmapValue: mode=%s -> E_NOTIMPL", TileModeName(mode));
            return E_NOTIMPL;
        }

        // 懒创建 + 缓存：LogonUI 在一次磁贴生命周期里可能反复调这里，
        // 每次都新建位图既泄漏又闪烁。
        if (!_hTileBmp && !_tileBmpTried)
        {
            _tileBmpTried = true;
            _hTileBmp = CreateLegacyTileBitmap();
        }

        *phbmp = _hTileBmp;
        return _hTileBmp ? S_OK : E_FAIL;
    }

    // 未公开接口 ICredentialProviderCredential3：直接交 BITMAPINFOHEADER + 预乘
    // alpha 的 32bpp 像素。这条路径 alpha 会被合成，锁屏上才是真透明。
    // 返回失败码时 LogonUI 会自己回退到上面的 GetBitmapValue。
    IFACEMETHODIMP GetBitmapBufferValue(DWORD dwFieldID, DWORD* pImageBufferSize,
        BYTE** ppImageBuffer) override
    {
        if (!pImageBufferSize || !ppImageBuffer) return E_INVALIDARG;
        *pImageBufferSize = 0;
        *ppImageBuffer = nullptr;
        if (dwFieldID != FI_TILE_IMAGE) return E_NOTIMPL;

        const TileMode mode = ReadTileMode();
        LogCallerStack("buffer-caller");

        if (mode == TileMode::HbmpOnly || TileLegacyModeRequested())
        {
            LogLine("GetBitmapBufferValue: mode=%s -> 回退 GetBitmapValue", TileModeName(mode));
            return E_NOTIMPL;
        }

        // 懒构建 + 缓存（模式变化时重建），每次调用只做一次 CoTaskMemAlloc + memcpy
        if (!_tileBufferTried || _tileBufferMode != (int)mode)
        {
            _tileBufferTried = true;
            _tileBufferMode = (int)mode;
            const bool pngMode = (mode == TileMode::Png || mode == TileMode::PngOnly);
            const bool ok = pngMode
                ? BuildTilePngBytes(_tileBufferBytes)
                : BuildTileBufferBytes(_tileBufferBytes, mode);
            if (!ok) _tileBufferBytes.clear();
        }
        if (_tileBufferBytes.empty()) return E_FAIL;

        const DWORD total = (DWORD)_tileBufferBytes.size();
        BYTE* buffer = (BYTE*)CoTaskMemAlloc(total);
        if (!buffer) return E_OUTOFMEMORY;
        memcpy(buffer, _tileBufferBytes.data(), total);

        *pImageBufferSize = total;
        *ppImageBuffer = buffer;
        LogLine("GetBitmapBufferValue ok mode=%s bytes=%u", TileModeName(mode), (unsigned)total);
        return S_OK;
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

        const SupervisorReply reply = QuerySupervisor();
        LogLine("GetSerialization state=%s shownAge=%lld shownField=%d",
            reply.state.c_str(), reply.shownAgeMs, (int)reply.hasShownField);

        std::wstring domain, user;
        if (!SplitAccount(_userSid.c_str(), domain, user))
        {
            LogLine("account lookup failed for sid=%ls", _userSid.c_str());
            if (ppszOptionalStatusText) DuplicateString(L"无法确定账户，请使用密码登录", ppszOptionalStatusText);
            return S_OK;
        }

        if (reply.state != "present")
        {
            if (ppszOptionalStatusText) DuplicateString(L"未检测到主人，请正对摄像头或使用密码登录", ppszOptionalStatusText);
            return S_OK;
        }

        // 主人在场还不够：等 overlay 真的把「检测到主人」画到屏幕上（超时兜底）。
        // 这一步是「UI 没更新就解锁」的修复点；失败（人走了）就什么都不提交。
        if (!WaitForOverlayShown())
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
        const HRESULT hr = BuildCredPackSerialization(domain, user, password, pcpcs);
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
    HBITMAP _hTileBmp;              // 懒创建的老接口位图，析构时 DeleteObject
    bool _tileBmpTried;             // 解码失败后不再重试，避免每次调用都撞 WIC
    std::vector<BYTE> _tileBufferBytes;  // V3 缓冲区模板（PNG 字节 / BITMAPINFOHEADER + 像素）
    bool _tileBufferTried = false;       // 同上，构建失败不重试
    int _tileBufferMode = -1;            // 构建时的 TileMode（模式变化要重建）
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

        // 只在「已封装密码 + 主人在场」时把自己设为默认并自动提交。
        // 其他情况（没配密码 / 人不在）必须把默认磁贴让给系统密码/PIN，
        // 否则锁屏界面会被我们独占到无法用密码登录。
        //
        // 这里**只看 present**，不在这里等 overlay 的渲染确认：渲染确认的等待放在
        // GetSerialization（真正提交那一刻），否则「谁当默认磁贴」这件事会卡在等确认上，
        // 而等不到确认时磁贴就不自动提交了 —— 那是比早解锁更糟的故障。
        const bool autoLogon = HasSealedPassword() && QuerySupervisorState() == "present";
        *pbAutoLogonWithDefault = autoLogon ? TRUE : FALSE;
        LogLine("GetCredentialCount autoLogonWithDefault=%d", (int)autoLogon);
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

            // 锁屏瞬间若状态已经是 present，直接通知一次，别等状态变化
            if (last == "present" && _pcpe)
            {
                LogLine("initial state present, notify CredentialsChanged");
                _pcpe->CredentialsChanged(_upAdviseContext);
            }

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
