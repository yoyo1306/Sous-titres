# Sous-titres

Barre de sous-titres en direct **anglais → français** (et transcription directe français / anglais) pour Windows 11 (**WinUI 3 / .NET 10**), conçue à l'identique de *Sous-titres en direct* de Windows 11 — 100 % locale et gratuite sur GPU (Vulkan).

![Sous-titres](apercu.png)

## Installation (PC Windows 11 vierge)

Télécharger et lancer **`Sous-titres-Setup-2.2.0.exe`** depuis les [Releases GitHub](https://github.com/yoyo1306/Sous-titres/releases) :

- Installe `SousTitres.exe` + les runtimes `.NET 10` et **Windows App SDK (WinUI 3)** embarqués (AIO self-contained, aucun prérequis) dans `C:\Program Files\Sous-titres`.
- Crée les raccourcis **Menu Démarrer / Bureau** et propose l'option de **démarrage avec Windows**.
- Désinstallation propre depuis **Paramètres Windows → Applications**.
- Au premier lancement, télécharge automatiquement les modèles IA + `llama-server` Vulkan dans `%LocalAppData%\SousTitresFR\`.

## Fonctionnalités

- **Interface 100 % native Windows 11 (WinUI 3)** :
  - Fond verre dépoli **Desktop Acrylic** (`570 × 86` par défaut), coins arrondis DWM, ombres natives et redimensionnement invisible sur les 4 bords/coins.
  - Menu `⚙` natif `MenuFlyout` Windows 11 :
    - **Position** : *Au-dessus de l'écran* (AppBar), *En dessous de l'écran* (AppBar), *Superposé à l'écran* (flottant).
    - **Modifier la langue** : *Auto → Français* (transcrit le français directement, traduit l'anglais en français), *Anglais → Français*, *Français*, *Anglais*.
    - **Source de données audio** : *Inclure l'audio système* (WASAPI Loopback, bascule automatique de périphérique), *Inclure l'audio du microphone*.
    - **Préférences** : *Filtrer le langage inadapté*, *Afficher le texte original*, *Mettre en pause*, *Style des sous-titres* (*Par défaut*, *Clair*, *Sombre*, *Blanc sur noir*, *Texte grand*, accès direct aux paramètres Windows).
  - Affichage par **lignes entières exactes** (DirectWrite) sans demi-ligne coupée, avec historique scrollable à la molette.
- **Raccourci clavier global** : `Win + Alt + L` (ou `Ctrl + Alt + L` en secours) + icône dans la zone de notification pour masquer/afficher instantanément (0 % GPU lorsque masqué).
- **Moteur IA 100 % local sur GPU (Vulkan)** :
  - **Reconnaissance vocale** : `Whisper large-v3-turbo` (`ggml-large-v3-turbo-q5_0.bin` via `Whisper.net.Runtime.Vulkan`).
  - **Traduction contextuelle** : `TranslateGemma 4B` (`translategemma-4b-it-Q4_K_M.gguf` via `llama-server` Vulkan) — préserve les noms propres, marques, acronymes et expressions idiomatiques en français naturel.

## Recompiler

Prérequis : **SDK .NET 10** (`win-x64`) et **Inno Setup 6**.

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

Publie l'application WinUI 3 self-contained dans `publish\` puis génère l'installateur dans `dist\Sous-titres-Setup-2.2.0.exe`.
