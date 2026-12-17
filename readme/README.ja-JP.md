<div align="center">
  <a href="https://github.com/Dynesshely/Absentia"><img src="../assets/readme/banner.svg" alt="Absentia — Windows 向けの顔認証自動ロック"></a>
</div>

<p align="center">
  <b>在席すれば守り、離席すればロック。</b><br>
  <sub>カメラで在席を判断し、離れればロック、戻ればロック解除。 · Windows 10 / 11 向けの顔検出オートロック</sub>
</p>

<!-- languages:start · node scripts/lang-bar.mjs -->
<p align="center">
  <a href="../README.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/zh-CN-inactive-dark.svg"><img src="../assets/readme/languages/zh-CN-inactive-light.svg" alt="简体中文" height="32"></picture></a>
  <a href="README.en-US.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/en-US-inactive-dark.svg"><img src="../assets/readme/languages/en-US-inactive-light.svg" alt="English" height="32"></picture></a>
  <a href="README.ja-JP.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/ja-JP-active-dark.svg"><img src="../assets/readme/languages/ja-JP-active-light.svg" alt="日本語" height="32"></picture></a>
  <a href="README.ko-KR.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/ko-KR-inactive-dark.svg"><img src="../assets/readme/languages/ko-KR-inactive-light.svg" alt="한국어" height="32"></picture></a>
  <br>
  <a href="README.es-ES.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/es-ES-inactive-dark.svg"><img src="../assets/readme/languages/es-ES-inactive-light.svg" alt="Español" height="32"></picture></a>
  <a href="README.fr-FR.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/fr-FR-inactive-dark.svg"><img src="../assets/readme/languages/fr-FR-inactive-light.svg" alt="Français" height="32"></picture></a>
  <a href="README.de-DE.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/de-DE-inactive-dark.svg"><img src="../assets/readme/languages/de-DE-inactive-light.svg" alt="Deutsch" height="32"></picture></a>
  <a href="README.ru-RU.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/ru-RU-inactive-dark.svg"><img src="../assets/readme/languages/ru-RU-inactive-light.svg" alt="Русский" height="32"></picture></a>
</p>
<!-- languages:end -->

<p align="center">
  <a href="https://github.com/Dynesshely/Absentia/releases/latest"><img alt="Release" src="https://img.shields.io/github/v/release/Dynesshely/Absentia?style=flat-square&labelColor=0B0D10&color=1A1E24&label=release"></a>
  <img alt="Platform: Windows 10 / 11" src="https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-1A1E24?style=flat-square&labelColor=0B0D10">
  <img alt=".NET 10" src="https://img.shields.io/badge/.NET-10.0-1A1E24?style=flat-square&labelColor=0B0D10">
  <img alt="C# + C++" src="https://img.shields.io/badge/C%23-C%2B%2B-1A1E24?style=flat-square&labelColor=0B0D10">
  <img alt="i18n: 9 locales" src="https://img.shields.io/badge/i18n-9%20locales-1A1E24?style=flat-square&labelColor=0B0D10">
  <a href=".././LICENSE"><img alt="License: Apache-2.0" src="https://img.shields.io/badge/license-Apache--2.0-E7E9EC?style=flat-square&labelColor=0B0D10&logo=opensourceinitiative&logoColor=E7E9EC"></a>
  <a href="https://github.com/Dynesshely/Absentia/actions/workflows/release.yml"><img alt="release workflow" src="https://github.com/Dynesshely/Absentia/actions/workflows/release.yml/badge.svg"></a>
</p>

<p align="center">
  <a href="#preview">画面プレビュー</a> · <a href="#why">なぜ</a> · <a href="#features">主な機能</a> · <a href="#arch">アーキテクチャ</a> · <a href="#install">インストール</a> · <a href="#i18n">多言語対応</a> · <a href="#commercial">商用ライセンス</a>
</p>

---

<a id="preview"></a>
## 画面プレビュー

<table>
  <tr>
    <td width="50%" align="center"><img src="../assets/readme/shot-settings-overview.png" alt="Absentia 設定 · 概要"><br><sub><b>設定 · 概要</b> — 状態が設定より先</sub></td>
    <td width="50%" align="center"><img src="../assets/readme/shot-settings-lock.png" alt="Absentia 設定 · ロック画面とマスク"><br><sub><b>ロック画面とマスク</b> — 3 つのロック形態</sub></td>
  </tr>
  <tr>
    <td width="50%" align="center"><img src="../assets/readme/shot-editor.png" alt="Absentia ロック画面レイアウトエディター"><br><sub><b>ロック画面レイアウトエディター</b> — 見たままを編集できるマスク キャンバス</sub></td>
    <td width="50%" align="center"><img src="../assets/readme/shot-settings-en-US.png" alt="Absentia 英語 UI"><br><sub><b>9 ロケール</b> — 既定では Windows の言語に追従</sub></td>
  </tr>
</table>

<a id="why"></a>
## 解決する課題

「泥棒対策」ではなく、**誤操作対策**です：

- 席を立った隙に猫がキーボードへ飛び乗り、意味不明な文字列を打ち込んだり、メッセージを誤送信したりする
- ロックをかけ忘れて戻ってみると、家の子どもに画面を勝手に触られていた

そのため、全ディスク暗号化は行わず、Windows のサインイン セキュリティ ポリシーを置き換えることもしません。目指しているのは**在席検知 + 離席時のロック + 復帰時のロック解除**です。

<a id="features"></a>
## 主な機能

| 機能 | 説明 |
| :--- | :--- |
| **在席検知** | カメラ + YuNet 検出 + SFace 認識。ローカル カメラとネットワーク ストリーム（`camera.url`）に対応 |
| **離席時ロック** | 3 つのモードから選択可能：軽量マスク（ロックしない） · システムのロック画面（全画面を引き継ぐ） · まずマスク、後でロック（おすすめ） |
| **顔認証による自動ロック解除** | オーナーを認識 → Credential Provider が TPM でシールしたパスワードを自動送信 |
| **脱出経路** | `右Shift 右Shift Esc Esc Esc` でシステムのパスワード ログインへ。`Ctrl+Alt+Del` は常に有効 |
| **安全フォールバック** | CP がロック画面を引き継ぐのは「シール済みパスワード + オーナー在席」の場合のみ。それ以外はすべてシステムのパスワード / PIN に譲る |
| **静かな見守り · 青磁 UI** | 一新した WPF UI：7 グループの設定ナビゲーション、状態カード、ロック画面レイアウトエディター、4 ステップのガイド。ウィンドウは位置 / サイズ / 最後のページを記憶し、設定ウィンドウは単一インスタンス |
| **多言語** | 9 ロケール。既定では Windows のシステム UI 言語に追従。インストーラーには 8 言語のインストール ウィザードを同梱 |
| **信頼性と電源** | suspend / resume への対応、ロック画面のタイムアウト時 re-poke、クラッシュからの復旧、グローバル例外のセーフ ステート、CP のタイムアウト上限 |
| **ロック画面の背景** | 単色 / 静止画 / Wallpaper Engine のリアルタイム映像 / 動画。コンポーネント化されたレイアウト（時計 / 日付 / 状態 / ヒント カード） |
| **資格情報の安全性** | Windows TPM のマシン キーでパスワードをシール。オーナー在席時のみ自動送信 |

<a id="arch"></a>
## コア フロー

```text
Absentia.exe（ユーザー セッション）
  ├─ カメラ フレーム取得 → YuNet 検出 + SFace 認識
  ├─ 状態マシン：Present / Absent / Paused / SafeLocked
  ├─ 離席時は設定に従ってロック形態を選択
  └─ ロック時は Wallpaper Engine のリアルタイム映像を \\.\pipe\AbsentiaWeFrame 経由でサービスへ転送
        │
        ▼
SupervisorSvc.exe（Windows サービス、SYSTEM）
  ├─ 名前付きパイプ \\.\pipe\AbsentiaState で在席状態を集約
  ├─ WTS セッション状態からロックを判定 → Overlay を起動 / クリーンアップし、Overlay のハートビートを監視
  ├─ WE フレームを Global\AbsentiaWeFrame へ保存（作成できるのは SYSTEM のみ、セッションをまたいで参照可能）
  └─ 状態を Credential Provider へ転送
        │
        ▼
Overlay.exe（Winlogon セキュア デスクトップ）
  ├─ 全画面マスク UI（時刻 / 日付 / 状態 / escape のヒント）
  ├─ 背景：単色 / 静止画 / Wallpaper Engine のリアルタイム フレーム（共有メモリを読み、フレームがなければ 3 秒で単色に戻る）
  ├─ 低レベル キーボード フック：キー入力を飲み込み、escape シーケンスで終了
  └─ HidPoke.exe でドライバー レベルのクリックを 1 回注入し、LogonUI をロック画面の最初の画面から資格情報画面へ切り替える
        │
        ▼
AbsentiaCredentialProvider.dll（LogonUI 内部）
  ├─ ロック画面のタイル（スキャンライン付きの顔アイコン + 状態テキスト）
  ├─ オーナーが在席し、パスワードがシール済みのときに自動送信
  └─ TPM からパスワードを取り出す → CredPackAuthenticationBufferW → LsaLogonUser
```

## 主な設計判断

| 判断 | 理由 |
| :--- | :--- |
| **C# WPF メイン アプリ** | ユーザー セッション内の UI、トレイ、設定、顔認識 |
| **C++ Credential Provider** | システムのサインイン画面は COM + LSA が必須で、C# では直接実装できない |
| **スケジュール タスクではなく Windows サービス** | `schtasks` はインストーラー環境で黙って失敗する（Inno の `Parameters` はバックスラッシュをエスケープしない）。`sc.exe` は確実 |
| **TPM でシールしたパスワード** | CP は `KERB_INTERACTIVE_LOGON` を組み立てるために平文パスワードを必要とする。TPM のマシン キーで暗号化して保存し、キーはエクスポート不可 |
| **HIDMaestro 仮想マウス** | セキュア デスクトップは、ユーザーが実際に操作するまで `SendInput` の合成入力を破棄する。ドライバー レベルの仮想 HID だけが通過できる |
| **HidPoke を NativeAOT で配布** | コールド スタートが 183 ms から 4 ms に短縮され、ロック画面の応答が明らかに速くなった |

<a id="install"></a>
## インストール

[Releases](https://github.com/Dynesshely/Absentia/releases) から現行バージョン（`v0.7.0`）をダウンロードします：

```text
Absentia-0.7.0-Setup.exe
```

インストーラーは次の処理を行います：

1. `C:\Program Files\Absentia` にインストール
2. インストール言語を 8 言語から選択（簡体字中国語 / English / 日本語 / 韓国語 / 繁体字中国語 / Français / Deutsch / Español）
3. ライセンス契約ページを表示 —— `licenses/LICENSE-AGREEMENT.txt` に同意しないと先へ進めません
4. Credential Provider を登録（64 ビット ビュー）
5. `AbsentiaSupervisor` Windows サービスを作成（起動時に自動開始）
6. スタート メニュー / デスクトップにショートカットを作成（Glimpse アイコン）
7. インストール後、`C:\Program Files\Absentia\licenses\` で第三者ライセンスの全文とソースコード提供の申し出を確認できます

初回起動時には**セットアップ ウィザード**が表示されます：ようこそ → アカウント パスワードの登録（TPM でシール）→ カメラ チェック → 完了。

> [!NOTE]
> インストールには管理者権限が必要で、ログイン経路に変更を加えます：Credential Provider の登録、仮想 HID ドライバーのインストール、SYSTEM サービスの作成。
> これらの変更を許容できるマシンで先に検証してください。アンインストーラーはレジストリ項目、サービス、ドライバーをまとめて削除します。

<a id="i18n"></a>
## 多言語対応

初回リリースでは **9 ロケール**に対応しています：`zh-CN` · `zh-Hans` · `zh-TW` · `en-US` · `ja-JP` · `ko-KR` · `fr-FR` · `de-DE` · `es-ES`。

- 既定では **Windows の現在の UI 言語**に追従。手動で選ぶ場合は「設定 → 一般 → 表示言語」から変更できます（Absentia の再起動後に反映）
- インストール ウィザードは 8 言語に対応し、起動時に選択できます。インストール言語は記憶されます
- すべての UI 文言（約 700 件）は `src/Absentia.App/Localization/Strings/*.json` に格納されています

## 設定

`%LOCALAPPDATA%\Absentia\settings.json` の主な項目：

```json
{
  "camera": { "index": 0, "url": null },
  "detection": { "leaveTimeoutSec": 10, "returnGraceSec": 1.5 },
  "identity": { "enabled": true, "threshold": 0.363 },
  "lock": {
    "mode": "topmostThenOverlay",
    "overlaySwitchSec": 8,
    "escapeSequence": ["RightShift", "RightShift", "Esc", "Esc", "Esc"],
    "hidMouseProfile": "logitech-g502-hero"
  }
}
```

<details>
<summary>デバッグ ログの場所</summary>

| ファイル | 内容 |
| :--- | :--- |
| `%LOCALAPPDATA%\Absentia\logs\*.log` | メイン プログラムのログ（状態、認識、エラー） |
| `C:\ProgramData\Absentia\supervisor.log` | サービスのログ（ロック画面の検出、Overlay のライフサイクル） |
| `C:\ProgramData\Absentia\cp.log` | Credential Provider のログ |
| `C:\ProgramData\Absentia\overlay.log` | Overlay のログ（ウィンドウ、クリック、Z-order） |
| `C:\ProgramData\Absentia\hidpoke-lock.log` | セキュア デスクトップのクリック ログ |

</details>

## 既知の制限

1. **セキュア デスクトップ（Winlogon）はシステムの保護領域**：サードパーティのウィンドウは LogonUI を安定して前面に出すことができません。私たちは「ドライバー レベルのクリック + LogonUI の非表示 + overlay の遅延表示」で回避していますが、LogonUI をロック画面の最初の画面から資格情報画面へ切り替えるには、やはり HidPoke による 1 回のクリックが必要です。
2. **HIDMaestro ドライバーは管理者権限で 1 回インストールが必要**（自己署名証明書。テスト署名モードは不要）。
3. **TPM はこのマシンにバインド**：別のマシンに移した場合や OS を再インストールした場合は、パスワードをシールし直す必要があります。
4. **Overlay は .NET に依存**：HidPoke は NativeAOT の単一ファイルですが、HIDMaestro.Core は引き続きパッケージに同梱して配布する必要があります。

## プロジェクト構成

```text
src/
  Absentia.App/        WPF メイン プログラム（MVVM）+ Localization 9 ロケール
  Absentia.Core/       状態マシン、設定、テンプレート、ウィンドウ配置、ログ
  Absentia.Interop/    Win32 P/Invoke / トレイ アイコン
  Absentia.Core.Tests/ 602 個の単体テスト
cp/
  AbsentiaCredentialProvider/  C++ COM 資格情報プロバイダー
  cp-test/                     Overlay / Supervisor / SupervisorSvc / TpmSeal / HidPoke
  third_party/hidmaestro/      仮想 HID ドライバー SDK
installer/             Inno Setup スクリプト（8 言語メッセージ + LicenseFile）
licenses/              第三者ライセンス全文 + SOURCE-OFFER / UNCONFIRMED
tools/                 ビルド / 運用 / ライセンス検証スクリプト
assets/                アイコンと README 素材
```

## ソースからのビルド

- **.NET SDK 11**（`global.json` では `11.0.100` に固定。ターゲット フレームワークは `net10.0-windows` / `net10.0-windows10.0.26100.0`）
- C++ 側（Credential Provider、Overlay、SupervisorSvc、HidPoke）は MSBuild で個別にビルドし、成果物は `artifacts/cp`、`artifacts/cp-test` に出力されます
- ONNX モデルはリポジトリに含まれないため、先に `pwsh -File tools/fetch-models.ps1` を実行して YuNet / SFace をダウンロードします

```powershell
dotnet build Absentia.slnx -c Release
dotnet test  src/Absentia.Core.Tests/Absentia.Core.Tests.csproj
```

リリースとパッケージングの実際のパラメーターは [.github/workflows/release.yml](../.github/workflows/release.yml) と [installer/absentia.iss](../installer/absentia.iss)（Inno Setup）にあります。ローカルでパッケージする前に `pwsh -File tools/check-licenses.ps1` でライセンス ファイルが完全かどうかを検証してください。

<a id="commercial"></a>
## 商用ライセンスとブランド カスタマイズ

> [!IMPORTANT]
> **企業での導入には、別途商用ライセンスまたは追加の許諾が必要です。** 社内への一括導入、クローズドソース / 商用での再配布、OEM / ホワイト ラベル、およびあらゆるブランド カスタマイズ用途が含まれます。

Absentia の公開ソースは [Apache License 2.0](.././LICENSE) で公開しており、個人利用とオープンソースの場面ではこのライセンスに従って利用できます。上記の企業向け用途では、先に書面による商用ライセンスを取得してください（双方が署名した商用ライセンス契約に準じます）。

**ブランド カスタマイズ サービス**も提供しています：

- 製品名 / アイコン / ロゴ / インストーラー / About ページのブランディング
- 既定のポリシー、テーマ、UI 言語をプリセット。インストーラー言語とライセンス文言もプリセット
- 社内向け一括展開プラン、SLA、コンプライアンス資料一式（第三者ライセンス一覧 / SBOM）
- ニーズに合わせた機能と統合のカスタマイズ

商用ライセンス / ブランド カスタマイズのお問い合わせ：**dynesshely@gmail.com**（会社名、用途、規模を明記してください）

---

## Star History

<p align="center">
  <a href="https://star-history.com/#Dynesshely/Absentia&Date">
    <img src="https://api.star-history.com/svg?repos=Dynesshely/Absentia&type=Date&theme=dark" alt="Star History チャート" width="760">
  </a>
</p>

---

## ライセンス

**本プロジェクトのコード：[Apache License 2.0](.././LICENSE)** —— 商用利用、改変、再配布を許可。明示的な特許許諾と特許報復条項を伴います。

第三者依存関係の一覧、著作権表示、ライセンス全文：

- [THIRD-PARTY-NOTICES.md](.././THIRD-PARTY-NOTICES.md) —— 項目ごとの一覧と LGPL 義務の説明
- [licenses/](.././licenses/) —— ライセンス全文（Apache-2.0、LGPL-2.1、MIT、BSD-2/3、.NET Runtime、WindowsDesktop、Windows SDK、OpenCV、モデルなど）。インストール時に `{app}\licenses\` へ同梱（38 ファイル）
- インストール契約ページ：[licenses/LICENSE-AGREEMENT.txt](.././licenses/LICENSE-AGREEMENT.txt) —— 同意しないとインストールを続行できません
- LGPL ソースコード提供の申し出：[licenses/SOURCE-OFFER.md](.././licenses/SOURCE-OFFER.md)、未確認事項：[licenses/UNCONFIRMED.md](.././licenses/UNCONFIRMED.md)

### 第三者依存関係

| 依存関係 | 用途 | ライセンス | 配布形態 |
| :--- | :--- | :--- | :--- |
| [OpenCvSharp4](https://github.com/shimat/opencvsharp) + `.runtime.win` 4.13.0 | 顔検出 / 認識 | Apache-2.0 | NuGet、プログラムに同梱して配布 |
| YuNet `face_detection_yunet_2023mar.onnx` | 顔検出モデル | MIT | ビルド出力として `models/` に配置 |
| SFace `face_recognition_sface_2021dec.onnx` | 顔認識モデル | Apache-2.0 | ビルド出力として `models/` に配置 |
| [libvlc](https://www.videolan.org/vlc/libvlc.html)（VideoLAN.LibVLC.Windows 3.0.24） | 動画壁紙のデコード | LGPL-2.1-or-later | `libvlc/win-x64/` の独立したファイル、ユーザーが差し替え可能 |
| LibVLCSharp / LibVLCSharp.WPF 3.10.2 | libvlc の .NET バインディング | LGPL-2.1-or-later | NuGet、マネージド DLL |
| [HIDMaestro](https://github.com/hifihedgehog/HIDMaestro) 2.4.2 | ドライバー レベルの仮想マウス（セキュア デスクトップでのクリック） | MIT（usbip-win2 BSD-2-Clause、DsHidMini BSD-3-Clause を含む） | `cp/third_party/hidmaestro/` |
| [nlohmann/json](https://github.com/nlohmann/json) 3.11.3 | CP 側の JSON 解析（header-only） | MIT | `cp/third_party/nlohmann/` |
| System.Security.Cryptography.ProtectedData 9.0.0 | データ保護 API のバインディング | MIT | NuGet |
| .NET 10 Runtime / WindowsDesktop / Windows SDK | 自己完結型ランタイム | MIT + .NET Library License + Windows SDK License | publish とともに配布 |
| [Inno Setup](https://jrsoftware.org/isinfo.php) 6.7.3 | インストーラー | Inno Setup License | ビルド ツールのみ（製品には同梱しない）。条項は `licenses/Inno-Setup-License.txt` |

> **libvlc の LGPL-2.1 義務**：動的ライブラリとして使用し、インストール パッケージ内では常に独立した差し替え可能なファイル（`libvlc/win-x64/`、単一ファイルには詰め込まない）です。配布時にはパッケージとともに LGPL-2.1 の全文とソースコードの入手方法を提供し、ユーザーがこのライブラリを差し替えられるようにします。詳細は [licenses/SOURCE-OFFER.md](.././licenses/SOURCE-OFFER.md) と [licenses/README.md](.././licenses/README.md) を参照してください。

> テスト用の依存関係（xunit / coverlet / Microsoft.NET.Test.Sdk）は製品に同梱されず、上記の一覧には含まれません。

---

<p align="center"><sub>Absentia · ラテン語で「不在」 · カメラの在席検知で、ロックし忘れのない離席を</sub></p>
