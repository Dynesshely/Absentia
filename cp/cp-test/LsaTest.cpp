// LsaTest.exe <domain> <user> <password> [msv|neg]
// 隔离验证 KERB_INTERACTIVE_LOGON + LsaLogonUser
#include <windows.h>
#include <ntsecapi.h>
#include <cstdio>
#include <cstring>

#pragma comment(lib, "secur32.lib")
#pragma comment(lib, "advapi32.lib")

static void Log(const char* fmt, ...)
{
    FILE* f = nullptr;
    if (fopen_s(&f, "C:\\ProgramData\\Absentia\\lsa.log", "a") != 0 || !f) return;
    SYSTEMTIME st; GetLocalTime(&st);
    fprintf(f, "%04d-%02d-%02d %02d:%02d:%02d ", st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond);
    va_list a; va_start(a, fmt); vfprintf(f, fmt, a); va_end(a);
    fputc('\n', f); fclose(f);
}

static ULONG LookupPkg(HANDLE lsa, const char* name)
{
    LSA_STRING s = {};
    s.Buffer = const_cast<char*>(name);
    s.Length = (USHORT)strlen(name);
    s.MaximumLength = s.Length + 1;

    ULONG pkg = 0;
    const NTSTATUS st = LsaLookupAuthenticationPackage(lsa, &s, &pkg);
    Log("lookup %s -> pkg=%u status=0x%08X", name, pkg, (unsigned)st);
    wprintf(L"lookup %hs -> pkg=%u status=0x%08X\n", name, pkg, (unsigned)st);
    return st == 0 ? pkg : 0;
}

int wmain(int argc, wchar_t** argv)
{
    const wchar_t* domain = argc > 1 ? argv[1] : L".";
    const wchar_t* user = argc > 2 ? argv[2] : L"Laber 001";
    const wchar_t* password = argc > 3 ? argv[3] : L"";   // 密码只能从命令行传入，不要把任何真实密码写进仓库
    const bool useMsv = argc > 4 && _wcsicmp(argv[4], L"msv") == 0;

    LSA_HANDLE lsa = nullptr;
    NTSTATUS st = LsaConnectUntrusted(&lsa);
    if (st != 0) { wprintf(L"LsaConnectUntrusted 0x%08X\n", (unsigned)st); return 1; }

    const ULONG pkgNeg = LookupPkg(lsa, "Negotiate");
    const ULONG pkgMsv = LookupPkg(lsa, "MSV1_0");
    const ULONG pkg = useMsv ? pkgMsv : pkgNeg;

    const DWORD domainBytes = (DWORD)((wcslen(domain) + 1) * sizeof(WCHAR));
    const DWORD userBytes = (DWORD)((wcslen(user) + 1) * sizeof(WCHAR));
    const DWORD passBytes = (DWORD)((wcslen(password) + 1) * sizeof(WCHAR));
    const DWORD total = (DWORD)sizeof(KERB_INTERACTIVE_LOGON) + domainBytes + userBytes + passBytes;

    BYTE* buffer = (BYTE*)CoTaskMemAlloc(total);
    if (!buffer) return 2;
    ZeroMemory(buffer, total);

    auto* logon = (KERB_INTERACTIVE_LOGON*)buffer;
    logon->MessageType = KerbInteractiveLogon;

    BYTE* p = buffer + sizeof(KERB_INTERACTIVE_LOGON);
    memcpy(p, domain, domainBytes);
    logon->LogonDomainName.Length = (USHORT)(wcslen(domain) * sizeof(WCHAR));
    logon->LogonDomainName.MaximumLength = (USHORT)domainBytes;
    logon->LogonDomainName.Buffer = (PWSTR)p;
    p += domainBytes;

    memcpy(p, user, userBytes);
    logon->UserName.Length = (USHORT)(wcslen(user) * sizeof(WCHAR));
    logon->UserName.MaximumLength = (USHORT)userBytes;
    logon->UserName.Buffer = (PWSTR)p;
    p += userBytes;

    memcpy(p, password, passBytes);
    logon->Password.Length = (USHORT)(wcslen(password) * sizeof(WCHAR));
    logon->Password.MaximumLength = (USHORT)passBytes;
    logon->Password.Buffer = (PWSTR)p;

    {
        FILE* dump = nullptr;
        if (fopen_s(&dump, "C:\\ProgramData\\Absentia\\lsa-serial.bin", "wb") == 0 && dump)
        {
            fwrite(buffer, 1, total, dump);
            fclose(dump);
        }
    }

    LSA_STRING origin = {};
    origin.Buffer = const_cast<char*>("Absentia");
    origin.Length = (USHORT)strlen("Absentia");
    origin.MaximumLength = origin.Length + 1;

    TOKEN_SOURCE sourceContext = {};
    strcpy_s(sourceContext.SourceName, sizeof(sourceContext.SourceName), "ABSENT");
    sourceContext.SourceIdentifier.LowPart = 0x4142534E;

    void* profile = nullptr;
    ULONG profileLen = 0;
    LUID logonId = {};
    HANDLE token = nullptr;
    QUOTA_LIMITS quotas = {};
    NTSTATUS subStatus = 0;

    Log("LsaLogonUser total=%u pkg=%u (%s) domain=%ls user=%ls", total, pkg, useMsv ? "MSV1_0" : "Negotiate", domain, user);
    wprintf(L"calling LsaLogonUser pkg=%u %ls\n", pkg, useMsv ? L"MSV1_0" : L"Negotiate");

    st = LsaLogonUser(lsa, &origin, Interactive, pkg, buffer, total, nullptr, &sourceContext,
        &profile, &profileLen, &logonId, &token, &quotas, &subStatus);

    Log("LsaLogonUser status=0x%08X substatus=0x%08X", (unsigned)st, (unsigned)subStatus);
    wprintf(L"status=0x%08X substatus=0x%08X\n", (unsigned)st, (unsigned)subStatus);

    if (token) CloseHandle(token);
    if (profile) LsaFreeReturnBuffer(profile);
    LsaClose(lsa);
    CoTaskMemFree(buffer);
    return st == 0 ? 0 : 3;
}
