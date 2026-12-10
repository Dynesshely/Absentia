// Overlay.exe —— 在 WinSta0\Winlogon 桌面上画全屏窗口，验证 overlay 可行性
#include <windows.h>
#include <cstdio>
#include <vector>

static void Log(const char* fmt, ...)
{
    FILE* f = nullptr;
    if (fopen_s(&f, "C:\\ProgramData\\Absentia\\overlay.log", "a") != 0 || f == nullptr)
        return;
    SYSTEMTIME st; GetLocalTime(&st);
    fprintf(f, "%04d-%02d-%02d %02d:%02d:%02d ", st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond);
    va_list a; va_start(a, fmt); vfprintf(f, fmt, a); va_end(a);
    fputc('\n', f); fclose(f);
}

static bool SaveScreenBmp(const wchar_t* path)
{
    HDC hdc = GetDC(NULL);
    if (!hdc) return false;
    const int w = GetSystemMetrics(SM_CXSCREEN), h = GetSystemMetrics(SM_CYSCREEN);
    HDC mem = CreateCompatibleDC(hdc);
    HBITMAP bmp = CreateCompatibleBitmap(hdc, w, h);
    SelectObject(mem, bmp);
    BitBlt(mem, 0, 0, w, h, hdc, 0, 0, SRCCOPY);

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
    if (!f) { ReleaseDC(NULL, hdc); return false; }
    fwrite(&bfh, 1, sizeof(bfh), f);
    fwrite(&bih, 1, sizeof(bih), f);
    fwrite(bits.data(), 1, size, f);
    fclose(f);

    DeleteObject(bmp); DeleteDC(mem); ReleaseDC(NULL, hdc);
    return true;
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

    const BOOL ok = PrintWindow(hwnd, mem, PW_RENDERFULLCONTENT);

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
    return ok != FALSE;
}

LRESULT CALLBACK WndProc(HWND h, UINT m, WPARAM w, LPARAM l)
{
    if (m == WM_DESTROY) { PostQuitMessage(0); return 0; }
    if (m == WM_PAINT)
    {
        PAINTSTRUCT ps; HDC dc = BeginPaint(h, &ps);
        RECT rc; GetClientRect(h, &rc);

        HBRUSH bg = CreateSolidBrush(RGB(12, 15, 20));
        FillRect(dc, &rc, bg);
        DeleteObject(bg);

        // 醒目的测试框
        HPEN pen = CreatePen(PS_SOLID, 6, RGB(255, 64, 64));
        HGDIOBJ oldPen = SelectObject(dc, pen);
        HGDIOBJ oldBrush = SelectObject(dc, GetStockObject(NULL_BRUSH));
        Rectangle(dc, 40, 40, rc.right - 40, rc.bottom - 40);
        SelectObject(dc, oldPen); SelectObject(dc, oldBrush); DeleteObject(pen);

        SetBkMode(dc, TRANSPARENT);
        SetTextColor(dc, RGB(240, 244, 248));
        HFONT font = CreateFontW(48, 0, 0, 0, FW_SEMIBOLD, 0, 0, 0, DEFAULT_CHARSET, 0, 0, 0, 0, L"Segoe UI");
        HGDIOBJ oldFont = SelectObject(dc, font);
        const wchar_t* line1 = L"Absentia Overlay";
        const wchar_t* line2 = L"running on WinSta0\\Winlogon";
        TextOutW(dc, 80, 110, line1, (int)wcslen(line1));
        SelectObject(dc, font);
        HFONT font2 = CreateFontW(26, 0, 0, 0, FW_NORMAL, 0, 0, 0, DEFAULT_CHARSET, 0, 0, 0, 0, L"Segoe UI");
        SelectObject(dc, font2);
        TextOutW(dc, 80, 180, line2, (int)wcslen(line2));
        SelectObject(dc, oldFont);
        DeleteObject(font); DeleteObject(font2);

        EndPaint(h, &ps);
        return 0;
    }
    return DefWindowProc(h, m, w, l);
}

int WINAPI wWinMain(HINSTANCE hInst, HINSTANCE, LPWSTR, int)
{
    Log("overlay start, session=%lu", (unsigned long)0);
    HDESK desk = GetThreadDesktop(GetCurrentThreadId());
    wchar_t deskName[256] = {};
    DWORD needed = 0;
    if (desk) GetUserObjectInformationW(desk, UOI_NAME, deskName, sizeof(deskName), &needed);
    Log("desktop=%ls", deskName);

    WNDCLASSEXW wc = { sizeof(wc) };
    wc.lpfnWndProc = WndProc;
    wc.hInstance = hInst;
    wc.hCursor = LoadCursor(nullptr, IDC_ARROW);
    wc.lpszClassName = L"AbsentiaOverlayTest";
    if (!RegisterClassExW(&wc))
    {
        Log("RegisterClassEx failed: %lu", GetLastError());
        return 1;
    }

    const int w = GetSystemMetrics(SM_CXSCREEN);
    const int h = GetSystemMetrics(SM_CYSCREEN);
    HWND hwnd = CreateWindowExW(
        WS_EX_TOPMOST | WS_EX_TOOLWINDOW,
        L"AbsentiaOverlayTest", L"Absentia Overlay",
        WS_POPUP | WS_VISIBLE,
        0, 0, w, h, nullptr, nullptr, hInst, nullptr);
    if (!hwnd)
    {
        Log("CreateWindowEx failed: %lu", GetLastError());
        return 2;
    }
    Log("window created %p visible=%d screen=%dx%d", hwnd, (int)IsWindowVisible(hwnd), w, h);

    UpdateWindow(hwnd);

    Sleep(1500);
    const bool shot = SaveScreenBmp(L"C:\\ProgramData\\Absentia\\overlay.bmp");
    Log("screen capture saved=%d (may be blank on secure desktop)", (int)shot);

    const bool selfShot = SaveWindowBmp(hwnd, L"C:\\ProgramData\\Absentia\\overlay-self.bmp");
    Log("PrintWindow saved=%d", (int)selfShot);

    // Z-order：看我们上面还有没有别的窗口
    int above = 0;
    HWND prev = GetWindow(hwnd, GW_HWNDPREV);
    while (prev && above < 6)
    {
        wchar_t cls[256] = {};
        GetClassNameW(prev, cls, 256);
        Log("  above: class=%ls visible=%d", cls, (int)IsWindowVisible(prev));
        above++;
        prev = GetWindow(prev, GW_HWNDPREV);
    }
    Log("windows above us: total=%d", above);

    // 10 秒后自行退出，方便测试时不用手动清理
    MSG msg = {};
    const ULONGLONG deadline = GetTickCount64() + 10000;
    while (GetTickCount64() < deadline)
    {
        while (PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE))
        {
            if (msg.message == WM_QUIT) goto done;
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
        Sleep(50);
    }
done:
    Log("overlay exit");
    return 0;
}
