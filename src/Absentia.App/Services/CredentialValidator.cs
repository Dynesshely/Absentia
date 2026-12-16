using System;
using System.Runtime.InteropServices;
using Absentia.App.Localization;

namespace Absentia.App.Services;

/// <summary>
/// 用 LogonUser 验证账户密码是否正确。封装到 TPM 之前必须先验证，
/// 否则输错密码会被静默封装，锁屏后自动解锁永远失败且没人知道原因。
/// </summary>
internal static class CredentialValidator
{
    private const int LOGON32_LOGON_INTERACTIVE = 2;
    private const int LOGON32_PROVIDER_DEFAULT = 0;
    private const int ERROR_LOGON_FAILURE = 1326;
    private const int ERROR_ACCOUNT_RESTRICTION = 1327;
    private const int ERROR_ACCOUNT_DISABLED = 1331;
    private const int ERROR_PASSWORD_EXPIRED = 1330;

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LogonUser(string user, string domain, string password, int logonType, int logonProvider, out IntPtr token);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    public static bool Validate(string password, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrEmpty(password))
        {
            error = Loc.Get("credential.empty");
            return false;
        }

        var user = Environment.UserName;
        var domain = Environment.UserDomainName;

        if (LogonUser(user, domain, password, LOGON32_LOGON_INTERACTIVE, LOGON32_PROVIDER_DEFAULT, out var token))
        {
            if (token != IntPtr.Zero)
                CloseHandle(token);
            return true;
        }

        var code = Marshal.GetLastWin32Error();
        error = code switch
        {
            ERROR_LOGON_FAILURE => Loc.Get("credential.wrong"),
            ERROR_ACCOUNT_RESTRICTION => Loc.Get("credential.restricted"),
            ERROR_ACCOUNT_DISABLED => Loc.Get("credential.disabled"),
            ERROR_PASSWORD_EXPIRED => Loc.Get("credential.expired"),
            _ => Loc.Format("credential.failedFormat", code),
        };
        return false;
    }
}
