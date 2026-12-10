// TpmSeal.exe —— 验证 TPM (Microsoft Platform Crypto Provider) 机器密钥的跨身份加解密
// usage: TpmSeal.exe create <keyName>
//        TpmSeal.exe encrypt <keyName> <plainFile> <outFile>
//        TpmSeal.exe decrypt <keyName> <inFile> <outFile>
#include <windows.h>
#include <ncrypt.h>
#include <cstdio>
#include <vector>

#pragma comment(lib, "ncrypt.lib")

static void Log(const char* fmt, ...)
{
    FILE* f = nullptr;
    if (fopen_s(&f, "C:\\ProgramData\\Absentia\\tpm.log", "a") != 0 || f == nullptr) return;
    SYSTEMTIME st; GetLocalTime(&st);
    fprintf(f, "%04d-%02d-%02d %02d:%02d:%02d ", st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond);
    va_list a; va_start(a, fmt); vfprintf(f, fmt, a); va_end(a);
    fputc('\n', f); fclose(f);
}

static bool ReadFileBytes(const wchar_t* path, std::vector<BYTE>& out)
{
    FILE* f = nullptr;
    if (_wfopen_s(&f, path, L"rb") != 0 || !f) return false;
    fseek(f, 0, SEEK_END);
    long n = ftell(f);
    fseek(f, 0, SEEK_SET);
    out.resize(n > 0 ? n : 0);
    if (n > 0) fread(out.data(), 1, n, f);
    fclose(f);
    return true;
}

static bool WriteFileBytes(const wchar_t* path, const BYTE* data, DWORD len)
{
    FILE* f = nullptr;
    if (_wfopen_s(&f, path, L"wb") != 0 || !f) return false;
    fwrite(data, 1, len, f);
    fclose(f);
    return true;
}

int wmain(int argc, wchar_t** argv)
{
    if (argc < 3)
    {
        wprintf(L"usage: TpmSeal create|encrypt|decrypt <keyName> [in] [out]\n");
        return 1;
    }

    const wchar_t* cmd = argv[1];
    const wchar_t* keyName = argv[2];

    NCRYPT_PROV_HANDLE prov = 0;
    SECURITY_STATUS st = NCryptOpenStorageProvider(&prov, MS_PLATFORM_CRYPTO_PROVIDER, 0);
    if (st != ERROR_SUCCESS)
    {
        Log("NCryptOpenStorageProvider failed 0x%08X", st);
        wprintf(L"open provider failed 0x%08X\n", st);
        return 2;
    }

    // seal：一条命令完成「确保密钥存在 + 加密」，供 setup 脚本与首次引导使用
    if (_wcsicmp(cmd, L"seal") == 0 && argc >= 5)
    {
        NCRYPT_KEY_HANDLE existing = 0;
        NTSTATUS exists = NCryptOpenKey(prov, &existing, keyName, 0, NCRYPT_MACHINE_KEY_FLAG);
        if (exists == ERROR_SUCCESS)
        {
            NCryptFreeObject(existing);
        }
        else
        {
            NCRYPT_KEY_HANDLE created = 0;
            st = NCryptCreatePersistedKey(prov, &created, NCRYPT_RSA_ALGORITHM, keyName, 0,
                NCRYPT_MACHINE_KEY_FLAG | NCRYPT_OVERWRITE_KEY_FLAG);
            if (st != ERROR_SUCCESS)
            {
                Log("seal create key failed 0x%08X", st);
                wprintf(L"seal create failed 0x%08X\n", st);
                NCryptFreeObject(prov);
                return 3;
            }

            DWORD exportPolicy = 0;
            NCryptSetProperty(created, NCRYPT_EXPORT_POLICY_PROPERTY, (PBYTE)&exportPolicy, sizeof(exportPolicy), 0);
            DWORD bits = 2048;
            NCryptSetProperty(created, NCRYPT_LENGTH_PROPERTY, (PBYTE)&bits, sizeof(bits), 0);
            st = NCryptFinalizeKey(created, 0);
            NCryptFreeObject(created);
            if (st != ERROR_SUCCESS)
            {
                Log("seal finalize failed 0x%08X", st);
                wprintf(L"seal finalize failed 0x%08X\n", st);
                NCryptFreeObject(prov);
                return 4;
            }
        }

        cmd = L"encrypt";
    }

    if (_wcsicmp(cmd, L"create") == 0)
    {
        NCRYPT_KEY_HANDLE key = 0;
        st = NCryptCreatePersistedKey(prov, &key, NCRYPT_RSA_ALGORITHM, keyName, 0,
            NCRYPT_MACHINE_KEY_FLAG | NCRYPT_OVERWRITE_KEY_FLAG);
        if (st != ERROR_SUCCESS)
        {
            Log("NCryptCreatePersistedKey failed 0x%08X", st);
            wprintf(L"create failed 0x%08X\n", st);
            NCryptFreeObject(prov);
            return 3;
        }

        DWORD exportPolicy = 0; // 不可导出
        NCryptSetProperty(key, NCRYPT_EXPORT_POLICY_PROPERTY, (PBYTE)&exportPolicy, sizeof(exportPolicy), 0);

        DWORD bits = 2048;
        NCryptSetProperty(key, NCRYPT_LENGTH_PROPERTY, (PBYTE)&bits, sizeof(bits), 0);

        st = NCryptFinalizeKey(key, 0);
        Log("create finalized st=0x%08X", st);
        wprintf(L"create st=0x%08X\n", st);
        NCryptFreeObject(key);
        NCryptFreeObject(prov);
        return st == ERROR_SUCCESS ? 0 : 4;
    }

    NCRYPT_KEY_HANDLE key = 0;
    st = NCryptOpenKey(prov, &key, keyName, 0, NCRYPT_MACHINE_KEY_FLAG);
    if (st != ERROR_SUCCESS)
    {
        Log("NCryptOpenKey failed 0x%08X", st);
        wprintf(L"open key failed 0x%08X\n", st);
        NCryptFreeObject(prov);
        return 5;
    }

    if (_wcsicmp(cmd, L"encrypt") == 0 && argc >= 5)
    {
        std::vector<BYTE> plain;
        if (!ReadFileBytes(argv[3], plain)) { wprintf(L"read failed\n"); return 6; }

        DWORD outLen = 0;
        st = NCryptEncrypt(key, plain.data(), (DWORD)plain.size(), nullptr, nullptr, 0, &outLen, NCRYPT_PAD_PKCS1_FLAG);
        if (st != ERROR_SUCCESS) { wprintf(L"encrypt size failed 0x%08X\n", st); return 7; }

        std::vector<BYTE> cipher(outLen);
        st = NCryptEncrypt(key, plain.data(), (DWORD)plain.size(), nullptr, cipher.data(), outLen, &outLen, NCRYPT_PAD_PKCS1_FLAG);
        if (st != ERROR_SUCCESS) { wprintf(L"encrypt failed 0x%08X\n", st); return 8; }

        WriteFileBytes(argv[4], cipher.data(), outLen);
        Log("encrypt ok, %u bytes -> %u bytes", (unsigned)plain.size(), (unsigned)outLen);
        wprintf(L"encrypt ok %u -> %u\n", (unsigned)plain.size(), (unsigned)outLen);
    }
    else if (_wcsicmp(cmd, L"decrypt") == 0 && argc >= 5)
    {
        std::vector<BYTE> cipher;
        if (!ReadFileBytes(argv[3], cipher)) { wprintf(L"read failed\n"); return 9; }

        DWORD outLen = 0;
        st = NCryptDecrypt(key, cipher.data(), (DWORD)cipher.size(), nullptr, nullptr, 0, &outLen, NCRYPT_PAD_PKCS1_FLAG);
        if (st != ERROR_SUCCESS) { wprintf(L"decrypt size failed 0x%08X\n", st); return 10; }

        std::vector<BYTE> plain(outLen + 1, 0);
        st = NCryptDecrypt(key, cipher.data(), (DWORD)cipher.size(), nullptr, plain.data(), outLen, &outLen, NCRYPT_PAD_PKCS1_FLAG);
        if (st != ERROR_SUCCESS) { wprintf(L"decrypt failed 0x%08X\n", st); return 11; }

        WriteFileBytes(argv[4], plain.data(), outLen);
        Log("decrypt ok, %u bytes -> %u bytes", (unsigned)cipher.size(), (unsigned)outLen);
        wprintf(L"decrypt ok %u -> %u bytes: %.*hs\n", (unsigned)cipher.size(), (unsigned)outLen, (int)outLen, (char*)plain.data());
    }
    else
    {
        wprintf(L"unknown command\n");
    }

    NCryptFreeObject(key);
    NCryptFreeObject(prov);
    return 0;
}
