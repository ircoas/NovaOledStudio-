<img width="2557" height="1437" alt="Screenshot 2026-12-11 220404" src="https://github.com/user-attachments/assets/770362eb-44e9-4ba2-b75c-647a6540e68e" />
<img width="2557" height="1437" alt="Screenshot 2026-12-11 220212" src="https://github.com/user-attachments/assets/c73d32b9-1a67-41e6-8711-2a6aad5fcd83" />
<img width="2555" height="1437" alt="Screenshot 2026-12-11 220202" src="https://github.com/user-attachments/assets/ad733a26-36c9-4af1-8c58-eeabe04e1d15" />
<img width="2557" height="1437" alt="Screenshot 2026-12-11 220051" src="https://github.com/user-attachments/assets/05714e6d-4408-4376-a2d5-847b00e16907" />
<img width="2557" height="1437" alt="Screenshot 2026-12-11 220035" src="https://github.com/user-attachments/assets/22fc4569-1ada-40b5-9dfc-e981a3c43c92" />
# Nova OLED Studio

**Modern, open-source, burn-in-safe custom OLED controller for SteelSeries Arctis Nova Pro (Wired GameDAC Gen 2 & Wireless Base Station).**

> 🇹🇷 **Türkçe açıklama aşağıdadır** / **English description below**

---

## English

### What is Nova OLED Studio?
**Nova OLED Studio** is a lightweight, 100% open-source Windows desktop application that unlocks the 128×64 monochrome OLED screen on your **SteelSeries Arctis Nova Pro (GameDAC Gen 2 Wired & Wireless Base Station)** directly over USB HID — without needing SteelSeries GG / Engine running in the background and **without modifying firmware**.

![Main Interface Screenshot](docs/screenshot-main.png)
*(Replace with your own screenshot after uploading to GitHub)*

### Key Features
- **Zero-Lag Liquid Glass UI (Light & Dark + Classic Themes):** Smooth 144Hz-friendly WPF interface with animated liquid-droplet navigation, spring micro-interactions, crisp ClearType typography, and 4 switchable themes (`Liquid Koyu`, `Liquid Açık`, `Klasik Koyu`, `Klasik Açık`).
- **Live Audio Visualizer (Sonar-Aware):** 16-band real-time WASAPI Loopback FFT spectrum analyzer that automatically detects and locks onto your active SteelSeries Sonar / Arctis Nova Pro output endpoint.
- **Smart Now-Playing Media Display:** Priority-ordered detection for **Spotify**, **YouTube Music** (app & browser), **Apple Music**, **Soundpad**, and any Windows SMTC media source — complete with a custom pixel-perfect 5×7 font.
- **AV-Clean Hardware Telemetry HUD:** Real-time **CPU** (`GetSystemTimes`), **NVIDIA GPU** (usage %, °C, VRAM via native `nvml.dll`), **RAM**, and **Network** stats — **zero `WinRing0.sys` kernel drivers**, so it won't trigger Vanguard, Faceit AC, or antivirus false positives.
- **Built-in Animated Gallery & Custom Pixel/GIF Studio:** 6 ready-to-use animations (Alfa Romeo, Retro Cassette, Star Warp, Matrix Rain, Cyber HUD, Minimal Zen), plus a 128×64 pixel editor, PNG/JPG/GIF importer with Floyd-Steinberg dithering, and `.novaoled` project export/import.
- **Game Auto-Profiles:** Automatically switch OLED modes when specific games or apps are running (e.g., show Hardware HUD while gaming, revert to Media/Clock when closed).
- **OLED Burn-In Guard & Pixel Sweeper:** Automatic pixel shifting, configurable idle dimming/sleep, and a built-in moving-bar Pixel Sweeper to help keep your 128×64 OLED panel healthy.

### Supported Hardware
- **SteelSeries Arctis Nova Pro Wired** (GameDAC Gen 2 — `VID_1038`, `PID_12CD` / `12CB`)
- **SteelSeries Arctis Nova Pro Wireless** (Base Station — `PID_12E0` / `12E5` / `225D`)

### Download & Usage
1. Go to the **[Releases](../../releases)** page on the right sidebar.
2. Download one of the two portable ZIP packages:
   - **`NovaOledStudio_v1.0_Hafif_Portable.zip`** *(~6.3 MB)* — Lightweight portable version (requires .NET 10 Desktop Runtime).
   - **`NovaOledStudio_v1.0_TamPaket_Kurulumsuz_x64.zip`** *(~76.5 MB)* — Self-contained portable version (includes everything, zero dependencies).
3. Extract the ZIP and run `NovaOledStudio.exe`.

### Security & Antivirus Transparency
- **100% Open Source:** Every line of C# / XAML code is in this repository. You can build it yourself with `dotnet build`.
- **No Kernel Drivers (`WinRing0.sys` free):** Uses only standard Windows APIs (`hid.dll`, `nvml.dll`, `WASAPI`, `Windows.Media.Control`).
- **No Network Calls & No Admin Rights Required:** Runs as standard user (`asInvoker`), makes zero internet requests, and never packs/obfuscates the executable.
- Because the app is not signed with a paid EV code-signing certificate, Windows SmartScreen may show *"Windows protected your PC"* on first launch — click **More info → Run anyway** (or compile from source yourself).

---

## Türkçe

### Nova OLED Studio Nedir?
**Nova OLED Studio**, **SteelSeries Arctis Nova Pro (Kablolu GameDAC Gen 2 ve Kablosuz Base Station)** cihazlarının 128×64 OLED ekranını doğrudan USB HID üzerinden kontrol eden, **açık kaynaklı**, **OLED yanma korumalı** ve **%100 Türkçe** Windows masaüstü uygulamasıdır. Cihazın yazılımına (firmware) hiçbir kalıcı müdahale yapmaz; uygulamayı kapattığınızda ekran anında orijinal haline döner.

### Öne Çıkan Özellikler
- **Akıcı Liquid Glass Arayüz (4 Tema):** `Liquid Koyu`, `Liquid Açık`, `Klasik Koyu` ve `Klasik Açık` tema seçenekleri; akıcı animasyonlar ve yüksek okunabilirlikli ClearType tipografi.
- **Sonar Uyumlu Canlı Ses Görselleştirici:** SteelSeries GG Sonar açıkken bile doğru ses çıkışını otomatik yakalayan 16 bantlı canlı FFT spektrum.
- **Akıllı Medya Ekranı:** Spotify, YouTube Music, Apple Music, Soundpad ve tarayıcı medya oynatıcılarını öncelik sırasıyla net piksel fontla OLED ekrana yansıtır.
- **Antivirüs & Anti-Cheat Dostu Sistem İzleme:** `WinRing0.sys` gibi çekirdek sürücüleri kullanmadan CPU, NVIDIA GPU (°C / % / VRAM), RAM ve Ağ hızını okur. Vanguard / Faceit AC ile çakışmaz.
- **Animasyon Galerisi & Piksel/GIF Stüdyosu:** 6 hazır animasyon, 128×64 piksel çizim editörü, PNG/JPG/GIF içe aktarma ve `.novaoled` proje paylaşımı.
- **OLED Yanma Koruması & Piksel Temizleyici:** Otomatik piksel kaydırma (pixel shift), boşta parlaklık kısma/uyku modu ve yerleşik Piksel Süpürücü.

### Kurulum
1. Sağ taraftaki **[Releases](../../releases)** bölümüne tıklayın.
2. **`NovaOledStudio_v1.0_TamPaket_Kurulumsuz_x64.zip`** (ek kurulum gerektirmez) veya **`NovaOledStudio_v1.0_Hafif_Portable.zip`** dosyasını indirin.
3. ZIP'ten çıkarıp `NovaOledStudio.exe` dosyasını çalıştırın.

### Build from Source / Kaynaktan Derleme
```bash
dotnet publish NovaOledStudio.csproj -c Release -r win-x64 --self-contained false
```

### License / Lisans
MIT License — free to use, modify, and share.
