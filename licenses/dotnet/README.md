# .NET / Windows Desktop / Windows SDK 许可文本

本目录是随 Absentia 安装包分发的 .NET 相关许可与第三方声明。抓取/复制日期：2026-12-17。

## 文件与来源

| 文件 | 对应组件 | 来源（抓取日 2026-12-17） |
| :--- | :--- | :--- |
| `LICENSE-NETCore.TXT` | .NET Runtime 10.0.15 | NuGet 包 `Microsoft.NETCore.App.Runtime.win-x64` 10.0.15 的 `LICENSE.TXT`（原样复制） |
| `THIRD-PARTY-NOTICES-NETCore.TXT` | .NET Runtime 10.0.15 | 同上包的 `THIRD-PARTY-NOTICES.TXT`（原样复制，78,041 B） |
| `LICENSE-WindowsDesktop.TXT` | .NET Windows Desktop Runtime 10.0.15 | NuGet 包 `Microsoft.WindowsDesktop.App.Runtime.win-x64` 10.0.15 的 `LICENSE`（原样复制） |
| `THIRD-PARTY-NOTICES-WPF.TXT` | WPF（Windows Desktop Runtime 的一部分） | <https://github.com/dotnet/wpf/blob/v10.0.15/THIRD-PARTY-NOTICES.TXT> |
| `THIRD-PARTY-NOTICES-WinForms.TXT` | WinForms（Windows Desktop Runtime 的一部分） | <https://github.com/dotnet/winforms/blob/v10.0.15/THIRD-PARTY-NOTICES.TXT> |
| `NET-Library-License.txt` | `coreclr.dll`、`Microsoft.DiaSymReader.Native.amd64.dll`、`PresentationNative_cor3.dll`、`vcruntime140_cor3.dll`、`wpfgfx_cor3.dll` 等 | <https://dotnet.microsoft.com/en-us/dotnet_library_license.htm>（Microsoft .NET Library License 官方页面，2026-12-17 抓取后转为纯文本） |
| `Windows-SDK-License.txt` | `D3DCompiler_47_cor3.dll`；以及 `Microsoft.Windows.SDK.NET.dll`、`WinRT.Runtime.dll`（`Microsoft.Windows.SDK.NET.Ref` 10.0.26100.87） | <https://learn.microsoft.com/en-us/legal/windows-sdk/license>（官方 Markdown 源，2026-12-17 抓取） |
| `license-information-windows.md` | 说明 Windows 上 .NET 各二进制分别用哪种许可 | <https://github.com/dotnet/core/blob/main/license-information-windows.md>（官方说明，仅供参考，不是许可本身） |

版本核对：`artifacts/publish-final4/Absentia.deps.json` 的 `libraries` 列出
`runtimepack.Microsoft.NETCore.App.Runtime.win-x64/10.0.15`、
`runtimepack.Microsoft.WindowsDesktop.App.Runtime.win-x64/10.0.15`、
`runtimepack.Microsoft.Windows.SDK.NET.Ref/10.0.26100.87`。

WindowsDesktop runtimepack 只自带 `LICENSE`，不带 `THIRD-PARTY-NOTICES.TXT`；WPF / WinForms 的两份声明取自这两个仓库的 `v10.0.15` tag。
抓取时这两份内容与各自 `main` 分支逐字节一致（SHA-256 相同），但**微软并未在 runtimepack 内明确标注**这两份声明与 10.0.15 的对应关系，见 `../UNCONFIRMED.md`。

## 各二进制的许可归属（来自 `license-information-windows.md`）

- **.NET Library License**：`coreclr.dll`（以及以 single-file 方式发布的 .NET 运行时，原因见官方说明）、`Microsoft.DiaSymReader.Native.{x86|amd64|arm|arm64}.dll`、`PresentationNative_cor3.dll`、`vcruntime140_cor3.dll`、`wpfgfx_cor3.dll`。
- **Windows SDK License**：`D3DCompiler_47_cor3.dll`。`Microsoft.Windows.SDK.NET.Ref` 的 nuspec 把 `<licenseUrl>` 指向 `https://aka.ms/WinSDKLicenseURL`，即 Windows SDK License；`Microsoft.Windows.SDK.NET.dll` 与 `WinRT.Runtime.dll` 是否完全在 Windows SDK 的「Distributable Code」清单内未由该 nuspec 明确，见 `../UNCONFIRMED.md`。
- **MIT License**：其余二进制与文件（全文见 `../MIT.txt`、`LICENSE-NETCore.TXT`、`LICENSE-WindowsDesktop.TXT`）。
- **第三方声明**：`THIRD-PARTY-NOTICES-*.TXT`（包含 zlib、Json.NET、Ookii.Dialogs 等第三方组件声明）。

## 微软许可的再分发要求（原文摘录）

`NET-Library-License.txt` 第 3 条与 `Windows-SDK-License.txt` 的 Distribution Requirements 要求再分发者：

- 仅在应用程序中使用 Distributable Code，不得作为独立分发；
- 要求下游分销商与最终用户同意**至少与本协议同等保护**的条款；
- 就本应用程序的分发或使用产生的索赔（除仅基于未修改 Distributable Code 的索赔外）为 Microsoft 抗辩、赔偿并使其免受损害；
- 不得使用 Microsoft 商标，不得作出微软背书的暗示；不得修改或删除微软/其供应商的通知。

这些 flow-down 条款还需写入 Absentia 的最终用户许可协议（EULA）；本目录只负责随附微软许可全文与声明。

## 未确认

见 `../UNCONFIRMED.md` 第 4、5 项。
