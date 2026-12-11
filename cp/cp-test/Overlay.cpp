// Overlay.exe —— 在 WinSta0\Winlogon 桌面上全屏显示，并实时查询 supervisor 状态
#include <windows.h>
#include <cstdio>
#include <cstring>
#include <string>
#include <vector>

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

    if (m == WM_PAINT)
    {
        PAINTSTRUCT ps;
        HDC dc = BeginPaint(h, &ps);
        RECT rc;
        GetClientRect(h, &rc);

        HBRUSH bg = CreateSolidBrush(RGB(12, 15, 20));
        FillRect(dc, &rc, bg);
        DeleteObject(bg);

        SetBkMode(dc, TRANSPARENT);
        SetTextAlign(dc, TA_LEFT);

        // 靠左布局（与 WPF 遮罩一致）
        const int left = 64;

        HFONT fontBrand = CreateFontW(18, 0, 0, 0, FW_NORMAL, 0, 0, 0, DEFAULT_CHARSET, 0, 0, 0, 0, L"Segoe UI");
        HGDIOBJ oldFont = SelectObject(dc, fontBrand);
        SetTextColor(dc, RGB(140, 150, 160));
        TextOutW(dc, left, 56, L"ABSENTIA", 8);

        SYSTEMTIME st;
        GetLocalTime(&st);

        wchar_t timeText[16];
        swprintf_s(timeText, L"%02d:%02d", st.wHour, st.wMinute);
        HFONT fTime = CreateFontW(64, 0, 0, 0, FW_LIGHT, 0, 0, 0, DEFAULT_CHARSET, 0, 0, 0, 0, L"Segoe UI");
        SelectObject(dc, fTime);
        SetTextColor(dc, RGB(231, 233, 236));
        TextOutW(dc, left, 120, timeText, (int)wcslen(timeText));

        wchar_t dateText[64];
        swprintf_s(dateText, L"%d年%d月%d日", st.wYear, st.wMonth, st.wDay);
        HFONT fDate = CreateFontW(20, 0, 0, 0, FW_NORMAL, 0, 0, 0, DEFAULT_CHARSET, 0, 0, 0, 0, L"Segoe UI");
        SelectObject(dc, fDate);
        SetTextColor(dc, RGB(150, 160, 172));
        TextOutW(dc, left + 2, 196, dateText, (int)wcslen(dateText));

        const bool present = strcmp(g_state, "present") == 0;
        const bool absent = strcmp(g_state, "absent") == 0;
        const wchar_t* title = present ? L"检测到主人" : absent ? L"主人不在" : L"正在等待状态";
        const COLORREF color = present ? RGB(90, 220, 140) : RGB(231, 233, 236);

        HFONT fTitle = CreateFontW(34, 0, 0, 0, FW_LIGHT, 0, 0, 0, DEFAULT_CHARSET, 0, 0, 0, 0, L"Segoe UI");
        SelectObject(dc, fTitle);
        SetTextColor(dc, color);
        TextOutW(dc, left, 250, title, (int)wcslen(title));

        wchar_t sub[256];
        if (present)
            swprintf_s(sub, L"相似度 %.3f · 正在验证", g_sim);
        else if (absent)
            swprintf_s(sub, L"检测到人脸后自动恢复");
        else
            swprintf_s(sub, L"supervisor 未连接");

        HFONT fSub = CreateFontW(20, 0, 0, 0, FW_NORMAL, 0, 0, 0, DEFAULT_CHARSET, 0, 0, 0, 0, L"Segoe UI");
        SelectObject(dc, fSub);
        SetTextColor(dc, RGB(150, 160, 172));
        TextOutW(dc, left + 1, 292, sub, (int)wcslen(sub));

        HFONT fFoot = CreateFontW(17, 0, 0, 0, FW_NORMAL, 0, 0, 0, DEFAULT_CHARSET, 0, 0, 0, 0, L"Segoe UI");
        SelectObject(dc, fFoot);
        SetTextColor(dc, RGB(110, 118, 128));
        TextOutW(dc, left, rc.bottom - 84, L"按 右Shift 右Shift Esc Esc Esc 进入系统密码登录", 47);

        HFONT fMode = CreateFontW(15, 0, 0, 0, FW_NORMAL, 0, 0, 0, DEFAULT_CHARSET, 0, 0, 0, 0, L"Segoe UI");
        SelectObject(dc, fMode);
        SetTextColor(dc, RGB(92, 101, 112));
        TextOutW(dc, left, rc.bottom - 44, L"Winlogon overlay", 16);

        SelectObject(dc, oldFont);
        DeleteObject(fontBrand); DeleteObject(fTime); DeleteObject(fDate);
        DeleteObject(fTitle); DeleteObject(fSub); DeleteObject(fFoot); DeleteObject(fMode);

        EndPaint(h, &ps);
        return 0;
    }

    return DefWindowProc(h, m, w, l);
}

int WINAPI wWinMain(HINSTANCE hInst, HINSTANCE, LPWSTR, int)
{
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
        InvalidateRect(hwnd, nullptr, FALSE);
        UpdateWindow(hwnd);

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
