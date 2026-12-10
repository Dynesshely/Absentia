// LsaTest.exe —— 用与 CP 相同的 KERB_INTERACTIVE_LOGON 直接调 LsaLogonUser，隔离格式问题
#include <windows.h>
#include <ntsecapi.h>
#include <cstdio>
#include <string>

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

int wmain(int argc, wchar_t** argv)
{
    const wchar_t* domain = argc > 1 ? argv[1] : L".";
    const wchar_t* user = argc > 2 ? argv[2] : L"Laber 001";
    const wchar_t* password = argc > 3 ? argv[3] : L"<redacted-password>";

    LSA_STRING pkgName = {};
    pkgName.Buffer = const_cast<char*>("Negotiate");
    pkgName.Length = (USHORT)strlen("Negotiate");
    pkgName.MaximumLength = pkgName.Length + 1;

    LSA_HANDLE lsa = nullptr;
    NTSTATUS st = LsaConnectUntrusted(&lsa);
    if (st != 0) { wprintf(L"LsaConnectUntrusted 0x%08X\n", (unsigned)st); return 1; }

    ULONG pkg = 0;
    st = LsaLookupAuthenticationPackage(lsa, &pkgName, &pkg);
    if (st != 0) { wprintf(L"LookupPackage 0x%08X\n", (unsigned)st); return 2; }

    const DWORD domainBytes = (DWORD)((wcslen(domain) + 1) * sizeof(WCHAR));
    const DWORD userBytes = (DWORD)((wcslen(user) + 1) * sizeof(WCHAR));
    const DWORD passBytes = (DWORD)((wcslen(password) + 1) * sizeof(WCHAR));
    const DWORD total = (DWORD)sizeof(KERB_INTERACTIVE_LOGON) + domainBytes + userBytes + passBytes;

    BYTE* buffer = (BYTE*)CoTaskMemAlloc(total);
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

    LSA_STRING origin = {};
    origin.Buffer = const_cast<char*>("Absentia");
    origin.Length = (USHORT)strlen("Absentia");
    origin.MaximumLength = origin.Length + 1;

    void* profile = nullptr;
    ULONG profileLen = 0;
    LUID logonId = {};
    HANDLE token = nullptr;
    QUOTA_LIMITS quotas = {};
    NTSTATUS subStatus = 0;

    Log("calling LsaLogonUser total=%u domain=%ls user=%ls pkg=%u", total, domain, user, pkg);

    TOKEN_SOURCE sourceContext = {};
    strcpy_s(sourceContext.SourceName, sizeof(sourceContext.SourceName), "Absentia");
    sourceContext.SourceIdentifier.LowPart = 0x4142534E; // 'ABSN'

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
