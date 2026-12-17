<div align="center">
  <a href="https://github.com/Dynesshely/Absentia"><img src="../assets/readme/banner.svg" alt="Absentia — Face-presence auto-lock for Windows"></a>
</div>

<p align="center">
  <b>Si estás, te protege; si te ausentas, se bloquea.</b><br>
  <sub>La cámara detecta si estás frente al equipo: si te vas, se bloquea la pantalla; cuando vuelves, se desbloquea. · Face-presence auto-lock for Windows 10 / 11</sub>
</p>

<!-- languages:start · node scripts/lang-bar.mjs -->
<p align="center">
  <a href="../README.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/zh-CN-inactive-dark.svg"><img src="../assets/readme/languages/zh-CN-inactive-light.svg" alt="简体中文" height="32"></picture></a>
  <a href="README.en-US.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/en-US-inactive-dark.svg"><img src="../assets/readme/languages/en-US-inactive-light.svg" alt="English" height="32"></picture></a>
  <a href="README.ja-JP.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/ja-JP-inactive-dark.svg"><img src="../assets/readme/languages/ja-JP-inactive-light.svg" alt="日本語" height="32"></picture></a>
  <a href="README.ko-KR.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/ko-KR-inactive-dark.svg"><img src="../assets/readme/languages/ko-KR-inactive-light.svg" alt="한국어" height="32"></picture></a>
  <br>
  <a href="README.es-ES.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/es-ES-active-dark.svg"><img src="../assets/readme/languages/es-ES-active-light.svg" alt="Español" height="32"></picture></a>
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
  <a href="#preview">Vista previa</a> · <a href="#why">Por qué</a> · <a href="#features">Capacidades clave</a> · <a href="#arch">Arquitectura</a> · <a href="#install">Instalación</a> · <a href="#i18n">Internacionalización</a> · <a href="#commercial">Licencia comercial</a>
</p>

---

<a id="preview"></a>
## Vista previa

<table>
  <tr>
    <td width="50%" align="center"><img src="../assets/readme/shot-settings-overview.png" alt="Absentia Ajustes · Resumen"><br><sub><b>Ajustes · Resumen</b> — el estado antes que los ajustes</sub></td>
    <td width="50%" align="center"><img src="../assets/readme/shot-settings-lock.png" alt="Absentia Ajustes · Bloqueo y máscara"><br><sub><b>Bloqueo y máscara</b> — tres modos de bloqueo</sub></td>
  </tr>
  <tr>
    <td width="50%" align="center"><img src="../assets/readme/shot-editor.png" alt="Editor de diseño de la pantalla de bloqueo de Absentia"><br><sub><b>Editor de diseño de la pantalla de bloqueo</b> — un lienzo WYSIWYG para la máscara</sub></td>
    <td width="50%" align="center"><img src="../assets/readme/shot-settings-en-US.png" alt="Interfaz de Absentia en inglés"><br><sub><b>9 idiomas</b> — sigue el idioma de Windows de forma predeterminada</sub></td>
  </tr>
</table>

<a id="why"></a>
## Qué resuelve

No es «antirrobo»: es **protección contra pulsaciones accidentales**:

- Te levantas un momento, el gato salta al teclado y teclea un montón de caracteres sin sentido o envía mensajes por error.
- Olvidas bloquear la pantalla y, al volver, descubres que los niños de casa han estado tocándola.

Por eso no cifra el disco entero ni sustituye las políticas de seguridad de inicio de sesión de Windows; lo que hace es **detectar tu presencia + bloquear al ausentarte + desbloquear al volver**.

<a id="features"></a>
## Capacidades clave

| Capacidad | Descripción |
| :--- | :--- |
| **Detección de presencia** | Cámara + detección YuNet + reconocimiento SFace; admite cámara local y flujo de red (`camera.url`) |
| **Bloqueo por ausencia** | Tres modos: máscara ligera (sin bloquear) · bloqueo del sistema (toma el control de toda la pantalla) · primero máscara y luego bloqueo (recomendado) |
| **Desbloqueo facial automático** | Al reconocer al propietario → el Credential Provider envía automáticamente la contraseña sellada en TPM |
| **Vía de escape** | `RightShift RightShift Esc Esc Esc` → inicio de sesión con la contraseña del sistema; `Ctrl+Alt+Del` siempre disponible |
| **Retroceso seguro** | El CP solo toma el control del bloqueo con «contraseña sellada + propietario presente»; en cualquier otro caso cede el paso a la contraseña / PIN del sistema |
| **Vigilia silenciosa · interfaz Celadón** | Nueva interfaz WPF: navegación de ajustes en siete grupos, tarjetas de estado, editor de diseño de la pantalla de bloqueo y asistente en cuatro pasos; la ventana recuerda su posición / tamaño / última página, y la ventana de ajustes es única (singleton) |
| **Multilingüe** | 9 idiomas; por defecto sigue el idioma de la interfaz de Windows; el instalador incluye un asistente en 8 idiomas |
| **Fiabilidad y energía** | Adaptación a suspend / resume, re-disparo (re-poke) tras el tiempo de espera del bloqueo, recuperación ante fallos, estado seguro ante excepciones globales y tiempo de espera acotado en CP |
| **Fondo de bloqueo** | Color sólido / imagen estática / imagen en vivo de Wallpaper Engine / vídeo; diseño por componentes (reloj / fecha / estado / tarjeta de aviso) |
| **Seguridad de credenciales** | Contraseña sellada con la clave de máquina del TPM de Windows; solo se envía automáticamente cuando el propietario está presente |

<a id="arch"></a>
## Flujo principal

```text
Absentia.exe (sesión de usuario)
  ├─ Captura de fotogramas de la cámara → detección YuNet + reconocimiento SFace
  ├─ Máquina de estados: Present / Absent / Paused / SafeLocked
  ├─ En ausencia, elige el modo de bloqueo según los ajustes
  └─ Al bloquear, envía la imagen en vivo de Wallpaper Engine al servicio por \\.\pipe\AbsentiaWeFrame
        │
        ▼
SupervisorSvc.exe (servicio de Windows, SYSTEM)
  ├─ Canal con nombre \\.\pipe\AbsentiaState: agrega el estado de presencia
  ├─ Según el estado de la sesión WTS, decide el bloqueo → inicia / limpia Overlay y vigila el latido de Overlay
  ├─ Vuelca los fotogramas de WE en Global\AbsentiaWeFrame (solo SYSTEM puede crearlo; visible entre sesiones)
  └─ Reenvía el estado al Credential Provider
        │
        ▼
Overlay.exe (escritorio seguro de Winlogon)
  ├─ Interfaz de máscara a pantalla completa (hora / fecha / estado / aviso de escape)
  ├─ Fondo: color sólido / imagen estática / fotogramas en vivo de Wallpaper Engine (lee memoria compartida; sin fotogramas, vuelve al color sólido a los 3 s)
  ├─ Gancho de teclado de bajo nivel: absorbe las teclas + salida por secuencia de escape
  └─ Con HidPoke.exe, inyecta un clic a nivel de controlador para pasar LogonUI de la primera pantalla de bloqueo a la pantalla de credenciales
        │
        ▼
AbsentiaCredentialProvider.dll (dentro de LogonUI)
  ├─ Mosaico de la pantalla de bloqueo (icono de cara con líneas de escaneo + texto de estado)
  ├─ Envía automáticamente si el propietario está presente y la contraseña está sellada
  └─ El TPM extrae la contraseña → CredPackAuthenticationBufferW → LsaLogonUser
```

## Decisiones de diseño clave

| Decisión | Motivo |
| :--- | :--- |
| **Aplicación principal en C# WPF** | Interfaz, bandeja, ajustes y reconocimiento facial dentro de la sesión del usuario |
| **Credential Provider en C++** | La pantalla de inicio de sesión del sistema exige COM + LSA; C# no puede hacerlo directamente |
| **Servicio de Windows en lugar de tarea programada** | `schtasks` falla en silencio en el entorno del instalador (el `Parameters` de Inno no escapa las barras invertidas); `sc.exe` es fiable |
| **Contraseña sellada en TPM** | El CP necesita la contraseña en claro para construir `KERB_INTERACTIVE_LOGON`; se guarda cifrada con la clave de máquina del TPM, que no se puede exportar |
| **Ratón virtual HIDMaestro** | El escritorio seguro descarta la entrada sintética de `SendInput` (antes de la interacción real del usuario); solo un HID virtual a nivel de controlador puede atravesarlo |
| **HidPoke publicado con NativeAOT** | El arranque en frío baja de 183 ms a 4 ms; la respuesta al bloqueo es notablemente más rápida |

<a id="install"></a>
## Instalación

Descarga la versión actual (`v0.7.0`) desde [Releases](https://github.com/Dynesshely/Absentia/releases):

```text
Absentia-0.7.0-Setup.exe
```

El instalador:

1. Instala en `C:\Program Files\Absentia`
2. Pregunta el idioma de instalación en 8 idiomas (chino simplificado / inglés / japonés / coreano / chino tradicional / francés / alemán / español)
3. Muestra la página del acuerdo de licencia: hay que aceptar `licenses/LICENSE-AGREEMENT.txt` para continuar
4. Registra el Credential Provider (vista de 64 bits)
5. Crea el servicio de Windows `AbsentiaSupervisor` (inicio automático)
6. Crea accesos directos en el menú Inicio / escritorio (icono Glimpse)
7. Tras la instalación, en `C:\Program Files\Absentia\licenses\` se consultan todos los textos completos de licencias de terceros y la oferta de código fuente

Al primer arranque aparece el **asistente de configuración**: bienvenida → introducir la contraseña de la cuenta (sellada en TPM) → comprobación de la cámara → listo.

> [!NOTE]
> La instalación requiere permisos de administrador y modifica la cadena de inicio de sesión: registra el Credential Provider, instala el controlador HID virtual y crea un servicio SYSTEM.
> Valídala primero en una máquina donde esos cambios sean aceptables; el desinstalador elimina también las claves del registro, el servicio y el controlador.

<a id="i18n"></a>
## Internacionalización

Desde la primera versión se admiten **9 locales**: `zh-CN` · `zh-Hans` · `zh-TW` · `en-US` · `ja-JP` · `ko-KR` · `fr-FR` · `de-DE` · `es-ES`.

- Por defecto, Absentia sigue el **idioma actual de la interfaz de Windows**; también se puede elegir a mano en «Ajustes → General → Idioma de la interfaz» (surte efecto al reiniciar Absentia)
- El asistente de instalación admite 8 idiomas que se eligen al inicio; la elección se recuerda
- Todos los textos de la interfaz (unos 700) se guardan en `src/Absentia.App/Localization/Strings/*.json`

## Configuración

Claves principales de `%LOCALAPPDATA%\Absentia\settings.json`:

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
<summary>Ubicación de los registros de depuración</summary>

| Archivo | Contenido |
| :--- | :--- |
| `%LOCALAPPDATA%\Absentia\logs\*.log` | Registro de la aplicación principal (estado, reconocimiento, errores) |
| `C:\ProgramData\Absentia\supervisor.log` | Registro del servicio (detección del bloqueo, ciclo de vida del overlay) |
| `C:\ProgramData\Absentia\cp.log` | Registro del Credential Provider |
| `C:\ProgramData\Absentia\overlay.log` | Registro del overlay (ventana, clics, orden Z) |
| `C:\ProgramData\Absentia\hidpoke-lock.log` | Registro de clics en el escritorio seguro |

</details>

## Limitaciones conocidas

1. **El escritorio seguro (Winlogon) es una zona protegida del sistema**: una ventana de terceros no puede imponerse de forma fiable a LogonUI. Lo sorteamos con «clic a nivel de controlador + ocultar LogonUI + mostrar el overlay con retraso», pero sigue haciendo falta un clic de HidPoke para que LogonUI pase a la pantalla de credenciales.
2. **El controlador HIDMaestro requiere una instalación única como administrador** (certificado autofirmado; no hace falta el modo de firma de pruebas).
3. **El TPM está ligado a esta máquina**: si cambias de equipo o reinstalas el sistema, hay que volver a sellar la contraseña.
4. **Overlay depende de .NET**: HidPoke es un único archivo NativeAOT, pero HIDMaestro.Core sigue teniendo que distribuirse con el paquete.

## Estructura del proyecto

```text
src/
  Absentia.App/        Aplicación principal WPF (MVVM) + Localization 9 locales
  Absentia.Core/       Máquina de estados, ajustes, plantillas, posicionamiento de ventanas, registros
  Absentia.Interop/    Win32 P/Invoke / icono de bandeja
  Absentia.Core.Tests/ 602 pruebas unitarias
cp/
  AbsentiaCredentialProvider/  Credential Provider COM en C++
  cp-test/                     Overlay / Supervisor / SupervisorSvc / TpmSeal / HidPoke
  third_party/hidmaestro/      SDK del controlador HID virtual
installer/             Script de Inno Setup (mensajes en 8 idiomas + LicenseFile)
licenses/              Textos completos de licencias de terceros + SOURCE-OFFER / UNCONFIRMED
tools/                 Scripts de compilación / mantenimiento / verificación de licencias
assets/                Iconos y recursos del README
```

## Compilar desde el código fuente

- **.NET SDK 11** (`global.json` fija `11.0.100`; marcos de destino `net10.0-windows` / `net10.0-windows10.0.26100.0`)
- El lado C++ (Credential Provider, Overlay, SupervisorSvc, HidPoke) se compila aparte con MSBuild; los artefactos van a `artifacts/cp` y `artifacts/cp-test`
- Los modelos ONNX no se versionan: ejecuta antes `pwsh -File tools/fetch-models.ps1` para descargar YuNet / SFace

```powershell
dotnet build Absentia.slnx -c Release
dotnet test  src/Absentia.Core.Tests/Absentia.Core.Tests.csproj
```

Los parámetros reales de publicación y empaquetado están en [.github/workflows/release.yml](../.github/workflows/release.yml) e [installer/absentia.iss](../installer/absentia.iss) (Inno Setup); antes de empaquetar en local, ejecuta `pwsh -File tools/check-licenses.ps1` para comprobar que los archivos de licencia están completos.

<a id="commercial"></a>
## Licencia comercial y personalización de marca

> [!IMPORTANT]
> **El despliegue empresarial requiere una licencia comercial o una autorización adicional aparte.** Incluye el despliegue masivo dentro de una empresa, la redistribución cerrada / comercial, OEM / marca blanca y cualquier uso de personalización de marca.

El código público de Absentia se publica bajo la [Apache License 2.0](.././LICENSE); los escenarios personales y de código abierto pueden usar esa licencia. Para los escenarios empresariales anteriores, solicítanos primero una autorización comercial por escrito (se rige por el acuerdo de licencia comercial firmado por ambas partes).

También ofrecemos **servicios de personalización de marca**:

- Personalización de nombre de producto / icono / logotipo / instalador / página «Acerca de»
- Políticas, temas e idioma de interfaz predeterminados; idioma del instalador y textos de licencia predeterminados
- Planes de despliegue masivo dentro de la empresa, SLA y paquete de materiales de cumplimiento (lista de licencias de terceros / SBOM)
- Funciones e integraciones a medida

Consultas sobre licencia comercial / personalización de marca: **dynesshely@gmail.com** (indica empresa, escenario y escala).

---

## Historial de estrellas

<p align="center">
  <a href="https://star-history.com/#Dynesshely/Absentia&Date">
    <img src="https://api.star-history.com/svg?repos=Dynesshely/Absentia&type=Date&theme=dark" alt="Gráfico de historial de estrellas" width="760">
  </a>
</p>

---

## Licencia

**Código de este proyecto: [Apache License 2.0](.././LICENSE)** — permite uso comercial, modificación y redistribución; incluye una concesión explícita de patentes y una cláusula de represalia por patentes.

Lista de dependencias de terceros, avisos de copyright y textos completos de licencias:

- [THIRD-PARTY-NOTICES.md](.././THIRD-PARTY-NOTICES.md) — lista detallada y explicación de las obligaciones LGPL
- [licenses/](.././licenses/) — textos completos de las licencias (Apache-2.0, LGPL-2.1, MIT, BSD-2/3, .NET Runtime, WindowsDesktop, Windows SDK, OpenCV, modelos, etc.); se incluyen en la instalación en `{app}\licenses\` (38 archivos)
- Página del acuerdo de instalación: [licenses/LICENSE-AGREEMENT.txt](.././licenses/LICENSE-AGREEMENT.txt) — hay que aceptarla para continuar la instalación
- Oferta de código fuente LGPL: [licenses/SOURCE-OFFER.md](.././licenses/SOURCE-OFFER.md); asuntos no confirmados: [licenses/UNCONFIRMED.md](.././licenses/UNCONFIRMED.md)

### Dependencias de terceros

| Dependencia | Uso | Licencia | Forma de distribución |
| :--- | :--- | :--- | :--- |
| [OpenCvSharp4](https://github.com/shimat/opencvsharp) + `.runtime.win` 4.13.0 | Detección / reconocimiento facial | Apache-2.0 | NuGet, se distribuye con la aplicación |
| YuNet `face_detection_yunet_2023mar.onnx` | Modelo de detección facial | MIT | Se genera con la compilación en `models/` |
| SFace `face_recognition_sface_2021dec.onnx` | Modelo de reconocimiento facial | Apache-2.0 | Se genera con la compilación en `models/` |
| [libvlc](https://www.videolan.org/vlc/libvlc.html) (VideoLAN.LibVLC.Windows 3.0.24) | Decodificación de fondos de vídeo | LGPL-2.1-or-later | Archivos independientes en `libvlc/win-x64/`, reemplazables por el usuario |
| LibVLCSharp / LibVLCSharp.WPF 3.10.2 | Enlaces .NET para libvlc | LGPL-2.1-or-later | NuGet, DLL gestionadas |
| [HIDMaestro](https://github.com/hifihedgehog/HIDMaestro) 2.4.2 | Ratón virtual a nivel de controlador (clic en el escritorio seguro) | MIT (incluye usbip-win2 BSD-2-Clause y DsHidMini BSD-3-Clause) | `cp/third_party/hidmaestro/` |
| [nlohmann/json](https://github.com/nlohmann/json) 3.11.3 | Análisis de JSON en el lado CP (solo cabecera) | MIT | `cp/third_party/nlohmann/` |
| System.Security.Cryptography.ProtectedData 9.0.0 | Enlaces de la API de protección de datos | MIT | NuGet |
| .NET 10 Runtime / WindowsDesktop / Windows SDK | Entorno de ejecución autocontenido | MIT + .NET Library License + Windows SDK License | Se distribuye con publish |
| [Inno Setup](https://jrsoftware.org/isinfo.php) 6.7.3 | Instalador | Inno Setup License | Solo herramienta de compilación (no se distribuye con el producto); términos en `licenses/Inno-Setup-License.txt` |

> **Obligaciones LGPL-2.1 de libvlc**: se usa como biblioteca dinámica y en el instalador siempre son archivos independientes y reemplazables (`libvlc/win-x64/`, no incrustados en un único archivo). Al distribuir, se incluye el texto completo de la licencia LGPL-2.1 y la forma de obtener el código fuente, y se permite al usuario sustituir la biblioteca. Más detalles en [licenses/SOURCE-OFFER.md](.././licenses/SOURCE-OFFER.md) y [licenses/README.md](.././licenses/README.md).

> Las dependencias de pruebas (xunit / coverlet / Microsoft.NET.Test.Sdk) no se distribuyen con el producto y no forman parte de la lista anterior.

---

<p align="center"><sub>Absentia · «ausencia» en latín · detección de presencia con cámara para que ninguna ausencia se quede sin bloqueo</sub></p>
