// 日志启动时轮转的共用 helper（Overlay.cpp / SupervisorSvc.cpp / Supervisor.cpp / Provider.cpp）。
// 只在每个进程第一次写日志前调用一次：当前文件超过 8 MiB 就把旧文件改名为 <路径>.1（覆盖更老的 .1）。
// 平时追加日志仍然沿用原来的 fopen("a")，不增加每行 stat；失败一律静默，不改变日志格式。
#pragma once

#include <windows.h>
#include <string>

namespace absentia
{
// 当前文件超过这个大小才轮转；轮转后只保留 1 个旧文件（<log>.1），再往后旧文件被覆盖。
inline constexpr unsigned long long kLogRotateBytes = 8ull * 1024ull * 1024ull;

// 当前日志文件大小；不存在 / 不是文件 / 查询失败都返回 0。
inline unsigned long long LogFileSize(const wchar_t* path)
{
    if (path == nullptr || *path == L'\0')
        return 0;

    WIN32_FILE_ATTRIBUTE_DATA data = {};
    if (!GetFileAttributesExW(path, GetFileExInfoStandard, &data))
        return 0;
    if ((data.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0)
        return 0;
    return (static_cast<unsigned long long>(data.nFileSizeHigh) << 32) | data.nFileSizeLow;
}

// 程序启动、第一次写日志前调用：超过 maxBytes 才把当前日志挪到 <path>.1。
//   * 先覆盖已有 .1（MOVEFILE_REPLACE_EXISTING），只保留一个旧文件；
//   * 文件正被其它进程占用（共享冲突）时 MoveFileExW 会失败，保持原样继续追加，绝不抛出 / 弹窗；
//   * 调用方自己保证「每进程只调用一次」，常规日志写入路径没有额外文件系统调用。
inline void RotateLogFileOnStartup(const wchar_t* path, unsigned long long maxBytes = kLogRotateBytes)
{
    if (path == nullptr || *path == L'\0')
        return;
    if (LogFileSize(path) <= maxBytes)
        return;

    const std::wstring rotated = std::wstring(path) + L".1";
    // 一次原子替换即可；失败（源文件或旧 .1 被占用 / 权限不足）时不要先删旧 .1，
    // 否则源文件搬不走会把上一份旧日志也弄丢。保持现状、静默继续追加。
    MoveFileExW(path, rotated.c_str(), MOVEFILE_REPLACE_EXISTING);
}
}
