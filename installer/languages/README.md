# installer\languages — 第三方语言文件

安装脚本 `installer\absentia.iss` 的 `[Languages]` 支持 8 种语言。其中 6 种直接用
Inno Setup 编译器自带的 `compiler:Languages\*.isl`（不复制、不修改 Inno Setup 安装目录），
只有**中文**因为本地 Inno Setup 6 不带，放在本目录：

| 文件 | 语言 | LanguageID | CodePage | 来源 |
| --- | --- | --- | --- | --- |
| `ChineseSimplified.isl` | 简体中文 (zh-CN) | `$0804` | 936 | [jrsoftware/issrc → Files/Languages/ChineseSimplified.isl](https://github.com/jrsoftware/issrc/blob/main/Files/Languages/ChineseSimplified.isl) |
| `ChineseTraditional.isl` | 繁體中文 (zh-TW) | `$0404` | 950 | [jrsoftware/issrc → Files/Languages/ChineseTraditional.isl](https://github.com/jrsoftware/issrc/blob/main/Files/Languages/ChineseTraditional.isl) |

`LanguageID` / `LanguageCodePage` / `LanguageName` / 字体都写在文件自身的 `[LangOptions]` 里，
所以 `[Languages]` 条目只需要 `Name` + `MessagesFile`（Inno Setup 6 的 `[Languages]` 段**不接受**
`LanguageID` 参数，写了会编译报错）。

## 来源与许可

- 两份文件原样取自 Inno Setup 官方源码仓库 `jrsoftware/issrc` 的 `Files/Languages/` 目录
  （<https://jrsoftware.org/files/istrans/> 的下载链接就指向同一位置）。
- 文件自身声明适用于 **Inno Setup 6.5.0+**；本仓库用 **Inno Setup 6.7.3** 编译验证通过，
  两文件的 `[Messages]` 键与 `Default.isl` 完全对齐（缺失的键会自动回退到英文，这两份没有缺失）。
- 许可：**Inno Setup License**，Copyright (C) 1997-2026 Jordan Russell，
  Portions Copyright (C) 2000-2026 Martijn Laan。允许使用、修改、再分发；
  再分发源码文件时必须保留原有版权声明与许可文本（全文见 issrc 仓库根目录 `license.txt`）。
- 简体中文译文维护者：Zhenghan Yang (Kira)；繁體中文译文维护者：GoneTone 等（见各文件头部注释）。
- 本仓库只在这两份文件开头加了一段「来源/许可」注释，其余内容未做任何改动。

## 升级 Inno Setup 时

若编译器升到更高版本、`Default.isl` 新增了消息键，可用同样方式重新拉取这两份文件覆盖本目录
（并保留文件头的来源注释），或等官方 `Files/Languages/` 更新后再拉。
缺少的键不会导致编译失败——Inno Setup 会用 `Default.isl` 里的英文补齐。
