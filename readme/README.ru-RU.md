<div align="center">
  <a href="https://github.com/Dynesshely/Absentia"><img src="../assets/readme/banner.svg" alt="Absentia — Face-presence auto-lock for Windows"></a>
</div>

<p align="center">
  <b>Присутствуешь — под защитой, ушёл — экран заблокирован.</b><br>
  <sub>Камера определяет, за компьютером ли ты: ушёл — блокировка, вернулся — разблокировка. · Face-presence auto-lock for Windows 10 / 11</sub>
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
  <a href="README.de-DE.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/de-DE-inactive-dark.svg"><img src="../assets/readme/languages/de-DE-inactive-light.svg" alt="Deutsch" height="32"></picture></a>
  <a href="README.ru-RU.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/ru-RU-active-dark.svg"><img src="../assets/readme/languages/ru-RU-active-light.svg" alt="Русский" height="32"></picture></a>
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
  <a href="#preview">Скриншоты</a> · <a href="#why">Зачем</a> · <a href="#features">Возможности</a> · <a href="#arch">Архитектура</a> · <a href="#install">Установка</a> · <a href="#i18n">Локализация</a> · <a href="#commercial">Коммерческая лицензия</a>
</p>

---

<a id="preview"></a>
## Скриншоты интерфейса

<table>
  <tr>
    <td width="50%" align="center"><img src="../assets/readme/shot-settings-overview.png" alt="Absentia — настройки · обзор"><br><sub><b>Настройки · обзор</b> — состояние важнее настроек</sub></td>
    <td width="50%" align="center"><img src="../assets/readme/shot-settings-lock.png" alt="Absentia — настройки · блокировка и оверлей"><br><sub><b>Блокировка и оверлей</b> — три формы блокировки</sub></td>
  </tr>
  <tr>
    <td width="50%" align="center"><img src="../assets/readme/shot-editor.png" alt="Absentia — редактор раскладки экрана блокировки"><br><sub><b>Редактор раскладки экрана блокировки</b> — холст оверлея по принципу WYSIWYG</sub></td>
    <td width="50%" align="center"><img src="../assets/readme/shot-settings-en-US.png" alt="Absentia English UI"><br><sub><b>9 локалей</b> — по умолчанию язык Windows</sub></td>
  </tr>
</table>

<a id="why"></a>
## Какую задачу решает

Речь не о защите от **воров**, а о защите от **случайных нажатий**:

- Ты встал и ушёл, кот прыгнул на клавиатуру и намолотил абракадабру / отправил лишние сообщения
- Ты забыл заблокировать экран, вернулся — а ребёнок уже понажимал на нём всё подряд

Поэтому Absentia не шифрует диск целиком и не заменяет политики входа Windows; она делает **распознавание присутствия + блокировку при уходе + разблокировку при возвращении**.

<a id="features"></a>
## Возможности

| Возможность | Описание |
| :--- | :--- |
| **Определение присутствия** | Камера + детекция YuNet + распознавание SFace; поддерживаются локальные камеры и сетевые потоки (`camera.url`) |
| **Блокировка при уходе** | Три варианта на выбор: лёгкий оверлей (без блокировки) · системная блокировка (полный перехват экрана) · сначала оверлей, позже блокировка (рекомендуется) |
| **Автоматическая разблокировка по лицу** | Владелец распознан → Credential Provider сам отправляет пароль, запечатанный в TPM |
| **Запасной выход** | `RightShift RightShift Esc Esc Esc` — вход по системному паролю; `Ctrl+Alt+Del` доступен всегда |
| **Безопасный откат** | CP перехватывает экран блокировки только при «запечатанный пароль + владелец на месте»; во всех остальных случаях уступает системному паролю / PIN |
| **Тихая стража · UI «селадон»** | Новый интерфейс на WPF: навигация по шести группам настроек, карточка состояния, редактор раскладки экрана блокировки, мастер из четырёх шагов; окно запоминает позицию / размер / последнюю страницу, окно настроек — в единственном экземпляре |
| **Мультиязычность** | 9 локалей, по умолчанию — язык интерфейса Windows; в установочный пакет встроен мастер установки на 8 языках |
| **Надёжность и питание** | адаптация к suspend / resume, повторное «подталкивание» при таймауте блокировки, восстановление после сбоев, глобальное безопасное состояние при исключениях, ограниченный таймаут CP |
| **Фон экрана блокировки** | Сплошной цвет / статичное изображение / живая картинка Wallpaper Engine / видео; компонентная раскладка (часы / дата / статус / карточка подсказки) |
| **Защита учётных данных** | Пароль запечатывается машинным ключом TPM Windows; автоматическая отправка только при присутствии владельца |

<a id="arch"></a>
## Основной конвейер

```text
Absentia.exe (сеанс пользователя)
  ├─ захват кадра с камеры → детекция YuNet + распознавание SFace
  ├─ конечный автомат: Present / Absent / Paused / SafeLocked
  ├─ при отсутствии выбрать форму блокировки из настроек
  └─ при блокировке транслировать живую картинку Wallpaper Engine через \\.\pipe\AbsentiaWeFrame службе
        │
        ▼
SupervisorSvc.exe (служба Windows, SYSTEM)
  ├─ именованный канал \\.\pipe\AbsentiaState собирает состояние присутствия
  ├─ по состоянию сеанса WTS определить блокировку → запустить / убрать Overlay и следить за его heartbeat
  ├─ перекладывать кадры WE в Global\AbsentiaWeFrame (создать может только SYSTEM, видно между сеансами)
  └─ передавать состояние в Credential Provider
        │
        ▼
Overlay.exe (безопасный рабочий стол Winlogon)
  ├─ полноэкранный оверлей (время / дата / статус / подсказка про escape)
  ├─ фон: сплошной цвет / статичное изображение / живой кадр Wallpaper Engine (читается из разделяемой памяти; нет кадра 3 с — снова сплошной цвет)
  ├─ низкоуровневый хук клавиатуры: перехват клавиш + выход по escape-последовательности
  └─ HidPoke.exe внедряет один клик уровня драйвера и переключает LogonUI с первого экрана блокировки на экран учётных данных
        │
        ▼
AbsentiaCredentialProvider.dll (внутри LogonUI)
  ├─ плитка на экране блокировки (значок лица со сканирующими линиями + текст статуса)
  ├─ автоматическая отправка, когда владелец на месте и пароль запечатан
  └─ TPM достаёт пароль → CredPackAuthenticationBufferW → LsaLogonUser
```

## Ключевые проектные решения

| Решение | Причина |
| :--- | :--- |
| **Основная программа на C# WPF** | UI, трей, настройки и распознавание лиц в пользовательской сессии |
| **Credential Provider на C++** | Системному экрану входа нужны COM + LSA, на C# это напрямую не сделать |
| **Служба Windows вместо планировщика заданий** | `schtasks` в среде установщика молча падает (Inno не экранирует обратные слэши в `Parameters`), `sc.exe` работает надёжно |
| **Пароль, запечатанный в TPM** | CP нужен пароль в открытом виде, чтобы собрать `KERB_INTERACTIVE_LOGON`; хранение — зашифровано машинным ключом TPM, ключ неэкспортируемый |
| **Виртуальная мышь HIDMaestro** | Безопасный рабочий стол отбрасывает синтетический ввод `SendInput` (до первого реального действия пользователя), пробивается только виртуальный HID уровня драйвера |
| **Публикация HidPoke через NativeAOT** | Холодный старт сократился с 183 мс до 4 мс, реакция на блокировку заметно быстрее |

<a id="install"></a>
## Установка

Скачай текущую версию (`v0.7.0`) из [Releases](https://github.com/Dynesshely/Absentia/releases):

```text
Absentia-0.7.0-Setup.exe
```

Установщик:

1. устанавливает в `C:\Program Files\Absentia`
2. спрашивает язык установки на 8 языках (简体中文 / English / 日本語 / 한국어 / 繁體中文 / Français / Deutsch / Español)
3. показывает страницу лицензионного соглашения — без принятия `licenses/LICENSE-AGREEMENT.txt` продолжить нельзя
4. регистрирует Credential Provider (64-битное представление)
5. создаёт службу Windows `AbsentiaSupervisor` (автозапуск при загрузке)
6. создаёт ярлыки в меню «Пуск» / на рабочем столе (значок Glimpse)
7. после установки в `C:\Program Files\Absentia\licenses\` доступны полные тексты лицензий третьих сторон и предложение исходников

При первом запуске откроется **мастер настройки**: приветствие → ввод пароля учётной записи (запечатывание в TPM) → проверка камеры → готово.

> [!NOTE]
> Для установки нужны права администратора, и она затрагивает цепочку входа: регистрирует Credential Provider, устанавливает виртуальный HID-драйвер, создаёт службу SYSTEM.
> Сначала проверь на машине, где такие изменения допустимы; деинсталлятор удалит и записи реестра, и службу, и драйвер.

<a id="i18n"></a>
## Локализация

В первой версии поддерживается **9 локалей**: `zh-CN` · `zh-Hans` · `zh-TW` · `en-US` · `ja-JP` · `ko-KR` · `fr-FR` · `de-DE` · `es-ES`.

- По умолчанию используется **текущий язык интерфейса Windows**; можно выбрать вручную в «Настройки → Общие → Язык интерфейса» (применяется после перезапуска Absentia)
- Мастер установки поддерживает 8 языков, язык выбирается при запуске и запоминается
- Все тексты интерфейса (около 700 строк) лежат в `src/Absentia.App/Localization/Strings/*.json`

## Конфигурация

Основные пункты в `%LOCALAPPDATA%\Absentia\settings.json`:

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
<summary>Где лежат отладочные логи</summary>

| Файл | Содержимое |
| :--- | :--- |
| `%LOCALAPPDATA%\Absentia\logs\*.log` | Лог основной программы (состояние, распознавание, ошибки) |
| `C:\ProgramData\Absentia\supervisor.log` | Лог службы (детекция блокировки, жизненный цикл overlay) |
| `C:\ProgramData\Absentia\cp.log` | Лог Credential Provider |
| `C:\ProgramData\Absentia\overlay.log` | Лог Overlay (окно, клики, Z-order) |
| `C:\ProgramData\Absentia\hidpoke-lock.log` | Лог кликов на безопасном рабочем столе |

</details>

## Известные ограничения

1. **Безопасный рабочий стол (Winlogon) — защищённая системная зона**: сторонние окна не могут стабильно перекрыть LogonUI. Мы обходим это «кликом уровня драйвера + скрытием LogonUI + отложенным показом overlay», но всё равно нужен один клик HidPoke, чтобы LogonUI переключился на экран учётных данных.
2. **Драйвер HIDMaestro нужно один раз установить с правами администратора** (самоподписанный сертификат, режим тестовой подписи не нужен).
3. **TPM привязан к машине**: после замены компьютера или переустановки системы пароль нужно запечатать заново.
4. **Overlay зависит от .NET**: HidPoke — это single-file сборка NativeAOT, но HIDMaestro.Core по-прежнему нужно поставлять вместе с пакетом.

## Структура проекта

```text
src/
  Absentia.App/        основная программа на WPF (MVVM) + Localization, 9 локалей
  Absentia.Core/       конечный автомат, настройки, шаблоны, позиционирование, логи
  Absentia.Interop/    Win32 P/Invoke / значок в трее
  Absentia.Core.Tests/ 588 модульных тестов
cp/
  AbsentiaCredentialProvider/  провайдер учётных данных COM на C++
  cp-test/                     Overlay / Supervisor / SupervisorSvc / TpmSeal / HidPoke
  third_party/hidmaestro/      SDK виртуального HID-драйвера
installer/             скрипт Inno Setup (сообщения на 8 языках + LicenseFile)
licenses/              полные тексты лицензий третьих сторон + SOURCE-OFFER / UNCONFIRMED
tools/                 скрипты сборки / эксплуатации / проверки лицензий
assets/                значки и материалы README
```

## Сборка из исходников

- **.NET SDK 11** (`global.json` фиксирует `11.0.100`; целевые платформы `net10.0-windows` / `net10.0-windows10.0.26100.0`)
- C++-часть (Credential Provider, Overlay, SupervisorSvc, HidPoke) собирается отдельно через MSBuild, результат выводится в `artifacts/cp`, `artifacts/cp-test`
- Модели ONNX в репозиторий не входят: сначала запусти `pwsh -File tools/fetch-models.ps1`, чтобы скачать YuNet / SFace

```powershell
dotnet build Absentia.slnx -c Release
dotnet test  src/Absentia.Core.Tests/Absentia.Core.Tests.csproj
```

Фактические параметры публикации и упаковки — в [.github/workflows/release.yml](../.github/workflows/release.yml) и [installer/absentia.iss](../installer/absentia.iss) (Inno Setup); перед локальной сборкой пакета запусти `pwsh -File tools/check-licenses.ps1`, чтобы проверить полноту файлов лицензий.

<a id="commercial"></a>
## Коммерческая лицензия и брендирование

> [!IMPORTANT]
> **Для корпоративного развёртывания требуется отдельная коммерческая лицензия или дополнительное разрешение.** Сюда входят массовое развёртывание внутри компании, закрытое и коммерческое распространение, OEM / white-label, а также любое брендирование.

Открытый исходный код Absentia публикуется под [Apache License 2.0](.././LICENSE); частные и open-source сценарии могут использовать его по этой лицензии; для перечисленных корпоративных сценариев сначала получи наше письменное коммерческое разрешение (действительным считается соглашение о коммерческой лицензии, подписанное обеими сторонами).

Мы также предлагаем **услуги брендирования**:

- брендирование названия продукта / значка / логотипа / установщика / страницы «О программе»
- предустановка политик по умолчанию, тем и языка интерфейса; предустановка языка установщика и текстов лицензии
- решения для массового развёртывания в компании, SLA, пакет комплаенса (перечень лицензий третьих сторон / SBOM)
- доработка функций и интеграций под задачу

По вопросам коммерческой лицензии / брендирования: **dynesshely@gmail.com** (укажи компанию, сценарий и масштаб)

---

## Star History

<p align="center">
  <a href="https://star-history.com/#Dynesshely/Absentia&Date">
    <img src="https://api.star-history.com/svg?repos=Dynesshely/Absentia&type=Date&theme=dark" alt="Star History Chart" width="760">
  </a>
</p>

---

## Лицензия

**Код этого проекта: [Apache License 2.0](.././LICENSE)** — разрешены коммерческое использование, изменение и перераспространение; включает явную патентную лицензию и оговорку о патентной ответной реакции.

Перечень сторонних зависимостей, уведомления об авторских правах и полные тексты лицензий:

- [THIRD-PARTY-NOTICES.md](.././THIRD-PARTY-NOTICES.md) — построчный перечень и пояснение обязанностей по LGPL
- [licenses/](.././licenses/) — полные тексты лицензий (Apache-2.0, LGPL-2.1, MIT, BSD-2/3, .NET Runtime, WindowsDesktop, Windows SDK, OpenCV, модели и др.); при установке копируются в `{app}\licenses\` (38 файлов)
- Страница соглашения в установщике: [licenses/LICENSE-AGREEMENT.txt](.././licenses/LICENSE-AGREEMENT.txt) — без принятия установка не продолжится
- Предложение исходников для LGPL: [licenses/SOURCE-OFFER.md](.././licenses/SOURCE-OFFER.md); неуточнённые пункты: [licenses/UNCONFIRMED.md](.././licenses/UNCONFIRMED.md)

### Сторонние зависимости

| Зависимость | Назначение | Лицензия | Форма распространения |
| :--- | :--- | :--- | :--- |
| [OpenCvSharp4](https://github.com/shimat/opencvsharp) + `.runtime.win` 4.13.0 | Детекция / распознавание лиц | Apache-2.0 | NuGet, поставляется с программой |
| YuNet `face_detection_yunet_2023mar.onnx` | Модель детекции лиц | MIT | выводится при сборке в `models/` |
| SFace `face_recognition_sface_2021dec.onnx` | Модель распознавания лиц | Apache-2.0 | выводится при сборке в `models/` |
| [libvlc](https://www.videolan.org/vlc/libvlc.html) (VideoLAN.LibVLC.Windows 3.0.24) | Декодирование видеообоев | LGPL-2.1-or-later | отдельные файлы в `libvlc/win-x64/`, пользователь может заменить |
| LibVLCSharp / LibVLCSharp.WPF 3.10.2 | .NET-обвязка для libvlc | LGPL-2.1-or-later | NuGet, управляемые DLL |
| [HIDMaestro](https://github.com/hifihedgehog/HIDMaestro) 2.4.2 | виртуальная мышь уровня драйвера (клик на безопасном рабочем столе) | MIT (внутри usbip-win2 BSD-2-Clause, DsHidMini BSD-3-Clause) | `cp/third_party/hidmaestro/` |
| [nlohmann/json](https://github.com/nlohmann/json) 3.11.3 | разбор JSON на стороне CP (header-only) | MIT | `cp/third_party/nlohmann/` |
| System.Security.Cryptography.ProtectedData 9.0.0 | обвязка Data Protection API | MIT | NuGet |
| .NET 10 Runtime / WindowsDesktop / Windows SDK | self-contained runtime | MIT + .NET Library License + Windows SDK License | поставляется вместе с `publish` |
| [Inno Setup](https://jrsoftware.org/isinfo.php) 6.7.3 | установщик | Inno Setup License | только инструмент сборки (с продуктом не поставляется); условия в `licenses/Inno-Setup-License.txt` |

> **Обязанности LGPL-2.1 для libvlc**: библиотека используется динамически, в установочном пакете она всегда лежит отдельным заменяемым файлом (`libvlc/win-x64/`, не упакована в single-file). При распространении вместе с пакетом поставляются полный текст LGPL-2.1 и способ получения исходников, а пользователь может заменить библиотеку. Подробнее — [licenses/SOURCE-OFFER.md](.././licenses/SOURCE-OFFER.md) и [licenses/README.md](.././licenses/README.md).

> Тестовые зависимости (xunit / coverlet / Microsoft.NET.Test.Sdk) с продуктом не поставляются и в перечень выше не входят.

---

<p align="center"><sub>Absentia · лат. «отсутствие» · распознавание присутствия по камере вместо однажды забытой блокировки</sub></p>
