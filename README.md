
# Nova OLED Studio (English Fork)

**Modern, open-source, burn-in-safe custom OLED controller for SteelSeries Arctis Nova Pro (Wired GameDAC Gen 2 & Wireless Base Station).**

> Fork of [`ircoas/NovaOledStudio-`](https://github.com/ircoas/NovaOledStudio-) with a full English UI, tray menu, OLED labels, and `en-US` date formatting.

<img width="2557" height="1437" alt="Screenshot 2026-12-11 220404" src="https://github.com/user-attachments/assets/770362eb-44e9-4ba2-b75c-647a6540e68e" />
<img width="2557" height="1437" alt="Screenshot 2026-12-11 220212" src="https://github.com/user-attachments/assets/c73d32b9-1a67-41e6-8711-2a6aad5fcd83" />
<img width="2555" height="1437" alt="Screenshot 2026-12-11 220202" src="https://github.com/user-attachments/assets/ad733a26-36c9-4af1-8c58-eeabe04e1d15" />
<img width="2557" height="1437" alt="Screenshot 2026-12-11 220051" src="https://github.com/user-attachments/assets/05714e6d-4408-4376-a2d5-847b00e16907" />
<img width="2557" height="1437" alt="Screenshot 2026-12-11 220035" src="https://github.com/user-attachments/assets/22fc4569-1ada-40b5-9dfc-e981a3c43c92" />

## What is Nova OLED Studio?
**Nova OLED Studio** is a lightweight, 100% open-source Windows desktop application that unlocks the 128×64 monochrome OLED screen on your **SteelSeries Arctis Nova Pro (GameDAC Gen 2 Wired & Wireless Base Station)** directly over USB HID — without needing SteelSeries GG / Engine running in the background and **without modifying firmware**.

## Key Features
- **Zero-Lag Liquid Glass UI (Light & Dark + Classic Themes):** Smooth 144Hz-friendly WPF interface with animated liquid-droplet navigation, spring micro-interactions, crisp ClearType typography, and 4 switchable themes (`Liquid Dark`, `Liquid Light`, `Classic Dark`, `Classic Light`).
- **Live Audio Visualizer (Sonar-Aware):** 16-band real-time WASAPI Loopback FFT spectrum analyzer that automatically detects and locks onto your active SteelSeries Sonar / Arctis Nova Pro output endpoint.
- **Smart Now-Playing Media Display:** Priority-ordered detection for **Spotify**, **YouTube Music** (app & browser), **Apple Music**, **Soundpad**, and any Windows SMTC media source — complete with a custom pixel-perfect 5×7 font.
- **AV-Clean Hardware Telemetry HUD:** Real-time **CPU** (`GetSystemTimes`), **NVIDIA GPU** (usage %, °C, VRAM via native `nvml.dll`), **RAM**, and **Network** stats — **zero `WinRing0.sys` kernel drivers**, so it won't trigger Vanguard, Faceit AC, or antivirus false positives.
- **Built-in Animated Gallery & Custom Pixel/GIF Studio:** 6 ready-to-use animations (Alfa Romeo, Retro Cassette, Star Warp, Matrix Rain, Cyber HUD, Minimal Zen), plus a 128×64 pixel editor, PNG/JPG/GIF importer with Floyd-Steinberg dithering, and `.novaoled` project export/import.
- **Game Auto-Profiles:** Automatically switch OLED modes when specific games or apps are running (e.g., show Hardware HUD while gaming, revert to Media/Clock when closed).
- **OLED Burn-In Guard & Pixel Sweeper:** Automatic pixel shifting, configurable idle dimming/sleep, lock-screen blanking, periodic 30 min / 5s pixel rest, and a built-in moving-bar Pixel Sweeper to help keep your 128×64 OLED panel healthy.

## Supported Hardware
- **SteelSeries Arctis Nova Pro Wired** (GameDAC Gen 2 — `VID_1038`, `PID_12CD` / `12CB`)
- **SteelSeries Arctis Nova Pro Wireless** (Base Station — `PID_12E0` / `12E5` / `225D`)

## Security & Antivirus Transparency
- **100% Open Source:** Every line of C# / XAML code is in this repository. You can build it yourself with `dotnet build`.
- **No Kernel Drivers (`WinRing0.sys` free):** Uses only standard Windows APIs (`hid.dll`, `nvml.dll`, `WASAPI`, `Windows.Media.Control`).
- **No Network Calls & No Admin Rights Required:** Runs as standard user (`asInvoker`), makes zero internet requests, and never packs/obfuscates the executable.

## Build from Source
Requires the **.NET 10 SDK** on Windows:
```bash
dotnet publish NovaOledStudio.csproj -c Release -r win-x64 --self-contained false
```

## License
MIT License — original project copyright (c) 2026 ircoas. Free to use, modify, and share.
