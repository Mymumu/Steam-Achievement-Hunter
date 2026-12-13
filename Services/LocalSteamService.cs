using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
#if WINDOWS
using Microsoft.Win32;
#endif
using SteamAchievementHunter.Models;

namespace SteamAchievementHunter.Services;

/// <summary>
/// Reads local Steam client data directly (zero login required!):
/// - Steam installation path (Registry + common fallback paths)
/// - Logged-in local Steam accounts (config/loginusers.vdf + ActiveUser)
/// - Installed Steam games across all library folders (libraryfolders.vdf + appmanifest_*.acf)
/// - Local playtime & last-played timestamps (userdata/{steam32}/config/localconfig.vdf)
/// - Local achievement schemas & unlock states (appcache/stats/UserGameStatsSchema_*.bin & UserGameStats_*.bin)
/// </summary>
public sealed class LocalSteamService
{
    public const ulong SteamId64Base = 76561197960265728UL;

    // Non-game Steam runtime/redistributable AppIDs to exclude from installed game list
    private static readonly HashSet<int> IgnoredToolAppIds = new()
    {
        228980,  // Steamworks Common Redistributables
        1070560, // Steam Linux Runtime
        1391110, // Steam Linux Runtime - Soldier
        1628350, // Steam Linux Runtime - Sniper
        1493710, // Proton Experimental
        1887720, // Proton 7.0
        2348590, // Proton 8.0
        2805730, // Proton 9.0
        2180100, // Proton Hotfix
        1826330, // Proton EasyAntiCheat Runtime
        1161040, // Proton BattlEye Runtime
    };

    private string? _cachedSteamPath;

    public string GetSteamInstallPath()
    {
#if !WINDOWS
        return "";
#else
        if (!string.IsNullOrEmpty(_cachedSteamPath) && Directory.Exists(_cachedSteamPath))
            return _cachedSteamPath;

        var candidates = new List<string>();

        try
        {
            using var hkcu = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            var p = hkcu?.GetValue("SteamPath") as string ?? hkcu?.GetValue("SteamExe") as string;
            if (!string.IsNullOrWhiteSpace(p))
            {
                if (p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    p = Path.GetDirectoryName(p);
                if (!string.IsNullOrWhiteSpace(p))
                    candidates.Add(p.Replace('/', '\\'));
            }
        }
        catch { }

        try
        {
            using var hklm = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam")
                          ?? Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Valve\Steam");
            var p = hklm?.GetValue("InstallPath") as string;
            if (!string.IsNullOrWhiteSpace(p))
                candidates.Add(p.Replace('/', '\\'));
        }
        catch { }

        candidates.Add(@"C:\Program Files (x86)\Steam");
        candidates.Add(@"D:\Program Files (x86)\Steam");
        candidates.Add(@"D:\Steam");
        candidates.Add(@"E:\Steam");

        foreach (var c in candidates)
        {
            if (Directory.Exists(c) && (Directory.Exists(Path.Combine(c, "steamapps")) || File.Exists(Path.Combine(c, "steam.exe"))))
            {
                _cachedSteamPath = c;
                return c;
            }
        }

        return "";
#endif
    }

    public string GetLibraryCachePath()
    {
        var steam = GetSteamInstallPath();
        if (string.IsNullOrEmpty(steam)) return "";
        var dir = Path.Combine(steam, "appcache", "librarycache");
        return Directory.Exists(dir) ? dir : "";
    }

    public uint GetActiveProcessSteamId32()
    {
#if WINDOWS
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam\ActiveProcess");
            var raw = key?.GetValue("ActiveUser");
            if (raw is int i && i > 0) return (uint)i;
            if (raw is uint u && u > 0) return u;
        }
        catch { }
#endif
        return 0;
    }

    public static uint SteamId64To32(string steamId64)
    {
        if (ulong.TryParse(steamId64, out ulong id64) && id64 > SteamId64Base)
            return (uint)(id64 - SteamId64Base);
        return 0;
    }

    public static string SteamId32To64(uint steamId32) => (SteamId64Base + steamId32).ToString();

    public List<LocalSteamAccountDto> DetectLocalAccounts()
    {
        var result = new List<LocalSteamAccountDto>();
        var steamPath = GetSteamInstallPath();
        if (string.IsNullOrEmpty(steamPath)) return result;

        uint activeId32 = GetActiveProcessSteamId32();
        var loginUsersPath = Path.Combine(steamPath, "config", "loginusers.vdf");
        if (File.Exists(loginUsersPath))
        {
            try
            {
                var root = VdfParser.ParseText(File.ReadAllText(loginUsersPath));
                var users = root["users"];
                if (users?.Children != null)
                {
                    foreach (var (sid64, node) in users.Children)
                    {
                        if (!ulong.TryParse(sid64, out ulong parsed64) || parsed64 <= SteamId64Base)
                            continue;

                        uint id32 = (uint)(parsed64 - SteamId64Base);
                        long ts = node["Timestamp"]?.AsLong() ?? 0;
                        bool autoLogin = (node["MostRecent"]?.AsString() == "1") || (node["AutoLogin"]?.AsString() == "1");

                        result.Add(new LocalSteamAccountDto
                        {
                            SteamId64 = sid64,
                            SteamId32 = id32,
                            AccountName = node["AccountName"]?.AsString() ?? "",
                            PersonaName = node["PersonaName"]?.AsString() ?? sid64,
                            IsAutoLogin = autoLogin,
                            IsActiveProcess = activeId32 != 0 && activeId32 == id32,
                            LastLoginUtc = ts > 0 ? DateTimeOffset.FromUnixTimeSeconds(ts).ToString("O") : ""
                        });
                    }
                }
            }
            catch { }
        }

        // Fallback: inspect userdata folders if loginusers.vdf had nothing
        if (result.Count == 0)
        {
            var userdataDir = Path.Combine(steamPath, "userdata");
            if (Directory.Exists(userdataDir))
            {
                foreach (var dir in Directory.GetDirectories(userdataDir))
                {
                    var name = Path.GetFileName(dir);
                    if (uint.TryParse(name, out uint id32) && id32 > 0)
                    {
                        result.Add(new LocalSteamAccountDto
                        {
                            SteamId64 = SteamId32To64(id32),
                            SteamId32 = id32,
                            AccountName = name,
                            PersonaName = $"Steam User ({name})",
                            IsActiveProcess = activeId32 == id32
                        });
                    }
                }
            }
        }

        return result
            .OrderByDescending(a => a.IsActiveProcess)
            .ThenByDescending(a => a.IsAutoLogin)
            .ThenByDescending(a => a.LastLoginUtc)
            .ToList();
    }

    public List<LocalInstalledSteamGameDto> ScanInstalledGames()
    {
        var results = new List<LocalInstalledSteamGameDto>();
        var seenAppIds = new HashSet<int>();
        var steamPath = GetSteamInstallPath();
        if (string.IsNullOrEmpty(steamPath)) return results;

        var libraryRoots = GetSteamLibraryFolders(steamPath);
        var libCacheDir = GetLibraryCachePath();

        foreach (var libRoot in libraryRoots)
        {
            var steamAppsDir = Path.Combine(libRoot, "steamapps");
            if (!Directory.Exists(steamAppsDir)) continue;

            IEnumerable<string> manifests;
            try
            {
                manifests = Directory.EnumerateFiles(steamAppsDir, "appmanifest_*.acf");
            }
            catch
            {
                continue;
            }

            foreach (var manifest in manifests)
            {
                try
                {
                    var root = VdfParser.ParseText(File.ReadAllText(manifest));
                    var appState = root["AppState"];
                    if (appState == null) continue;

                    int appId = appState["appid"]?.AsInt() ?? 0;
                    if (appId <= 0 || IgnoredToolAppIds.Contains(appId) || !seenAppIds.Add(appId))
                        continue;

                    string name = appState["name"]?.AsString() ?? $"App {appId}";
                    string installDir = appState["installdir"]?.AsString() ?? "";
                    long sizeBytes = appState["SizeOnDisk"]?.AsLong() ?? 0;
                    long lastPlayedUnix = appState["LastPlayed"]?.AsLong() ?? 0;

                    string fullInstallPath = !string.IsNullOrWhiteSpace(installDir)
                        ? Path.Combine(steamAppsDir, "common", installDir)
                        : steamAppsDir;

                    string driveLetter = "";
                    try
                    {
                        var pathRoot = Path.GetPathRoot(fullInstallPath);
                        if (!string.IsNullOrEmpty(pathRoot) && pathRoot.Length >= 2)
                            driveLetter = pathRoot.Substring(0, 2).ToUpperInvariant();
                    }
                    catch { }

                    results.Add(new LocalInstalledSteamGameDto
                    {
                        AppId = appId,
                        DisplayName = name,
                        InstallDir = installDir,
                        InstallPath = fullInstallPath,
                        DriveLetter = driveLetter,
                        SizeOnDiskBytes = sizeBytes,
                        LastPlayedUtc = lastPlayedUnix > 0
                            ? DateTimeOffset.FromUnixTimeSeconds(lastPlayedUnix).ToString("O")
                            : "",
                        LocalCoverUrl = ResolveLocalCoverUrl(libCacheDir, appId)
                    });
                }
                catch { }
            }
        }

        return results.OrderBy(g => g.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<string> GetSteamLibraryFolders(string steamPath)
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { steamPath };
        var vdfPath = Path.Combine(steamPath, "steamapps", "libraryfolders.vdf");
        if (!File.Exists(vdfPath)) return folders.ToList();

        try
        {
            var root = VdfParser.ParseText(File.ReadAllText(vdfPath));
            var libNode = root["libraryfolders"] ?? root["LibraryFolders"];
            if (libNode?.Children != null)
            {
                foreach (var (_, entry) in libNode.Children)
                {
                    if (entry.IsObject)
                    {
                        var p = entry["path"]?.AsString();
                        if (!string.IsNullOrWhiteSpace(p) && Directory.Exists(p))
                            folders.Add(p);
                    }
                    else if (!string.IsNullOrWhiteSpace(entry.StringValue) && Directory.Exists(entry.StringValue))
                    {
                        folders.Add(entry.StringValue);
                    }
                }
            }
        }
        catch { }

        return folders.ToList();
    }

    public string ResolveLocalCoverUrl(string libCacheDir, int appId)
    {
        if (string.IsNullOrEmpty(libCacheDir)) return "";

        // Modern Steam librarycache layout: librarycache/{appid}/header.jpg or hashed subfolders
        var appDir = Path.Combine(libCacheDir, appId.ToString());
        if (Directory.Exists(appDir))
        {
            var preferredNames = new[]
            {
                "header_schinese.jpg",
                "header.jpg",
                "capsule_616x353_schinese.jpg",
                "capsule_616x353.jpg",
                "library_600x900_schinese.jpg",
                "library_600x900.jpg"
            };

            foreach (var name in preferredNames)
            {
                var direct = Path.Combine(appDir, name);
                if (File.Exists(direct))
                    return $"https://steamcache.local/{appId}/{name}";
            }

            // Steam 2024+ puts hashed subfolders inside librarycache/{appid}/{hash}/header.jpg
            try
            {
                var found = Directory.EnumerateFiles(appDir, "*header*.jpg", SearchOption.AllDirectories).FirstOrDefault()
                         ?? Directory.EnumerateFiles(appDir, "*capsule_616x353*.jpg", SearchOption.AllDirectories).FirstOrDefault();
                if (!string.IsNullOrEmpty(found))
                {
                    var rel = Path.GetRelativePath(libCacheDir, found).Replace('\\', '/');
                    return $"https://steamcache.local/{rel}";
                }
            }
            catch { }
        }

        // Legacy flat layout: librarycache/{appid}_header.jpg
        var flatHeader = Path.Combine(libCacheDir, $"{appId}_header.jpg");
        if (File.Exists(flatHeader))
            return $"https://steamcache.local/{appId}_header.jpg";

        return "";
    }

    /// <summary>
    /// Reads Playtime (minutes) and LastPlayed timestamps for all apps in localconfig.vdf.
    /// </summary>
    public Dictionary<int, (int? MinutesPlayed, DateTimeOffset LastPlayedUtc)> ReadLocalPlaytimes(string steamId64)
    {
        var map = new Dictionary<int, (int?, DateTimeOffset)>();
        uint id32 = SteamId64To32(steamId64);
        var steamPath = GetSteamInstallPath();
        if (id32 == 0 || string.IsNullOrEmpty(steamPath)) return map;

        var lcPath = Path.Combine(steamPath, "userdata", id32.ToString(), "config", "localconfig.vdf");
        if (!File.Exists(lcPath)) return map;

        try
        {
            var root = VdfParser.ParseText(File.ReadAllText(lcPath));
            var apps = root["UserLocalConfigStore"]?["Software"]?["Valve"]?["Steam"]?["apps"];
            if (apps?.Children == null) return map;

            foreach (var (appIdStr, appNode) in apps.Children)
            {
                if (!int.TryParse(appIdStr, out int appId) || appId <= 0 || !appNode.IsObject)
                    continue;

                long lastPlayed = appNode["LastPlayed"]?.AsLong() ?? 0;
                int? playtime = null;
                var ptNode = appNode["Playtime"];
                if (ptNode != null && int.TryParse(ptNode.AsString(), out int mins) && mins >= 0)
                    playtime = mins;

                if (lastPlayed > 0 || playtime.HasValue)
                {
                    var dt = lastPlayed > 0 ? DateTimeOffset.FromUnixTimeSeconds(lastPlayed) : DateTimeOffset.MinValue;
                    map[appId] = (playtime, dt);
                }
            }
        }
        catch { }

        return map;
    }

    /// <summary>
    /// Scans all local Steam appcache/stats files for this user and returns fast, complete game achievement records!
    /// </summary>
    public List<SteamGameSyncRecord> ScanLocalGameStats(string steamId64, List<LocalInstalledSteamGameDto> installed)
    {
        var results = new Dictionary<int, SteamGameSyncRecord>();
        var steamPath = GetSteamInstallPath();
        if (string.IsNullOrEmpty(steamPath)) return new List<SteamGameSyncRecord>();

        uint id32 = SteamId64To32(steamId64);
        var playtimes = ReadLocalPlaytimes(steamId64);
        var installedByAppId = installed.ToDictionary(g => g.AppId);
        var libCacheDir = GetLibraryCachePath();

        // 1. Scan UserGameStats_{id32}_{appid}.bin files
        var statsDir = Path.Combine(steamPath, "appcache", "stats");
        if (id32 > 0 && Directory.Exists(statsDir))
        {
            var pattern = $"UserGameStats_{id32}_*.bin";
            IEnumerable<string> userStatFiles;
            try
            {
                userStatFiles = Directory.EnumerateFiles(statsDir, pattern);
            }
            catch
            {
                userStatFiles = Array.Empty<string>();
            }

            foreach (var userFile in userStatFiles)
            {
                var fileName = Path.GetFileNameWithoutExtension(userFile);
                var match = Regex.Match(fileName, @"^UserGameStats_\d+_(\d+)$");
                if (!match.Success || !int.TryParse(match.Groups[1].Value, out int appId) || appId <= 0)
                    continue;

                var achs = ReadLocalAchievementsForApp(steamId64, appId, out string schemaGameName);
                if (achs.Count == 0 && !playtimes.ContainsKey(appId) && !installedByAppId.ContainsKey(appId))
                    continue;

                int unlocked = achs.Count(a => a.IsUnlocked);
                playtimes.TryGetValue(appId, out var pt);
                installedByAppId.TryGetValue(appId, out var inst);

                // Avoid junk schema names like "testtest" when we have a real installed name
                string fallbackName = inst?.DisplayName ?? "";
                if (string.IsNullOrWhiteSpace(fallbackName) && IsPlausibleGameName(schemaGameName))
                    fallbackName = schemaGameName;

                var lastPlayed = pt.LastPlayedUtc;
                if (lastPlayed == DateTimeOffset.MinValue && achs.Count > 0)
                {
                    var latestUnlock = achs.Where(a => a.TimeUnlockedUtc.HasValue)
                        .Select(a => a.TimeUnlockedUtc!.Value)
                        .DefaultIfEmpty(DateTimeOffset.MinValue)
                        .Max();
                    if (latestUnlock > lastPlayed) lastPlayed = latestUnlock;
                }

                results[appId] = new SteamGameSyncRecord
                {
                    AppId = appId,
                    NameEn = fallbackName,
                    HeaderImage = ResolveCoverOrCdn(libCacheDir, appId),
                    LastTimePlayedUtc = lastPlayed,
                    MinutesPlayed = pt.MinutesPlayed,
                    CurrentAchievements = achs.Count > 0 ? unlocked : null,
                    TotalAchievements = achs.Count > 0 ? achs.Count : null,
                    HasSteamAchievementsFeature = achs.Count > 0 ? true : null,
                    LocalAchievements = achs.Count > 0 ? achs : null
                };
            }
        }

        // 2. Also include played games from localconfig.vdf that might have a schema or playtime even without UserGameStats
        foreach (var (appId, pt) in playtimes)
        {
            if (IgnoredToolAppIds.Contains(appId)) continue;
            if (results.ContainsKey(appId)) continue;
            if ((pt.MinutesPlayed ?? 0) <= 0 && pt.LastPlayedUtc == DateTimeOffset.MinValue) continue;

            var achs = ReadLocalAchievementsForApp(steamId64, appId, out string schemaGameName);
            installedByAppId.TryGetValue(appId, out var inst);
            string fallbackName = inst?.DisplayName ?? (IsPlausibleGameName(schemaGameName) ? schemaGameName : "");

            results[appId] = new SteamGameSyncRecord
            {
                AppId = appId,
                NameEn = fallbackName,
                HeaderImage = ResolveCoverOrCdn(libCacheDir, appId),
                LastTimePlayedUtc = pt.LastPlayedUtc,
                MinutesPlayed = pt.MinutesPlayed,
                CurrentAchievements = achs.Count > 0 ? achs.Count(a => a.IsUnlocked) : null,
                TotalAchievements = achs.Count > 0 ? achs.Count : null,
                HasSteamAchievementsFeature = achs.Count > 0 ? true : null,
                LocalAchievements = achs.Count > 0 ? achs : null
            };
        }

        return results.Values.ToList();
    }

    /// <summary>
    /// Reads full bilingual achievement schema + local unlock status/timestamps from Steam's binary VDF files!
    /// Includes REAL names & descriptions of hidden achievements!
    /// </summary>
    public List<CachedSteamAchievement> ReadLocalAchievementsForApp(string steamId64, int appId, out string schemaGameName)
    {
        schemaGameName = "";
        var list = new List<CachedSteamAchievement>();
        var steamPath = GetSteamInstallPath();
        if (string.IsNullOrEmpty(steamPath)) return list;

        var statsDir = Path.Combine(steamPath, "appcache", "stats");
        var schemaPath = Path.Combine(statsDir, $"UserGameStatsSchema_{appId}.bin");
        if (!File.Exists(schemaPath)) return list;

        try
        {
            var schemaRoot = VdfParser.ParseBinary(File.ReadAllBytes(schemaPath));
            var appNode = schemaRoot[appId.ToString()] ?? schemaRoot.Children?.Values.FirstOrDefault();
            if (appNode == null) return list;

            schemaGameName = appNode["gamename"]?.AsString() ?? "";
            var statsNode = appNode["stats"];
            if (statsNode?.Children == null) return list;

            // Load optional user unlock file
            VdfParser.VdfNode? userCache = null;
            uint id32 = SteamId64To32(steamId64);
            if (id32 > 0)
            {
                var userPath = Path.Combine(statsDir, $"UserGameStats_{id32}_{appId}.bin");
                if (File.Exists(userPath))
                {
                    try
                    {
                        var userRoot = VdfParser.ParseBinary(File.ReadAllBytes(userPath));
                        userCache = userRoot["cache"] ?? userRoot.Children?.Values.FirstOrDefault();
                    }
                    catch { }
                }
            }

            foreach (var (statId, statNode) in statsNode.Children)
            {
                var bits = statNode["bits"];
                if (bits?.Children == null || bits.Children.Count == 0) continue;

                // Read bitmask & unlock times for this stat block
                uint bitmask = 0;
                VdfParser.VdfNode? timesNode = null;
                var userStat = userCache?[statId];
                if (userStat != null)
                {
                    var dataNode = userStat["data"];
                    if (dataNode?.IntValue.HasValue == true)
                        bitmask = unchecked((uint)dataNode.IntValue.Value);
                    else if (dataNode != null && int.TryParse(dataNode.AsString(), out int parsedMask))
                        bitmask = unchecked((uint)parsedMask);

                    timesNode = userStat["AchievementTimes"];
                }

                // Order bits numerically (0..31) to preserve game default order
                var orderedBits = bits.Children
                    .Select(kv => (Index: int.TryParse(kv.Key, out int idx) ? idx : 999, kv.Key, kv.Value))
                    .OrderBy(x => x.Index);

                foreach (var (bitIndex, bitKey, achNode) in orderedBits)
                {
                    string apiName = achNode["name"]?.AsString() ?? "";
                    if (string.IsNullOrWhiteSpace(apiName)) continue;

                    var display = achNode["display"];
                    string nameEn = ExtractLocalized(display?["name"], "english", fallbackAny: true);
                    string descEn = ExtractLocalized(display?["desc"], "english", fallbackAny: true);
                    string nameZh = ExtractLocalized(display?["name"], "schinese", fallbackAny: false);
                    string descZh = ExtractLocalized(display?["desc"], "schinese", fallbackAny: false);

                    if (string.IsNullOrWhiteSpace(nameZh))
                        nameZh = ExtractLocalized(display?["name"], "tchinese", fallbackAny: false);
                    if (string.IsNullOrWhiteSpace(descZh))
                        descZh = ExtractLocalized(display?["desc"], "tchinese", fallbackAny: false);

                    bool hasOfficialZh = (!string.IsNullOrWhiteSpace(nameZh) && ContainsCjk(nameZh)) ||
                                         (!string.IsNullOrWhiteSpace(descZh) && ContainsCjk(descZh));

                    bool isHidden = (display?["hidden"]?.AsInt() ?? 0) != 0;
                    string iconHash = display?["icon"]?.AsString() ?? "";
                    string iconGrayHash = display?["icon_gray"]?.AsString() ?? "";

                    bool isUnlocked = bitIndex >= 0 && bitIndex < 32 && ((bitmask & (1u << bitIndex)) != 0);
                    DateTimeOffset? unlockTime = null;
                    long unlockUnix = timesNode?[bitKey]?.AsLong() ?? 0;
                    if (unlockUnix > 0)
                    {
                        isUnlocked = true;
                        unlockTime = DateTimeOffset.FromUnixTimeSeconds(unlockUnix);
                    }

                    list.Add(new CachedSteamAchievement
                    {
                        ApiName = apiName,
                        NameEn = string.IsNullOrWhiteSpace(nameEn) ? apiName : nameEn,
                        DescriptionEn = descEn,
                        NameZh = hasOfficialZh ? nameZh : "",
                        DescriptionZh = hasOfficialZh ? descZh : "",
                        HasOfficialZh = hasOfficialZh,
                        IsUnlocked = isUnlocked,
                        TimeUnlockedUtc = unlockTime,
                        IsSecret = isHidden,
                        IconUrl = BuildIconUrl(appId, iconHash),
                        IconGrayUrl = BuildIconUrl(appId, iconGrayHash)
                    });
                }
            }
        }
        catch { }

        return list;
    }

    private static string ExtractLocalized(VdfParser.VdfNode? node, string lang, bool fallbackAny)
    {
        if (node == null) return "";
        if (!node.IsObject) return fallbackAny ? node.AsString() : "";

        var exact = node[lang]?.AsString();
        if (!string.IsNullOrWhiteSpace(exact)) return exact;

        if (!fallbackAny) return "";

        var en = node["english"]?.AsString();
        if (!string.IsNullOrWhiteSpace(en)) return en;

        if (node.Children != null)
        {
            foreach (var (k, v) in node.Children)
            {
                if (string.Equals(k, "token", StringComparison.OrdinalIgnoreCase)) continue;
                var s = v.AsString();
                if (!string.IsNullOrWhiteSpace(s)) return s;
            }
        }
        return "";
    }

    public static string BuildIconUrl(int appId, string iconFile)
    {
        if (string.IsNullOrWhiteSpace(iconFile)) return "";
        if (iconFile.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            iconFile.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return iconFile;
        return $"https://steamcdn-a.akamaihd.net/steamcommunity/public/images/apps/{appId}/{iconFile}";
    }

    public static string BuildCdnHeaderUrl(int appId) =>
        $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{appId}/header.jpg";

    private string ResolveCoverOrCdn(string libCacheDir, int appId)
    {
        var local = ResolveLocalCoverUrl(libCacheDir, appId);
        return !string.IsNullOrEmpty(local) ? local : BuildCdnHeaderUrl(appId);
    }

    private static bool IsPlausibleGameName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var trimmed = name.Trim();
        if (trimmed.Length < 2) return false;
        if (trimmed.Equals("test", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("testtest", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("ValveTestApp", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("ValveTestApp", StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    private static bool ContainsCjk(string text)
    {
        foreach (char c in text)
        {
            if (c >= 0x4E00 && c <= 0x9FFF) return true;
        }
        return false;
    }

    public static void LaunchSteamGame(int appId)
    {
        if (appId <= 0) throw new AppErrorException("ERR_INVALID_APPID");
#if WINDOWS
        Process.Start(new ProcessStartInfo
        {
            FileName = $"steam://rungameid/{appId}",
            UseShellExecute = true
        });
#endif
    }

    public static void UninstallSteamGame(int appId)
    {
        if (appId <= 0) throw new AppErrorException("ERR_INVALID_APPID");
#if WINDOWS
        Process.Start(new ProcessStartInfo
        {
            FileName = $"steam://uninstall/{appId}",
            UseShellExecute = true
        });
#endif
    }

    public static void OpenInstallFolder(string installPath)
    {
#if WINDOWS
        if (string.IsNullOrWhiteSpace(installPath) || !Directory.Exists(installPath))
            throw new AppErrorException("ERR_FOLDER_MISSING");

        Process.Start(new ProcessStartInfo
        {
            FileName = installPath,
            UseShellExecute = true
        });
#endif
    }
}
