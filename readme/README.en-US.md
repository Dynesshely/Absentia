<div align="center">
  <a href="https://github.com/Dynesshely/Absentia"><img src="../assets/readme/banner.svg" alt="Absentia — Face-presence auto-lock for Windows"></a>
</div>

<p align="center">
  <b>Present, it guards. Absent, it locks.</b><br>
  <sub>Your camera tells whether you're at the computer: leave and it locks, come back and it unlocks. · Face-presence auto-lock for Windows 10 / 11</sub>
</p>

<!-- languages:start · node scripts/lang-bar.mjs -->
<p align="center">
  <a href="../README.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/zh-CN-inactive-dark.svg"><img src="../assets/readme/languages/zh-CN-inactive-light.svg" alt="简体中文" height="32"></picture></a>
  <a href="README.en-US.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/en-US-active-dark.svg"><img src="../assets/readme/languages/en-US-active-light.svg" alt="English" height="32"></picture></a>
  <a href="README.ja-JP.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/ja-JP-inactive-dark.svg"><img src="../assets/readme/languages/ja-JP-inactive-light.svg" alt="日本語" height="32"></picture></a>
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
  <a href="#preview">Preview</a> · <a href="#why">Why</a> · <a href="#features">Features</a> · <a href="#arch">Architecture</a> · <a href="#install">Install</a> · <a href="#i18n">i18n</a> · <a href="#commercial">Commercial licensing</a>
</p>

---

<a id="preview"></a>
## Interface preview

<table>
  <tr>
    <td width="50%" align="center"><img src="../assets/readme/shot-settings-overview.png" alt="Absentia Settings · Overview"><br><sub><b>Settings · Overview</b> — status before settings</sub></td>
    <td width="50%" align="center"><img src="../assets/readme/shot-settings-lock.png" alt="Absentia Settings · Lock screen and overlay"><br><sub><b>Lock screen &amp; overlay</b> — three lock modes</sub></td>
  </tr>
  <tr>
    <td width="50%" align="center"><img src="../assets/readme/shot-editor.png" alt="Absentia lock screen layout editor"><br><sub><b>Lock screen layout editor</b> — a WYSIWYG overlay canvas</sub></td>
    <td width="50%" align="center"><img src="../assets/readme/shot-settings-en-US.png" alt="Absentia English UI"><br><sub><b>9 locales</b> — follows the Windows display language by default</sub></td>
  </tr>
</table>

<a id="why"></a>
## What it solves

This isn't an anti-theft tool — it's about preventing **accidental input**:

- You get up and leave, and your cat walks over the keyboard — typing gibberish or sending a message by accident
- You forget to lock the screen and come back to find your kids have been clicking around on it

So it doesn't do full-disk encryption, and it doesn't replace Windows sign-in security policy. What it does is **presence awareness + lock on absence + unlock on return**.

<a id="features"></a>
## Core capabilities

| Capability | Description |
| :--- | :--- |
| **Presence detection** | Camera + YuNet detection + SFace recognition; supports local cameras and network streams (`camera.url`) |
| **Lock on absence** | Three modes: lightweight overlay (no lock) · system lock (full-screen takeover) · overlay first, lock later (recommended) |
| **Automatic face unlock** | Owner recognized → the Credential Provider automatically submits the TPM-sealed password |
| **Escape hatch** | `RightShift RightShift Esc Esc Esc` switches to system password sign-in; `Ctrl+Alt+Del` always works |
| **Safe fallback** | The CP only takes over the lock screen when the password is sealed and the owner is present; otherwise it always yields to the system password / PIN |
| **Silent watch · Celadon UI** | All-new WPF interface: seven settings navigation groups, a status card, a lock-screen layout editor, and a four-step wizard; the window remembers its position / size / last page, and the settings window is a singleton |
| **Multilingual** | 9 locales, following the Windows system UI language by default; the installer includes an 8-language setup wizard |
| **Reliability & power** | Suspend / resume handling, lock-screen timeout re-poke, crash recovery, global exception safe state, bounded CP timeouts |
| **Lock-screen background** | Solid color / static image / live Wallpaper Engine frame / video; component-based layout (clock / date / status / hint card) |
| **Credential security** | Password sealed with a Windows TPM machine key; submitted automatically only while the owner is present |

<a id="arch"></a>
## Core pipeline

```text
Absentia.exe (user session)
  ├─ Capture camera frames → YuNet detection + SFace recognition
  ├─ State machine: Present / Absent / Paused / SafeLocked
  ├─ When absent, choose the lock mode from settings
  └─ When locked, push live Wallpaper Engine frames to the service via \\.\pipe\AbsentiaWeFrame
        │
        ▼
SupervisorSvc.exe (Windows service, SYSTEM)
  ├─ Named pipe \\.\pipe\AbsentiaState aggregates presence state
  ├─ Detect lock from WTS session state → start / clean up Overlay, and watch the Overlay heartbeat
  ├─ Forward WE frames into Global\AbsentiaWeFrame (only SYSTEM can create it; visible across sessions)
  └─ Forward state to the Credential Provider
        │
        ▼
Overlay.exe (Winlogon secure desktop)
  ├─ Full-screen overlay UI (time / date / status / escape hint)
  ├─ Background: solid color / static image / live Wallpaper Engine frame (reads shared memory; falls back to solid color if no frames for 3 s)
  ├─ Low-level keyboard hook: swallow keys + exit on the escape sequence
  └─ Inject one driver-level click with HidPoke.exe to move LogonUI from the first lock screen to the credentials screen
        │
        ▼
AbsentiaCredentialProvider.dll (inside LogonUI)
  ├─ Lock-screen tile (face scan-line icon + status text)
  ├─ Auto-submit when the owner is present and the password is sealed
  └─ Retrieve password from TPM → CredPackAuthenticationBufferW → LsaLogonUser
```

## Key design decisions

| Decision | Rationale |
| :--- | :--- |
| **C# WPF main app** | UI, tray, settings, and face recognition in the user session |
| **C++ Credential Provider** | The system sign-in UI requires COM + LSA, which C# cannot do directly |
| **Windows service, not a scheduled task** | `schtasks` fails silently in the installer environment (Inno's `Parameters` doesn't escape backslashes); `sc.exe` is reliable |
| **TPM-sealed password** | The CP needs the plaintext password to build `KERB_INTERACTIVE_LOGON`; it is stored encrypted with a TPM machine key that cannot be exported |
| **HIDMaestro virtual mouse** | The secure desktop discards synthetic `SendInput` input (until real user interaction); only a driver-level virtual HID gets through |
| **NativeAOT-published HidPoke** | Cold start drops from 183 ms to 4 ms, making lock-screen response noticeably faster |

<a id="install"></a>
## Installation

Download the current release (`v0.7.0`) from [Releases](https://github.com/Dynesshely/Absentia/releases):

```text
Absentia-0.7.0-Setup.exe
```

The installer will:

1. Install to `C:\Program Files\Absentia`
2. Ask for the setup language in 8 languages (Simplified Chinese / English / Japanese / Korean / Traditional Chinese / French / German / Spanish)
3. Show the license agreement page — you must accept `licenses/LICENSE-AGREEMENT.txt` to continue
4. Register the Credential Provider (64-bit view)
5. Create the `AbsentiaSupervisor` Windows service (starts at boot)
6. Create Start menu / desktop shortcuts (Glimpse icon)
7. After installation, `C:\Program Files\Absentia\licenses\` holds the full text of all third-party licenses and the source offer

The first launch opens a **setup wizard**: Welcome → enter your account password (TPM-sealed) → camera check → Done.

> [!NOTE]
> Installation requires administrator rights and changes the sign-in chain: it registers a Credential Provider, installs a virtual HID driver, and creates a SYSTEM service.
> Validate on a machine where these changes are acceptable first; the uninstaller removes the registry entries, service, and driver together.

<a id="i18n"></a>
## Internationalization

The initial release supports **9 locales**: `zh-CN` · `zh-Hans` · `zh-TW` · `en-US` · `ja-JP` · `ko-KR` · `fr-FR` · `de-DE` · `es-ES`.

- Follows the **current Windows UI language** by default; you can also choose manually under "Settings → General → Interface language" (restart Absentia to apply)
- The setup wizard supports 8 languages, which you choose at launch; the setup language is remembered
- All UI strings (about 700) live in `src/Absentia.App/Localization/Strings/*.json`

## Configuration

Key entries in `%LOCALAPPDATA%\Absentia\settings.json`:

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
<summary>Debug log locations</summary>

| File | Contents |
| :--- | :--- |
| `%LOCALAPPDATA%\Absentia\logs\*.log` | Main app log (state, recognition, errors) |
| `C:\ProgramData\Absentia\supervisor.log` | Service log (lock-screen detection, overlay lifecycle) |
| `C:\ProgramData\Absentia\cp.log` | Credential Provider log |
| `C:\ProgramData\Absentia\overlay.log` | Overlay log (windows, clicks, Z-order) |
| `C:\ProgramData\Absentia\hidpoke-lock.log` | Secure desktop click log |

</details>

## Known limitations

1. **The secure desktop (Winlogon) is a protected system area**: third-party windows cannot reliably cover LogonUI. We work around this with a driver-level click + hiding LogonUI + delayed overlay display, but one HidPoke click is still needed to get LogonUI onto the credentials screen.
2. **The HIDMaestro driver requires a one-time administrator install** (self-signed certificate; no test-signing mode needed).
3. **TPM is bound to this machine**: after switching machines or reinstalling Windows, the password must be sealed again.
4. **Overlay depends on .NET**: HidPoke is a single NativeAOT file, but HIDMaestro.Core still needs to be distributed with the package.

## Project structure

```text
src/
  Absentia.App/        WPF main app (MVVM) + Localization, 9 locales
  Absentia.Core/       State machine, settings, templates, positioning, logging
  Absentia.Interop/    Win32 P/Invoke / tray icon
  Absentia.Core.Tests/ 602 unit tests
cp/
  AbsentiaCredentialProvider/  C++ COM credential provider
  cp-test/                     Overlay / Supervisor / SupervisorSvc / TpmSeal / HidPoke
  third_party/hidmaestro/      Virtual HID driver SDK
installer/             Inno Setup scripts (8-language messages + LicenseFile)
licenses/              Full third-party license texts + SOURCE-OFFER / UNCONFIRMED
tools/                 Build / ops / license-check scripts
assets/                Icons and README assets
```

## Building from source

- **.NET SDK 11** (`global.json` pins `11.0.100`; target frameworks `net10.0-windows` / `net10.0-windows10.0.26100.0`)
- The C++ side (Credential Provider, Overlay, SupervisorSvc, HidPoke) is built separately with MSBuild; output goes to `artifacts/cp` and `artifacts/cp-test`
- ONNX models are not checked in; first run `pwsh -File tools/fetch-models.ps1` to download YuNet / SFace

```powershell
dotnet build Absentia.slnx -c Release
dotnet test  src/Absentia.Core.Tests/Absentia.Core.Tests.csproj
```

See [.github/workflows/release.yml](../.github/workflows/release.yml) and [installer/absentia.iss](../installer/absentia.iss) (Inno Setup) for the actual release and packaging parameters; before packaging locally, run `pwsh -File tools/check-licenses.ps1` to verify the license files are complete.

<a id="commercial"></a>
## Commercial licensing & branding

> [!IMPORTANT]
> **Enterprise deployment requires a separate commercial license or additional authorization.** This includes internal bulk deployment, closed-source / commercial redistribution, OEM / white-label, and any branding customization.

Absentia's public source code is released under the [Apache License 2.0](.././LICENSE), and personal and open-source use may proceed under that license; for the enterprise scenarios above, please obtain our written commercial authorization first (subject to a signed commercial license agreement).

We also offer **branding customization services**:

- Product name / icon / logo / installer / About page branding
- Preset default policies, themes, and UI language; preset installer language and license copy
- Internal bulk deployment planning, SLAs, and compliance packs (third-party license list / SBOM)
- Custom features and integrations as needed

Commercial licensing / branding inquiries: **dynesshely@gmail.com** (please include your company, use case, and scale)

---

## Star History

<p align="center">
  <a href="https://star-history.com/#Dynesshely/Absentia&Date">
    <img src="https://api.star-history.com/svg?repos=Dynesshely/Absentia&type=Date&theme=dark" alt="Star History Chart" width="760">
  </a>
</p>

---

## License

**Project code: [Apache License 2.0](.././LICENSE)** — commercial use, modification, and redistribution are permitted; includes an express patent grant and a patent retaliation clause.

Third-party dependency list, copyright notices, and full license texts:

- [THIRD-PARTY-NOTICES.md](.././THIRD-PARTY-NOTICES.md) — itemized list and LGPL obligations
- [licenses/](.././licenses/) — complete license texts (Apache-2.0, LGPL-2.1, MIT, BSD-2/3, .NET Runtime, WindowsDesktop, Windows SDK, OpenCV, models, etc.); installed to `{app}\licenses\` (38 files)
- Installer agreement page: [licenses/LICENSE-AGREEMENT.txt](.././licenses/LICENSE-AGREEMENT.txt) — must be accepted to continue installation
- LGPL source offer: [licenses/SOURCE-OFFER.md](.././licenses/SOURCE-OFFER.md); unresolved items: [licenses/UNCONFIRMED.md](.././licenses/UNCONFIRMED.md)

### Third-party dependencies

| Dependency | Purpose | License | Distribution |
| :--- | :--- | :--- | :--- |
| [OpenCvSharp4](https://github.com/shimat/opencvsharp) + `.runtime.win` 4.13.0 | Face detection / recognition | Apache-2.0 | NuGet, distributed with the app |
| YuNet `face_detection_yunet_2023mar.onnx` | Face detection model | MIT | Copied to `models/` in the build output |
| SFace `face_recognition_sface_2021dec.onnx` | Face recognition model | Apache-2.0 | Copied to `models/` in the build output |
| [libvlc](https://www.videolan.org/vlc/libvlc.html) (VideoLAN.LibVLC.Windows 3.0.24) | Video wallpaper decoding | LGPL-2.1-or-later | Separate files under `libvlc/win-x64/`, replaceable by the user |
| LibVLCSharp / LibVLCSharp.WPF 3.10.2 | .NET bindings for libvlc | LGPL-2.1-or-later | NuGet, managed DLLs |
| [HIDMaestro](https://github.com/hifihedgehog/HIDMaestro) 2.4.2 | Driver-level virtual mouse (secure desktop clicks) | MIT (bundles usbip-win2 BSD-2-Clause and DsHidMini BSD-3-Clause) | `cp/third_party/hidmaestro/` |
| [nlohmann/json](https://github.com/nlohmann/json) 3.11.3 | JSON parsing on the CP side (header-only) | MIT | `cp/third_party/nlohmann/` |
| System.Security.Cryptography.ProtectedData 9.0.0 | Data Protection API bindings | MIT | NuGet |
| .NET 10 Runtime / WindowsDesktop / Windows SDK | Self-contained runtime | MIT + .NET Library License + Windows SDK License | Shipped with the publish output |
| [Inno Setup](https://jrsoftware.org/isinfo.php) 6.7.3 | Installer | Inno Setup License | Build tool only (not distributed with the product); terms in `licenses/Inno-Setup-License.txt` |

> **LGPL-2.1 obligations for libvlc**: it is used as a dynamic library and always ships as separate, replaceable files (`libvlc/win-x64/`, never packed into a single file). Distributions include the full LGPL-2.1 license text and source-retrieval instructions, and allow the user to replace the library. See [licenses/SOURCE-OFFER.md](.././licenses/SOURCE-OFFER.md) and [licenses/README.md](.././licenses/README.md) for details.

> Test-time dependencies (xunit / coverlet / Microsoft.NET.Test.Sdk) are not distributed with the product and are not in the list above.

---

<p align="center"><sub>Absentia · Latin for "absence" · camera-based presence awareness so you never walk away unlocked</sub></p>
