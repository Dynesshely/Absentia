<div align="center">
  <a href="https://github.com/Dynesshely/Absentia"><img src="../assets/readme/banner.svg" alt="Absentia — Face-presence auto-lock for Windows"></a>
</div>

<p align="center">
  <b>Présent, il veille ; absent, il verrouille.</b><br>
  <sub>La caméra vérifie si vous êtes devant l’ordinateur : vous partez, l’écran se verrouille ; vous revenez, il se déverrouille. · Face-presence auto-lock for Windows 10 / 11</sub>
</p>

<!-- languages:start · node scripts/lang-bar.mjs -->
<p align="center">
  <a href="../README.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/zh-CN-inactive-dark.svg"><img src="../assets/readme/languages/zh-CN-inactive-light.svg" alt="简体中文" height="32"></picture></a>
  <a href="README.en-US.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/en-US-inactive-dark.svg"><img src="../assets/readme/languages/en-US-inactive-light.svg" alt="English" height="32"></picture></a>
  <a href="README.ja-JP.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/ja-JP-inactive-dark.svg"><img src="../assets/readme/languages/ja-JP-inactive-light.svg" alt="日本語" height="32"></picture></a>
  <a href="README.ko-KR.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/ko-KR-inactive-dark.svg"><img src="../assets/readme/languages/ko-KR-inactive-light.svg" alt="한국어" height="32"></picture></a>
  <br>
  <a href="README.es-ES.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/es-ES-inactive-dark.svg"><img src="../assets/readme/languages/es-ES-inactive-light.svg" alt="Español" height="32"></picture></a>
  <a href="README.fr-FR.md"><picture><source media="(prefers-color-scheme: dark)" srcset="../assets/readme/languages/fr-FR-active-dark.svg"><img src="../assets/readme/languages/fr-FR-active-light.svg" alt="Français" height="32"></picture></a>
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
  <a href="#preview">Aperçu</a> · <a href="#why">Pourquoi</a> · <a href="#features">Fonctionnalités clés</a> · <a href="#arch">Architecture</a> · <a href="#install">Installation</a> · <a href="#i18n">Internationalisation</a> · <a href="#commercial">Licence commerciale</a>
</p>

---

<a id="preview"></a>
## Aperçu

<table>
  <tr>
    <td width="50%" align="center"><img src="../assets/readme/shot-settings-overview.png" alt="Absentia Paramètres · Vue d’ensemble"><br><sub><b>Paramètres · Vue d’ensemble</b> — l’état avant les réglages</sub></td>
    <td width="50%" align="center"><img src="../assets/readme/shot-settings-lock.png" alt="Absentia Paramètres · Verrouillage et masque"><br><sub><b>Verrouillage et masque</b> — trois modes de verrouillage</sub></td>
  </tr>
  <tr>
    <td width="50%" align="center"><img src="../assets/readme/shot-editor.png" alt="Éditeur de disposition de l’écran de verrouillage d’Absentia"><br><sub><b>Éditeur de disposition du verrouillage</b> — un canevas WYSIWYG pour le masque</sub></td>
    <td width="50%" align="center"><img src="../assets/readme/shot-settings-en-US.png" alt="Interface d’Absentia en anglais"><br><sub><b>9 langues</b> — suit par défaut la langue de Windows</sub></td>
  </tr>
</table>

<a id="why"></a>
## Ce que cela résout

Ce n’est pas un « antivol », c’est une protection contre les **manipulations accidentelles** :

- Vous vous levez, le chat saute sur le clavier et tape un tas de charabia / envoie des messages par erreur.
- Vous oubliez de verrouiller l’écran et, en revenant, vous découvrez que les enfants ont cliqué partout.

Il ne chiffre donc pas le disque et ne remplace pas les stratégies de sécurité de connexion de Windows ; il fait de la **détection de présence + verrouillage en cas d’absence + déverrouillage au retour**.

<a id="features"></a>
## Fonctionnalités clés

| Fonctionnalité | Description |
| :--- | :--- |
| **Détection de présence** | Caméra + détection YuNet + reconnaissance SFace ; caméra locale et flux réseau (`camera.url`) pris en charge |
| **Verrouillage en cas d’absence** | Trois modes : masque léger (sans verrouiller) · verrouillage système (prise de contrôle de tout l’écran) · masque d’abord puis verrouillage (recommandé) |
| **Déverrouillage facial automatique** | Propriétaire reconnu → le Credential Provider envoie automatiquement le mot de passe scellé dans le TPM |
| **Issue de secours** | `RightShift RightShift Esc Esc Esc` → connexion par mot de passe système ; `Ctrl+Alt+Del` toujours disponible |
| **Repli sécurisé** | Le CP ne prend la main sur le verrouillage que dans le cas « mot de passe scellé + propriétaire présent » ; dans tous les autres cas, il laisse la main au mot de passe / PIN du système |
| **Veille silencieuse · interface Céladon** | Nouvelle interface WPF : navigation des paramètres en sept groupes, cartes d’état, éditeur de disposition de l’écran de verrouillage et assistant en quatre étapes ; la fenêtre mémorise sa position / taille / dernière page, et la fenêtre des paramètres est unique (singleton) |
| **Multilingue** | 9 langues, par défaut celle de l’interface de Windows ; l’installateur embarque un assistant en 8 langues |
| **Fiabilité et alimentation** | Gestion de suspend / resume, re-déclenchement (re-poke) après le délai de verrouillage, reprise après crash, état sûr en cas d’exception globale, délai d’attente borné du CP |
| **Fond d’écran de verrouillage** | Couleur unie / image fixe / image en direct de Wallpaper Engine / vidéo ; mise en page par composants (horloge / date / état / carte d’avis) |
| **Sécurité des identifiants** | Mot de passe scellé par la clé machine du TPM de Windows ; envoyé automatiquement uniquement quand le propriétaire est présent |

<a id="arch"></a>
## Flux principal

```text
Absentia.exe (session utilisateur)
  ├─ Capture des images de la caméra → détection YuNet + reconnaissance SFace
  ├─ Machine à états : Present / Absent / Paused / SafeLocked
  ├─ En cas d’absence, choisit le mode de verrouillage selon les paramètres
  └─ Au verrouillage, envoie l’image en direct de Wallpaper Engine au service via \\.\pipe\AbsentiaWeFrame
        │
        ▼
SupervisorSvc.exe (service Windows, SYSTEM)
  ├─ Tube nommé \\.\pipe\AbsentiaState : agrège l’état de présence
  ├─ D’après l’état de session WTS, décide du verrouillage → lance / nettoie Overlay et surveille le heartbeat d’Overlay
  ├─ Pousse les images WE dans Global\AbsentiaWeFrame (seul SYSTEM peut le créer ; visible entre sessions)
  └─ Transmet l’état au Credential Provider
        │
        ▼
Overlay.exe (bureau sécurisé Winlogon)
  ├─ Interface de masque plein écran (heure / date / état / indication d’échappement)
  ├─ Arrière-plan : couleur unie / image fixe / images en direct de Wallpaper Engine (lit la mémoire partagée ; sans image, retour à la couleur unie après 3 s)
  ├─ Crochet clavier de bas niveau : avale les touches + sortie par séquence d’échappement
  └─ Injecte avec HidPoke.exe un clic au niveau du pilote pour faire passer LogonUI du premier écran de verrouillage à l’écran des identifiants
        │
        ▼
AbsentiaCredentialProvider.dll (dans LogonUI)
  ├─ Tuile de verrouillage (icône de visage avec lignes de scan + texte d’état)
  ├─ Envoie automatiquement si le propriétaire est présent et que le mot de passe est scellé
  └─ Le TPM extrait le mot de passe → CredPackAuthenticationBufferW → LsaLogonUser
```

## Décisions de conception clés

| Décision | Raison |
| :--- | :--- |
| **Application principale en C# WPF** | Interface, zone de notification, paramètres et reconnaissance faciale dans la session utilisateur |
| **Credential Provider en C++** | L’écran de connexion système exige COM + LSA ; C# ne peut pas le faire directement |
| **Service Windows plutôt que tâche planifiée** | `schtasks` échoue silencieusement dans l’environnement de l’installateur (le `Parameters` d’Inno n’échappe pas les antislashs) ; `sc.exe` est fiable |
| **Mot de passe scellé dans le TPM** | Le CP a besoin du mot de passe en clair pour construire `KERB_INTERACTIVE_LOGON` ; il est stocké chiffré avec la clé machine du TPM, non exportable |
| **Souris virtuelle HIDMaestro** | Le bureau sécurisé ignore les entrées synthétiques de `SendInput` (avant toute interaction réelle de l’utilisateur) ; seul un HID virtuel au niveau du pilote peut passer |
| **HidPoke publié avec NativeAOT** | Le démarrage à froid passe de 183 ms à 4 ms ; la réaction au verrouillage est nettement plus rapide |

<a id="install"></a>
## Installation

Téléchargez la version actuelle (`v0.7.0`) depuis [Releases](https://github.com/Dynesshely/Absentia/releases) :

```text
Absentia-0.7.0-Setup.exe
```

L’installateur :

1. Installe dans `C:\Program Files\Absentia`
2. Demande la langue d’installation en 8 langues (chinois simplifié / anglais / japonais / coréen / chinois traditionnel / français / allemand / espagnol)
3. Affiche la page du contrat de licence : vous devez accepter `licenses/LICENSE-AGREEMENT.txt` pour continuer
4. Enregistre le Credential Provider (vue 64 bits)
5. Crée le service Windows `AbsentiaSupervisor` (démarrage automatique)
6. Crée les raccourcis du menu Démarrer / du Bureau (icône Glimpse)
7. Après l’installation, `C:\Program Files\Absentia\licenses\` permet de consulter tous les textes complets des licences tierces et l’offre de code source

Au premier lancement apparaît l’**assistant de démarrage** : bienvenue → saisie du mot de passe du compte (scellé dans le TPM) → vérification de la caméra → terminé.

> [!NOTE]
> L’installation nécessite les droits d’administrateur et modifie la chaîne de connexion : enregistrement du Credential Provider, installation du pilote HID virtuel, création d’un service SYSTEM.
> Validez-la d’abord sur une machine où ces changements sont acceptables ; le désinstalleur supprime également les clés de registre, le service et le pilote.

<a id="i18n"></a>
## Internationalisation

Dès la première version, **9 locales** sont prises en charge : `zh-CN` · `zh-Hans` · `zh-TW` · `en-US` · `ja-JP` · `ko-KR` · `fr-FR` · `de-DE` · `es-ES`.

- Par défaut, Absentia suit **la langue actuelle de l’interface de Windows** ; vous pouvez aussi la choisir manuellement dans « Paramètres → Général → Langue de l’interface » (prise en compte au redémarrage d’Absentia)
- L’assistant d’installation prend en charge 8 langues, choisies au lancement ; le choix est mémorisé
- Tous les textes de l’interface (environ 700) sont portés par `src/Absentia.App/Localization/Strings/*.json`

## Configuration

Clés principales de `%LOCALAPPDATA%\Absentia\settings.json` :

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
<summary>Emplacement des journaux de débogage</summary>

| Fichier | Contenu |
| :--- | :--- |
| `%LOCALAPPDATA%\Absentia\logs\*.log` | Journal de l’application principale (état, reconnaissance, erreurs) |
| `C:\ProgramData\Absentia\supervisor.log` | Journal du service (détection du verrouillage, cycle de vie de l’overlay) |
| `C:\ProgramData\Absentia\cp.log` | Journal du Credential Provider |
| `C:\ProgramData\Absentia\overlay.log` | Journal de l’overlay (fenêtre, clics, ordre Z) |
| `C:\ProgramData\Absentia\hidpoke-lock.log` | Journal des clics sur le bureau sécurisé |

</details>

## Limitations connues

1. **Le bureau sécurisé (Winlogon) est une zone protégée du système** : une fenêtre tierce ne peut pas se superposer de manière fiable à LogonUI. Nous contournons cela avec « clic au niveau du pilote + masquage de LogonUI + affichage différé de l’overlay », mais un clic de HidPoke reste nécessaire pour que LogonUI passe à l’écran des identifiants.
2. **Le pilote HIDMaestro nécessite une installation unique en administrateur** (certificat auto-signé, sans mode de signature de test).
3. **Le TPM est lié à cette machine** : changer de machine ou réinstaller le système impose de sceller à nouveau le mot de passe.
4. **Overlay dépend de .NET** : HidPoke est un fichier unique NativeAOT, mais HIDMaestro.Core doit toujours être distribué avec le paquet.

## Structure du projet

```text
src/
  Absentia.App/        Application principale WPF (MVVM) + Localization 9 locales
  Absentia.Core/       Machine à états, paramètres, modèles, positionnement de fenêtre, journaux
  Absentia.Interop/    Win32 P/Invoke / icône de la zone de notification
  Absentia.Core.Tests/ 602 tests unitaires
cp/
  AbsentiaCredentialProvider/  Credential Provider COM en C++
  cp-test/                     Overlay / Supervisor / SupervisorSvc / TpmSeal / HidPoke
  third_party/hidmaestro/      SDK du pilote HID virtuel
installer/             Script Inno Setup (messages en 8 langues + LicenseFile)
licenses/              Textes complets des licences tierces + SOURCE-OFFER / UNCONFIRMED
tools/                 Scripts de compilation / maintenance / vérification des licences
assets/                Icônes et ressources du README
```

## Compiler depuis les sources

- **.NET SDK 11** (`global.json` fixe `11.0.100` ; frameworks cibles `net10.0-windows` / `net10.0-windows10.0.26100.0`)
- Le côté C++ (Credential Provider, Overlay, SupervisorSvc, HidPoke) se compile à part avec MSBuild ; les artefacts sont produits dans `artifacts/cp` et `artifacts/cp-test`
- Les modèles ONNX ne sont pas versionnés : exécutez d’abord `pwsh -File tools/fetch-models.ps1` pour télécharger YuNet / SFace

```powershell
dotnet build Absentia.slnx -c Release
dotnet test  src/Absentia.Core.Tests/Absentia.Core.Tests.csproj
```

Les paramètres réels de publication et de packaging se trouvent dans [.github/workflows/release.yml](../.github/workflows/release.yml) et [installer/absentia.iss](../installer/absentia.iss) (Inno Setup) ; avant un packaging local, exécutez `pwsh -File tools/check-licenses.ps1` pour vérifier l’intégrité des fichiers de licence.

<a id="commercial"></a>
## Licence commerciale et personnalisation de marque

> [!IMPORTANT]
> **Le déploiement en entreprise nécessite une licence commerciale ou une autorisation supplémentaire distincte.** Cela inclut le déploiement en masse en interne, la redistribution fermée / commerciale, l’OEM / la marque blanche et tout usage de personnalisation de marque.

Le code source public d’Absentia est publié sous [Apache License 2.0](.././LICENSE) ; les usages personnels et open source peuvent s’en prévaloir. Pour les cas d’entreprise ci-dessus, demandez-nous d’abord une autorisation commerciale écrite (régie par l’accord de licence commerciale signé par les deux parties).

Nous proposons également des **services de personnalisation de marque** :

- Personnalisation du nom du produit / de l’icône / du logo / de l’installateur / de la page À propos
- Stratégies, thèmes et langue de l’interface prédéfinis ; langue de l’installateur et textes de licence prédéfinis
- Dispositifs de déploiement en masse en entreprise, SLA, dossier de conformité (liste des licences tierces / SBOM)
- Fonctionnalités et intégrations sur mesure

Demandes de licence commerciale / personnalisation de marque : **dynesshely@gmail.com** (précisez l’entreprise, le cas d’usage et l’échelle).

---

## Historique des étoiles

<p align="center">
  <a href="https://star-history.com/#Dynesshely/Absentia&Date">
    <img src="https://api.star-history.com/svg?repos=Dynesshely/Absentia&type=Date&theme=dark" alt="Graphique de l’historique des étoiles" width="760">
  </a>
</p>

---

## Licence

**Code de ce projet : [Apache License 2.0](.././LICENSE)** — autorise l’utilisation commerciale, la modification et la redistribution ; inclut une concession explicite de brevets et une clause de rétorsion en matière de brevets.

Liste des dépendances tierces, mentions de droits d’auteur et textes complets des licences :

- [THIRD-PARTY-NOTICES.md](.././THIRD-PARTY-NOTICES.md) — liste détaillée et explication des obligations LGPL
- [licenses/](.././licenses/) — textes complets des licences (Apache-2.0, LGPL-2.1, MIT, BSD-2/3, .NET Runtime, WindowsDesktop, Windows SDK, OpenCV, modèles, etc.) ; joints à l’installation dans `{app}\licenses\` (38 fichiers)
- Page du contrat d’installation : [licenses/LICENSE-AGREEMENT.txt](.././licenses/LICENSE-AGREEMENT.txt) — à accepter pour poursuivre l’installation
- Offre de code source LGPL : [licenses/SOURCE-OFFER.md](.././licenses/SOURCE-OFFER.md) ; points non confirmés : [licenses/UNCONFIRMED.md](.././licenses/UNCONFIRMED.md)

### Dépendances tierces

| Dépendance | Usage | Licence | Forme de distribution |
| :--- | :--- | :--- | :--- |
| [OpenCvSharp4](https://github.com/shimat/opencvsharp) + `.runtime.win` 4.13.0 | Détection / reconnaissance faciale | Apache-2.0 | NuGet, distribué avec l’application |
| YuNet `face_detection_yunet_2023mar.onnx` | Modèle de détection faciale | MIT | Produit à la compilation dans `models/` |
| SFace `face_recognition_sface_2021dec.onnx` | Modèle de reconnaissance faciale | Apache-2.0 | Produit à la compilation dans `models/` |
| [libvlc](https://www.videolan.org/vlc/libvlc.html) (VideoLAN.LibVLC.Windows 3.0.24) | Décodage des fonds vidéo | LGPL-2.1-or-later | Fichiers séparés dans `libvlc/win-x64/`, remplaçables par l’utilisateur |
| LibVLCSharp / LibVLCSharp.WPF 3.10.2 | Liaisons .NET pour libvlc | LGPL-2.1-or-later | NuGet, DLL managées |
| [HIDMaestro](https://github.com/hifihedgehog/HIDMaestro) 2.4.2 | Souris virtuelle au niveau du pilote (clic sur le bureau sécurisé) | MIT (comprend usbip-win2 BSD-2-Clause, DsHidMini BSD-3-Clause) | `cp/third_party/hidmaestro/` |
| [nlohmann/json](https://github.com/nlohmann/json) 3.11.3 | Analyse JSON côté CP (header-only) | MIT | `cp/third_party/nlohmann/` |
| System.Security.Cryptography.ProtectedData 9.0.0 | Liaisons de l’API de protection des données | MIT | NuGet |
| .NET 10 Runtime / WindowsDesktop / Windows SDK | Runtime autonome | MIT + .NET Library License + Windows SDK License | Distribué avec publish |
| [Inno Setup](https://jrsoftware.org/isinfo.php) 6.7.3 | Installateur | Inno Setup License | Outil de compilation uniquement (non distribué avec le produit) ; conditions dans `licenses/Inno-Setup-License.txt` |

> **Obligations LGPL-2.1 de libvlc** : utilisée comme bibliothèque dynamique, l’installation fournit toujours des fichiers séparés et remplaçables (`libvlc/win-x64/`, pas d’intégration dans un fichier unique). La distribution fournit le texte complet de la licence LGPL-2.1 et le moyen d’obtenir les sources, et permet à l’utilisateur de remplacer la bibliothèque. Voir [licenses/SOURCE-OFFER.md](.././licenses/SOURCE-OFFER.md) et [licenses/README.md](.././licenses/README.md).

> Les dépendances de test (xunit / coverlet / Microsoft.NET.Test.Sdk) ne sont pas distribuées avec le produit et ne figurent pas dans la liste ci-dessus.

---

<p align="center"><sub>Absentia · « absence » en latin · la détection de présence par caméra pour qu’aucune absence ne passe sans verrouillage</sub></p>
