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
// GDI+ 只用来画 Hint 卡片的抗锯齿圆角（Gdiplus::GraphicsPath + SmoothingModeAntiAlias）。
// 它是 Windows 自带组件，静态链 gdiplus.lib 即可，没有额外的运行时依赖。
// 必须排在 windows.h 之后。
#include <gdiplus.h>
#include <cstdio>
#include <cstring>
#include <cstdarg>
#include <cmath>
#include <cstdlib>
#include <string>
#include <vector>
#include "../third_party/nlohmann/json.hpp"
#include "WeFrameShared.h"

// 在场状态管道：默认 \\.\pipe\AbsentiaState，测试实例可用 ABSENTIA_STATE_PIPE 覆盖
// （与 WeFrameShared.h 的 weframe::StatePipePath() 同一套规则，方便自检时避开真服务）。
static const std::wstring g_statePipePath = weframe::StatePipePath();

static void Log(const char* fmt, ...);

// ---- GDI+ 生命周期 ---------------------------------------------------------
// GDI 的 RoundRect 是整数像素填充，圆角处没有任何覆盖率混合，四个角只能是台阶；
// GDI+ 的路径渲染自带覆盖率抗锯齿，正好用来做「WPF Border CornerRadius」那种圆角。
static ULONG_PTR g_gdiplusToken = 0;
static bool g_gdiplusReady = false;

static bool InitGdiplus()
{
    Gdiplus::GdiplusStartupInput input;
    input.GdiplusVersion = 1;
    input.DebugEventCallback = nullptr;
    input.SuppressBackgroundThread = FALSE;
    input.SuppressExternalCodecs = TRUE;   // 只画矢量形状，不需要图像编解码器
    g_gdiplusReady =
        Gdiplus::GdiplusStartup(&g_gdiplusToken, &input, nullptr) == Gdiplus::Ok;
    return g_gdiplusReady;
}

// 接管进程生命周期：wWinMain 里有多条 return，靠析构保证 GdiplusShutdown 一定被调用
struct GdiplusLifetime
{
    bool ready = false;

    GdiplusLifetime() { ready = InitGdiplus(); }

    ~GdiplusLifetime()
    {
        if (ready && g_gdiplusToken)
            Gdiplus::GdiplusShutdown(g_gdiplusToken);
        g_gdiplusReady = false;
    }
};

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
    // 默认写到 ProgramData（SYSTEM 跑的时候自然可写）；普通用户跑探针时那个文件可能只允许
    // SYSTEM 追加，所以给一个环境变量覆盖口子（tools/verify-weframe.ps1 用它把日志收到临时目录）。
    static const std::wstring logPath = []()
    {
        wchar_t buf[1024] = {};
        const DWORD n = GetEnvironmentVariableW(L"ABSENTIA_OVERLAY_LOG", buf, 1024);
        if (n > 0 && n < 1024)
            return std::wstring(buf, n);
        return std::wstring(L"C:\\ProgramData\\Absentia\\overlay.log");
    }();

    FILE* f = nullptr;
    if (_wfopen_s(&f, logPath.c_str(), L"a") != 0 || !f) return;
    SYSTEMTIME st; GetLocalTime(&st);
    fprintf(f, "%04d-%02d-%02d %02d:%02d:%02d ", st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond);
    va_list a; va_start(a, fmt); vfprintf(f, fmt, a); va_end(a);
    fputc('\n', f); fclose(f);
}

// 命名管道是主循环里唯一会阻塞的调用：服务端在、但暂时不回话时，同步 ReadFile 会一直等下去。
// 一旦卡在这里，整个进程中唯一的信息泵停摆——键盘钩子的低级回调要经本线程的消息队列派发，
// WM_PAINT 也不会被处理，秒刷新自然跟着停。所以这里改成 overlapped + 短超时（上限 50ms）。
//
// 两个超时点：
//   * 连接：管道实例全忙时 CreateFileW 返回 ERROR_PIPE_BUSY，用 WaitNamedPipeW 限住这段等待；
//   * 读写：WaitForSingleObject(hEvent, 50)，超时立刻 CancelIoEx 放弃，本轮按 offline 处理。
// 读/写都完成后逾时也未完成时，会先 CancelIoEx 再关句柄，避免关句柄时顺手把挂起的 IO 卡住。
static const DWORD PIPE_IO_TIMEOUT_MS = 50;
static const DWORD PIPE_CONNECT_TIMEOUT_MS = 30;

static HANDLE OpenStatePipe()
{
    const ULONGLONG deadline = GetTickCount64() + PIPE_CONNECT_TIMEOUT_MS;
    for (;;)
    {
        HANDLE pipe = CreateFileW(g_statePipePath.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr,
            OPEN_EXISTING, FILE_FLAG_OVERLAPPED, nullptr);
        if (pipe != INVALID_HANDLE_VALUE)
            return pipe;

        if (GetLastError() != ERROR_PIPE_BUSY)
            return INVALID_HANDLE_VALUE;   // 服务端根本没起（或没权限），不必等

        const ULONGLONG now = GetTickCount64();
        if (now >= deadline)
            return INVALID_HANDLE_VALUE;
        if (!WaitNamedPipeW(g_statePipePath.c_str(), (DWORD)(deadline - now)))
            return INVALID_HANDLE_VALUE;
    }
}

// overlapped 版本的「同步」WriteFile：最多等 timeoutMs，超时 / 失败都返回 false
static bool PipeWrite(HANDLE pipe, HANDLE evt, const void* data, DWORD bytes, DWORD timeoutMs)
{
    OVERLAPPED ov = {};
    ov.hEvent = evt;
    ResetEvent(evt);

    DWORD done = 0;
    if (WriteFile(pipe, data, bytes, &done, &ov))
        return true;
    if (GetLastError() != ERROR_IO_PENDING)
        return false;
    if (WaitForSingleObject(evt, timeoutMs) != WAIT_OBJECT_0)
        return false;
    return GetOverlappedResult(pipe, &ov, &done, FALSE) != FALSE;
}

static bool PipeRead(HANDLE pipe, HANDLE evt, void* data, DWORD bytes, DWORD* got, DWORD timeoutMs)
{
    OVERLAPPED ov = {};
    ov.hEvent = evt;
    ResetEvent(evt);

    DWORD done = 0;
    if (ReadFile(pipe, data, bytes, &done, &ov))
    {
        *got = done;
        return true;
    }
    if (GetLastError() != ERROR_IO_PENDING)
        return false;
    if (WaitForSingleObject(evt, timeoutMs) != WAIT_OBJECT_0)
        return false;
    if (!GetOverlappedResult(pipe, &ov, &done, FALSE))
        return false;
    *got = done;
    return true;
}

static std::string QuerySupervisor()
{
    std::string reply = "offline";

    HANDLE pipe = OpenStatePipe();
    if (pipe == INVALID_HANDLE_VALUE)
        return reply;

    HANDLE evt = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (!evt)
    {
        CloseHandle(pipe);
        return reply;
    }

    const char* req = "QUERY\n";
    char buf[256] = {};
    DWORD got = 0;

    // 先写后读；写失败也要继续读（服务端可能已经在我们写之前就写好了回复）
    if (!PipeWrite(pipe, evt, req, (DWORD)strlen(req), PIPE_IO_TIMEOUT_MS))
        CancelIoEx(pipe, nullptr);
    if (PipeRead(pipe, evt, buf, sizeof(buf) - 1, &got, PIPE_IO_TIMEOUT_MS) && got > 0)
        reply.assign(buf, got);

    // 统一收尾：取消所有仍未完成的 IO，再关句柄
    CancelIoEx(pipe, nullptr);
    CloseHandle(evt);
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
    CK_Background,   // 背景：不参与 z-order，永远先画、铺满整窗（见 PaintBackground）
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

    // ---- 背景专用（只有 kind == CK_Background 使用；其余 kind 忽略）----
    int backgroundMode = 0;                 // 0=none 1=color 2=image 3=wallpaperEngine
    bool hasBackgroundColor = false;
    COLORREF backgroundColor = RGB(0x0B, 0x0D, 0x10);
    std::wstring backgroundImagePath;
    double backgroundOpacity = 1.0;
    double backgroundBlur = 0.0;            // 只有 WPF 实现了模糊；C++ 侧保留字段不使用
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

// 背景来源取值（与 C# 的 BackgroundMode 对齐）
static const int BGK_None = 0;
static const int BGK_Color = 1;
static const int BGK_Image = 2;
static const int BGK_WallpaperEngine = 3;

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

// 格式串里是否用到了亚秒（f / ff / fff / ffff / fffff / fffffff）：
// 引号 '...' / "..." 里的字面量与反斜杠转义不算。只有真的用到了才需要提高刷新频率。
static bool FormatHasFractionalSeconds(const std::wstring& format)
{
    const size_t n = format.size();
    for (size_t i = 0; i < n;)
    {
        const wchar_t c = format[i];
        if (c == L'\'' || c == L'"')
        {
            const wchar_t quote = c;
            ++i;
            while (i < n && format[i] != quote)
                ++i;
            if (i < n)
                ++i;
            continue;
        }
        if (c == L'\\' && i + 1 < n)
        {
            i += 2;
            continue;
        }
        if (c == L'f')
            return true;
        ++i;
    }
    return false;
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
    if (kind == "background") return CK_Background;
    return CK_Text;
}

// 背景来源，取值与 C# 的 BackgroundModeJsonConverter 一一对应（大小写 / 下划线不敏感，未知值按 none）
static int ParseBackgroundMode(const std::string& text)
{
    std::string mode;
    for (char ch : text)
    {
        if (ch == '_' || ch == '-' || ch == ' ' || ch == '\t')
            continue;
        mode.push_back((char)tolower((unsigned char)ch));
    }
    if (mode == "color" || mode == "colour" || mode == "solid") return BGK_Color;
    if (mode == "image" || mode == "picture" || mode == "file") return BGK_Image;
    if (mode == "wallpaperengine" || mode == "wallpaper" || mode == "we") return BGK_WallpaperEngine;
    return BGK_None;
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
static void ReleaseBackgroundImage();   // 定义在 PaintFrame 之前（背景绘制那一节）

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

            // 背景专用字段（旧配置没有这些键 → 保持默认 none，行为与加背景之前一致）
            const std::string bgMode = JStr(jc, "backgroundMode");
            if (!bgMode.empty())
                c.backgroundMode = ParseBackgroundMode(bgMode);

            // ParseHexColor 对 #AARRGGBB 会先按 OVERLAY_BG 混一次 alpha（与既有的文字颜色语义一致），
            // 背景自己的 opacity 由 backgroundOpacity 负责，两者不冲突。
            const std::string bgColor = JStr(jc, "backgroundColor");
            if (!bgColor.empty())
                c.hasBackgroundColor = ParseHexColor(bgColor, c.backgroundColor);

            c.backgroundImagePath = Utf8ToWide(JStr(jc, "backgroundImagePath"));
            c.backgroundOpacity = JNum(jc, "backgroundOpacity", 1.0);
            if (!(c.backgroundOpacity >= 0.0))
                c.backgroundOpacity = 0.0;   // NaN 保护
            if (c.backgroundOpacity > 1.0)
                c.backgroundOpacity = 1.0;
            c.backgroundBlur = JNum(jc, "backgroundBlur", 0.0);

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

    // 配置换了就丢掉旧的背景图缓存（路径 / 修改时间都会变，留着只会占内存）
    ReleaseBackgroundImage();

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

                    if (c.kind == CK_Background)
                    {
                        Log("layout:       background mode=%d opacity=%.2f blur=%.2f（blur 仅 WPF） image=%ls",
                            c.backgroundMode, c.backgroundOpacity, c.backgroundBlur,
                            c.backgroundImagePath.c_str());
                    }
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

// ---- 时钟节拍 ------------------------------------------------------------
// 秒刷新不再由 WM_TIMER 触发：WM_TIMER 是低优先级消息，系统会把积压的同类定时器消息合并，
// 主循环里只要有一次阻塞（管道读超时、布局重载），消息泵就停住，恢复后那些被合并掉的
// 定时器消息表现为「停 2~3 秒再连跳 2~3 秒」。现在改成主循环自己按 GetLocalTime 判断。

// 「显示内容真正依赖的时间」的签名：时分秒（亚秒格式再并上毫秒）。
// 只有签名变了才重画，所以秒刷新严格是每来一个新秒一次，不会多画也不会漏。
static unsigned long long TimeSignature(const SYSTEMTIME& st, bool subSecond)
{
    unsigned long long key =
        (unsigned long long)st.wHour * 3600ull +
        (unsigned long long)st.wMinute * 60ull +
        (unsigned long long)st.wSecond;
    if (subSecond)
        key = key * 1000ull + (unsigned long long)st.wMilliseconds;
    return key;
}

// 布局里是否有可见的 Clock / Date 组件用了亚秒格式：有就按 ~60Hz 刷新，没有就按秒节拍。
static bool LayoutUsesSubSecond()
{
    for (const auto& c : GetLayout().components)
    {
        if (!c.visible)
            continue;
        if (c.kind != CK_Clock && c.kind != CK_Date)
            continue;
        if (FormatHasFractionalSeconds(c.format))
            return true;
    }
    return false;
}

// QPC 毫秒（自进程启动以来的绝对值没意义，这里只用差值）。
// GetTickCount64 的分辨率约等于系统定时器粒度（15.6ms），量「秒间隔」会自带量化误差，
// 所以验收日志用 QPC 计时。
static double QpcNowMs()
{
    static LARGE_INTEGER freq = {};
    if (freq.QuadPart == 0)
        QueryPerformanceFrequency(&freq);

    LARGE_INTEGER now = {};
    QueryPerformanceCounter(&now);
    if (freq.QuadPart == 0)
        return 0.0;
    return (double)now.QuadPart * 1000.0 / (double)freq.QuadPart;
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

// 一段圆角矩形的路径：四段 AddArc 拼起来，半径按像素取整，四角几何完全相同。
static void AddRoundRectPath(Gdiplus::GraphicsPath& path,
    float left, float top, float right, float bottom, float radius)
{
    float r = radius;
    const float halfW = (right - left) * 0.5f;
    const float halfH = (bottom - top) * 0.5f;
    if (r > halfW) r = halfW;
    if (r > halfH) r = halfH;
    if (r < 0.0f) r = 0.0f;

    const float d = r * 2.0f;
    path.AddArc(left, top, d, d, 180.0f, 90.0f);            // 左上
    path.AddArc(right - d, top, d, d, 270.0f, 90.0f);       // 右上
    path.AddArc(right - d, bottom - d, d, d, 0.0f, 90.0f);  // 右下
    path.AddArc(left, bottom - d, d, d, 90.0f, 90.0f);      // 左下
    path.CloseFigure();
}

// 卡片本体的圆角：GDI+ 路径 + 抗锯齿。
//
// 为什么不用 GDI 的 RoundRect：
//   * 它是整数像素填充，圆角弧线没有覆盖率混合，4 个角一律是台阶（1080p 下半径才 7px，锯齿非常显眼）；
//   * 它的椭圆参数是「宽高」，半径只能落在整数像素上，填充与描边各算一遍内切椭圆，视觉半径不均匀。
//
// GDI+ 这边与 WPF Border.CornerRadius 是同一套几何：四段 AddArc，SmoothingModeAntiAlias 负责
// 边缘覆盖率混合。实测两条要点（都在 Overlay.exe --render-hint 离屏自检里逐像素核对过）：
//   1. 填充用「不透明色」是精确的；GDI+ 对半透明色的抗锯齿会重复混合（1px 的 0x2A 白线会画成
//      两像素宽、亮度约 2 倍）。所以描边沿用原来的做法——先把 #2AFFFFFF 按背景混合成不透明色；
//   2. GDI+ 的坐标是「像素中心在整数上」，路径取 [x-0.5, x+w-0.5] 才正好覆盖像素列 x..x+w-1
//      （GDI 里 (x, x+w) 的语义），否则整张卡片会偏右/偏下一个像素。
// 1px 描边用「外框路径 - 内缩 1px 的内框路径」的奇偶填充环来做，而不是 Pen：
// Pen 的 1px 中轴落在像素边界上会被 AA 摊成两像素，环填充则严格只占最外一像素。
static bool PaintRoundedCardGdiplus(HDC dc, int x, int y, int w, int h, int radius)
{
    if (!g_gdiplusReady || w <= 1 || h <= 1 || radius <= 0)
        return false;

    Gdiplus::Graphics gfx(dc);
    if (gfx.GetLastStatus() != Gdiplus::Ok)
        return false;

    gfx.SetSmoothingMode(Gdiplus::SmoothingModeAntiAlias);
    gfx.SetCompositingMode(Gdiplus::CompositingModeSourceOver);
    gfx.SetCompositingQuality(Gdiplus::CompositingQualityHighQuality);
    gfx.SetPixelOffsetMode(Gdiplus::PixelOffsetModeNone);

    // 覆盖像素列 x..x+w-1、行 y..y+h-1（与 GDI 的 (x, y, x+w, y+h) 完全一致）
    const float left = (float)x - 0.5f;
    const float top = (float)y - 0.5f;
    const float right = (float)(x + w) - 0.5f;
    const float bottom = (float)(y + h) - 0.5f;

    Gdiplus::GraphicsPath body;
    AddRoundRectPath(body, left, top, right, bottom, (float)radius);
    if (body.GetLastStatus() != Gdiplus::Ok)
        return false;

    const Gdiplus::SolidBrush fill(Gdiplus::Color(255,
        (BYTE)GetRValue(CARD_BG),
        (BYTE)GetGValue(CARD_BG),
        (BYTE)GetBValue(CARD_BG)));
    if (gfx.FillPath(&fill, &body) != Gdiplus::Ok)
        return false;

    // 描边：0x2AFFFFFF 与旧 GDI 代码一样先按背景混合（见上面第 1 点），再作为不透明 1px 环填充。
    // 环的内框半径取 radius-1，保证四周环宽一致（WPF 的 BorderThickness=1 也是这个效果）。
    Gdiplus::GraphicsPath inner;
    AddRoundRectPath(inner, left + 1.0f, top + 1.0f, right - 1.0f, bottom - 1.0f,
        (float)radius - 1.0f);

    Gdiplus::GraphicsPath ring(Gdiplus::FillModeAlternate);
    ring.AddPath(&body, FALSE);
    ring.AddPath(&inner, FALSE);

    const COLORREF line = BlendOnBg(CARD_LINE_ARGB, OVERLAY_BG);
    const Gdiplus::SolidBrush ringBrush(Gdiplus::Color(255,
        (BYTE)GetRValue(line), (BYTE)GetGValue(line), (BYTE)GetBValue(line)));
    gfx.FillPath(&ringBrush, &ring);
    gfx.Flush();   // 必须在交回 GDI（TextOut）之前把 GDI+ 缓冲冲掉
    return true;
}

// 提示卡片：圆角矩形 + 三行文字（标题 / 按键序列 / 脚注），三行都不带括号
static void PaintHintCard(HDC dc, const LayoutComponent& c, int x, int y, int w, int h, double scale)
{
    if (w <= 0 || h <= 0)
        return;

    const int radius = (int)lround(HINT_RADIUS * scale);

    // 单独取证（相机）：先画卡片本体，不要裁剪。
    // 原来 SaveDC + IntersectClipRect(x+1, y+1, ...) 把 RoundRect 也一起裁了，
    // 描边最外一像素被切掉半圈，四角看起来更不齐。
    if (!PaintRoundedCardGdiplus(dc, x, y, w, h, radius))
    {
        // GDI+ 不可用（极端情况）时的退化路径：保持原来的整数像素 RoundRect。
        // 注意先取回旧对象再删，别把新画刷/画笔留在 DC 里当悬垂句柄。
        const HBRUSH fill = CreateSolidBrush(CARD_BG);
        const HPEN pen = CreatePen(PS_SOLID, 1, BlendOnBg(CARD_LINE_ARGB, OVERLAY_BG));
        const HGDIOBJ oldBrush = SelectObject(dc, fill);
        const HGDIOBJ oldPen = SelectObject(dc, pen);
        RoundRect(dc, x, y, x + w, y + h, radius * 2, radius * 2);
        SelectObject(dc, oldBrush);
        SelectObject(dc, oldPen);
        DeleteObject(fill);
        DeleteObject(pen);
    }

    // WPF 的 Border 会把超出卡片的内容裁掉（内层 TextBlock 只拿到卡片内宽），GDI 默认不裁，
    // 所以文字部分 SaveDC + 裁剪到卡片内框，画完 RestoreDC。
    const int saved = SaveDC(dc);
    IntersectClipRect(dc, x + 1, y + 1, x + w - 1, y + h - 1);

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
}

// ---- 离屏自检 ------------------------------------------------------------
// Overlay.exe --render-hint <输出.bmp> <缩放>
//
// 锁屏 overlay 只能在 Winlogon 安全桌面上显示，本机做交互式截图验证会打断用户，
// 所以留一条「不开窗口、不切桌面、不碰 LogonUI」的离屏渲染入口：进程启动后直接把
// Hint 卡片按给定缩放画进 32bpp 内存位图并写成 BMP，然后退出。
// 验收（圆角抗锯齿）就靠这条路径取证。

static std::vector<std::wstring> SplitCommandLine(const wchar_t* cmdLine)
{
    std::vector<std::wstring> out;
    std::wstring cur;
    bool inQuote = false;

    for (const wchar_t* p = cmdLine; p && *p; ++p)
    {
        const wchar_t c = *p;
        if (c == L'"')
        {
            inQuote = !inQuote;
            continue;
        }
        if (!inQuote && (c == L' ' || c == L'\t'))
        {
            if (!cur.empty())
            {
                out.push_back(cur);
                cur.clear();
            }
            continue;
        }
        cur.push_back(c);
    }
    if (!cur.empty())
        out.push_back(cur);
    return out;
}

// legacy = 强制走 GDI RoundRect 的退化路径，用来和 GDI+ 版本做同参数对照
static int RenderHintCardToBmp(const std::wstring& path, double scale, bool legacy)
{
    if (!(scale > 0.05) || !(scale < 64.0))
        scale = 1.0;

    // 设计稿里 Hint 组件是 384×96，环绕 16 设计像素留白，方便看圆角与背景的过渡
    const int cardW = (int)lround(384.0 * scale);
    const int cardH = (int)lround(96.0 * scale);
    const int margin = (int)lround(16.0 * scale) + 8;
    const int imgW = cardW + margin * 2;
    const int imgH = cardH + margin * 2;
    if (imgW <= 0 || imgH <= 0)
        return 1;

    BITMAPINFO bi = {};
    bi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    bi.bmiHeader.biWidth = imgW;
    bi.bmiHeader.biHeight = -imgH;   // 负高度 = 自上而下，写 BMP 时可整块输出
    bi.bmiHeader.biPlanes = 1;
    bi.bmiHeader.biBitCount = 32;
    bi.bmiHeader.biCompression = BI_RGB;

    void* bits = nullptr;
    HDC screen = GetDC(nullptr);
    HDC mem = CreateCompatibleDC(screen);
    HBITMAP dib = CreateDIBSection(mem, &bi, DIB_RGB_COLORS, &bits, nullptr, 0);
    if (!mem || !dib || !bits)
    {
        if (dib) DeleteObject(dib);
        if (mem) DeleteDC(mem);
        ReleaseDC(nullptr, screen);
        Log("render-hint: CreateDIBSection failed %lu", GetLastError());
        return 1;
    }

    const HGDIOBJ oldBmp = SelectObject(mem, dib);

    HBRUSH bg = CreateSolidBrush(OVERLAY_BG);
    RECT rc = { 0, 0, imgW, imgH };
    FillRect(mem, &rc, bg);
    DeleteObject(bg);

    // 用内置默认布局（escapeHint 是钩子真正认的序列），不去读用户的 settings.json
    g_layout = DefaultLayout();
    g_layoutReady = true;

    // PaintFrame 会先设 TRANSPARENT；这里单独走一遍，否则文字会带一块不透明底色
    SetBkMode(mem, TRANSPARENT);
    if (legacy)
        g_gdiplusReady = false;   // 让 PaintHintCard 退回 GDI RoundRect 路径（仅自检用）

    LayoutComponent card;
    card.kind = CK_Hint;
    card.fontSize = 11.5;
    card.fontFamily = L"Microsoft YaHei UI, Segoe UI";
    card.visible = true;
    PaintHintCard(mem, card, margin, margin, cardW, cardH, scale);

    SelectObject(mem, oldBmp);
    GdiFlush();

    BITMAPFILEHEADER bfh = {};
    BITMAPINFOHEADER bih = bi.bmiHeader;
    bih.biSizeImage = (DWORD)imgW * (DWORD)imgH * 4;
    bfh.bfType = 0x4D42;
    bfh.bfOffBits = sizeof(bfh) + sizeof(bih);
    bfh.bfSize = bfh.bfOffBits + bih.biSizeImage;

    bool ok = false;
    FILE* f = nullptr;
    if (_wfopen_s(&f, path.c_str(), L"wb") == 0 && f)
    {
        ok = fwrite(&bfh, 1, sizeof(bfh), f) == sizeof(bfh) &&
             fwrite(&bih, 1, sizeof(bih), f) == sizeof(bih) &&
             fwrite(bits, 1, bih.biSizeImage, f) == bih.biSizeImage;
        fclose(f);
    }

    DeleteObject(dib);
    DeleteDC(mem);
    ReleaseDC(nullptr, screen);

    Log("render-hint: %ls scale=%.4f card=%dx%d image=%dx%d ok=%d",
        path.c_str(), scale, cardW, cardH, imgW, imgH, (int)ok);
    return ok ? 0 : 1;
}

// ---- 背景（Kind=Background）------------------------------------------------
// 与 WPF 的 OverlayViewModel.RefreshBackground 同一套规则：
//   color           → 纯色填充（按 backgroundOpacity 与遮罩底色混合）
//   image           → GDI+ 解码图片，按 UniformToFill 等比铺满（超出部分居中裁掉）；
//                     路径不可用 / 解码失败时退回纯色（与 LockScreenBackground.Describe 一致）
//   wallpaperEngine → **C++ 侧不支持**，退回纯色。原因：这条路线要 Windows.Graphics.Capture
//                     （WinRT 投影 + D3D11 帧池 + SoftwareBitmap 回读），把这个只有 GDI 的
//                     overlay 改成混合 DirectX 的渲染器成本过高，而且 overlay 还跑在
//                     Winlogon 安全桌面上。动态壁纸背景只由 WPF 遮罩（Topmost 形态）实现，
//                     见 src/Absentia.App/Services/WallpaperCaptureService.cs。
// 背景永远在组件之前画，不参与组件列表的 z-order，也不占 design 坐标。

static Gdiplus::Image* g_bgImage = nullptr;
static IStream* g_bgImageStream = nullptr;    // GDI+ 解码期间必须保持有效，随 Image 一起缓存
static std::wstring g_bgImagePath;
static FILETIME g_bgImageStamp = {};
static Gdiplus::Bitmap* g_bgScaled = nullptr; // 预缩放到窗口尺寸的副本（每秒重画时省掉双三次插值）
static int g_bgScaledW = 0;
static int g_bgScaledH = 0;

static void ReleaseBackgroundImage()
{
    delete g_bgScaled;
    g_bgScaled = nullptr;
    g_bgScaledW = 0;
    g_bgScaledH = 0;

    delete g_bgImage;
    g_bgImage = nullptr;

    if (g_bgImageStream)
    {
        g_bgImageStream->Release();
        g_bgImageStream = nullptr;
    }

    g_bgImagePath.clear();
    g_bgImageStamp = {};
}

// 按 opacity 把纯色混到遮罩底色上（opacity=0 等价于不画）
static COLORREF BlendOverlayColor(COLORREF color, double opacity)
{
    if (opacity <= 0.0)
        return OVERLAY_BG;
    if (opacity >= 1.0)
        return color;

    return RGB(
        ColorByte(opacity * GetRValue(color) + (1.0 - opacity) * GetRValue(OVERLAY_BG)),
        ColorByte(opacity * GetGValue(color) + (1.0 - opacity) * GetGValue(OVERLAY_BG)),
        ColorByte(opacity * GetBValue(color) + (1.0 - opacity) * GetBValue(OVERLAY_BG)));
}

// 整块读进内存再解码：Gdiplus::Image::FromFile 会一直占着文件句柄，
// 用户换壁纸 / 移动文件都会失败；内存流没有这个问题（流要随 Image 一起保活）。
static bool ReadImageBytes(const std::wstring& path, std::string& out)
{
    HANDLE h = CreateFileW(path.c_str(), GENERIC_READ,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE)
        return false;

    LARGE_INTEGER size = {};
    if (!GetFileSizeEx(h, &size) || size.QuadPart <= 0 || size.QuadPart > (64LL << 20))
    {
        CloseHandle(h);
        return false;
    }

    out.resize((size_t)size.QuadPart);
    DWORD got = 0;
    const BOOL ok = ReadFile(h, out.data(), (DWORD)out.size(), &got, nullptr);
    CloseHandle(h);
    if (!ok || got == 0)
        return false;

    out.resize(got);
    return true;
}

static Gdiplus::Image* AcquireBackgroundImage(const std::wstring& path)
{
    if (!g_gdiplusReady || path.empty())
        return nullptr;

    const FILETIME stamp = FileStamp(path);
    if (g_bgImage && !g_bgImagePath.empty() &&
        _wcsicmp(g_bgImagePath.c_str(), path.c_str()) == 0 &&
        CompareFileTime(&stamp, &g_bgImageStamp) == 0)
        return g_bgImage;

    ReleaseBackgroundImage();

    std::string bytes;
    if (!ReadImageBytes(path, bytes) || bytes.empty())
    {
        Log("background: 读不到图片 %ls (err=%lu)", path.c_str(), GetLastError());
        return nullptr;
    }

    HGLOBAL memory = GlobalAlloc(GMEM_MOVEABLE, bytes.size());
    if (!memory)
        return nullptr;

    void* target = GlobalLock(memory);
    if (!target)
    {
        GlobalFree(memory);
        return nullptr;
    }
    memcpy(target, bytes.data(), bytes.size());
    GlobalUnlock(memory);

    if (FAILED(CreateStreamOnHGlobal(memory, TRUE, &g_bgImageStream)))
    {
        GlobalFree(memory);
        g_bgImageStream = nullptr;
        return nullptr;
    }

    g_bgImage = Gdiplus::Image::FromStream(g_bgImageStream);
    if (!g_bgImage || g_bgImage->GetLastStatus() != Gdiplus::Ok)
    {
        Log("background: 解码失败 %ls", path.c_str());
        ReleaseBackgroundImage();
        return nullptr;
    }

    g_bgImagePath = path;
    g_bgImageStamp = stamp;
    Log("background: 加载图片 %ls (%ux%u)", path.c_str(),
        g_bgImage->GetWidth(), g_bgImage->GetHeight());
    return g_bgImage;
}

// UniformToFill 预缩放：一次性把图片插值到窗口尺寸，之后每帧只是一次 1:1 合成。
// （overlay 秒级重画，4K 图每帧双三次插值会明显拖慢时钟。）
static Gdiplus::Bitmap* BuildScaledBackground(Gdiplus::Image* image, int width, int height)
{
    if (!image || !g_gdiplusReady || width <= 0 || height <= 0)
        return nullptr;

    const int srcW = (int)image->GetWidth();
    const int srcH = (int)image->GetHeight();
    if (srcW <= 0 || srcH <= 0)
        return nullptr;

    Gdiplus::Bitmap* scaled = new Gdiplus::Bitmap(width, height, PixelFormat32bppPARGB);
    if (!scaled || scaled->GetLastStatus() != Gdiplus::Ok)
    {
        delete scaled;
        return nullptr;
    }

    Gdiplus::Graphics gfx(scaled);
    if (gfx.GetLastStatus() != Gdiplus::Ok)
    {
        delete scaled;
        return nullptr;
    }

    gfx.SetCompositingMode(Gdiplus::CompositingModeSourceCopy);
    gfx.SetInterpolationMode(Gdiplus::InterpolationModeHighQualityBicubic);
    gfx.SetPixelOffsetMode(Gdiplus::PixelOffsetModeHighQuality);
    gfx.SetSmoothingMode(Gdiplus::SmoothingModeNone);

    const double factor = (std::max)((double)width / srcW, (double)height / srcH);
    const int drawW = (int)lround(srcW * factor);
    const int drawH = (int)lround(srcH * factor);
    const int x = (width - drawW) / 2;
    const int y = (height - drawH) / 2;

    if (gfx.DrawImage(image, Gdiplus::Rect(x, y, drawW, drawH), 0, 0, srcW, srcH, Gdiplus::UnitPixel) != Gdiplus::Ok)
    {
        delete scaled;
        return nullptr;
    }

    gfx.Flush();
    return scaled;
}


// ---- Wallpaper Engine 帧通道（Global\AbsentiaWeFrame）---------------------
// 帧从 Absentia（session 1，普通用户）经命名管道送到 SupervisorSvc（SYSTEM），
// 由服务写进 Global 共享内存；这里只做「读 + 画」，不碰捕获，也不需要 WinRT / D3D。
// 协议见 cp/cp-test/WeFrameShared.h（C++）与 src/Absentia.Core/WinlogonWeFrameProtocol.cs。
//
// 刷新策略：
//   * 主循环每个 tick 只看一眼共享内存头（128 字节），frameCounter 变了才拷像素；
//   * 时钟 / 状态触发的重画直接用上一份本地副本，不会每帧再拷一次；
//   * 超过 kStaleAfterMs 没有新帧（服务没装 / WE 停了 / explorer 重启 / 用户换静态壁纸）
//     就当作「没有帧」，PaintBackground 退回纯色 —— 不白屏，也不会冻住一张旧画面。

static weframe::Reader g_weReader;
static weframe::FrameInfo g_weInfo;
static std::vector<BYTE> g_wePixels;       // 本地副本：绘制期间服务可以继续更新映射
static bool g_weHaveFrame = false;
static bool g_weFresh = false;             // 最近一次判断：这一帧还算"新鲜"（3 秒内）
static ULONGLONG g_weLastFrameTick = 0;    // 最近一次成功拿到新帧的时刻
static ULONGLONG g_weNextOpen = 0;         // 打不开时下次重试的时间
static bool g_weOpenFailLogged = false;
static bool g_weForcePoll = false;         // 探针模式要无视布局直接轮询
static bool g_weFallbackLogged = false;

// 当前布局里可见的背景组件是不是 wallpaperEngine
static bool LayoutWantsWeFrame()
{
    const LockLayout& layout = GetLayout();
    for (const auto& c : layout.components)
    {
        if (c.visible && c.kind == CK_Background)
            return c.backgroundMode == BGK_WallpaperEngine;
    }
    return false;
}

static bool WeFrameEnsureReader()
{
    if (g_weReader.IsOpen())
        return true;

    const ULONGLONG now = GetTickCount64();
    if (now < g_weNextOpen)
        return false;
    g_weNextOpen = now + 2000;

    std::wstring error;
    if (g_weReader.Open(error))
    {
        g_weOpenFailLogged = false;
        g_weFallbackLogged = false;
        Log("weframe: 已打开共享内存 %ls", weframe::MappingName().c_str());
        return true;
    }

    if (!g_weOpenFailLogged)
    {
        g_weOpenFailLogged = true;
        Log("weframe: %ls（背景会退回纯色）", error.c_str());
    }
    return false;
}

static void ReleaseWeFrameSurface();

// 主循环每 tick 调一次。返回 true 表示画面来源变了（收到新帧 / 新鲜↔过期切换），需要重绘。
static bool WeFramePollOnce()
{
    bool changed = false;

    if (!g_weForcePoll && !LayoutWantsWeFrame())
    {
        if (g_weReader.IsOpen())
        {
            g_weReader.Close();
            g_wePixels.clear();
            g_wePixels.shrink_to_fit();
            g_weHaveFrame = false;
            g_weFresh = false;
            ReleaseWeFrameSurface();   // 11MB 帧 DIB + 可能的整屏中间层，切走就别占着
            Log("weframe: 背景已不是 wallpaperEngine，关闭帧通道");
            changed = true;
        }
        return changed;
    }

    if (!WeFrameEnsureReader())
    {
        if (g_weFresh)
        {
            g_weFresh = false;
            changed = true;
        }
        return changed;
    }

    const ULONGLONG now = GetTickCount64();

    weframe::FrameInfo info;
    if (weframe::TryReadInfo(g_weReader.header, info) && info.Ready())
    {
        if (!g_weHaveFrame || info.frameCounter != g_weInfo.frameCounter)
        {
            const size_t need = (size_t)info.payloadBytes;
            g_wePixels.resize(need);
            if (weframe::TryReadPixels(g_weReader.header, info, g_wePixels.data(), g_wePixels.size()))
            {
                g_weInfo = info;
                g_weHaveFrame = true;
                g_weLastFrameTick = now;
                changed = true;

                if (info.frameCounter == 1 || info.frameCounter % 300 == 0)
                {
                    Log("weframe: 第 %llu 帧 %ux%u stride=%u bytes=%u writer=pid%lu/session%lu owner=pid%lu/session%lu",
                        (unsigned long long)info.frameCounter, (unsigned)info.width, (unsigned)info.height,
                        (unsigned)info.stride, (unsigned)info.payloadBytes,
                        (unsigned long)info.writerPid, (unsigned long)info.writerSession,
                        (unsigned long)info.ownerPid, (unsigned long)info.ownerSession);
                }
            }
        }
    }

    const bool fresh = g_weHaveFrame && (now - g_weLastFrameTick) <= weframe::kStaleAfterMs;
    if (fresh != g_weFresh)
    {
        g_weFresh = fresh;
        changed = true;
        if (!fresh)
            Log("weframe: %llu ms 没有新帧，背景退回纯色",
                (unsigned long long)(now - g_weLastFrameTick));
    }
    return changed;
}

// 画帧用的两块离屏表面（缓存起来，避免每帧重新建 DIB）
struct WeFrameSurface
{
    HBITMAP frameBmp = nullptr;   // 帧原始尺寸（32bpp 自上而下，与 BGRA 行序一致）
    HDC frameDc = nullptr;
    void* frameBits = nullptr;
    int frameW = 0;
    int frameH = 0;

    HBITMAP coverBmp = nullptr;   // opacity < 1 时按窗口尺寸合成的中间层
    HDC coverDc = nullptr;
    int coverW = 0;
    int coverH = 0;
};

static WeFrameSurface g_weSurface;

static void ReleaseWeFrameSurface()
{
    if (g_weSurface.frameDc) { DeleteDC(g_weSurface.frameDc); g_weSurface.frameDc = nullptr; }
    if (g_weSurface.frameBmp) { DeleteObject(g_weSurface.frameBmp); g_weSurface.frameBmp = nullptr; }
    g_weSurface.frameBits = nullptr;
    g_weSurface.frameW = 0;
    g_weSurface.frameH = 0;

    if (g_weSurface.coverDc) { DeleteDC(g_weSurface.coverDc); g_weSurface.coverDc = nullptr; }
    if (g_weSurface.coverBmp) { DeleteObject(g_weSurface.coverBmp); g_weSurface.coverBmp = nullptr; }
    g_weSurface.coverW = 0;
    g_weSurface.coverH = 0;
}

static HBITMAP CreateTopDownDib(HDC dc, int width, int height, void** bits)
{
    BITMAPINFO bi = {};
    bi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    bi.bmiHeader.biWidth = width;
    bi.bmiHeader.biHeight = -height;   // 负高度 = 自上而下，和 BGRA 帧的行序一致
    bi.bmiHeader.biPlanes = 1;
    bi.bmiHeader.biBitCount = 32;
    bi.bmiHeader.biCompression = BI_RGB;
    return CreateDIBSection(dc, &bi, DIB_RGB_COLORS, bits, nullptr, 0);
}

static bool PrepareWeFrameSurface(int width, int height)
{
    if (g_weSurface.frameBmp && g_weSurface.frameW == width && g_weSurface.frameH == height)
        return true;

    ReleaseWeFrameSurface();

    HDC screen = GetDC(nullptr);
    g_weSurface.frameDc = CreateCompatibleDC(screen);
    g_weSurface.frameBmp = g_weSurface.frameDc
        ? CreateTopDownDib(g_weSurface.frameDc, width, height, &g_weSurface.frameBits)
        : nullptr;
    ReleaseDC(nullptr, screen);

    if (!g_weSurface.frameDc || !g_weSurface.frameBmp || !g_weSurface.frameBits)
    {
        ReleaseWeFrameSurface();
        Log("weframe: 建帧 DIB 失败 %dx%d err=%lu", width, height, (unsigned long)GetLastError());
        return false;
    }

    SelectObject(g_weSurface.frameDc, g_weSurface.frameBmp);
    g_weSurface.frameW = width;
    g_weSurface.frameH = height;
    return true;
}

static bool PrepareWeCoverSurface(int width, int height)
{
    if (g_weSurface.coverBmp && g_weSurface.coverW == width && g_weSurface.coverH == height)
        return true;

    if (g_weSurface.coverDc) { DeleteDC(g_weSurface.coverDc); g_weSurface.coverDc = nullptr; }
    if (g_weSurface.coverBmp) { DeleteObject(g_weSurface.coverBmp); g_weSurface.coverBmp = nullptr; }
    g_weSurface.coverW = 0;
    g_weSurface.coverH = 0;

    HDC screen = GetDC(nullptr);
    g_weSurface.coverDc = CreateCompatibleDC(screen);
    g_weSurface.coverBmp = g_weSurface.coverDc ? CreateCompatibleBitmap(screen, width, height) : nullptr;
    ReleaseDC(nullptr, screen);

    if (!g_weSurface.coverDc || !g_weSurface.coverBmp)
    {
        if (g_weSurface.coverDc) { DeleteDC(g_weSurface.coverDc); g_weSurface.coverDc = nullptr; }
        if (g_weSurface.coverBmp) { DeleteObject(g_weSurface.coverBmp); g_weSurface.coverBmp = nullptr; }
        Log("weframe: 建不透明中间层失败 %dx%d err=%lu", width, height, (unsigned long)GetLastError());
        return false;
    }

    SelectObject(g_weSurface.coverDc, g_weSurface.coverBmp);
    g_weSurface.coverW = width;
    g_weSurface.coverH = height;
    return true;
}

// 缩放模式：整数倍放大（本机 2560×1080 → 5120×2160 正好 2×）用 COLORONCOLOR。
// 实测 HALFTONE 在 5120×2160 上 ~72ms/帧，超过 15fps 的 66ms 预算；COLORONCOLOR 是
// GDI 的快速路径（约 1/4 时间），2× 最近邻在锁屏背景上看不出明显差别。
// 非整数倍（例如 2560×1080 → 3840×2160）仍用 HALFTONE，画质优先。
static int g_weStretchOverride = 0;   // 0 = 自动；探针用它分别实测两种模式

static int StretchModeFor(double scale)
{
    if (scale >= 1.99 && std::fabs(scale - std::floor(scale + 0.5)) < 0.01)
        return COLORONCOLOR;
    return HALFTONE;
}

// 按 UniformToFill（等比铺满 + 居中裁切）把帧画到 dc 的 rc 区域。
// opacity < 1 时走 AlphaBlend；否则一次 StretchBlt —— 比 GDI+ 每帧重采样便宜得多。
static bool DrawWeFrame(HDC dc, const RECT& rc, double opacity)
{
    if (!g_weFresh || !g_weHaveFrame || g_wePixels.empty())
        return false;
    if (g_weInfo.width == 0 || g_weInfo.height == 0)
        return false;

    const int srcW = (int)g_weInfo.width;
    const int srcH = (int)g_weInfo.height;
    if (!PrepareWeFrameSurface(srcW, srcH))
        return false;

    // 拷进帧 DIB（stride 理论上就是 width*4，但按行拷才不怕服务端将来对齐变化）
    {
        const BYTE* src = g_wePixels.data();
        BYTE* dst = (BYTE*)g_weSurface.frameBits;
        const size_t srcStride = g_weInfo.stride;
        const size_t dstStride = (size_t)srcW * 4;
        for (int y = 0; y < srcH; ++y)
            memcpy(dst + (size_t)y * dstStride, src + (size_t)y * srcStride, dstStride);
    }

    const int winW = rc.right - rc.left;
    const int winH = rc.bottom - rc.top;
    if (winW <= 0 || winH <= 0)
        return false;

    const double scale = (std::max)((double)winW / srcW, (double)winH / srcH);
    const int drawW = (int)lround(srcW * scale);
    const int drawH = (int)lround(srcH * scale);
    const int drawX = (winW - drawW) / 2;   // ≤ 0：超出窗口的部分靠裁剪吃掉
    const int drawY = (winH - drawH) / 2;

    const int saved = SaveDC(dc);
    IntersectClipRect(dc, rc.left, rc.top, rc.right, rc.bottom);

    if (opacity >= 0.999)
    {
        const int mode = g_weStretchOverride != 0 ? g_weStretchOverride : StretchModeFor(scale);
        SetStretchBltMode(dc, mode);
        if (mode == HALFTONE)
            SetBrushOrgEx(dc, 0, 0, nullptr);
        StretchBlt(dc, rc.left + drawX, rc.top + drawY, drawW, drawH,
            g_weSurface.frameDc, 0, 0, srcW, srcH, SRCCOPY);
    }
    else
    {
        // AlphaBlend 只能 1:1 混合：先缩放到窗口尺寸的中间层，再整块带 alpha 贴回去
        if (!PrepareWeCoverSurface(winW, winH))
        {
            RestoreDC(dc, saved);
            return false;
        }

        SetStretchBltMode(g_weSurface.coverDc, HALFTONE);
        SetBrushOrgEx(g_weSurface.coverDc, 0, 0, nullptr);
        StretchBlt(g_weSurface.coverDc, drawX, drawY, drawW, drawH,
            g_weSurface.frameDc, 0, 0, srcW, srcH, SRCCOPY);

        BLENDFUNCTION blend = {};
        blend.BlendOp = AC_SRC_OVER;
        blend.SourceConstantAlpha = (BYTE)ColorByte(opacity * 255.0);
        blend.AlphaFormat = 0;
        AlphaBlend(dc, rc.left, rc.top, winW, winH, g_weSurface.coverDc, 0, 0, winW, winH, blend);
    }

    RestoreDC(dc, saved);
    return true;
}

// 背景：在组件之前画，铺满整个窗口
static void PaintBackground(HDC dc, const LockLayout& layout, const RECT& rc)
{
    const LayoutComponent* background = nullptr;
    for (const auto& c : layout.components)
    {
        if (c.visible && c.kind == CK_Background)
        {
            background = &c;
            break;
        }
    }

    if (!background || background->backgroundMode == BGK_None)
        return;

    const int width = rc.right - rc.left;
    const int height = rc.bottom - rc.top;
    if (width <= 0 || height <= 0)
        return;

    double opacity = background->backgroundOpacity;
    if (!(opacity > 0.0))
        return;   // NaN / 0：不画
    if (opacity > 1.0)
        opacity = 1.0;

    const COLORREF solid = background->hasBackgroundColor ? background->backgroundColor : OVERLAY_BG;

    if (background->backgroundMode == BGK_Image)
    {
        Gdiplus::Image* image = AcquireBackgroundImage(background->backgroundImagePath);
        if (image)
        {
            if (!g_bgScaled || g_bgScaledW != width || g_bgScaledH != height)
            {
                delete g_bgScaled;
                g_bgScaled = BuildScaledBackground(image, width, height);
                g_bgScaledW = g_bgScaled ? width : 0;
                g_bgScaledH = g_bgScaled ? height : 0;
                Log("background: 预缩放 -> %dx%d ok=%d", width, height, (int)(g_bgScaled != nullptr));
            }

            if (g_bgScaled)
            {
                Gdiplus::Graphics gfx(dc);
                if (gfx.GetLastStatus() == Gdiplus::Ok)
                {
                    gfx.SetCompositingMode(Gdiplus::CompositingModeSourceOver);
                    gfx.SetInterpolationMode(Gdiplus::InterpolationModeNearestNeighbor);   // 1:1 合成
                    gfx.SetPixelOffsetMode(Gdiplus::PixelOffsetModeHalf);

                    Gdiplus::ImageAttributes attributes;
                    if (opacity < 0.999)
                    {
                        // Gdiplus::ColorMatrix 是一个 5×5 的 m[5][5] 数组（不是 m00/m11 命名字段）
                        Gdiplus::ColorMatrix matrix = {};
                        matrix.m[0][0] = 1.0f;
                        matrix.m[1][1] = 1.0f;
                        matrix.m[2][2] = 1.0f;
                        matrix.m[3][3] = (float)opacity;   // α 缩放
                        matrix.m[4][4] = 1.0f;
                        attributes.SetColorMatrix(&matrix);
                    }

                    const Gdiplus::Rect dest(rc.left, rc.top, width, height);
                    if (gfx.DrawImage(g_bgScaled, dest, 0, 0, width, height,
                            Gdiplus::UnitPixel, &attributes) == Gdiplus::Ok)
                    {
                        gfx.Flush();   // 交回 GDI 之前冲掉 GDI+ 缓冲
                        return;
                    }
                }
            }
        }

        // 图片不可用：落到下面的纯色（与 WPF 的「退回纯色」一致）
    }

    if (background->backgroundMode == BGK_WallpaperEngine)
    {
        // 帧由 SupervisorSvc（SYSTEM）从 Absentia 的管道转存进 Global 共享内存，见 WeFrame* 一节。
        if (DrawWeFrame(dc, rc, opacity))
            return;

        if (!g_weFallbackLogged)
        {
            g_weFallbackLogged = true;
            Log("background: wallpaperEngine 当前没有可用帧（共享内存没建 / 超过 %llu ms 没更新），"
                "已退回纯色", (unsigned long long)weframe::kStaleAfterMs);
        }
        // 落到下面的纯色（与 WPF 遮罩的「无首帧时先铺纯色」一致）
    }

    const HBRUSH brush = CreateSolidBrush(BlendOverlayColor(solid, opacity));
    FillRect(dc, &rc, brush);
    DeleteObject(brush);
}

static void PaintFrame(HDC dc, const RECT& rc)
{
    const LockLayout& layout = GetLayout();

    HBRUSH background = CreateSolidBrush(OVERLAY_BG);
    FillRect(dc, &rc, background);
    DeleteObject(background);

    // 背景组件（Kind=Background）永远先画、铺满整窗：它不参与组件列表的 z-order
    PaintBackground(dc, layout, rc);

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

        // 背景已经在最底层画过了，这里跳过（它没有文本内容）
        if (c.kind == CK_Background)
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

// 离屏整帧自检（不建窗口、不切桌面）：Overlay.exe --render-frame <out.bmp> [宽] [高]
// 用来在没有真实锁屏的情况下检查背景与组件排版；配合环境变量 ABSENTIA_SETTINGS 指定配置：
//   set ABSENTIA_SETTINGS=D:\tmp\bg-settings.json
//   Overlay.exe --render-frame D:\tmp\bg-frame.bmp 1600 675
// 生产路径不会走到这里（命令行为空时行为与以前完全一致）。
static int RenderFrameToBmp(const std::wstring& path, int width, int height)
{
    if (width <= 0) width = 1600;
    if (height <= 0) height = 675;

    BITMAPINFO bi = {};
    bi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    bi.bmiHeader.biWidth = width;
    bi.bmiHeader.biHeight = -height;   // 负高度 = 自上而下，写 BMP 时可整块输出
    bi.bmiHeader.biPlanes = 1;
    bi.bmiHeader.biBitCount = 32;
    bi.bmiHeader.biCompression = BI_RGB;

    void* bits = nullptr;
    HDC screen = GetDC(nullptr);
    HDC mem = CreateCompatibleDC(screen);
    HBITMAP dib = CreateDIBSection(mem, &bi, DIB_RGB_COLORS, &bits, nullptr, 0);
    if (!mem || !dib || !bits)
    {
        if (dib) DeleteObject(dib);
        if (mem) DeleteDC(mem);
        ReleaseDC(nullptr, screen);
        Log("render-frame: CreateDIBSection failed %lu", GetLastError());
        return 1;
    }

    const HGDIOBJ oldBmp = SelectObject(mem, dib);
    RECT rc = { 0, 0, width, height };
    // 离屏自检时也看一眼帧通道，这样 --render-frame 能画出真正收到的 WE 帧
    WeFramePollOnce();
    PaintFrame(mem, rc);
    SelectObject(mem, oldBmp);
    GdiFlush();

    BITMAPFILEHEADER bfh = {};
    BITMAPINFOHEADER bih = bi.bmiHeader;
    bih.biSizeImage = (DWORD)width * (DWORD)height * 4;
    bfh.bfType = 0x4D42;
    bfh.bfOffBits = sizeof(bfh) + sizeof(bih);
    bfh.bfSize = bfh.bfOffBits + bih.biSizeImage;

    bool ok = false;
    FILE* f = nullptr;
    if (_wfopen_s(&f, path.c_str(), L"wb") == 0 && f)
    {
        ok = fwrite(&bfh, 1, sizeof(bfh), f) == sizeof(bfh) &&
             fwrite(&bih, 1, sizeof(bih), f) == sizeof(bih) &&
             fwrite(bits, 1, bih.biSizeImage, f) == bih.biSizeImage;
        fclose(f);
    }

    DeleteObject(dib);
    DeleteDC(mem);
    ReleaseDC(nullptr, screen);

    Log("render-frame: %ls %dx%d ok=%d", path.c_str(), width, height, (int)ok);
    return ok ? 0 : 1;
}


// 帧通道探针（不建窗口、不切桌面）：
//   Overlay.exe --probe-weframe <秒> [out.bmp] [宽] [高]
// 用来实测「Absentia 写 → 服务转存 → 安全桌面读」这条链路：把读到的尺寸 / 序号 / 帧龄 /
// 写者与属主的 pid+session 写进 overlay.log，可选地把「当前布局 + 收到的帧」渲染成 BMP，
// 并实测整屏缩放绘制的耗时（15fps 的预算是 66ms，这条数据决定 HALFTONE 能不能用）。
static int ProbeWeFrame(double seconds, const std::wstring& outBmp, int bmpWidth, int bmpHeight)
{
    DWORD sessionId = 0;
    ProcessIdToSessionId(GetCurrentProcessId(), &sessionId);
    const std::wstring mapping = weframe::MappingName();
    Log("weframe-probe: start pid=%lu session=%lu mapping=%ls",
        (unsigned long)GetCurrentProcessId(), (unsigned long)sessionId, mapping.c_str());

    g_weForcePoll = true;

    // 最多等 2 秒让服务 / 写入方就绪
    bool opened = false;
    for (int i = 0; i < 40 && !opened; ++i)
    {
        opened = WeFrameEnsureReader();
        if (!opened)
            Sleep(50);
    }

    if (!opened)
    {
        Log("weframe-probe: 打不开共享内存 %ls（错误见上一条 weframe: 日志）", mapping.c_str());
        // 仍然把当前布局画出来，方便区分「没帧」与「画错」
        if (!outBmp.empty())
            RenderFrameToBmp(outBmp, bmpWidth, bmpHeight);
        return 3;
    }

    const ULONGLONG deadline = GetTickCount64() + (ULONGLONG)(seconds <= 0.0 ? 5.0 : seconds) * 1000ull;
    uint64_t lastCounter = 0;
    int received = 0;

    int ticks = 0;
    while (GetTickCount64() < deadline)
    {
        const bool pollChanged = WeFramePollOnce();
        ticks++;
        if (pollChanged)
        {
            Log("weframe-probe: 轮询变化 tick=%d haveFrame=%d counter=%llu fresh=%d pixels=%zu",
                ticks, (int)g_weHaveFrame, (unsigned long long)g_weInfo.frameCounter,
                (int)g_weFresh, g_wePixels.size());
        }
        else if (ticks % 100 == 0)
        {
            Log("weframe-probe: 心跳 tick=%d haveFrame=%d fresh=%d", ticks,
                (int)g_weHaveFrame, (int)g_weFresh);
        }

        if (g_weHaveFrame && g_weInfo.frameCounter != lastCounter)
        {
            lastCounter = g_weInfo.frameCounter;
            received++;

            if (received <= 3 || received % 30 == 0)
            {
                // 采样几个像素 + 全帧 FNV-1a：证明拿到的是真实像素，不是全零 / 撕裂缓冲
                const BYTE* px = g_wePixels.data();
                uint32_t fnv = 2166136261u;
                for (size_t i = 0; i < g_wePixels.size(); ++i)
                {
                    fnv ^= px[i];
                    fnv *= 16777619u;
                }
                const size_t mid = (g_wePixels.size() / 2) & ~(size_t)3;
                Log("weframe-probe: 帧#%llu srcSeq=%llu %ux%u stride=%u bytes=%u age=%llu ms "
                    "writer=pid%lu/session%lu owner=pid%lu/session%lu fnv=%08X "
                    "px(0,0)=%02X%02X%02X%02X mid=%02X%02X%02X%02X",
                    (unsigned long long)g_weInfo.frameCounter,
                    (unsigned long long)g_weInfo.sourceFrameSeq,
                    (unsigned)g_weInfo.width, (unsigned)g_weInfo.height,
                    (unsigned)g_weInfo.stride, (unsigned)g_weInfo.payloadBytes,
                    (unsigned long long)g_weInfo.AgeMs(GetTickCount64()),
                    (unsigned long)g_weInfo.writerPid, (unsigned long)g_weInfo.writerSession,
                    (unsigned long)g_weInfo.ownerPid, (unsigned long)g_weInfo.ownerSession,
                    (unsigned)fnv,
                    px[0], px[1], px[2], px[3],
                    px[mid], px[mid + 1], px[mid + 2], px[mid + 3]);
            }
        }

        Sleep(15);
    }

    // 绘制耗时实测：按实际屏幕尺寸整屏缩放（与真实 WM_PAINT 里同一条 DrawWeFrame 路径）
    const int screenW = GetSystemMetrics(SM_CXSCREEN);
    const int screenH = GetSystemMetrics(SM_CYSCREEN);
    if (screenW > 0 && screenH > 0 && g_weFresh)
    {
        HDC screen = GetDC(nullptr);
        HDC mem = CreateCompatibleDC(screen);
        void* bits = nullptr;
        HBITMAP dib = mem ? CreateTopDownDib(mem, screenW, screenH, &bits) : nullptr;
        if (mem && dib && bits)
        {
            const HGDIOBJ old = SelectObject(mem, dib);
            RECT rc = { 0, 0, screenW, screenH };
            const int draws = 10;
            const int modes[3] = { 0, HALFTONE, COLORONCOLOR };
            const char* names[3] = { "auto", "HALFTONE", "COLORONCOLOR" };
            for (int m = 0; m < 3; ++m)
            {
                g_weStretchOverride = modes[m];
                const double begin = QpcNowMs();
                for (int i = 0; i < draws; ++i)
                    DrawWeFrame(mem, rc, 1.0);
                GdiFlush();
                const double elapsedMs = QpcNowMs() - begin;
                Log("weframe-probe: 整屏绘制 %dx%d x%d %s 平均 %.2f ms/帧（15fps 预算 66ms）",
                    screenW, screenH, draws, names[m], elapsedMs / draws);
            }
            g_weStretchOverride = 0;
            SelectObject(mem, old);
        }
        if (dib) DeleteObject(dib);
        if (mem) DeleteDC(mem);
        ReleaseDC(nullptr, screen);
    }
    else if (g_weFresh)
    {
        Log("weframe-probe: 屏幕尺寸取不到（%dx%d），跳过绘制耗时", screenW, screenH);
    }

    if (!outBmp.empty())
        RenderFrameToBmp(outBmp, bmpWidth, bmpHeight);

    Log("weframe-probe: done received=%d haveFrame=%d fresh=%d mapping=%ls out=%ls",
        received, (int)g_weHaveFrame, (int)g_weFresh, mapping.c_str(),
        outBmp.empty() ? L"(none)" : outBmp.c_str());

    return received > 0 ? 0 : 2;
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
    // 只剩 5 秒一次的兜底刷新；秒刷新由主循环按 GetLocalTime 驱动，不再走这里。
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

int WINAPI wWinMain(HINSTANCE hInst, HINSTANCE, LPWSTR lpCmdLine, int)
{
    EnableDpiAwareness();
    GdiplusLifetime gdiplus;   // 进程内第一个 GDI+ 对象之前必须完成 startup
    Log("overlay demo start");

    // 离屏自检（不建窗口、不切桌面）：Overlay.exe --render-hint <out.bmp> [scale]
    // 生产路径永远不会走到这里，命令行为空时行为与以前完全一致。
    {
        const std::vector<std::wstring> args = SplitCommandLine(lpCmdLine);
        if (!args.empty() && args[0] == L"--render-hint")
        {
            const std::wstring out = args.size() > 1
                ? args[1]
                : std::wstring(L"C:\\ProgramData\\Absentia\\hint-card.bmp");
            const double scale = args.size() > 2 ? wcstod(args[2].c_str(), nullptr) : 1.0;
            const bool legacy = args.size() > 3 && args[3] == L"legacy";
            return RenderHintCardToBmp(out, scale, legacy);
        }

        // 离屏整帧（含背景）：Overlay.exe --render-frame <out.bmp> [width] [height]
        if (!args.empty() && args[0] == L"--render-frame")
        {
            const std::wstring out = args.size() > 1
                ? args[1]
                : std::wstring(L"C:\\ProgramData\\Absentia\\frame.bmp");
            const int width = args.size() > 2 ? (int)wcstol(args[2].c_str(), nullptr, 10) : 1600;
            const int height = args.size() > 3 ? (int)wcstol(args[3].c_str(), nullptr, 10) : 675;
            return RenderFrameToBmp(out, width, height);
        }

        // 帧通道探针（跨会话验证用）：Overlay.exe --probe-weframe <秒> [out.bmp] [宽] [高]
        // 不建窗口、不切桌面，可以把收到的帧渲染成 BMP，并把尺寸 / 序号 / 帧龄 / 写者会话写进日志。
        if (!args.empty() && args[0] == L"--probe-weframe")
        {
            const double seconds = args.size() > 1 ? wcstod(args[1].c_str(), nullptr) : 5.0;
            const std::wstring out = args.size() > 2 ? args[2] : std::wstring();
            const int bmpWidth = args.size() > 3 ? (int)wcstol(args[3].c_str(), nullptr, 10) : 1600;
            const int bmpHeight = args.size() > 4 ? (int)wcstol(args[4].c_str(), nullptr, 10) : 675;
            return ProbeWeFrame(seconds, out, bmpWidth, bmpHeight);
        }
    }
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

    // 兜底刷新定时器：5 秒一次，只在主循环万一被外部长时间拖住时保证画面还会更新。
    // 秒刷新不再依赖它——WM_TIMER 是低优先级消息，系统会把积压的同类消息合并，
    // 主循环只要阻塞一次（管道读超时、布局重载），消息泵就停，恢复后那几秒的定时器消息
    // 已经被合并掉，于是出现「某一秒停 2~3 秒、下一秒连跳 2~3 秒」。
    // 现在时钟由主循环按 GetLocalTime 自己判断节拍（见下面的 tick 逻辑）。
    SetTimer(hwnd, 1, 5000, nullptr);
    UpdateWindow(hwnd);

    HHOOK hook = SetWindowsHookExW(WH_KEYBOARD_LL, LowLevelKeyboardProc, GetModuleHandleW(nullptr), 0);
    Log("keyboard hook installed=%d", hook != nullptr);

    // 常驻：主循环 tick 15ms（亚秒格式 8ms），状态管道每 200ms 一次，1s/6s/11s 各截一张图
    const ULONGLONG start = GetTickCount64();
    int shotIndex = 0;

    // ---- 时钟节拍状态（取代 WM_TIMER）----
    bool subSecond = LayoutUsesSubSecond();
    bool haveTimeKey = false;
    unsigned long long timeKey = 0;
    std::string lastState(g_state);
    double lastSim = g_sim;
    ULONGLONG lastPaint = 0;
    ULONGLONG lastStatePoll = 0;

    // 秒变化间隔日志：默认只记异常拍（|Δ-1000ms| > 50ms），避免把 overlay.log 刷满；
    // 需要完整分布时设 ABSENTIA_CLOCK_LOG=1，每一拍都记。
    const bool logEveryBeat = EnvValue(L"ABSENTIA_CLOCK_LOG") == L"1";
    int lastBeatSecond = -1;
    double lastBeatAtMs = 0.0;

    // WE 帧到货时可能正好撞上 16ms 最小重绘间隔：先记下来，下一拍再画，别把这一帧丢掉
    bool pendingPaint = false;

    while (true)
    {
        const ULONGLONG loopAt = GetTickCount64();

        // 1) 状态管道：短超时（≤50ms）+ 200ms 节流。
        //    supervisor 没起时 CreateFileW 立刻失败；起了但不回话时最多等 50ms，
        //    消息泵与时钟不会再被它拖住。
        if (loopAt - lastStatePoll >= 200)
        {
            lastStatePoll = loopAt;
            RefreshState();
        }

        // 2) 配置热重载（内部已限流到 3s 一次）；布局变了可能改变是否需要亚秒刷新
        if (MaybeReloadLayout())
            subSecond = LayoutUsesSubSecond();

        // 2b) WE 帧通道：只看一眼共享内存头，序号变了才拷像素（背景不是 wallpaperEngine 时
        //     内部直接返回，连映射都不打开）
        if (WeFramePollOnce())
            pendingPaint = true;

        // 3) 时钟：按「显示内容真正依赖的时间签名」判断要不要重画，不再等定时器消息
        SYSTEMTIME now;
        GetLocalTime(&now);
        const unsigned long long key = TimeSignature(now, subSecond);
        const bool timeChanged = !haveTimeKey || key != timeKey;
        const bool stateChanged = strcmp(g_state, lastState.c_str()) != 0 || g_sim != lastSim;

        // 亚秒格式 / 有动态壁纸帧时给一帧最小间隔 16ms（≈60Hz）；秒格式本来就是 1s 一次
        const ULONGLONG minGap = (subSecond || g_weFresh) ? 16 : 0;
        if ((timeChanged || stateChanged || pendingPaint) && loopAt - lastPaint >= minGap)
        {
            InvalidateRect(hwnd, nullptr, FALSE);
            UpdateWindow(hwnd);   // 立刻画，不等消息循环空闲，否则又变成「延迟一拍」
            lastPaint = GetTickCount64();
            pendingPaint = false;
        }
        if (timeChanged)
        {
            timeKey = key;
            haveTimeKey = true;
        }
        lastState.assign(g_state);
        lastSim = g_sim;

        // 4) 秒变化间隔实测（QPC 计时）：主循环一旦被拖住，这里会直接暴露成 2000/3000ms
        if (now.wSecond != lastBeatSecond)
        {
            const double atMs = QpcNowMs();
            if (lastBeatSecond >= 0)
            {
                const double delta = atMs - lastBeatAtMs;
                const double err = delta - 1000.0;
                if (logEveryBeat || err > 50.0 || err < -50.0)
                    Log("clock beat: second=%02u delta=%.1fms err=%+.1fms",
                        (unsigned)now.wSecond, delta, err);
            }
            lastBeatSecond = (int)now.wSecond;
            lastBeatAtMs = atMs;
        }

        // 5) LogonUI 会在我们不注意时把自己重新显示出来（系统会重建它），
        //    所以每 500ms 检查一次：只要它可见就藏掉，同时把 overlay 顶回最前。
        static ULONGLONG lastRaise = 0;
        if (loopAt - lastRaise > 500)
        {
            lastRaise = loopAt;

            // 重新枚举：LogonUI 被系统重建过，重新把它压到下面
            HideLogonUI();

            SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
            ForceForeground(hwnd);
        }

        // 6) 截图（保持原行为：1s / 6s / 11s）
        const int elapsed = (int)(GetTickCount64() - start);
        if (elapsed >= shotIndex * 5000 + 1000 && shotIndex < 3)
        {
            wchar_t path[256];
            swprintf_s(path, L"C:\\ProgramData\\Absentia\\live-%d.bmp", shotIndex + 1);
            SaveWindowBmp(hwnd, path);
            Log("shot %d at %dms state=%hs", shotIndex + 1, elapsed, g_state);
            shotIndex++;
        }

        // 7) 消息泵：低级键盘钩子的回调要走本线程消息队列派发，tick 越小触发越及时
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

        // 8) 小睡：15ms ≈ 系统定时器粒度（15.6ms），秒边界最晚约 16ms 后被发现；
        //    亚秒格式用 8ms（实际同样被粒度抬到 ~15.6ms，约 64Hz）。绝不忙等。
        Sleep(subSecond ? 8 : 15);
    }

    Log("overlay demo exit");
    DestroyWindow(hwnd);
    return 0;
}
