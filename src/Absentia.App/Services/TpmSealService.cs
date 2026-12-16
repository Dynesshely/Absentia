using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;
using Absentia.App.Localization;
using Absentia.Core;

namespace Absentia.App.Services;

public enum TpmSealAvailability
{
    /// <summary>工具在位且当前进程已是管理员。</summary>
    Available,

    /// <summary>工具在位，但当前进程不是管理员（封装会触发 UAC 提权）。</summary>
    NeedsElevation,

    /// <summary>找不到 TpmSeal.exe。</summary>
    ToolMissing,
}

public enum TpmSealOutcome
{
    Sealed,
    Cancelled,
    NotElevated,
    ToolMissing,
    Failed,
}

public sealed record TpmSealResult(TpmSealOutcome Outcome, string Message)
{
    public bool IsSuccess => Outcome == TpmSealOutcome.Sealed;
}

/// <summary>
/// 把本机账户密码用 TPM（Microsoft Platform Crypto Provider，密钥 AbsentiaPwd）封装。
/// 与 tools/setup-unlock-password.ps1 等价，只把交互换成图形界面：
///   写临时文件（UTF-16LE 无 BOM） → 提权调用 TpmSeal.exe → 删除临时文件。
/// </summary>
public interface ITpmSealService
{
    /// <summary>实际解析到的 TpmSeal.exe 路径（找不到时是首选候选路径）。</summary>
    string ToolPath { get; }

    /// <summary>TPM 密文落盘位置：%ProgramData%\Absentia\pwd.bin。</summary>
    string OutputPath { get; }

    string KeyName { get; }

    TpmSealAvailability CheckAvailability();

    string DescribeAvailability();

    Task<TpmSealResult> SealAsync(string password, CancellationToken cancellationToken = default);
}

public sealed class TpmSealService : ITpmSealService
{
    /// <summary>可用环境变量覆盖工具路径（部署/排查用）。</summary>
    public const string PathOverrideVariable = "ABSENTIA_TPMSEAL";

    private readonly string _toolPath;
    private string? _commandMode;

    public TpmSealService(string? toolPathOverride = null, string? outputPathOverride = null)
    {
        KeyName = "AbsentiaPwd";
        _toolPath = toolPathOverride ?? ResolveToolPath();
        OutputPath = outputPathOverride ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Absentia", "pwd.bin");
    }

    public string KeyName { get; }

    public string ToolPath => _toolPath;

    public string OutputPath { get; }

    public static bool IsElevated
    {
        get
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// 路径解析顺序（可配置 + 回退）：
    ///   1. 环境变量 ABSENTIA_TPMSEAL
    ///   2. 安装目录 &lt;AppBase&gt;\cp\TpmSeal.exe（NSIS 装到 $INSTDIR\cp）
    ///   3. &lt;AppBase&gt;\TpmSeal.exe
    ///   4. 开发目录回退：向上最多 6 层找 artifacts\cp-test\TpmSeal.exe 或 cp\cp-test\TpmSeal.exe
    /// </summary>
    public static string ResolveToolPath(string? startDirectory = null)
    {
        var env = Environment.GetEnvironmentVariable(PathOverrideVariable);
        if (!string.IsNullOrWhiteSpace(env))
            return env;

        var appBase = string.IsNullOrWhiteSpace(startDirectory) ? AppContext.BaseDirectory : startDirectory;
        var candidates = new List<string>
        {
            Path.Combine(appBase, "cp", "TpmSeal.exe"),
            Path.Combine(appBase, "TpmSeal.exe"),
        };

        try
        {
            var dir = new DirectoryInfo(appBase);
            for (var i = 0; i < 6 && dir is not null; i++)
            {
                candidates.Add(Path.Combine(dir.FullName, "artifacts", "cp-test", "TpmSeal.exe"));
                candidates.Add(Path.Combine(dir.FullName, "cp", "cp-test", "TpmSeal.exe"));
                dir = dir.Parent;
            }
        }
        catch
        {
            // 路径枚举失败就只用前两个候选
        }

        foreach (var candidate in candidates)
        {
            try
            {
                if (File.Exists(candidate))
                    return candidate;
            }
            catch
            {
                // 单个候选无效不影响后续
            }
        }

        return candidates[0];
    }

    public TpmSealAvailability CheckAvailability()
    {
        if (!File.Exists(_toolPath))
            return TpmSealAvailability.ToolMissing;

        return IsElevated ? TpmSealAvailability.Available : TpmSealAvailability.NeedsElevation;
    }

    public string DescribeAvailability() => CheckAvailability() switch
    {
        TpmSealAvailability.Available =>
            Loc.Get("tpm.available"),
        TpmSealAvailability.NeedsElevation =>
            Loc.Get("tpm.needsElevation"),
        _ =>
            Loc.Format("tpm.toolMissingFormat", _toolPath, PathOverrideVariable),
    };

    public async Task<TpmSealResult> SealAsync(string password, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(password))
            return new TpmSealResult(TpmSealOutcome.Failed, Loc.Get("tpm.passwordEmpty"));

        if (!File.Exists(_toolPath))
            return new TpmSealResult(TpmSealOutcome.ToolMissing, Loc.Get("tpm.toolMissingShort"));

        if (!IsElevated)
        {
            // 未提权也能走：用 Verb=runas 现提权。这里不直接拒绝，只提示。
            Log.Info("TPM 封装：当前进程未提权，将用 UAC 提权调用 TpmSeal。");
        }

        var directory = Path.GetDirectoryName(OutputPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var temp = Path.Combine(Path.GetTempPath(), "absentia-pwd-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            // TpmSeal 读的是原始字节，脚本用 [Text.Encoding]::Unicode（UTF-16LE、无 BOM）
            File.WriteAllText(temp, password, new UnicodeEncoding(false, false));

            var mode = ResolveCommandMode();
            var before = TryGetWriteTimeUtc(OutputPath);

            var first = mode == "seal"
                ? await RunElevatedAsync(WindowlessArgs("seal", temp), cancellationToken)
                : await RunElevatedAsync(WindowlessArgs("create", null), cancellationToken);

            if (first.Cancelled)
                return new TpmSealResult(TpmSealOutcome.Cancelled, Loc.Get("tpm.cancelled"));

            if (mode != "seal")
            {
                // 兜底路径：先建密钥（可能已存在，忽略失败）再加密
                var second = await RunElevatedAsync(WindowlessArgs("encrypt", temp), cancellationToken);
                if (second.Cancelled)
                    return new TpmSealResult(TpmSealOutcome.Cancelled, Loc.Get("tpm.cancelled"));
            }

            if (IsFreshlyWritten(before))
                return new TpmSealResult(TpmSealOutcome.Sealed, Loc.Format("tpm.sealedFormat", OutputPath));

            // 无窗口路径失败时，回退成直接提权调用（多一次 UAC，但能拿到真实退出码）
            var directArgs = mode == "seal" ? DirectArgs("seal", temp) : DirectArgs("encrypt", temp);
            if (mode != "seal")
                await RunElevatedAsync(DirectArgs("create", null), cancellationToken);

            var fallback = await RunElevatedAsync(directArgs, cancellationToken);
            if (fallback.Cancelled)
                return new TpmSealResult(TpmSealOutcome.Cancelled, Loc.Get("tpm.cancelled"));

            if (IsFreshlyWritten(before))
                return new TpmSealResult(TpmSealOutcome.Sealed, Loc.Format("tpm.sealedFormat", OutputPath));

            return new TpmSealResult(TpmSealOutcome.Failed,
                fallback.Error is { Length: > 0 }
                    ? Loc.Get("tpm.failedPrefix") + fallback.Error
                    : Loc.Format("tpm.failedNoOutputFormat", OutputPath));
        }
        catch (Exception ex)
        {
            Log.Error("TPM 封装异常：" + ex);
            return new TpmSealResult(TpmSealOutcome.Failed, Loc.Get("tpm.exceptionPrefix") + ex.Message);
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch
            {
                Log.Warn("临时密码文件删除失败：" + temp);
            }
        }
    }

    private static DateTime? TryGetWriteTimeUtc(string path)
    {
        try
        {
            return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null;
        }
        catch
        {
            return null;
        }
    }

    private bool IsFreshlyWritten(DateTime? before)
    {
        var now = TryGetWriteTimeUtc(OutputPath);
        if (now is null)
            return false;

        if (before is null)
            return true;

        return now > before;
    }

    /// <summary>
    /// 探查 TpmSeal 支持哪个动词。仓库里的 TpmSeal.cpp 实现的是 create / encrypt / decrypt，
    /// 而 tools/setup-unlock-password.ps1 传的是 seal；两者不一致，所以这里先探再选。
    /// 探查用无窗口进程（UseShellExecute=false + RedirectStandardOutput），不会闪控制台。
    /// </summary>
    private string ResolveCommandMode()
    {
        if (_commandMode is not null)
            return _commandMode;

        _commandMode = "seal";
        try
        {
            var psi = new ProcessStartInfo(_toolPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
            };

            using var probe = Process.Start(psi);
            if (probe is not null)
            {
                var output = probe.StandardOutput.ReadToEnd() + probe.StandardError.ReadToEnd();
                probe.WaitForExit(3000);
                if (!output.Contains("seal", StringComparison.OrdinalIgnoreCase)
                    && output.Contains("encrypt", StringComparison.OrdinalIgnoreCase))
                {
                    _commandMode = "encrypt";
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("探查 TpmSeal 动词失败（按 seal 处理）：" + ex.Message);
        }

        Log.Info($"TpmSeal 动词模式：{_commandMode}（{_toolPath}）");
        return _commandMode;
    }

    /// <summary>无窗口启动：conhost --headless 包一层，避免控制台窗口抢前台。</summary>
    private List<string> WindowlessArgs(string command, string? tempFile)
    {
        var conhost = Path.Combine(Environment.SystemDirectory, "conhost.exe");
        var commandLine = new List<string>();
        if (File.Exists(conhost))
        {
            commandLine.Add(conhost);
            commandLine.Add("--headless");
        }

        commandLine.Add(_toolPath);
        commandLine.Add(command);
        commandLine.Add(KeyName);
        if (tempFile is not null)
        {
            commandLine.Add(tempFile);
            commandLine.Add(OutputPath);
        }

        return commandLine;
    }

    private List<string> DirectArgs(string command, string? tempFile)
    {
        var commandLine = new List<string> { _toolPath, command, KeyName };
        if (tempFile is not null)
        {
            commandLine.Add(tempFile);
            commandLine.Add(OutputPath);
        }

        return commandLine;
    }

    private readonly record struct RunResult(bool Cancelled, bool Started, string Error);

    private static Task<RunResult> RunElevatedAsync(List<string> commandLine, CancellationToken cancellationToken)
        => Task.Run(() => RunElevated(commandLine, cancellationToken), cancellationToken);

    private static RunResult RunElevated(List<string> commandLine, CancellationToken cancellationToken)
    {
        var exe = commandLine[0];
        var arguments = string.Join(" ", commandLine.Skip(1).Select(Quote));

        var psi = new ProcessStartInfo(exe, arguments)
        {
            UseShellExecute = true,
            Verb = "runas",                 // 触发 UAC 提权
            WindowStyle = ProcessWindowStyle.Hidden,
        };

        try
        {
            using var process = Process.Start(psi);
            if (process is null)
                return new RunResult(false, false, Loc.Get("tpm.error.launchFailedPrefix") + exe);

            var finished = WaitForExit(process, cancellationToken);
            if (!finished)
                return new RunResult(true, true, Loc.Get("tpm.error.waitCancelled"));

            return process.ExitCode == 0
                ? new RunResult(false, true, string.Empty)
                : new RunResult(false, true, Loc.Get("tpm.error.exitCodePrefix") + process.ExitCode);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new RunResult(true, false, Loc.Get("tpm.error.userCancelled"));
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1260)
        {
            return new RunResult(false, false, Loc.Get("tpm.error.groupPolicyPrefix") + ex.Message);
        }
        catch (Exception ex)
        {
            return new RunResult(false, false, ex.Message);
        }
    }

    private static bool WaitForExit(Process process, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddMinutes(3);
        while (!process.WaitForExit(250))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // 结束失败不阻塞取消
                }

                return false;
            }

            if (DateTime.UtcNow > deadline)
                return false;
        }

        return true;
    }

    private static string Quote(string value)
        => value.Contains(' ') || value.Contains('\t')
            ? "\"" + value + "\""
            : value;
}
