<div align="center">
  <a href="https://github.com/Dynesshely/Absentia"><img src="../assets/readme/banner.svg" alt="Absentia — Face-presence auto-lock for Windows"></a>
</div>

<p align="center">
  <b>Anwesend heißt bewacht, abwesend heißt gesperrt.</b><br>
  <sub>Die Kamera erkennt, ob du am Rechner bist: weggehen sperrt, zurückkommen entsperrt. · Face-presence auto-lock for Windows 10 / 11</sub>
</p>

<!-- languages:start · node scripts/lang-bar.mjs -->
<p align="center">
  <a href="../README.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/zh-CN-inactive-dark.svg"><img src="../assets/readme/languages/zh-CN-inactive-light.svg" alt="简体中文" height="32"></picture></a>
  <a href="README.en-US.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/en-US-inactive-dark.svg"><img src="../assets/readme/languages/en-US-inactive-light.svg" alt="English" height="32"></picture></a>
  <a href="README.ja-JP.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/ja-JP-inactive-dark.svg"><img src="../assets/readme/languages/ja-JP-inactive-light.svg" alt="日本語" height="32"></picture></a>
  <a href="README.ko-KR.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/ko-KR-inactive-dark.svg"><img src="../assets/readme/languages/ko-KR-inactive-light.svg" alt="한국어" height="32"></picture></a>
  <br>
  <a href="README.es-ES.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/es-ES-inactive-dark.svg"><img src="../assets/readme/languages/es-ES-inactive-light.svg" alt="Español" height="32"></picture></a>
  <a href="README.fr-FR.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/fr-FR-inactive-dark.svg"><img src="../assets/readme/languages/fr-FR-inactive-light.svg" alt="Français" height="32"></picture></a>
  <a href="README.de-DE.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/de-DE-active-dark.svg"><img src="../assets/readme/languages/de-DE-active-light.svg" alt="Deutsch" height="32"></picture></a>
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
  <a href="#preview">Vorschau</a> · <a href="#why">Warum</a> · <a href="#features">Funktionen</a> · <a href="#arch">Architektur</a> · <a href="#install">Installation</a> · <a href="#i18n">Internationalisierung</a> · <a href="#commercial">Kommerzielle Lizenz</a>
</p>

---

<a id="preview"></a>
## Vorschau der Oberfläche

<table>
  <tr>
    <td width="50%" align="center"><img src="../assets/readme/shot-settings-overview.png" alt="Absentia Einstellungen · Übersicht"><br><sub><b>Einstellungen · Übersicht</b> — Status vor Einstellungen</sub></td>
    <td width="50%" align="center"><img src="../assets/readme/shot-settings-lock.png" alt="Absentia Einstellungen · Sperre und Overlay"><br><sub><b>Sperre und Overlay</b> — drei Formen der Sperre</sub></td>
  </tr>
  <tr>
    <td width="50%" align="center"><img src="../assets/readme/shot-editor.png" alt="Absentia Editor für das Sperrbildschirm-Layout"><br><sub><b>Editor für das Sperrbildschirm-Layout</b> — WYSIWYG-Leinwand für das Overlay</sub></td>
    <td width="50%" align="center"><img src="../assets/readme/shot-settings-en-US.png" alt="Absentia English UI"><br><sub><b>9 Locales</b> — folgt standardmäßig der Windows-Sprache</sub></td>
  </tr>
</table>

<a id="why"></a>
## Welches Problem es löst

Es geht nicht um **Diebstahlschutz**, sondern um **Schutz vor versehentlicher Eingabe**:

- Du stehst auf und gehst weg, die Katze springt auf die Tastatur und tippt Zeichensalat / verschickt versehentlich Nachrichten
- Du vergisst zu sperren, kommst zurück und das Kind hat auf dem Bildschirm herumgeklickt

Deshalb verschlüsselt es nicht die ganze Festplatte und ersetzt auch keine Windows-Anmelderichtlinien; es macht **Anwesenheitserkennung + Sperren bei Abwesenheit + Entsperren bei Rückkehr**.

<a id="features"></a>
## Kernfunktionen

| Funktion | Beschreibung |
| :--- | :--- |
| **Anwesenheitserkennung** | Kamera + YuNet-Detektion + SFace-Identifikation; unterstützt lokale Kameras und Netzwerkstreams (`camera.url`) |
| **Sperren bei Abwesenheit** | Drei Varianten wählbar: leichtes Overlay (kein Sperren) · System sperren (Vollbildübernahme) · erst Overlay, später sperren (empfohlen) |
| **Automatische Entsperrung per Gesicht** | Besitzer erkannt → Credential Provider übergibt automatisch das TPM-versiegelte Passwort |
| **Notausgang** | `RightShift RightShift Esc Esc Esc` führt zur Anmeldung mit Systempasswort; `Strg+Alt+Entf` ist immer verfügbar |
| **Sicherer Rückfall** | Der CP übernimmt den Sperrbildschirm nur bei „versiegeltes Passwort + Besitzer anwesend“; in allen anderen Fällen bleibt es beim Systempasswort / PIN |
| **Stille Wache · Seladon-UI** | Neue WPF-Oberfläche: Navigation mit sieben Einstellungsgruppen, Statuskarte, Editor für das Sperrbildschirm-Layout, Assistent in vier Schritten; das Fenster merkt Position / Größe / letzte Seite, das Einstellungsfenster ist ein Singleton |
| **Mehrsprachig** | 9 Locales, folgt standardmäßig der Windows-UI-Sprache; das Installationspaket bringt einen Installationsassistenten in 8 Sprachen mit |
| **Zuverlässigkeit und Energie** | suspend / resume-Unterstützung, erneutes Anstoßen nach Sperr-Timeout, Wiederherstellung nach Absturz, globaler Sicherzustand bei Ausnahmen, begrenzter CP-Timeout |
| **Sperrbildschirm-Hintergrund** | Einfarbig / Standbild / Wallpaper Engine in Echtzeit / Video; komponentenbasiertes Layout (Uhr / Datum / Status / Hinweiskarte) |
| **Anmeldedaten-Sicherheit** | Windows-TPM-Maschinenschlüssel versiegelt das Passwort; Übergabe nur bei anwesendem Besitzer |

<a id="arch"></a>
## Kernablauf

```text
Absentia.exe (Benutzersitzung)
  ├─ Kamera-Frame aufnehmen → YuNet-Detektion + SFace-Identifikation
  ├─ Zustandsautomat: Present / Absent / Paused / SafeLocked
  ├─ bei Abwesenheit Sperrform laut Einstellungen wählen
  └─ beim Sperren Wallpaper-Engine-Bild live über \\.\pipe\AbsentiaWeFrame an den Dienst senden
        │
        ▼
SupervisorSvc.exe (Windows-Dienst, SYSTEM)
  ├─ Named Pipe \\.\pipe\AbsentiaState bündelt den Anwesenheitsstatus
  ├─ anhand des WTS-Sitzungsstatus Sperre erkennen → Overlay starten / aufräumen und Overlay-Heartbeat überwachen
  ├─ WE-Frames nach Global\AbsentiaWeFrame umlagern (nur SYSTEM legt den an, sitzungsübergreifend sichtbar)
  └─ Status an den Credential Provider weiterreichen
        │
        ▼
Overlay.exe (sicherer Winlogon-Desktop)
  ├─ Vollbild-Overlay (Uhrzeit / Datum / Status / Escape-Hinweis)
  ├─ Hintergrund: einfarbig / Standbild / Wallpaper-Engine-Liveframe (aus dem Shared Memory; ohne Frame nach 3 s zurück auf einfarbig)
  ├─ Low-Level-Tastatur-Hook: Tasten schlucken + Escape-Sequenz zum Verlassen
  └─ HidPoke.exe injiziert einen Klick auf Treiberebene und bringt LogonUI vom ersten Sperrbildschirm auf die Anmeldeansicht
        │
        ▼
AbsentiaCredentialProvider.dll (innerhalb LogonUI)
  ├─ Kachel auf dem Sperrbildschirm (Gesichtsscan-Symbol + Statustext)
  ├─ bei anwesendem Besitzer und versiegeltem Passwort automatisch übergeben
  └─ TPM holt das Passwort → CredPackAuthenticationBufferW → LsaLogonUser
```

## Zentrale Designentscheidungen

| Entscheidung | Grund |
| :--- | :--- |
| **C#-WPF-Hauptprogramm** | UI, Tray, Einstellungen und Gesichtserkennung in der Benutzersitzung |
| **C++ Credential Provider** | Die Systemanmeldung erfordert COM + LSA, mit C# ist das nicht direkt machbar |
| **Windows-Dienst statt geplanter Aufgabe** | `schtasks` scheitert in der Installer-Umgebung still (Innos `Parameters` maskiert Backslashes nicht), `sc.exe` ist zuverlässig |
| **TPM-versiegeltes Passwort** | Der CP braucht das Klartextpasswort, um `KERB_INTERACTIVE_LOGON` zu bilden; gespeichert wird es mit dem TPM-Maschinenschlüssel verschlüsselt, der Schlüssel ist nicht exportierbar |
| **Virtuelle Maus von HIDMaestro** | Der sichere Desktop verwirft synthetische `SendInput`-Eingaben (bis zur ersten echten Interaktion des Nutzers); durch kommt nur ein virtueller HID auf Treiberebene |
| **NativeAOT für HidPoke** | Kaltstart von 183 ms auf 4 ms, der Sperrbildschirm reagiert deutlich schneller |

<a id="install"></a>
## Installation

Aktuelle Version (`v0.7.0`) von den [Releases](https://github.com/Dynesshely/Absentia/releases) herunterladen:

```text
Absentia-0.7.0-Setup.exe
```

Der Installer:

1. installiert nach `C:\Program Files\Absentia`
2. fragt die Installationssprache in 8 Sprachen ab (简体中文 / English / 日本語 / 한국어 / 繁體中文 / Français / Deutsch / Español)
3. zeigt die Lizenzseite — `licenses/LICENSE-AGREEMENT.txt` muss akzeptiert werden, sonst geht es nicht weiter
4. registriert den Credential Provider (64-Bit-Ansicht)
5. legt den Windows-Dienst `AbsentiaSupervisor` an (Autostart beim Booten)
6. legt Verknüpfungen im Startmenü / auf dem Desktop an (Glimpse-Symbol)
7. nach der Installation stehen unter `C:\Program Files\Absentia\licenses\` alle Lizenztexte Dritter und das Quellcodeangebot bereit

Beim ersten Start erscheint ein **Einrichtungsassistent**: Willkommen → Kontopasswort hinterlegen (TPM-Versiegelung) → Kameraprüfung → fertig.

> [!NOTE]
> Die Installation erfordert Administratorrechte und greift in die Anmeldekette ein: Credential Provider registrieren, virtuellen HID-Treiber installieren, SYSTEM-Dienst anlegen.
> Bitte zuerst auf einem Rechner prüfen, auf dem diese Eingriffe akzeptabel sind; der Uninstaller entfernt Registrierungseinträge, Dienst und Treiber wieder.

<a id="i18n"></a>
## Internationalisierung

Zum Start **9 Locales**: `zh-CN` · `zh-Hans` · `zh-TW` · `en-US` · `ja-JP` · `ko-KR` · `fr-FR` · `de-DE` · `es-ES`.

- Standardmäßig gilt die **aktuelle Windows-UI-Sprache**; manuell wählbar unter „Einstellungen → Allgemein → Oberflächensprache“ (wirkt nach Neustart von Absentia)
- Der Installationsassistent unterstützt 8 Sprachen, du wählst sie beim Start; die Installationssprache wird gemerkt
- Alle Oberflächentexte (rund 700) liegen in `src/Absentia.App/Localization/Strings/*.json`

## Konfiguration

Wichtige Einträge in `%LOCALAPPDATA%\Absentia\settings.json`:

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
<summary>Speicherort der Debug-Logs</summary>

| Datei | Inhalt |
| :--- | :--- |
| `%LOCALAPPDATA%\Absentia\logs\*.log` | Log des Hauptprogramms (Status, Erkennung, Fehler) |
| `C:\ProgramData\Absentia\supervisor.log` | Dienst-Log (Sperrerkennung, Overlay-Lebenszyklus) |
| `C:\ProgramData\Absentia\cp.log` | Log des Credential Providers |
| `C:\ProgramData\Absentia\overlay.log` | Overlay-Log (Fenster, Klicks, Z-Order) |
| `C:\ProgramData\Absentia\hidpoke-lock.log` | Log der Klicks auf dem sicheren Desktop |

</details>

## Bekannte Einschränkungen

1. **Der sichere Desktop (Winlogon) ist ein geschützter Systembereich**: Fremde Fenster können sich nicht zuverlässig über LogonUI legen. Wir umgehen das mit „Klick auf Treiberebene + LogonUI ausblenden + Overlay verzögert anzeigen“, brauchen aber weiterhin einen HidPoke-Klick, damit LogonUI auf die Anmeldeansicht umschaltet.
2. **Der HIDMaestro-Treiber muss einmal mit Administratorrechten installiert werden** (selbstsigniertes Zertifikat, kein Testsignaturmodus nötig).
3. **TPM ist an die Maschine gebunden**: Nach Hardwarewechsel oder Neuinstallation des Systems muss das Passwort neu versiegelt werden.
4. **Das Overlay hängt von .NET ab**: HidPoke ist eine NativeAOT-Single-File-Anwendung, HIDMaestro.Core muss aber weiterhin mitgeliefert werden.

## Projektstruktur

```text
src/
  Absentia.App/        WPF-Hauptprogramm (MVVM) + Localization 9 Locale
  Absentia.Core/       Zustandsautomat, Einstellungen, Vorlagen, Positionierung, Logging
  Absentia.Interop/    Win32 P/Invoke / Tray-Symbol
  Absentia.Core.Tests/ 602 Unit-Tests
cp/
  AbsentiaCredentialProvider/  C++-COM-Credential-Provider
  cp-test/                     Overlay / Supervisor / SupervisorSvc / TpmSeal / HidPoke
  third_party/hidmaestro/      SDK für den virtuellen HID-Treiber
installer/             Inno-Setup-Skript (Meldungen in 8 Sprachen + LicenseFile)
licenses/              vollständige Texte der Lizenzen Dritter + SOURCE-OFFER / UNCONFIRMED
tools/                 Build- / Betriebs- / Lizenzprüfskripte
assets/                Symbole und README-Material
```

## Aus dem Quellcode bauen

- **.NET SDK 11** (`global.json` fixiert `11.0.100`; Zielframeworks `net10.0-windows` / `net10.0-windows10.0.26100.0`)
- Die C++-Seite (Credential Provider, Overlay, SupervisorSvc, HidPoke) wird separat mit MSBuild gebaut, Ausgabe nach `artifacts/cp`, `artifacts/cp-test`
- ONNX-Modelle liegen nicht im Repo; zuerst `pwsh -File tools/fetch-models.ps1` ausführen, um YuNet / SFace zu laden

```powershell
dotnet build Absentia.slnx -c Release
dotnet test  src/Absentia.Core.Tests/Absentia.Core.Tests.csproj
```

Die tatsächlichen Parameter für Release und Packaging stehen in [.github/workflows/release.yml](../.github/workflows/release.yml) und [installer/absentia.iss](../installer/absentia.iss) (Inno Setup); vor dem lokalen Packaging zuerst `pwsh -File tools/check-licenses.ps1` ausführen, um die Lizenzdateien auf Vollständigkeit zu prüfen.

<a id="commercial"></a>
## Kommerzielle Lizenz und Branding

> [!IMPORTANT]
> **Für den Unternehmenseinsatz ist eine kommerzielle Lizenz oder eine zusätzliche Genehmigung erforderlich.** Das umfasst die Masseninstallation im Unternehmen, Closed-Source- / kommerzielle Weitergabe, OEM / White-Label sowie jede Form von Branding.

Der öffentliche Quellcode von Absentia steht unter der [Apache License 2.0](.././LICENSE); private und Open-Source-Szenarien können ihn nach dieser Lizenz nutzen; für die genannten Unternehmensszenarien hol bitte vorab unsere schriftliche kommerzielle Genehmigung ein (maßgeblich ist die beiderseits unterzeichnete kommerzielle Lizenzvereinbarung).

Wir bieten außerdem **Branding-Dienstleistungen**:

- Branding von Produktname / Symbol / Logo / Installer / Über-Seite
- Voreingestellte Standardrichtlinien, Themes und Oberflächensprache; voreingestellte Installer-Sprache und Lizenztexte
- Masseninstallation im Unternehmen, SLA, Compliance-Paket (Liste der Lizenzen Dritter / SBOM)
- Individuelle Funktionen und Integrationen nach Bedarf

Kontakt für kommerzielle Lizenz / Branding: **dynesshely@gmail.com** (bitte Firma, Szenario und Größe angeben)

---

## Star History

<p align="center">
  <a href="https://star-history.com/#Dynesshely/Absentia&Date">
    <img src="https://api.star-history.com/svg?repos=Dynesshely/Absentia&type=Date&theme=dark" alt="Star History Chart" width="760">
  </a>
</p>

---

## Lizenz

**Code dieses Projekts: [Apache License 2.0](.././LICENSE)** — kommerzielle Nutzung, Änderung und Weitergabe erlaubt; enthält eine ausdrückliche Patentlizenz und eine Patentvergeltungsklausel.

Liste der Abhängigkeiten Dritter, Urheberrechtshinweise und vollständige Lizenztexte:

- [THIRD-PARTY-NOTICES.md](.././THIRD-PARTY-NOTICES.md) — Einzelaufstellung und Erläuterung der LGPL-Pflichten
- [licenses/](.././licenses/) — vollständige Lizenztexte (Apache-2.0, LGPL-2.1, MIT, BSD-2/3, .NET Runtime, WindowsDesktop, Windows SDK, OpenCV, Modelle u. a.); werden bei der Installation nach `{app}\licenses\` mitgeliefert (38 Dateien)
- Lizenzseite des Installers: [licenses/LICENSE-AGREEMENT.txt](.././licenses/LICENSE-AGREEMENT.txt) — muss akzeptiert werden, sonst keine Installation
- LGPL-Quellcodeangebot: [licenses/SOURCE-OFFER.md](.././licenses/SOURCE-OFFER.md); ungeklärte Punkte: [licenses/UNCONFIRMED.md](.././licenses/UNCONFIRMED.md)

### Abhängigkeiten Dritter

| Abhängigkeit | Zweck | Lizenz | Verteilung |
| :--- | :--- | :--- | :--- |
| [OpenCvSharp4](https://github.com/shimat/opencvsharp) + `.runtime.win` 4.13.0 | Gesichtsdetektion / -identifikation | Apache-2.0 | NuGet, wird mit dem Programm ausgeliefert |
| YuNet `face_detection_yunet_2023mar.onnx` | Modell zur Gesichtsdetektion | MIT | wird beim Build nach `models/` ausgegeben |
| SFace `face_recognition_sface_2021dec.onnx` | Modell zur Gesichtsidentifikation | Apache-2.0 | wird beim Build nach `models/` ausgegeben |
| [libvlc](https://www.videolan.org/vlc/libvlc.html) (VideoLAN.LibVLC.Windows 3.0.24) | Dekodierung von Video-Hintergründen | LGPL-2.1-or-later | separate Dateien in `libvlc/win-x64/`, vom Nutzer austauschbar |
| LibVLCSharp / LibVLCSharp.WPF 3.10.2 | .NET-Bindings für libvlc | LGPL-2.1-or-later | NuGet, verwaltete DLLs |
| [HIDMaestro](https://github.com/hifihedgehog/HIDMaestro) 2.4.2 | virtuelle Maus auf Treiberebene (Klick auf dem sicheren Desktop) | MIT (enthält usbip-win2 BSD-2-Clause, DsHidMini BSD-3-Clause) | `cp/third_party/hidmaestro/` |
| [nlohmann/json](https://github.com/nlohmann/json) 3.11.3 | JSON-Parsing auf der CP-Seite (header-only) | MIT | `cp/third_party/nlohmann/` |
| System.Security.Cryptography.ProtectedData 9.0.0 | Bindings für die Data Protection API | MIT | NuGet |
| .NET 10 Runtime / WindowsDesktop / Windows SDK | self-contained Runtime | MIT + .NET Library License + Windows SDK License | wird mit `publish` ausgeliefert |
| [Inno Setup](https://jrsoftware.org/isinfo.php) 6.7.3 | Installer | Inno Setup License | nur Build-Werkzeug (nicht mit dem Produkt ausgeliefert); Bedingungen in `licenses/Inno-Setup-License.txt` |

> **LGPL-2.1-Pflichten von libvlc**: libvlc wird als dynamische Bibliothek genutzt und liegt im Installationspaket immer als separat austauschbare Datei vor (`libvlc/win-x64/`, nicht in eine Single-File-Datei gepackt). Bei der Weitergabe werden der vollständige LGPL-2.1-Text und der Weg zum Quellcode mitgeliefert, und der Nutzer darf die Bibliothek austauschen. Details in [licenses/SOURCE-OFFER.md](.././licenses/SOURCE-OFFER.md) und [licenses/README.md](.././licenses/README.md).

> Testabhängigkeiten (xunit / coverlet / Microsoft.NET.Test.Sdk) werden nicht mit dem Produkt ausgeliefert und stehen nicht in der obigen Liste.

---

<p align="center"><sub>Absentia · lateinisch für „abwesend“ · Anwesenheitserkennung per Kamera statt einer vergessenen Sperre</sub></p>
