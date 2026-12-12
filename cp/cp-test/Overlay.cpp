// Overlay.exe —— 在 WinSta0\Winlogon 桌面上全屏显示，并实时查询 supervisor 状态
//
// 绘制不再硬编码坐标：布局来自 settings.json 的 lockScreen 段，与 WPF 遮罩共用同一份
// 模型（src/Absentia.Core/LockScreenLayout.cs 定义模型，src/Absentia.App/OverlayWindow.xaml 按模型渲染）。
// 读不到配置时退回 DefaultLayout()——与 LockScreenLayout.Default() 等价，绝不会白屏。
//
// 只换了「读配置」与「绘制」两块；窗口创建、键盘钩子、PokeLogonUI、z-order 压制、
// 定时刷新、状态管道、截图全部保持原样。
#define NOMINMAX
#include <windows.h>
#include <cstdio>
#include <cstring>
#include <cstdarg>
#include <cmath>
#include <string>
#include <vector>
#include "../third_party/nlohmann/json.hpp"

static const wchar_t* PIPE_NAME = L"\\\\.\\pipe\\AbsentiaState";

static void Log(const char* fmt, ...);

static HWND g_hwnd = nullptr;
static int g_escapeIdx = 0;
static bool g_held[256] = {};
// 默认 escape 序列：右Shift 右Shift Esc Esc Esc
static const int g_escapeSeq[] = { VK_RSHIFT, VK_RSHIFT, VK_ESCAPE, VK_ESCAPE, VK_ESCAPE };
static const int g_escapeLen = 5;

static void RestoreLogonUI();
static void ForceForeground(HWND hwnd);

// ---- HidPoke（HIDMaestro 虚拟鼠标）-------------------------------------------------
// 安全桌面上，用户真实交互之前的 SendInput 会被系统丢弃（UIPI + 安全桌面门控）。
// HIDMaestro 的虚拟鼠标是真正的 HID 设备，注入走的是硬件输入栈，不受这条门控约束。
// HidPoke.exe 是同目录下的独立小工具：HidPoke.exe click -> 移光标到屏幕中心并左键单击。
static bool FindHidPoke(std::wstring& outPath)
{
    wchar_t self[MAX_PATH] = {};
    if (!GetModuleFileNameW(nullptr, self, MAX_PATH))
        return false;

    std::wstring dir(self);
    const size_t slash = dir.find_last_of(L'\\');
    if (slash == std::wstring::npos)
        return false;
    dir.resize(slash + 1);

    const std::wstring candidates[] = {
        dir + L"HidPoke.exe",
        L"C:\\ProgramData\\Absentia\\HidPoke.exe",
        dir + L"..\\HidPoke\\HidPoke.exe",
    };

    for (const auto& c : candidates)
    {
        const DWORD attr = GetFileAttributesW(c.c_str());
        if (attr != INVALID_FILE_ATTRIBUTES && !(attr & FILE_ATTRIBUTE_DIRECTORY))
        {
            outPath = c;
            return true;
        }
    }
    return false;
}

static bool PokeWithHidPoke(int timeoutMs)
{
    std::wstring exe;
    if (!FindHidPoke(exe))
    {
        Log("HidPoke: not found, fallback to SendInput");
        return false;
    }

    std::wstring cmd = L"\"" + exe + L"\" click";
    STARTUPINFOW si = { sizeof(si) };
    si.dwFlags = STARTF_USESHOWWINDOW;
    si.wShowWindow = SW_HIDE;
    PROCESS_INFORMATION pi = {};

    if (!CreateProcessW(nullptr, cmd.data(), nullptr, nullptr, FALSE,
            CREATE_NO_WINDOW, nullptr, nullptr, &si, &pi))
    {
        Log("HidPoke: CreateProcess failed %lu", GetLastError());
        return false;
    }

    const DWORD wait = WaitForSingleObject(pi.hProcess, (DWORD)timeoutMs);
    DWORD code = (DWORD)-1;
    GetExitCodeProcess(pi.hProcess, &code);
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);

    Log("HidPoke: exe=%ls wait=%lu exit=%lu", exe.c_str(), wait, code);
    return wait == WAIT_OBJECT_0 && code == 0;
}

// 用户明确授权：用一次点击让 LogonUI 从「锁屏第一屏」切到凭据界面。
// 实测点一下之后 overlay 就能稳定显示，所以这里把它自动化。
// 优先走 HidPoke（虚拟 HID 鼠标，内核输入栈级别），不可用时回退 SendInput。
static void PokeLogonUI()
{
    // 刚锁屏那一瞬间 LogonUI 可能还没建出窗口，直接回退 SendInput 会因为
    // 安全桌面的输入门控而无效，还会让我们提前显示、造成"闪一下 overlay"。
    // 所以先等 LogonUI 出现（最多 6 秒）。
    HWND logonUi = nullptr;
    for (int i = 0; i < 60; ++i)
    {
        logonUi = FindWindowW(L"LogonUI Logon Window", nullptr);
        if (logonUi) break;
        Sleep(100);
    }

    if (!logonUi)
    {
        Log("PokeLogonUI: LogonUI never appeared");
        return;
    }

    Log("PokeLogonUI: LogonUI ready hwnd=%p, sending click", logonUi);

    if (PokeWithHidPoke(15000))
    {
        Log("PokeLogonUI: virtual HID click sent via HidPoke");
        return;
    }

    // 驱动不可用时才回退（结果可能无效，但至少保留原行为）
    Log("PokeLogonUI: HidPoke unavailable, fallback to SendInput");
    SetCursorPos(GetSystemMetrics(SM_CXSCREEN) / 2, GetSystemMetrics(SM_CYSCREEN) / 2);
    INPUT down = {};
    down.type = INPUT_MOUSE;
    down.mi.dwFlags = MOUSEEVENTF_LEFTDOWN;
    SendInput(1, &down, sizeof(INPUT));
    Sleep(60);
    INPUT up = {};
    up.type = INPUT_MOUSE;
    up.mi.dwFlags = MOUSEEVENTF_LEFTUP;
    SendInput(1, &up, sizeof(INPUT));
}

// 独立桌面：overlay 跑在这里，LogonUI 在 Winlogon 桌面上完全不可见，
// 也就不存在「它抢焦点」的问题。
static HDESK g_winlogonDesk = nullptr;
static HDESK g_lockDesk = nullptr;

static bool EnterLockDesktop()
{
    g_winlogonDesk = GetThreadDesktop(GetCurrentThreadId());

    g_lockDesk = CreateDesktopW(L"AbsentiaLock", nullptr, nullptr, 0, GENERIC_ALL, nullptr);
    if (!g_lockDesk)
    {
        Log("CreateDesktop failed %lu", GetLastError());
        return false;
    }

    if (!SetThreadDesktop(g_lockDesk))
    {
        Log("SetThreadDesktop failed %lu", GetLastError());
        return false;
    }

    if (!SwitchDesktop(g_lockDesk))
    {
        Log("SwitchDesktop failed %lu", GetLastError());
        return false;
    }

    Log("entered lock desktop");
    return true;
}

static void LeaveLockDesktop()
{
    if (g_winlogonDesk)
    {
        SwitchDesktop(g_winlogonDesk);
        SetThreadDesktop(g_winlogonDesk);
        Log("left lock desktop");
    }
}

// 单纯 SetForegroundWindow 会被系统拒绝（前台锁定）。
// AttachThreadInput 把我们的输入队列挂到前台线程上，之后抢前台才会生效。
static void ForceForeground(HWND hwnd)
{
    if (!hwnd) return;
    if (GetForegroundWindow() == hwnd) return;

    const DWORD fgThread = GetWindowThreadProcessId(GetForegroundWindow(), nullptr);
    const DWORD myThread = GetCurrentThreadId();

    if (fgThread != 0 && fgThread != myThread)
    {
        AttachThreadInput(myThread, fgThread, TRUE);
        SetForegroundWindow(hwnd);
        BringWindowToTop(hwnd);
        SetFocus(hwnd);
        AttachThreadInput(myThread, fgThread, FALSE);
    }
    else
    {
        SetForegroundWindow(hwnd);
        BringWindowToTop(hwnd);
        SetFocus(hwnd);
    }
    Log("force foreground: fg=%d", (int)(GetForegroundWindow() == hwnd));
}

static LRESULT CALLBACK LowLevelKeyboardProc(int nCode, WPARAM wParam, LPARAM lParam)
{
    if (nCode == HC_ACTION)
    {
        auto* k = (KBDLLHOOKSTRUCT*)lParam;
        const bool down = (wParam == WM_KEYDOWN || wParam == WM_SYSKEYDOWN);
        const UINT vk = k->vkCode & 0xFF;

        if (down)
        {
            if (!g_held[vk])
            {
                g_held[vk] = true;
                if ((int)vk == g_escapeSeq[g_escapeIdx])
                {
                    g_escapeIdx++;
                    if (g_escapeIdx >= g_escapeLen)
                    {
                        Log("escape sequence matched, closing overlay");
                        RestoreLogonUI();
                        g_escapeIdx = 0;
                        if (g_hwnd) PostMessageW(g_hwnd, WM_CLOSE, 0, 0);
                    }
                }
                else
                {
                    g_escapeIdx = ((int)vk == g_escapeSeq[0]) ? 1 : 0;
                }
            }
        }
        else
        {
            g_held[vk] = false;
        }
        return 1; // 吞掉所有按键，避免操作到底下的 LogonUI
    }
    return CallNextHookEx(nullptr, nCode, wParam, lParam);
}

static char g_state[64] = "unknown";
static double g_sim = 0.0;
static volatile LONG g_running = 1;

static void Log(const char* fmt, ...)
{
    FILE* f = nullptr;
    if (fopen_s(&f, "C:\\ProgramData\\Absentia\\overlay.log", "a") != 0 || !f) return;
    SYSTEMTIME st; GetLocalTime(&st);
    fprintf(f, "%04d-%02d-%02d %02d:%02d:%02d ", st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond);
    va_list a; va_start(a, fmt); vfprintf(f, fmt, a); va_end(a);
    fputc('\n', f); fclose(f);
}

static std::string QuerySupervisor()
{
    HANDLE pipe = CreateFileW(PIPE_NAME, GENERIC_READ | GENERIC_WRITE, 0, nullptr,
        OPEN_EXISTING, 0, nullptr);
    if (pipe == INVALID_HANDLE_VALUE)
        return "offline";

    const char* req = "QUERY\n";
    DWORD written = 0;
    WriteFile(pipe, req, (DWORD)strlen(req), &written, nullptr);
    FlushFileBuffers(pipe);

    char buf[256] = {};
    DWORD got = 0;
    std::string reply = "offline";
    if (ReadFile(pipe, buf, sizeof(buf) - 1, &got, nullptr) && got > 0)
        reply.assign(buf, got);
    CloseHandle(pipe);

    while (!reply.empty() && (reply.back() == '\r' || reply.back() == '\n'))
        reply.pop_back();
    return reply;
}

static void RefreshState()
{
    const std::string r = QuerySupervisor();
    const size_t p = r.find('|');
    if (p != std::string::npos)
    {
        const std::string st = r.substr(0, p);
        strncpy_s(g_state, sizeof(g_state), st.c_str(), _TRUNCATE);
        const size_t p2 = r.find('|', p + 1);
        if (p2 != std::string::npos)
            g_sim = atof(r.substr(p + 1, p2 - p - 1).c_str());
    }
    else
    {
        strncpy_s(g_state, sizeof(g_state), r.c_str(), _TRUNCATE);
    }
}

// ============================================================================
//  锁屏布局：读 settings.json 的 lockScreen 段
//
//  与 WPF 遮罩共用同一份模型（Absentia.Core.LockScreenLayout）：
//  组件坐标是设计稿坐标系里的像素（默认画布 3413×1440），渲染时整体等比缩放到
//  实际屏幕并居中，所以同一份 settings.json 在 1080p / 4K 上都摆得一样。
//
//  配置文件查找顺序（overlay 可能以 SYSTEM 身份跑在 Winlogon 桌面，
//  这时 %LOCALAPPDATA% 指向 systemprofile，拿不到用户真正在用的那一份）：
//    1. %ABSENTIA_SETTINGS%（部署 / 调试时直指某个文件）
//    2. 本进程 %LOCALAPPDATA%\Absentia\settings.json
//    3. 已登录用户的 %LOCALAPPDATA%\Absentia\settings.json（HKEY_USERS\*\Volatile Environment）
//    4. C:\Users\<活跃用户>\AppData\Local\Absentia\settings.json（登录 hive 没加载时的兜底）
//    5. %ProgramData%\Absentia\settings.json（末位兜底）
//  全部读不到就用 DefaultLayout()，与 LockScreenLayout.Default() 等价。
// ============================================================================

// 主题 token（src/Absentia.App/Styles/Controls.xaml）：OverlayBg / Card / Line / Accent
static const COLORREF OVERLAY_BG = RGB(0x0B, 0x0D, 0x10);
static const COLORREF CARD_BG = RGB(0x1A, 0x1E, 0x24);
static const unsigned CARD_LINE_ARGB = 0x2AFFFFFFu;   // Line #2AFFFFFF
static const unsigned ACCENT_ARGB = 0xFF5AA0FFu;      // Accent #5AA0FF
static const unsigned MUTED_ARGB = 0xFF8B949E;        // Muted #8B949E
static const unsigned FG_ARGB = 0xFFE7E9EC;           // Fg #E7E9EC

// 提示卡片排版 token（Controls.xaml 的 HintCard*，单位是设计稿像素）
static const double HINT_PAD_X = 22.0;          // HintCardPadding 22,16 的水平半
static const double HINT_PAD_Y = 16.0;          // HintCardPadding 22,16 的垂直半
static const double HINT_RADIUS = 12.0;         // HintCardRadius 12
static const double HINT_TITLE_GAP = 8.0;       // HintCardTitleGap 0,0,0,8
static const double HINT_FOOTNOTE_GAP = 7.0;    // HintCardFootnoteGap 0,7,0,0
static const double HINT_KEY_FONT_DELTA = 2.5;  // 第二行 FontOffset +2.5
static const double HINT_FOOT_FONT_DELTA = -0.5;// 第三行 FontOffset -0.5

// 组件种类，取值与 C# 的 ComponentKind 一一对应（JsonStringEnumConverter 小驼峰）
enum ComponentKindW
{
    CK_Brand = 0,
    CK_Clock,
    CK_Date,
    CK_Status,
    CK_Subtitle,
    CK_Hint,
    CK_ModeLabel,
    CK_Text,
};

struct LayoutComponent
{
    int kind = CK_Text;
    double x = 0.0;
    double y = 0.0;
    double width = 0.0;
    double height = 0.0;
    double fontSize = 32.0;
    std::wstring fontFamily = L"Segoe UI";
    bool hasColor = false;
    COLORREF color = RGB(0xE7, 0xE9, 0xEC);
    std::wstring format;   // Clock / Date 的 .NET 格式串
    std::wstring text;     // Text 的静态内容
    int align = 0;         // 0=Left 1=Center 2=Right
    bool visible = true;
};

struct LockLayout
{
    double canvasWidth = 3413.0;
    double canvasHeight = 1440.0;
    std::vector<LayoutComponent> components;
    std::wstring escapeHint = L"按 右Shift 右Shift Esc Esc Esc 进入系统锁屏";
    std::wstring path;   // 实际用的配置文件；空 = 内置默认布局
    FILETIME stamp = {}; // 用于热重载比对
};

// ---- 文件 / 环境小工具 ---------------------------------------------------

static bool FileExistsW(const wchar_t* path)
{
    const DWORD attr = GetFileAttributesW(path);
    return attr != INVALID_FILE_ATTRIBUTES && !(attr & FILE_ATTRIBUTE_DIRECTORY);
}

static std::wstring EnvValue(const wchar_t* name)
{
    wchar_t buf[1024] = {};
    const DWORD n = GetEnvironmentVariableW(name, buf, 1024);
    if (n == 0 || n >= 1024)
        return std::wstring();
    return std::wstring(buf, n);
}

static FILETIME FileStamp(const std::wstring& path)
{
    WIN32_FILE_ATTRIBUTE_DATA data = {};
    FILETIME stamp = {};
    if (GetFileAttributesExW(path.c_str(), GetFileExInfoStandard, &data))
        stamp = data.ftLastWriteTime;
    return stamp;
}

static bool ReadFileBytes(const std::wstring& path, std::string& out)
{
    HANDLE h = CreateFileW(path.c_str(), GENERIC_READ,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE)
        return false;

    LARGE_INTEGER size = {};
    if (!GetFileSizeEx(h, &size) || size.QuadPart <= 0 || size.QuadPart > (16LL << 20))
    {
        CloseHandle(h);
        return false;
    }

    out.resize((size_t)size.QuadPart);
    DWORD got = 0;
    const BOOL ok = ReadFile(h, out.data(), (DWORD)out.size(), &got, nullptr);
    CloseHandle(h);
    if (!ok)
        return false;
    out.resize(got);

    // 去掉 UTF-8 BOM
    if (out.size() >= 3 && (unsigned char)out[0] == 0xEF &&
        (unsigned char)out[1] == 0xBB && (unsigned char)out[2] == 0xBF)
        out.erase(0, 3);
    return true;
}

static std::wstring Utf8ToWide(const std::string& text)
{
    if (text.empty())
        return std::wstring();
    const int n = MultiByteToWideChar(CP_UTF8, 0, text.data(), (int)text.size(), nullptr, 0);
    if (n <= 0)
        return std::wstring();
    std::wstring out((size_t)n, L'\0');
    MultiByteToWideChar(CP_UTF8, 0, text.data(), (int)text.size(), &out[0], n);
    return out;
}

// ---- 颜色 ---------------------------------------------------------------
// settings.json 里是 #RRGGBB 或 #AARRGGBB（WPF 的 ARGB 顺序）。GDI 的 COLORREF 是 0x00BBGGRR，
// 所以这里只把通道取出来交给 RGB() 拼，绝不直接强转数值（强转必反色）。
// 带 alpha 的颜色（如卡片描边 #2AFFFFFF）按不透明背景做一次 alpha 混合近似。

static int ColorByte(double v)
{
    if (v <= 0.0) return 0;
    if (v >= 255.0) return 255;
    return (int)(v + 0.5);
}

static COLORREF BlendOnBg(unsigned argb, COLORREF bg)
{
    const unsigned a = (argb >> 24) & 0xFFu;
    const int r = (int)((argb >> 16) & 0xFFu);
    const int g = (int)((argb >> 8) & 0xFFu);
    const int b = (int)(argb & 0xFFu);
    if (a >= 0xFFu)
        return RGB(r, g, b);
    const double t = (double)a / 255.0;
    return RGB(ColorByte(t * r + (1.0 - t) * GetRValue(bg)),
        ColorByte(t * g + (1.0 - t) * GetGValue(bg)),
        ColorByte(t * b + (1.0 - t) * GetBValue(bg)));
}

static bool ParseHexColor(const std::string& text, COLORREF& out)
{
    std::string hex;
    for (char ch : text)
    {
        if (ch == '#' || ch == ' ' || ch == '\t')
            continue;
        hex.push_back(ch);
    }
    if (hex.size() != 6 && hex.size() != 8)
        return false;

    unsigned value = 0;
    for (char ch : hex)
    {
        int digit = 0;
        if (ch >= '0' && ch <= '9') digit = ch - '0';
        else if (ch >= 'a' && ch <= 'f') digit = ch - 'a' + 10;
        else if (ch >= 'A' && ch <= 'F') digit = ch - 'A' + 10;
        else return false;
        value = (value << 4) | (unsigned)digit;
    }
    if (hex.size() == 6)
        value |= 0xFF000000u;   // 没写 alpha = 不透明

    out = BlendOnBg(value, OVERLAY_BG);
    return true;
}

// ---- .NET 格式串 → 文本 -------------------------------------------------
// settings.json 里 Clock / Date 的 format 是 .NET 的 DateTime 格式串（"HH:mm"、"yyyy年M月d日 dddd"），
// 不是 strftime。这里按 .NET 语义逐 token 替换；不认识的字符（中文、标点）原样输出。

static void AppendNumber(std::wstring& out, int value, int width)
{
    wchar_t buf[16] = {};
    swprintf_s(buf, L"%0*d", width, value);
    out += buf;
}

static void AppendLocaleField(std::wstring& out, const SYSTEMTIME& st, const wchar_t* pattern)
{
    wchar_t buf[128] = {};
    const int n = GetDateFormatEx(L"zh-CN", 0, &st, pattern, buf, 128, nullptr);
    if (n > 1)
        out.append(buf, (size_t)n - 1);   // 返回值含结尾 NUL
}

static std::wstring FormatDateTime(const std::wstring& format, const SYSTEMTIME& st)
{
    std::wstring out;
    const wchar_t* f = format.c_str();
    const size_t n = format.size();
    const bool pm = st.wHour >= 12;
    int hour12 = st.wHour % 12;
    if (hour12 == 0)
        hour12 = 12;

    for (size_t i = 0; i < n;)
    {
        const wchar_t c = f[i];

        // .NET 的转义：'文本' / "文本" / \x
        if (c == L'\'' || c == L'"')
        {
            const wchar_t quote = c;
            ++i;
            while (i < n && f[i] != quote)
                out.push_back(f[i++]);
            if (i < n)
                ++i;
            continue;
        }
        if (c == L'\\' && i + 1 < n)
        {
            out.push_back(f[i + 1]);
            i += 2;
            continue;
        }

        // 长 token 优先匹配
        if (i + 4 <= n && wcsncmp(f + i, L"yyyy", 4) == 0) { AppendNumber(out, st.wYear, 4); i += 4; continue; }
        if (i + 4 <= n && wcsncmp(f + i, L"MMMM", 4) == 0) { AppendLocaleField(out, st, L"MMMM"); i += 4; continue; }
        if (i + 4 <= n && wcsncmp(f + i, L"dddd", 4) == 0) { AppendLocaleField(out, st, L"dddd"); i += 4; continue; }
        if (i + 3 <= n && wcsncmp(f + i, L"yyy", 3) == 0) { AppendNumber(out, st.wYear, 3); i += 3; continue; }
        if (i + 3 <= n && wcsncmp(f + i, L"MMM", 3) == 0) { AppendLocaleField(out, st, L"MMM"); i += 3; continue; }
        if (i + 3 <= n && wcsncmp(f + i, L"ddd", 3) == 0) { AppendLocaleField(out, st, L"ddd"); i += 3; continue; }
        if (i + 3 <= n && wcsncmp(f + i, L"fff", 3) == 0) { AppendNumber(out, (int)st.wMilliseconds, 3); i += 3; continue; }
        if (i + 2 <= n && wcsncmp(f + i, L"yy", 2) == 0) { AppendNumber(out, st.wYear % 100, 2); i += 2; continue; }
        if (i + 2 <= n && wcsncmp(f + i, L"MM", 2) == 0) { AppendNumber(out, st.wMonth, 2); i += 2; continue; }
        if (i + 2 <= n && wcsncmp(f + i, L"dd", 2) == 0) { AppendNumber(out, st.wDay, 2); i += 2; continue; }
        if (i + 2 <= n && wcsncmp(f + i, L"HH", 2) == 0) { AppendNumber(out, st.wHour, 2); i += 2; continue; }
        if (i + 2 <= n && wcsncmp(f + i, L"hh", 2) == 0) { AppendNumber(out, hour12, 2); i += 2; continue; }
        if (i + 2 <= n && wcsncmp(f + i, L"mm", 2) == 0) { AppendNumber(out, st.wMinute, 2); i += 2; continue; }
        if (i + 2 <= n && wcsncmp(f + i, L"ss", 2) == 0) { AppendNumber(out, st.wSecond, 2); i += 2; continue; }
        if (i + 2 <= n && wcsncmp(f + i, L"ff", 2) == 0) { AppendNumber(out, (int)st.wMilliseconds / 10, 2); i += 2; continue; }
        if (i + 2 <= n && wcsncmp(f + i, L"tt", 2) == 0) { out += pm ? L"下午" : L"上午"; i += 2; continue; }

        switch (c)
        {
        case L'y': AppendNumber(out, st.wYear, 1); ++i; continue;
        case L'M': AppendNumber(out, st.wMonth, 1); ++i; continue;
        case L'd': AppendNumber(out, st.wDay, 1); ++i; continue;
        case L'H': AppendNumber(out, st.wHour, 1); ++i; continue;
        case L'h': AppendNumber(out, hour12, 1); ++i; continue;
        case L'm': AppendNumber(out, st.wMinute, 1); ++i; continue;
        case L's': AppendNumber(out, st.wSecond, 1); ++i; continue;
        case L'f': AppendNumber(out, (int)st.wMilliseconds / 100, 1); ++i; continue;
        default: out.push_back(c); ++i; continue;
        }
    }
    return out;
}

// ---- 字体 ---------------------------------------------------------------
// WPF 的 FontFamily 是「Microsoft YaHei UI, Segoe UI」这种回退列表，GDI 的 CreateFontW 只吃一个名字，
// 取第一个非空项；找不到时 GDI 自己会做字体替换，不会画不出字。

static std::wstring FirstFamilyName(const std::wstring& family)
{
    std::wstring name;
    for (wchar_t ch : family)
    {
        if (ch == L',')
            break;
        name.push_back(ch);
    }
    const size_t begin = name.find_first_not_of(L" \t");
    const size_t end = name.find_last_not_of(L" \t");
    if (begin == std::wstring::npos)
        return L"Segoe UI";
    return name.substr(begin, end - begin + 1);
}

struct FontEntry
{
    std::wstring face;
    int height;
    int weight;
    HFONT font;
};

static std::vector<FontEntry> g_fonts;

static void ClearFontCache()
{
    for (auto& e : g_fonts)
    {
        if (e.font)
            DeleteObject(e.font);
    }
    g_fonts.clear();
}

// height 传负数＝字符高度（em size），与 WPF 的 FontSize 语义一致
static HFONT GetFont(const std::wstring& family, int height, int weight)
{
    const std::wstring face = FirstFamilyName(family);
    for (const auto& e : g_fonts)
    {
        if (e.height == height && e.weight == weight && _wcsicmp(e.face.c_str(), face.c_str()) == 0)
            return e.font;
    }

    if (height > -1) height = -1;
    if (height < -4000) height = -4000;

    HFONT font = CreateFontW(height, 0, 0, 0, weight, FALSE, FALSE, FALSE, DEFAULT_CHARSET,
        OUT_TT_PRECIS, CLIP_DEFAULT_PRECIS, CLEARTYPE_QUALITY,
        DEFAULT_PITCH | FF_DONTCARE, face.c_str());
    if (!font)
        font = (HFONT)GetStockObject(DEFAULT_GUI_FONT);

    FontEntry entry = { face, height, weight, font };
    g_fonts.push_back(entry);
    return font;
}

static int FontLineHeight(HDC dc, HFONT font)
{
    HGDIOBJ old = SelectObject(dc, font);
    TEXTMETRICW tm = {};
    GetTextMetricsW(dc, &tm);
    SelectObject(dc, old);
    return tm.tmHeight > 0 ? tm.tmHeight : 16;
}

// ---- JSON → 布局 ---------------------------------------------------------

static double JNum(const nlohmann::json& j, const char* key, double def)
{
    auto it = j.find(key);
    if (it == j.end() || it->is_null())
        return def;
    if (it->is_number())
        return it->get<double>();
    return def;
}

static std::string JStr(const nlohmann::json& j, const char* key)
{
    auto it = j.find(key);
    if (it == j.end() || !it->is_string())
        return std::string();
    return it->get<std::string>();
}

static int ParseKind(const std::string& text)
{
    std::string kind;
    for (char ch : text)
        kind.push_back((char)tolower((unsigned char)ch));
    if (kind == "brand") return CK_Brand;
    if (kind == "clock") return CK_Clock;
    if (kind == "date") return CK_Date;
    if (kind == "status") return CK_Status;
    if (kind == "subtitle") return CK_Subtitle;
    if (kind == "hint") return CK_Hint;
    if (kind == "modelabel") return CK_ModeLabel;
    return CK_Text;
}

static int ParseAlign(const std::string& text)
{
    std::string align;
    for (char ch : text)
    {
        if (ch != ' ' && ch != '\t')
            align.push_back((char)tolower((unsigned char)ch));
    }
    if (align == "center") return 1;
    if (align == "right") return 2;
    return 0;
}

static LockLayout DefaultLayout();
static void LoadLayout();

static bool ParseLayout(const std::string& text, LockLayout& out, std::wstring& err)
{
    nlohmann::json root = nlohmann::json::parse(text, nullptr, false);
    if (root.is_discarded())
    {
        err = L"invalid json";
        return false;
    }
    if (!root.is_object())
    {
        err = L"root is not a json object";
        return false;
    }

    LockLayout layout;
    auto section = root.find("lockScreen");
    if (section == root.end() || section->is_null())
    {
        // 旧配置没有 lockScreen 段（或显式写了 null）：与 C# 的 SettingsStore 一样退默认布局
        out = DefaultLayout();
        return true;
    }
    if (!section->is_object())
    {
        err = L"lockScreen is not an object";
        return false;
    }

    layout.canvasWidth = JNum(*section, "canvasWidth", layout.canvasWidth);
    layout.canvasHeight = JNum(*section, "canvasHeight", layout.canvasHeight);
    if (!(layout.canvasWidth > 1.0))
        layout.canvasWidth = 3413.0;
    if (!(layout.canvasHeight > 1.0))
        layout.canvasHeight = 1440.0;

    auto components = section->find("components");
    if (components != section->end() && components->is_array())
    {
        for (const auto& jc : *components)
        {
            if (!jc.is_object())
                continue;

            LayoutComponent c;
            c.kind = ParseKind(JStr(jc, "kind"));
            c.x = JNum(jc, "x", 0.0);
            c.y = JNum(jc, "y", 0.0);
            c.width = JNum(jc, "width", 0.0);
            c.height = JNum(jc, "height", 0.0);
            c.fontSize = JNum(jc, "fontSize", 32.0);
            if (!(c.fontSize > 0.0))
                c.fontSize = 32.0;

            const std::string family = JStr(jc, "fontFamily");
            if (!family.empty())
                c.fontFamily = Utf8ToWide(family);

            const std::string color = JStr(jc, "color");
            if (!color.empty())
                c.hasColor = ParseHexColor(color, c.color);

            c.format = Utf8ToWide(JStr(jc, "format"));
            c.text = Utf8ToWide(JStr(jc, "text"));
            c.align = ParseAlign(JStr(jc, "align"));

            auto visible = jc.find("visible");
            if (visible != jc.end() && visible->is_boolean())
                c.visible = visible->get<bool>();

            layout.components.push_back(c);
        }
    }

    // 提示卡片第二行**不跟** settings 的 lock.escapeSequence 走：键盘钩子里的序列是编译期固定的
    // （g_escapeSeq = 右Shift 右Shift Esc Esc Esc），卡片必须描述钩子真正认的序列，
    // 否则用户照着卡片按却没反应，会被关在 overlay 里出不来。
    layout.escapeHint = L"按 右Shift 右Shift Esc Esc Esc 进入系统锁屏";

    out = layout;
    return true;
}

// 与 Absentia.Core.LockScreenLayout.Default() 完全等值（坐标、字号、颜色、字体逐个对齐）
static LockLayout DefaultLayout()
{
    const double left = 64.0;
    const std::wstring uiFont = L"Microsoft YaHei UI, Segoe UI";
    COLORREF muted = RGB(0x8B, 0x94, 0x9E);
    COLORREF fg = RGB(0xE7, 0xE9, 0xEC);

    LockLayout layout;
    layout.canvasWidth = 3413.0;
    layout.canvasHeight = 1440.0;

    auto add = [&](int kind, double x, double y, double w, double h, double font,
                   COLORREF color, const wchar_t* format, int align)
    {
        LayoutComponent c;
        c.kind = kind;
        c.x = x;
        c.y = y;
        c.width = w;
        c.height = h;
        c.fontSize = font;
        c.fontFamily = uiFont;
        c.hasColor = true;
        c.color = color;
        c.format = format ? format : L"";
        c.align = align;
        c.visible = true;
        layout.components.push_back(c);
    };

    add(CK_Brand, left, 528, 320, 26, 11.5, muted, L"", 0);
    add(CK_Clock, left, 592, 400, 92, 64.0, fg, L"HH:mm", 0);
    add(CK_Date, 66, 668, 560, 28, 13.0, muted, L"yyyy年M月d日 dddd", 0);
    add(CK_Status, left, 722, 720, 56, 34.0, fg, L"", 0);
    add(CK_Subtitle, 65, 764, 720, 28, 13.0, muted, L"", 0);
    add(CK_Hint, left, 816, 384, 96, 11.5, muted, L"", 0);
    add(CK_ModeLabel, left, 1380, 480, 26, 11.5, muted, L"", 0);

    layout.escapeHint = L"按 右Shift 右Shift Esc Esc Esc 进入系统锁屏";
    return layout;
}

// ---- 配置文件定位 --------------------------------------------------------

// 已登录用户的 %LOCALAPPDATA%：HKEY_USERS\<SID>\Volatile Environment 只在用户登录期间存在，
// 正好用来区分「活跃会话」与残留的 systemprofile。
static void CollectActiveUserLocalAppData(std::vector<std::wstring>& out)
{
    HKEY users = nullptr;
    if (RegOpenKeyExW(HKEY_USERS, L"", 0, KEY_READ, &users) != ERROR_SUCCESS)
        return;

    for (DWORD i = 0;; ++i)
    {
        wchar_t sid[256] = {};
        DWORD len = 256;
        const LSTATUS st = RegEnumKeyExW(users, i, sid, &len, nullptr, nullptr, nullptr, nullptr);
        if (st == ERROR_NO_MORE_ITEMS)
            break;
        if (st != ERROR_SUCCESS)
            continue;

        const std::wstring key(sid, len);
        if (key.empty() || _wcsicmp(key.c_str(), L".DEFAULT") == 0)
            continue;
        if (key.size() > 8 && _wcsicmp(key.c_str() + key.size() - 8, L"_Classes") == 0)
            continue;

        wchar_t localAppData[1024] = {};
        DWORD cb = sizeof(localAppData) - sizeof(wchar_t);
        const std::wstring volatileKey = key + L"\\Volatile Environment";
        const LSTATUS got = RegGetValueW(HKEY_USERS, volatileKey.c_str(), L"LOCALAPPDATA",
            RRF_RT_REG_SZ | RRF_RT_REG_EXPAND_SZ, nullptr, localAppData, &cb);
        if (got == ERROR_SUCCESS && cb > sizeof(wchar_t))
        {
            out.emplace_back(localAppData);
            continue;
        }

        // 兜底：ProfileList 里的 ProfileImagePath 拼 <profile>\AppData\Local
        wchar_t profile[1024] = {};
        cb = sizeof(profile) - sizeof(wchar_t);
        const std::wstring profileKey =
            L"SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\ProfileList\\" + key;
        if (RegGetValueW(HKEY_LOCAL_MACHINE, profileKey.c_str(), L"ProfileImagePath",
                RRF_RT_REG_SZ | RRF_RT_REG_EXPAND_SZ, nullptr, profile, &cb) == ERROR_SUCCESS &&
            cb > sizeof(wchar_t))
        {
            out.emplace_back(std::wstring(profile) + L"\\AppData\\Local");
        }
    }
    RegCloseKey(users);
}

// C:\Users\*（登录 hive 没加载时最后的用户目录兜底）
static void CollectUserProfileDirs(std::vector<std::wstring>& out)
{
    wchar_t win[MAX_PATH] = {};
    if (!GetWindowsDirectoryW(win, MAX_PATH))
        return;
    const std::wstring usersRoot = std::wstring(win) + L"\\Users";

    WIN32_FIND_DATAW fd = {};
    HANDLE h = FindFirstFileW((usersRoot + L"\\*").c_str(), &fd);
    if (h == INVALID_HANDLE_VALUE)
        return;
    do
    {
        if (!(fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY))
            continue;
        if (fd.cFileName[0] == L'.')
            continue;
        out.push_back(usersRoot + L"\\" + fd.cFileName + L"\\AppData\\Local");
    } while (FindNextFileW(h, &fd));
    FindClose(h);
}

static bool LocateSettings(std::wstring& path)
{
    std::vector<std::wstring> candidates;

    const std::wstring overridePath = EnvValue(L"ABSENTIA_SETTINGS");
    if (!overridePath.empty())
        candidates.push_back(overridePath);

    const std::wstring localAppData = EnvValue(L"LOCALAPPDATA");
    if (!localAppData.empty())
        candidates.push_back(localAppData + L"\\Absentia\\settings.json");

    std::vector<std::wstring> dirs;
    CollectActiveUserLocalAppData(dirs);
    CollectUserProfileDirs(dirs);
    for (const auto& dir : dirs)
    {
        if (!dir.empty())
            candidates.push_back(dir + L"\\Absentia\\settings.json");
    }

    std::wstring programData = EnvValue(L"PROGRAMDATA");
    if (programData.empty())
        programData = L"C:\\ProgramData";
    candidates.push_back(programData + L"\\Absentia\\settings.json");

    for (const auto& candidate : candidates)
    {
        if (FileExistsW(candidate.c_str()))
        {
            path = candidate;
            return true;
        }
    }
    return false;
}

static LockLayout g_layout;
static bool g_layoutReady = false;

static void LoadLayout()
{
    g_layoutReady = true;

    std::wstring path;
    if (LocateSettings(path))
    {
        std::string bytes;
        if (ReadFileBytes(path, bytes))
        {
            LockLayout parsed;
            std::wstring err;
            if (ParseLayout(bytes, parsed, err))
            {
                parsed.path = path;
                parsed.stamp = FileStamp(path);
                g_layout = parsed;

                Log("layout: %ls -> canvas %.0fx%.0f, %d components, escapeHint=%ls",
                    path.c_str(), g_layout.canvasWidth, g_layout.canvasHeight,
                    (int)g_layout.components.size(), g_layout.escapeHint.c_str());
                for (size_t i = 0; i < g_layout.components.size(); ++i)
                {
                    const LayoutComponent& c = g_layout.components[i];
                    Log("layout:  [%d] kind=%d x=%.1f y=%.1f w=%.1f h=%.1f font=%.1f face=%ls visible=%d",
                        (int)i, c.kind, c.x, c.y, c.width, c.height, c.fontSize,
                        c.fontFamily.c_str(), (int)c.visible);
                }
                return;
            }
            Log("layout: parse failed (%ls): %ls", path.c_str(), err.c_str());
        }
        else
        {
            Log("layout: cannot read %ls (err=%lu)", path.c_str(), GetLastError());
        }
    }
    else
    {
        Log("layout: no settings.json found, using built-in default layout");
    }

    g_layout = DefaultLayout();
    ClearFontCache();
}

static const LockLayout& GetLayout()
{
    if (!g_layoutReady)
        LoadLayout();
    return g_layout;
}

// 配置改了就下次重画时生效（编辑器保存 settings.json 后不用重启 overlay）。
// 返回 true 表示布局确实被重载了，调用方需要重绘。
static bool MaybeReloadLayout()
{
    static ULONGLONG lastCheck = 0;
    const ULONGLONG now = GetTickCount64();
    if (lastCheck != 0 && now - lastCheck < 3000)
        return false;
    lastCheck = now;

    if (!g_layoutReady)
    {
        LoadLayout();
        return true;
    }

    std::wstring path;
    const bool found = LocateSettings(path);
    if (!found && g_layout.path.empty())
        return false;   // 本来就用内置默认，且仍然没有配置文件

    if (found && _wcsicmp(path.c_str(), g_layout.path.c_str()) == 0)
    {
        const FILETIME stamp = FileStamp(path);
        if (CompareFileTime(&stamp, &g_layout.stamp) == 0)
            return false;
    }

    ClearFontCache();
    LoadLayout();
    return true;
}

// ---- 绘制 ---------------------------------------------------------------

static std::wstring ComponentText(const LayoutComponent& c, const SYSTEMTIME& st,
    bool present, bool absent)
{
    switch (c.kind)
    {
    case CK_Brand:
        return L"ABSENTIA";

    case CK_Clock:
        return FormatDateTime(c.format.empty() ? std::wstring(L"HH:mm") : c.format, st);

    case CK_Date:
        return FormatDateTime(c.format.empty() ? std::wstring(L"yyyy年M月d日 dddd") : c.format, st);

    case CK_Status:
        if (present) return L"检测到主人";
        if (absent) return L"主人不在";
        return L"正在等待状态";

    case CK_Subtitle:
    {
        wchar_t buf[256] = {};
        if (present)
            swprintf_s(buf, L"相似度 %.3f · 正在验证", g_sim);
        else if (absent)
            wcscpy_s(buf, L"检测到人脸后自动恢复");
        else
            wcscpy_s(buf, L"supervisor 未连接");
        return std::wstring(buf);
    }

    case CK_ModeLabel:
        return L"Winlogon overlay";

    case CK_Text:
        return c.text;

    default:
        return std::wstring();
    }
}

// 单行文字：按 align 在 [x, x+boxW) 里定位。不用 DrawTextW 是因为 Canvas 里的 TextBlock 不裁剪，
// 文本超宽时 WPF 会溢出显示，DrawTextW 会把它裁掉。
static void TextLine(HDC dc, const std::wstring& text, int x, int y, int boxW, int align)
{
    if (text.empty())
        return;

    SIZE size = {};
    if (!GetTextExtentPoint32W(dc, text.c_str(), (int)text.size(), &size))
        return;

    int dx = x;
    if (align == 1)
        dx = x + (boxW - size.cx) / 2;
    else if (align == 2)
        dx = x + boxW - size.cx;

    TextOutW(dc, dx, y, text.c_str(), (int)text.size());
}

// 提示卡片：圆角矩形 + 三行文字（标题 / 按键序列 / 脚注），三行都不带括号
static void PaintHintCard(HDC dc, const LayoutComponent& c, int x, int y, int w, int h, double scale)
{
    if (w <= 0 || h <= 0)
        return;

    const int radius = (int)lround(HINT_RADIUS * scale);

    // WPF 的 Border 会把超出卡片的内容裁掉（内层 TextBlock 只拿到卡片内宽），GDI 默认不裁，
    // 所以这里 SaveDC + 裁剪到卡片内框，画完 RestoreDC；对象要先 RestoreDC 取消选中再删。
    const int saved = SaveDC(dc);
    IntersectClipRect(dc, x + 1, y + 1, x + w - 1, y + h - 1);

    const HBRUSH fill = CreateSolidBrush(CARD_BG);
    const HPEN pen = CreatePen(PS_SOLID, 1, BlendOnBg(CARD_LINE_ARGB, OVERLAY_BG));
    SelectObject(dc, fill);
    SelectObject(dc, pen);
    RoundRect(dc, x, y, x + w, y + h, radius * 2, radius * 2);

    const int padX = (int)lround(HINT_PAD_X * scale);
    const int padY = (int)lround(HINT_PAD_Y * scale);
    const int textWidth = w - padX * 2;
    const COLORREF baseColor = c.hasColor ? c.color : BlendOnBg(MUTED_ARGB, OVERLAY_BG);
    const COLORREF accent = BlendOnBg(ACCENT_ARGB, OVERLAY_BG);

    int tx = x + padX;
    int ty = y + padY;

    // 第一行：标题（SemiBold，组件字号）
    HFONT titleFont = GetFont(c.fontFamily, -(int)lround(c.fontSize * scale), FW_SEMIBOLD);
    SelectObject(dc, titleFont);
    SetTextColor(dc, baseColor);
    TextLine(dc, L"无法恢复？", tx, ty, textWidth, 0);
    ty += FontLineHeight(dc, titleFont) + (int)lround(HINT_TITLE_GAP * scale);

    // 第二行（高亮）：逃生按键序列，字号比正文大 2.5
    HFONT keyFont = GetFont(c.fontFamily, -(int)lround((c.fontSize + HINT_KEY_FONT_DELTA) * scale), FW_SEMIBOLD);
    SelectObject(dc, keyFont);
    SetTextColor(dc, accent);
    TextLine(dc, GetLayout().escapeHint, tx, ty, textWidth, 0);
    ty += FontLineHeight(dc, keyFont) + (int)lround(HINT_FOOTNOTE_GAP * scale);

    // 第三行：兜底手段，字号比正文小 0.5
    HFONT footFont = GetFont(c.fontFamily, -(int)lround((c.fontSize + HINT_FOOT_FONT_DELTA) * scale), FW_NORMAL);
    SelectObject(dc, footFont);
    SetTextColor(dc, baseColor);
    TextLine(dc, L"或 Ctrl+Alt+Del 后用系统密码解锁", tx, ty, textWidth, 0);

    if (saved)
        RestoreDC(dc, saved);
    DeleteObject(fill);
    DeleteObject(pen);
}

static void PaintFrame(HDC dc, const RECT& rc)
{
    const LockLayout& layout = GetLayout();

    HBRUSH background = CreateSolidBrush(OVERLAY_BG);
    FillRect(dc, &rc, background);
    DeleteObject(background);
    SetBkMode(dc, TRANSPARENT);

    // 设计稿坐标 → 实际屏幕：等比缩放（min）再居中，等价于 WPF Viewbox Uniform
    const double screenW = (double)(rc.right - rc.left);
    const double screenH = (double)(rc.bottom - rc.top);
    const double canvasW = layout.canvasWidth > 1.0 ? layout.canvasWidth : 3413.0;
    const double canvasH = layout.canvasHeight > 1.0 ? layout.canvasHeight : 1440.0;
    double scale = 1.0;
    if (screenW > 0.0 && screenH > 0.0)
        scale = (std::min)(screenW / canvasW, screenH / canvasH);
    if (!(scale > 0.0001))
        scale = 1.0;
    const double offsetX = (screenW - canvasW * scale) * 0.5;
    const double offsetY = (screenH - canvasH * scale) * 0.5;

    const bool present = strcmp(g_state, "present") == 0;
    const bool absent = strcmp(g_state, "absent") == 0;

    SYSTEMTIME st;
    GetLocalTime(&st);

    for (const auto& c : layout.components)
    {
        if (!c.visible)
            continue;

        const int px = (int)lround(offsetX + c.x * scale);
        const int py = (int)lround(offsetY + c.y * scale);
        const int pw = (int)lround(c.width * scale);
        const int ph = (int)lround(c.height * scale);
        if (pw < 0)
            continue;

        if (c.kind == CK_Hint)
        {
            PaintHintCard(dc, c, px, py, pw, ph, scale);
            continue;
        }

        const std::wstring text = ComponentText(c, st, present, absent);
        if (text.empty())
            continue;

        // 字重与 WPF 的 ComponentKindFontWeightConverter 一致：Clock / Status 是 Light
        const int weight = (c.kind == CK_Clock || c.kind == CK_Status) ? FW_LIGHT : FW_NORMAL;
        HFONT font = GetFont(c.fontFamily, -(int)lround(c.fontSize * scale), weight);
        HGDIOBJ oldFont = SelectObject(dc, font);
        SetTextColor(dc, c.hasColor ? c.color : BlendOnBg(FG_ARGB, OVERLAY_BG));
        TextLine(dc, text, px, py, pw, c.align);
        SelectObject(dc, oldFont);
    }
}

static bool SaveWindowBmp(HWND hwnd, const wchar_t* path)
{
    RECT rc;
    if (!GetWindowRect(hwnd, &rc)) return false;
    const int w = rc.right - rc.left, h = rc.bottom - rc.top;
    if (w <= 0 || h <= 0) return false;

    HDC screen = GetDC(NULL);
    HDC mem = CreateCompatibleDC(screen);
    HBITMAP bmp = CreateCompatibleBitmap(screen, w, h);
    HGDIOBJ old = SelectObject(mem, bmp);
    PrintWindow(hwnd, mem, PW_RENDERFULLCONTENT);

    BITMAPFILEHEADER bfh = {};
    BITMAPINFOHEADER bih = {};
    bih.biSize = sizeof(bih);
    bih.biWidth = w; bih.biHeight = h; bih.biPlanes = 1; bih.biBitCount = 32; bih.biCompression = BI_RGB;
    const DWORD size = (DWORD)w * h * 4;
    bfh.bfType = 0x4D42;
    bfh.bfOffBits = sizeof(bfh) + sizeof(bih);
    bfh.bfSize = bfh.bfOffBits + size;

    std::vector<BYTE> bits(size);
    GetDIBits(mem, bmp, 0, h, bits.data(), (BITMAPINFO*)&bih, DIB_RGB_COLORS);

    FILE* f = nullptr;
    _wfopen_s(&f, path, L"wb");
    if (f)
    {
        fwrite(&bfh, 1, sizeof(bfh), f);
        fwrite(&bih, 1, sizeof(bih), f);
        fwrite(bits.data(), 1, size, f);
        fclose(f);
    }

    SelectObject(mem, old);
    DeleteObject(bmp); DeleteDC(mem); ReleaseDC(NULL, screen);
    return true;
}

// LogonUI 把壁纸/第一屏/凭据界面全画在同一个窗口（类名 "LogonUI Logon Window"）里，
// 没有可单独隐藏的子层。所以 overlay 显示时直接把 LogonUI 主窗口藏起来，
// 用户按 escape 退出 overlay 时再恢复它（否则就没人能看到登录界面了）。
static HWND g_logonUiHwnd = nullptr;

static void HideLogonUI()
{
    // 注意：不能 ShowWindow(SW_HIDE)——系统会立刻把它重新显示出来。
    // 正确做法是把它压到 overlay 之后（z-order 更低），这样既不会触发系统重建，
    // overlay 也稳定在上面。
    EnumWindows([](HWND h, LPARAM lParam) -> BOOL
    {
        const HWND overlay = (HWND)lParam;

        if (!IsWindowVisible(h))
            return TRUE;

        wchar_t cls[256] = {};
        if (GetClassNameW(h, cls, 256) <= 0)
            return TRUE;

        if (_wcsicmp(cls, L"LogonUI Logon Window") == 0)
        {
            g_logonUiHwnd = h;
            SetWindowPos(h, overlay, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            Log("pushed LogonUI below overlay hwnd=%p", h);
        }
        return TRUE;
    }, (LPARAM)g_hwnd);
}

static void RestoreLogonUI()
{
    if (g_logonUiHwnd && IsWindow(g_logonUiHwnd))
    {
        ShowWindow(g_logonUiHwnd, SW_SHOW);
        Log("restored LogonUI hwnd=%p", g_logonUiHwnd);
    }
}

static LRESULT CALLBACK WndProc(HWND h, UINT m, WPARAM w, LPARAM l)
{
    if (m == WM_DESTROY) { PostQuitMessage(0); return 0; }
    if (m == WM_TIMER) { InvalidateRect(h, nullptr, FALSE); return 0; }

    // 不擦背景：整窗都是我们自己画的，让系统擦会多一次填充、放大闪烁
    if (m == WM_ERASEBKGND)
        return 1;

    if (m == WM_PAINT)
    {
        PAINTSTRUCT ps;
        HDC dc = BeginPaint(h, &ps);
        RECT rc;
        GetClientRect(h, &rc);

        // 双缓冲：先整帧画到内存位图，再一次性 BitBlt 到窗口。
        // 直接往窗口 DC 逐元素画时，用户能看到中间状态（背景已刷、文字还没跟上），就是那层轻微闪烁。
        HDC mem = CreateCompatibleDC(dc);
        HBITMAP bmp = CreateCompatibleBitmap(dc, rc.right, rc.bottom);
        if (mem && bmp)
        {
            const HGDIOBJ old = SelectObject(mem, bmp);
            PaintFrame(mem, rc);
            BitBlt(dc, 0, 0, rc.right, rc.bottom, mem, 0, 0, SRCCOPY);
            SelectObject(mem, old);
            DeleteObject(bmp);
            DeleteDC(mem);
        }
        else
        {
            // 内存 DC 创建失败时退回直绘，至少还能显示
            if (bmp) DeleteObject(bmp);
            if (mem) DeleteDC(mem);
            PaintFrame(dc, rc);
        }

        EndPaint(h, &ps);
        return 0;
    }

    return DefWindowProc(h, m, w, l);
}

// 让 GDI 直接画在物理像素上。不声明 DPI 感知时，系统按缩放比把整个窗口位图拖大，
// 文字会发虚；而且 GetSystemMetrics 返回的是虚拟分辨率，设计稿坐标的换算会多绕一层。
// 这里动态加载（老系统没有就保持原行为，不影响启动）。
static void EnableDpiAwareness()
{
    typedef BOOL(WINAPI* SetProcessDpiAwarenessContextFn)(void*);

    HMODULE user32 = GetModuleHandleW(L"user32.dll");
    if (user32)
    {
        auto setContext =
            (SetProcessDpiAwarenessContextFn)GetProcAddress(user32, "SetProcessDpiAwarenessContext");
        if (setContext)
        {
            // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 == (DPI_AWARENESS_CONTEXT)-4
            if (setContext((void*)(INT_PTR)-4))
                return;
        }
        auto setAware = (BOOL(WINAPI*)())GetProcAddress(user32, "SetProcessDPIAware");
        if (setAware && setAware())
            return;
    }
    Log("dpi awareness: not enabled, metrics stay virtualized");
}

int WINAPI wWinMain(HINSTANCE hInst, HINSTANCE, LPWSTR, int)
{
    EnableDpiAwareness();
    Log("overlay demo start");
    // 注意：Winlogon 是安全桌面，SwitchDesktop 会被系统拒绝（183），
    // 所以 overlay 必须留在 Winlogon 桌面上，靠抢前台与 z-order 对抗 LogonUI。
    const bool onLockDesktop = false;
    HDESK desk = GetThreadDesktop(GetCurrentThreadId());
    wchar_t deskName[256] = {};
    DWORD needed = 0;
    if (desk) GetUserObjectInformationW(desk, UOI_NAME, deskName, sizeof(deskName), &needed);
    Log("desktop=%ls", deskName);

    WNDCLASSEXW wc = { sizeof(wc) };
    wc.lpfnWndProc = WndProc;
    wc.hInstance = hInst;
    wc.hCursor = LoadCursor(nullptr, IDC_ARROW);
    wc.lpszClassName = L"AbsentiaOverlayDemo";
    RegisterClassExW(&wc);

    const int w = GetSystemMetrics(SM_CXSCREEN);
    const int h = GetSystemMetrics(SM_CYSCREEN);
    HWND hwnd = CreateWindowExW(WS_EX_TOPMOST | WS_EX_TOOLWINDOW,
        L"AbsentiaOverlayDemo", L"Absentia",
        WS_POPUP, 0, 0, w, h, nullptr, nullptr, hInst, nullptr);
    if (!hwnd) { Log("CreateWindowEx failed %lu", GetLastError()); return 1; }
    g_hwnd = hwnd;
    Log("window created visible=%d %dx%d", (int)IsWindowVisible(hwnd), w, h);

    // LogonUI 同样是 Topmost：只靠 WS_EX_TOPMOST 创建顺序压不住它，
    // 必须显式 SetWindowPos + 抢前台，否则要用户点一下屏幕才会浮上来。
    PokeLogonUI();
    HideLogonUI();
    SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, w, h, SWP_SHOWWINDOW | SWP_NOACTIVATE);
    ShowWindow(hwnd, SW_SHOW);
    ForceForeground(hwnd);

    SetTimer(hwnd, 1, 1000, nullptr);
    UpdateWindow(hwnd);

    HHOOK hook = SetWindowsHookExW(WH_KEYBOARD_LL, LowLevelKeyboardProc, GetModuleHandleW(nullptr), 0);
    Log("keyboard hook installed=%d", hook != nullptr);

    // 常驻：每 250ms 刷新状态，每 5 秒截一张图
    const ULONGLONG start = GetTickCount64();
    int shotIndex = 0;
    while (true)
    {
        RefreshState();
        // 只在布局配置真的变了才主动重绘；时钟与状态刷新的显示由 WM_TIMER（每秒）驱动。
        // 之前无条件每 250ms 重绘一次，整窗反复重画，看起来就是闪烁。
        if (MaybeReloadLayout())
        {
            InvalidateRect(hwnd, nullptr, FALSE);
            UpdateWindow(hwnd);
        }

        // LogonUI 会在我们不注意时把自己重新显示出来（系统会重建它），
        // 所以每轮都检查一次：只要它可见就藏掉，同时把 overlay 顶回最前。
        static ULONGLONG lastRaise = 0;
        const ULONGLONG nowTick = GetTickCount64();
        if (nowTick - lastRaise > 500)
        {
            lastRaise = nowTick;

            // 重新枚举：LogonUI 被系统重建过，重新把它压到下面
            HideLogonUI();

            SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
            ForceForeground(hwnd);
        }

        const int elapsed = (int)(GetTickCount64() - start);
        if (elapsed >= shotIndex * 5000 + 1000 && shotIndex < 3)
        {
            wchar_t path[256];
            swprintf_s(path, L"C:\\ProgramData\\Absentia\\live-%d.bmp", shotIndex + 1);
            SaveWindowBmp(hwnd, path);
            Log("shot %d at %dms state=%hs", shotIndex + 1, elapsed, g_state);
            shotIndex++;
        }

        MSG msg;
        while (PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE))
        {
            if (msg.message == WM_CLOSE || msg.message == WM_QUIT)
            {
                Log("exit requested");
                RestoreLogonUI();
                if (onLockDesktop) LeaveLockDesktop();
                if (hook) UnhookWindowsHookEx(hook);
                DestroyWindow(hwnd);
                return 0;
            }
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
        Sleep(250);
    }

    Log("overlay demo exit");
    DestroyWindow(hwnd);
    return 0;
}
