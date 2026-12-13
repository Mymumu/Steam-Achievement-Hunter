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
- **🌐 English-First Achievements · Auto-Translate & Multi-Column Grid**
  - Opens incomplete games directly on the **🔒 Locked** filter (100% Perfect games open on **All**), arranged in a responsive **1 / 2 / 3-column achievement grid** with a one-click grid/list toggle and a global sticky **📌 Pin** game header.
  - Opens every game in **English** by default; switching to **简体中文** or **Bilingual** instantly displays official Chinese or seamlessly auto-translates and caches missing entries with a minimal 14px loading ring.
  - Reveals **Hidden Achievement** unlock conditions from Steam Schema + shows **Global Unlock Rarity (`%`)** with inline **Copy** & **🔎 Google Guide** buttons right beside the percentage.
  - Supports **Built-in Free Translation** (**Microsoft Edge** batch primary + **Google GTX** circuit breaker + **MyMemory** fallback), **DeepL API** (`:fx` Free & Pro), and **OpenAI-Compatible APIs** (GPT / DeepSeek / Ollama).
- **📊 Statistics Dashboard, 100% Hall of Fame & "My Year on Steam" Recaps**
  - Dedicated **Stats** tab with KPI milestones, 12-month unlock trend, **100% Perfect Completions Timeline** / Recent Unlocks toggle, **Rarest Achievements** / **All-Time Most Played Top 15** showcase, and one-click **Markdown / CSV** export.
  - **🗓️ Yearly Recaps (`My Year on Steam`)**: browse each year's unlocked achievements, 100% trophy wall, 12-month mini chart, busiest month, longest consecutive unlock streak, rarest unlock, Top 5 played games, and one-click **📸 Export Recap PNG** poster!
- **💿 Local Installed Steam Library + Launch & Uninstall**
  - Scans all Steam library drives, displays disk space (highlighting total reclaimable space on 100% Perfect games!), supports one-click **Play**, **Open Install Folder**, and **Uninstall via Steam** (button + right-click context menu).
- **🛡️ Smart Network Resilience, Polish & Extensible i18n**
  - **Dead-Proxy Auto-Fallback (`ResilientHttpHandler`)**: respects working system proxies (Clash/v2rayN), but automatically falls back to direct connection if a stale local loopback proxy stops listening.
  - Branded animated splash screen, PerMonitorV2 HiDPI manifest, WebView2 file-lock fallback, exact scroll position & last-viewed highlight on return, one-click copy game title, smart dismissible DLC alert banner, and responsive portrait/narrow secondary monitor layout.
  - Progressive chunked rendering (60fps on 1,500–5,000+ games), Dark/Light themes with native Windows DWM titlebar sync, and built-in **English** + **简体中文** UI with zero-code JSON locale packs!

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
