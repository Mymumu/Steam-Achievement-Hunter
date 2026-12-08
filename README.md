# 🏆 Steam Achievement Hunter / Steam 成就猎人

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![Build & Release](https://github.com/Mymumu/Steam-Achievement-Hunter/actions/workflows/release.yml/badge.svg)](https://github.com/Mymumu/Steam-Achievement-Hunter/actions/workflows/release.yml)
[![Platform: Windows x64](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6.svg)](https://github.com/Mymumu/Steam-Achievement-Hunter/releases)
[![.NET 9](https://img.shields.io/badge/.NET-9.0%20WPF%20%2B%20WebView2-512BD4.svg)](https://dotnet.microsoft.com/)

A fast, lightweight, open-source Windows desktop app crafted specifically for **Steam achievement hunters** — built with .NET 9 WPF + WebView2 (~1.9 MB single-file executable).

一款专为 **Steam 成就党** 打造的轻量级开源 Windows 桌面工具（基于 .NET 9 WPF + WebView2，单文件仅约 1.9 MB）。

👉 **[Download Latest Release / 下载最新版本](https://github.com/Mymumu/Steam-Achievement-Hunter/releases/latest)**

---

## ✨ Key Features / 核心特性

- **⚡ Zero-Friction Local Steam Detection + Optional Cloud Sync**
  - Automatically reads your local Steam client (`loginusers.vdf`, `localconfig.vdf`, `appcache/stats/*.bin`, `libraryfolders.vdf`, `appmanifest_*.acf`) with zero setup.
  - Optional one-click **Steam QR Sign-In** or **Steam Web API Key** syncs your complete cloud library (including unplayed/cloud-only games, private profiles, and exact `Profile Features Limited` status).
- **🎯 Smart "In Progress" & Ignore List**
  - **In Progress (`进行中`)** only lists games with at least 1 unlocked achievement and below 100%, automatically filtering out 0-achievement idled/card-farmed games.
  - **Ignore / Hide List (`已忽略`)** excludes unwanted or unobtainable games from completion rate and progress counters.
- **🚨 New DLC / Added Achievement Regression Alerts**
  - Remembers games you reached 100% Perfect on; if a developer later adds DLC achievements, the app automatically alerts you so nothing slips through the cracks.
- **🏷️ Steam "Profile Features Limited" Detection**
  - Automatically identifies games marked as *Profile Features Limited* via Steam's official vetted API, with a one-click filter checkbox and separate *Profile-Eligible Perfect Games* counter in the Stats dashboard.
- **🌐 English-First Achievements · One-Click Bilingual & Custom Translators**
  - Opens every game in **English** by default (ideal for searching SteamHunters / Steam Guides / Google), with one-click toggle to **Simplified Chinese** or **Bilingual stacked view**.
  - Reveals **Hidden Achievement** unlock conditions from Steam Schema + shows **Global Unlock Rarity (`%`)**.
  - Supports **Built-in Free Translation** (Google GTX + MyMemory), **DeepL API** (`:fx` Free & Pro), and **OpenAI-Compatible APIs** (GPT / DeepSeek / Ollama).
- **📊 Statistics Dashboard, Unlock Timeline & Report Export**
  - Dedicated **Stats** tab with KPI breakdown, 12-month unlock activity chart, recent achievement unlock timeline, rarest unlocked showcase, and one-click **Markdown / CSV** export.
- **💿 Local Installed Steam Library + Launch & Uninstall**
  - Scans all Steam library drives, displays disk space (highlighting total reclaimable space on 100% Perfect games!), supports one-click **Play**, **Open Install Folder**, and **Uninstall via Steam** (button + right-click context menu).
- **🚀 60fps Large-Library Scrolling, Dark/Light Themes & Extensible i18n**
  - Progressive chunked rendering smoothly handles libraries of 1,500–5,000+ games.
  - Dark & Light themes synchronized with native Windows DWM title bar colors.
  - Built-in **English** and **简体中文** UI, plus zero-code drop-in JSON locale packs!

---

## 🛠️ Build From Source / 本地编译

### Prerequisites / 环境要求
- Windows 10 / 11 (x64)
- [.NET 9.0 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)
- Microsoft Edge WebView2 Runtime (pre-installed on Windows 11 and modern Windows 10)

### Publish Single-File Executable / 发布单文件
```powershell
dotnet publish SteamAchievementHunter.csproj -c Release -r win-x64 --self-contained false `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish-out
```
The compiled executable will be generated at `publish-out/SteamAchievementHunter.exe`.

---

## 🌍 Contributing a New Language / 贡献新语种

Adding a new UI language requires **zero code changes**:
1. Copy [`wwwroot/locales/en.json`](wwwroot/locales/en.json) to `wwwroot/locales/<lang-code>.json` (e.g., `ja.json`, `ko.json`, `zh-TW.json`, `de.json`, `ru.json`).
2. Update the `_meta` header (`code`, `nativeName`, `englishName`, `appTitle`, `author`) and translate the values.
3. Submit a Pull Request — `.csproj` automatically embeds all `wwwroot/locales/*.json` files!

You can also test a custom `.json` pack without recompiling by dropping it into `%LocalAppData%\SteamAchievementHunter\locales\`. See [`wwwroot/locales/README.md`](wwwroot/locales/README.md) for details.

---

## 🔒 Privacy & Security / 隐私与安全

- All data (game cache, Steam session tokens, optional API keys) is stored **100% locally** under `%LocalAppData%\SteamAchievementHunter\`.
- Sensitive credentials (Steam login tokens, Steam Web API Key, DeepL / OpenAI API keys) are encrypted at rest using **Windows DPAPI (`CurrentUser`)**.
- This app is strictly a **read-only tracker** — it never unlocks, modifies, or tampers with Steam achievements or game files.

---

## 📄 License

Released under the [MIT License](LICENSE).
