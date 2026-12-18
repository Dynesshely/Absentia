<div align="center">
  <a href="https://github.com/Dynesshely/Absentia"><img src="../assets/readme/banner.svg" alt="Absentia — Windows용 얼굴 인식 자동 잠금"></a>
</div>

<p align="center">
  <b>자리에 있으면 지켜 주고, 자리를 비우면 잠급니다.</b><br>
  <sub>카메라로 PC 앞에 있는지 판단해, 떠나면 잠그고 돌아오면 잠금을 풉니다. · Windows 10 / 11용 얼굴 인식 자동 잠금</sub>
</p>

<!-- languages:start · node scripts/lang-bar.mjs -->
<p align="center">
  <a href="../README.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/zh-CN-inactive-dark.svg"><img src="../assets/readme/languages/zh-CN-inactive-light.svg" alt="简体中文" height="32"></picture></a>
  <a href="README.en-US.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/en-US-inactive-dark.svg"><img src="../assets/readme/languages/en-US-inactive-light.svg" alt="English" height="32"></picture></a>
  <a href="README.ja-JP.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/ja-JP-inactive-dark.svg"><img src="../assets/readme/languages/ja-JP-inactive-light.svg" alt="日本語" height="32"></picture></a>
  <a href="README.ko-KR.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/ko-KR-active-dark.svg"><img src="../assets/readme/languages/ko-KR-active-light.svg" alt="한국어" height="32"></picture></a>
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
  <a href="#preview">화면 미리보기</a> · <a href="#why">왜</a> · <a href="#features">핵심 기능</a> · <a href="#arch">아키텍처</a> · <a href="#install">설치</a> · <a href="#i18n">다국어</a> · <a href="#commercial">상업 라이선스</a>
</p>

---

<a id="preview"></a>
## 화면 미리보기

<table>
  <tr>
    <td width="50%" align="center"><img src="../assets/readme/shot-settings-overview.png" alt="Absentia 설정 · 개요"><br><sub><b>설정 · 개요</b> — 설정보다 상태가 먼저</sub></td>
    <td width="50%" align="center"><img src="../assets/readme/shot-settings-lock.png" alt="Absentia 설정 · 잠금 화면과 마스크"><br><sub><b>잠금 화면과 마스크</b> — 세 가지 잠금 방식</sub></td>
  </tr>
  <tr>
    <td width="50%" align="center"><img src="../assets/readme/shot-editor.png" alt="Absentia 잠금 화면 레이아웃 편집기"><br><sub><b>잠금 화면 레이아웃 편집기</b> — 보이는 그대로 편집하는 마스크 캔버스</sub></td>
    <td width="50%" align="center"><img src="../assets/readme/shot-settings-en-US.png" alt="Absentia 영어 UI"><br><sub><b>9개 로캘</b> — 기본은 Windows 언어를 따름</sub></td>
  </tr>
</table>

<a id="why"></a>
## 해결하는 문제

「도둑 방지」가 아니라 **오조작 방지**입니다:

- 자리를 비운 사이 고양이가 키보드 위로 뛰어올라 엉뚱한 문자열을 찍거나 메시지를 잘못 보내는 경우
- 잠금을 잊고 돌아와 보니 집 아이가 화면을 마음대로 건드린 경우

그래서 전체 디스크 암호화는 하지 않으며 Windows 로그인 보안 정책을 대신하지도 않습니다. 이 프로그램이 하는 일은 **재석 감지 + 이석 시 잠금 + 복귀 시 잠금 해제**입니다.

<a id="features"></a>
<a id="arch"></a>
## 핵심 아키텍처

<p align="center">
  <picture>
    <source type="image/svg+xml" srcset="../assets/readme/architecture-core.svg">
    <img src="../assets/readme/architecture-core.png" alt="Absentia 핵심 아키텍처: 카메라 → YuNet → SFace → 재석 상태 머신 → 세 가지 잠금 화면 방식 → SupervisorSvc → Overlay → Credential Provider → TPM 봉인 해제 → LSA 로그온, 오른쪽에 열 가지 핵심 기능 표시" width="100%">
  </picture>
</p>

Absentia를 한 줄로 읽기: **카메라 프레임 캡처 → YuNet 감지 → SFace 인식 → 재석 상태 머신 → 세 가지 잠금 화면 방식 → SYSTEM 조정 계층(SupervisorSvc) → Winlogon Overlay → Credential Provider → TPM 봉인 해제 → LSA 로그온**. 열 가지 핵심 기능은 같은 그림 오른쪽에 나열되어 있습니다. 편집 가능한 벡터 원본: [`architecture-core.svg`](../assets/readme/architecture-core.svg).

## 핵심 설계 결정

| 결정 | 이유 |
| :--- | :--- |
| **C# WPF 메인 프로그램** | 사용자 세션 안의 UI, 트레이, 설정, 얼굴 인식 |
| **C++ Credential Provider** | 시스템 로그인 화면은 COM + LSA가 필수이며, C#으로는 직접 구현할 수 없음 |
| **예약 작업이 아닌 Windows 서비스** | `schtasks`는 설치 관리자 환경에서 조용히 실패함(Inno의 `Parameters`는 백슬래시를 이스케이프하지 않음). `sc.exe`는 안정적 |
| **TPM으로 봉인한 비밀번호** | CP가 `KERB_INTERACTIVE_LOGON`을 구성하려면 평문 비밀번호가 필요함. TPM 컴퓨터 키로 암호화해 저장하며 키는 내보낼 수 없음 |
| **HIDMaestro 가상 마우스** | 보안 데스크톱은 사용자의 실제 입력이 있기 전까지 `SendInput`의 합성 입력을 버림. 드라이버 수준의 가상 HID만 통과할 수 있음 |
| **NativeAOT로 HidPoke 배포** | 콜드 스타트가 183 ms에서 4 ms로 줄어 잠금 화면 응답이 눈에 띄게 빨라짐 |

<a id="install"></a>
## 설치

[Releases](https://github.com/Dynesshely/Absentia/releases)에서 현재 버전(`v0.7.0`)을 내려받습니다:

```text
Absentia-0.7.0-Setup.exe
```

설치 프로그램은 다음을 수행합니다:

1. `C:\Program Files\Absentia`에 설치
2. 설치 언어를 8개 언어 중에서 선택(중국어 간체 / English / 일본어 / 한국어 / 중국어 번체 / Français / Deutsch / Español)
3. 라이선스 계약 페이지 표시 —— `licenses/LICENSE-AGREEMENT.txt`에 동의해야 계속 진행할 수 있음
4. Credential Provider 등록(64비트 보기)
5. `AbsentiaSupervisor` Windows 서비스 생성(부팅 시 자동 시작)
6. 시작 메뉴 / 바탕 화면 바로 가기 생성(Glimpse 아이콘)
7. 설치 후 `C:\Program Files\Absentia\licenses\`에서 모든 제3자 라이선스 전문과 소스 코드 제공 제안을 확인할 수 있음

처음 실행하면 **설정 마법사**가 표시됩니다: 환영 → 계정 비밀번호 입력(TPM 봉인) → 카메라 확인 → 완료.

> [!NOTE]
> 설치에는 관리자 권한이 필요하며 로그인 경로를 변경합니다: Credential Provider 등록, 가상 HID 드라이버 설치, SYSTEM 서비스 생성.
> 이러한 변경을 감수할 수 있는 컴퓨터에서 먼저 검증하세요. 제거 프로그램은 레지스트리 항목, 서비스, 드라이버를 함께 정리합니다.

<a id="i18n"></a>
## 다국어

첫 출시부터 **9개 로캘**을 지원합니다: `zh-CN` · `zh-Hans` · `zh-TW` · `en-US` · `ja-JP` · `ko-KR` · `fr-FR` · `de-DE` · `es-ES`.

- 기본값은 **Windows의 현재 UI 언어**를 따르며, 「설정 → 일반 → 인터페이스 언어」에서 직접 선택할 수도 있습니다(Absentia 재시작 후 적용)
- 설치 마법사는 8개 언어를 지원하며 시작할 때 직접 고릅니다. 선택한 설치 언어는 기억됩니다
- 모든 UI 문구(약 700개)는 `src/Absentia.App/Localization/Strings/*.json`에 들어 있습니다

## 구성

`%LOCALAPPDATA%\Absentia\settings.json`의 주요 항목:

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
<summary>디버그 로그 위치</summary>

| 파일 | 내용 |
| :--- | :--- |
| `%LOCALAPPDATA%\Absentia\logs\*.log` | 메인 프로그램 로그(상태, 인식, 오류) |
| `C:\ProgramData\Absentia\supervisor.log` | 서비스 로그(잠금 화면 감지, Overlay 수명 주기) |
| `C:\ProgramData\Absentia\cp.log` | Credential Provider 로그 |
| `C:\ProgramData\Absentia\overlay.log` | Overlay 로그(창, 클릭, Z-order) |
| `C:\ProgramData\Absentia\hidpoke-lock.log` | 보안 데스크톱 클릭 로그 |

</details>

## 알려진 제한

1. **보안 데스크톱(Winlogon)은 시스템 보호 영역**: 서드파티 창은 LogonUI를 안정적으로 덮을 수 없습니다. 저희는 「드라이버 수준 클릭 + LogonUI 숨김 + overlay 지연 표시」로 우회하지만, LogonUI를 잠금 화면 첫 화면에서 자격 증명 화면으로 전환하려면 여전히 HidPoke 클릭 한 번이 필요합니다.
2. **HIDMaestro 드라이버는 관리자 권한으로 한 번 설치해야 함**(자체 서명 인증서, 테스트 서명 모드 불필요).
3. **TPM은 이 컴퓨터에 바인딩**: 다른 컴퓨터로 옮기거나 OS를 다시 설치하면 비밀번호를 다시 봉인해야 합니다.
4. **Overlay는 .NET에 의존**: HidPoke는 NativeAOT 단일 파일이지만 HIDMaestro.Core는 여전히 패키지와 함께 배포해야 합니다.

## 프로젝트 아키텍처

<p align="center">
  <picture>
    <source type="image/svg+xml" srcset="../assets/readme/architecture-project.svg">
    <img src="../assets/readme/architecture-project.png" alt="Absentia 프로젝트 아키텍처: src / .NET 10 사용자 세션(App, Core, Interop, Tests), cp / C++ 보안 데스크톱 구성 요소(CredentialProvider, Overlay, Supervisor, SupervisorSvc, TpmSeal, HidPoke), installer/tools/assets, 그리고 빌드 및 릴리스 파이프라인과 모듈 간 계약" width="100%">
  </picture>
</p>

`src/` 는 C# / .NET 10 사용자 세션이고 `cp/` 는 C++ / Win32 COM 보안 데스크톱 구성 요소입니다. 그림에는 빌드 및 릴리스 파이프라인과 함께 명명된 파이프, 데이터 디렉터리, TPM, HID 드라이버 같은 모듈 간 계약도 담겨 있습니다. 편집 가능한 벡터 원본: [`architecture-project.svg`](../assets/readme/architecture-project.svg).

## 소스에서 빌드

- **.NET SDK 11**(`global.json`에서 `11.0.100`으로 고정. 대상 프레임워크 `net10.0-windows` / `net10.0-windows10.0.26100.0`)
- C++ 쪽(Credential Provider, Overlay, SupervisorSvc, HidPoke)은 MSBuild로 따로 빌드하며, 결과물은 `artifacts/cp`, `artifacts/cp-test`에 출력됩니다
- ONNX 모델은 저장소에 들어 있지 않으므로 먼저 `pwsh -File tools/fetch-models.ps1`을 실행해 YuNet / SFace를 내려받습니다

```powershell
dotnet build Absentia.slnx -c Release
dotnet test  src/Absentia.Core.Tests/Absentia.Core.Tests.csproj
```

릴리스 및 패키징의 실제 매개변수는 [.github/workflows/release.yml](../.github/workflows/release.yml)과 [installer/absentia.iss](../installer/absentia.iss)(Inno Setup)를 참고하세요. 로컬에서 패키징하기 전에 `pwsh -File tools/check-licenses.ps1`로 라이선스 파일이 완전한지 확인합니다.

<a id="commercial"></a>
## 상업 라이선스와 브랜드 맞춤

> [!IMPORTANT]
> **기업 배포에는 별도의 상업 라이선스나 추가 허가가 필요합니다.** 기업 내부 대량 배포, 클로즈드 소스 / 상업적 재배포, OEM / 화이트 라벨, 모든 브랜드 맞춤 용도가 포함됩니다.

Absentia의 공개 소스는 [Apache License 2.0](.././LICENSE)으로 공개되며, 개인 및 오픈 소스 용도로는 해당 라이선스에 따라 사용할 수 있습니다. 위의 기업 시나리오에는 먼저 서면 상업 라이선스를 받아야 합니다(양측이 서명한 상업 라이선스 계약이 기준입니다).

**브랜드 맞춤 서비스**도 제공합니다:

- 제품명 / 아이콘 / 로고 / 설치 프로그램 / 정보 페이지 브랜딩
- 기본 정책, 테마, UI 언어 사전 설정. 설치 프로그램 언어와 라이선스 문구 사전 설정
- 기업 내부 대량 배포 방안, SLA, 컴플라이언스 자료 패키지(제3자 라이선스 목록 / SBOM)
- 필요에 맞춘 기능 및 연동 맞춤 개발

상업 라이선스 / 브랜드 맞춤 문의: **dynesshely@gmail.com**(회사, 용도, 규모를 함께 적어 주세요)

---

## Star History

<p align="center">
  <a href="https://star-history.com/#Dynesshely/Absentia&Date">
    <img src="https://api.star-history.com/svg?repos=Dynesshely/Absentia&type=Date&theme=dark" alt="Star History 차트" width="760">
  </a>
</p>

---

## 라이선스

**이 프로젝트의 코드: [Apache License 2.0](.././LICENSE)** —— 상업적 이용, 수정, 재배포를 허용하며 명시적 특허 허여와 특허 보복 조항이 포함됩니다.

제3자 의존성 목록, 저작권 고지, 라이선스 전문:

- [THIRD-PARTY-NOTICES.md](.././THIRD-PARTY-NOTICES.md) —— 항목별 목록과 LGPL 의무 설명
- [licenses/](.././licenses/) —— 라이선스 전문(Apache-2.0, LGPL-2.1, MIT, BSD-2/3, .NET Runtime, WindowsDesktop, Windows SDK, OpenCV, 모델 등). 설치 시 `{app}\licenses\`에 함께 포함(파일 38개)
- 설치 계약 페이지: [licenses/LICENSE-AGREEMENT.txt](.././licenses/LICENSE-AGREEMENT.txt) —— 동의해야 설치를 계속할 수 있습니다
- LGPL 소스 코드 제공 제안: [licenses/SOURCE-OFFER.md](.././licenses/SOURCE-OFFER.md), 미확인 사항: [licenses/UNCONFIRMED.md](.././licenses/UNCONFIRMED.md)

### 제3자 의존성

| 의존성 | 용도 | 라이선스 | 배포 형태 |
| :--- | :--- | :--- | :--- |
| [OpenCvSharp4](https://github.com/shimat/opencvsharp) + `.runtime.win` 4.13.0 | 얼굴 감지 / 인식 | Apache-2.0 | NuGet, 프로그램과 함께 배포 |
| YuNet `face_detection_yunet_2023mar.onnx` | 얼굴 감지 모델 | MIT | 빌드 출력으로 `models/`에 배치 |
| SFace `face_recognition_sface_2021dec.onnx` | 얼굴 인식 모델 | Apache-2.0 | 빌드 출력으로 `models/`에 배치 |
| [libvlc](https://www.videolan.org/vlc/libvlc.html)(VideoLAN.LibVLC.Windows 3.0.24) | 동영상 배경 화면 디코딩 | LGPL-2.1-or-later | `libvlc/win-x64/`에 별도 파일, 사용자가 교체 가능 |
| LibVLCSharp / LibVLCSharp.WPF 3.10.2 | libvlc의 .NET 바인딩 | LGPL-2.1-or-later | NuGet, 관리 DLL |
| [HIDMaestro](https://github.com/hifihedgehog/HIDMaestro) 2.4.2 | 드라이버 수준 가상 마우스(보안 데스크톱 클릭) | MIT(usbip-win2 BSD-2-Clause, DsHidMini BSD-3-Clause 포함) | `cp/third_party/hidmaestro/` |
| [nlohmann/json](https://github.com/nlohmann/json) 3.11.3 | CP 측 JSON 파싱(header-only) | MIT | `cp/third_party/nlohmann/` |
| System.Security.Cryptography.ProtectedData 9.0.0 | 데이터 보호 API 바인딩 | MIT | NuGet |
| .NET 10 Runtime / WindowsDesktop / Windows SDK | 자체 포함 런타임 | MIT + .NET Library License + Windows SDK License | publish와 함께 배포 |
| [Inno Setup](https://jrsoftware.org/isinfo.php) 6.7.3 | 설치 관리자 | Inno Setup License | 빌드 도구 전용(제품에 배포하지 않음). 조항은 `licenses/Inno-Setup-License.txt` |

> **libvlc의 LGPL-2.1 의무**: 동적 라이브러리로 사용하며, 설치 패키지 안에서도 항상 독립적으로 교체 가능한 파일(`libvlc/win-x64/`, 단일 파일에 넣지 않음)입니다. 배포 시 패키지와 함께 LGPL-2.1 전문과 소스 코드 입수 방법을 제공하고 사용자가 해당 라이브러리를 교체할 수 있게 합니다. 자세한 내용은 [licenses/SOURCE-OFFER.md](.././licenses/SOURCE-OFFER.md)와 [licenses/README.md](.././licenses/README.md)를 참고하세요.

> 테스트용 의존성(xunit / coverlet / Microsoft.NET.Test.Sdk)은 제품과 함께 배포되지 않으며 위 목록에 포함되지 않습니다.

---

<p align="center"><sub>Absentia · 라틴어로 「부재」 · 카메라 기반 재석 감지로, 잠금을 놓치지 않는 자리 비움을</sub></p>
