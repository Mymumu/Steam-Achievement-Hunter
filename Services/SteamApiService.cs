using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using SteamAchievementHunter.Models;

namespace SteamAchievementHunter.Services;

/// <summary>
/// Handles all Steam network APIs:
/// - Zero-auth public Steam Community XML (Profile, Live Bilingual Achievements)
/// - Zero-auth Steam Store Browse API (Batch 50-app localized Chinese/English names & covers!)
/// - Zero-auth Global Achievement Rarity API (GetGlobalAchievementPercentagesForApp/v2)
/// - Authenticated Steam Web API (via WebView2 Steam Login access_token OR Steam Web API Key):
///   GetOwnedGames, GetAchievementsProgress (100-game batch!), GetPlayerAchievements, GetSchemaForGame
/// - Free EN -> ZH machine translation (Microsoft Edge batch primary + Google GTX / MyMemory fallback)
/// </summary>
public sealed class SteamApiService
{
    private readonly HttpClient _http;
    private readonly HttpClient _translateHttp;

    private static readonly SemaphoreSlim _bingTokenLock = new(1, 1);
    private static string? _bingHost;
    private static string? _bingIg;
    private static string? _bingKey;
    private static string? _bingToken;
    private static DateTimeOffset _bingTokenExpiresUtc = DateTimeOffset.MinValue;
    private static long _bingBlockedUntilTicks;
    private static long _googleBlockedUntilTicks;
    private static int _googleConsecutiveFailures;

    public SteamApiService()
    {
        _http = new HttpClient(new ResilientHttpHandler(), disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(25)
        };
        _http.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/125.0.0.0 Safari/537.36");

        _translateHttp = new HttpClient(new ResilientHttpHandler(), disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
    }

    /// <summary>
    /// Resolves a user input (SteamID64, Steam profile URL, or custom vanity name) into a SteamID64 + Profile!
    /// </summary>
    public async Task<UserProfileCache> ResolveProfileAsync(string input, string? apiKey = null, CancellationToken ct = default)
    {
        var cleaned = (input ?? "").Trim();
        if (string.IsNullOrWhiteSpace(cleaned))
            throw new AppErrorException("ERR_INVALID_STEAM_INPUT");

        // Extract from full steamcommunity.com URLs
        var profMatch = Regex.Match(cleaned, @"steamcommunity\.com/profiles/(\d{17})", RegexOptions.IgnoreCase);
        if (profMatch.Success) cleaned = profMatch.Groups[1].Value;

        var vanityMatch = Regex.Match(cleaned, @"steamcommunity\.com/id/([^/?#]+)", RegexOptions.IgnoreCase);
        if (vanityMatch.Success) cleaned = vanityMatch.Groups[1].Value;

        bool isId64 = Regex.IsMatch(cleaned, @"^\d{17}$");
        string xmlUrl = isId64
            ? $"https://steamcommunity.com/profiles/{cleaned}/?xml=1"
            : $"https://steamcommunity.com/id/{Uri.EscapeDataString(cleaned)}/?xml=1";

        try
        {
            var xml = await _http.GetStringAsync(xmlUrl, ct);
            var doc = XDocument.Parse(xml);
            var root = doc.Root;
            if (root != null && root.Name.LocalName == "profile")
            {
                var sid = root.Element("steamID64")?.Value?.Trim() ?? "";
                if (!string.IsNullOrWhiteSpace(sid))
                {
                    return new UserProfileCache
                    {
                        SteamId64 = sid,
                        PersonaName = root.Element("steamID")?.Value?.Trim() ?? sid,
                        AvatarUrl = root.Element("avatarFull")?.Value?.Trim()
                                 ?? root.Element("avatarMedium")?.Value?.Trim() ?? "",
                        ProfileUrl = $"https://steamcommunity.com/profiles/{sid}/",
                        PrivacyState = root.Element("privacyState")?.Value?.Trim() ?? "public",
                        OnlineState = root.Element("onlineState")?.Value?.Trim() ?? "offline",
                        LastUpdatedUtc = DateTimeOffset.UtcNow
                    };
                }
            }
        }
        catch when (!string.IsNullOrWhiteSpace(apiKey))
        {
            // Fallback to Web API if community XML is unreachable
        }

        // Fallback via Steam Web API if we have an API key
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            string steamId64 = cleaned;
            if (!isId64)
            {
                var resolveUrl = $"https://api.steampowered.com/ISteamUser/ResolveVanityURL/v1/?key={Uri.EscapeDataString(apiKey)}&vanityurl={Uri.EscapeDataString(cleaned)}";
                using var rDoc = await GetJsonAsync(resolveUrl, ct);
                if (rDoc.RootElement.TryGetProperty("response", out var resp) &&
                    resp.TryGetProperty("steamid", out var sidEl))
                {
                    steamId64 = sidEl.GetString() ?? "";
                }
            }

            if (Regex.IsMatch(steamId64, @"^\d{17}$"))
            {
                return await FetchProfileViaWebApiAsync(steamId64, apiKey, ct);
            }
        }

        if (isId64)
        {
            return new UserProfileCache
            {
                SteamId64 = cleaned,
                PersonaName = cleaned,
                ProfileUrl = $"https://steamcommunity.com/profiles/{cleaned}/",
                LastUpdatedUtc = DateTimeOffset.UtcNow
            };
        }

        throw new AppErrorException("ERR_PROFILE_NOT_FOUND");
    }

    public async Task<UserProfileCache> FetchProfileViaWebApiAsync(string steamId64, string apiKey, CancellationToken ct = default)
    {
        var url = $"https://api.steampowered.com/ISteamUser/GetPlayerSummaries/v2/?key={Uri.EscapeDataString(apiKey)}&steamids={steamId64}";
        using var doc = await GetJsonAsync(url, ct);
        if (doc.RootElement.TryGetProperty("response", out var resp) &&
            resp.TryGetProperty("players", out var players) &&
            players.ValueKind == JsonValueKind.Array &&
            players.GetArrayLength() > 0)
        {
            var p = players[0];
            return new UserProfileCache
            {
                SteamId64 = steamId64,
                PersonaName = GetString(p, "personaname", steamId64),
                AvatarUrl = GetString(p, "avatarfull", ""),
                ProfileUrl = GetString(p, "profileurl", $"https://steamcommunity.com/profiles/{steamId64}/"),
                PrivacyState = GetInt(p, "communityvisibilitystate", 1) == 3 ? "public" : "private",
                OnlineState = GetInt(p, "personastate", 0) > 0 ? "online" : "offline",
                LastUpdatedUtc = DateTimeOffset.UtcNow
            };
        }

        return new UserProfileCache { SteamId64 = steamId64, PersonaName = steamId64, LastUpdatedUtc = DateTimeOffset.UtcNow };
    }

    /// <summary>
    /// Scrapes recently played games from public Steam Community profile HTML (works with ZERO auth!).
    /// </summary>
    public async Task<List<SteamGameSyncRecord>> FetchPublicRecentGamesAsync(string steamId64, CancellationToken ct = default)
    {
        var results = new List<SteamGameSyncRecord>();
        try
        {
            var html = await _http.GetStringAsync($"https://steamcommunity.com/profiles/{steamId64}/?l=english", ct);
            var blocks = Regex.Split(html, @"<div class=""recent_game"">");
            for (int i = 1; i < blocks.Length; i++)
            {
                var block = blocks[i];
                var appMatch = Regex.Match(block, @"steamcommunity\.com/app/(\d+)");
                if (!appMatch.Success || !int.TryParse(appMatch.Groups[1].Value, out int appId))
                    continue;

                string name = "";
                var nameMatch = Regex.Match(block, @"<div class=""game_name"">\s*<a[^>]*>(.*?)</a>", RegexOptions.Singleline);
                if (nameMatch.Success)
                    name = WebUtility.HtmlDecode(Regex.Replace(nameMatch.Groups[1].Value, "<.*?>", "")).Trim();

                int? minutes = null;
                var hrsMatch = Regex.Match(block, @"([\d,.]+)\s*hrs\s+on\s+record", RegexOptions.IgnoreCase);
                if (hrsMatch.Success && double.TryParse(hrsMatch.Groups[1].Value.Replace(",", ""), CultureInfo.InvariantCulture, out double hrs))
                    minutes = (int)Math.Round(hrs * 60);

                int? curAch = null, totAch = null;
                var achMatch = Regex.Match(block, @"(\d+)\s+of\s+(\d+)", RegexOptions.IgnoreCase);
                if (achMatch.Success)
                {
                    curAch = int.Parse(achMatch.Groups[1].Value);
                    totAch = int.Parse(achMatch.Groups[2].Value);
                }

                results.Add(new SteamGameSyncRecord
                {
                    AppId = appId,
                    NameEn = name,
                    HeaderImage = LocalSteamService.BuildCdnHeaderUrl(appId),
                    MinutesPlayed = minutes,
                    CurrentAchievements = curAch,
                    TotalAchievements = totAch,
                    HasSteamAchievementsFeature = totAch > 0 ? true : null
                });
            }
        }
        catch { }

        return results;
    }

    /// <summary>
    /// Full Cloud Library Sync using either Steam WebView2 access_token OR Steam Web API Key!
    /// Fetches ALL owned games + batch achievement progress (100 games per call!).
    /// </summary>
    public async Task<List<SteamGameSyncRecord>> FetchCloudOwnedGamesWithProgressAsync(
        string steamId64,
        string? accessToken,
        string? apiKey,
        Action<string>? onProgress = null,
        CancellationToken ct = default)
    {
        string authQuery = BuildAuthQuery(accessToken, apiKey);
        if (string.IsNullOrEmpty(authQuery))
            throw new AppErrorException("ERR_CLOUD_AUTH_MISSING");

        onProgress?.Invoke("SYNC_CLOUD_GAMES");
        var ownedAllUrl = $"https://api.steampowered.com/IPlayerService/GetOwnedGames/v1/?{authQuery}&steamid={steamId64}&include_appinfo=1&include_played_free_games=1&skip_unvetted_apps=0";
        var ownedVettedUrl = $"https://api.steampowered.com/IPlayerService/GetOwnedGames/v1/?{authQuery}&steamid={steamId64}&include_appinfo=0&include_played_free_games=1&skip_unvetted_apps=1";

        var allTask = GetJsonAsync(ownedAllUrl, ct);
        var vettedTask = TryGetJsonAsync(ownedVettedUrl, ct);
        await Task.WhenAll((Task)allTask, vettedTask);

        HashSet<int>? vettedIds = null;
        using (var vDoc = vettedTask.Result)
        {
            if (vDoc != null &&
                vDoc.RootElement.TryGetProperty("response", out var vResp) &&
                vResp.TryGetProperty("games", out var vArr) &&
                vArr.ValueKind == JsonValueKind.Array &&
                vArr.GetArrayLength() > 0)
            {
                vettedIds = new HashSet<int>();
                foreach (var item in vArr.EnumerateArray())
                {
                    int vid = GetInt(item, "appid");
                    if (vid > 0) vettedIds.Add(vid);
                }
            }
        }

        var games = new List<SteamGameSyncRecord>();
        using (var doc = allTask.Result)
        {
            if (doc.RootElement.TryGetProperty("response", out var resp) &&
                resp.TryGetProperty("games", out var arr) &&
                arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    int appId = GetInt(item, "appid");
                    if (appId <= 0) continue;

                    int playtime = GetInt(item, "playtime_forever");
                    int playtime2w = GetInt(item, "playtime_2weeks");
                    long lastPlayedUnix = GetLong(item, "rtime_last_played");
                    string name = GetString(item, "name", "");

                    games.Add(new SteamGameSyncRecord
                    {
                        AppId = appId,
                        NameEn = name,
                        HeaderImage = LocalSteamService.BuildCdnHeaderUrl(appId),
                        MinutesPlayed = playtime,
                        MinutesPlayed2Weeks = playtime2w > 0 ? playtime2w : null,
                        LastTimePlayedUtc = lastPlayedUnix > 0
                            ? DateTimeOffset.FromUnixTimeSeconds(lastPlayedUnix)
                            : DateTimeOffset.MinValue,
                        IsProfileLimited = vettedIds != null ? !vettedIds.Contains(appId) : null
                    });
                }
            }
        }

        if (games.Count == 0) return games;

        // Batch-fetch achievement progress (80 games per call!) via IPlayerService/GetAchievementsProgress/v1
        onProgress?.Invoke($"SYNC_CLOUD_PROGRESS:{games.Count}");
        var byAppId = games.ToDictionary(g => g.AppId);
        const int batchSize = 80;
        var batches = new List<List<int>>();
        for (int i = 0; i < games.Count; i += batchSize)
        {
            batches.Add(games.Skip(i).Take(batchSize).Select(g => g.AppId).ToList());
        }

        using var gate = new SemaphoreSlim(4, 4);
        var tasks = batches.Select(async batch =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var sb = new StringBuilder($"https://api.steampowered.com/IPlayerService/GetAchievementsProgress/v1/?{authQuery}&steamid={steamId64}");
                for (int idx = 0; idx < batch.Count; idx++)
                {
                    sb.Append("&appids[").Append(idx).Append("]=").Append(batch[idx]);
                }

                using var progDoc = await GetJsonAsync(sb.ToString(), ct);
                if (progDoc.RootElement.TryGetProperty("response", out var resp) &&
                    resp.TryGetProperty("achievement_progress", out var progArr) &&
                    progArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in progArr.EnumerateArray())
                    {
                        int appId = GetInt(p, "appid");
                        if (!byAppId.TryGetValue(appId, out var rec)) continue;

                        int unlocked = GetInt(p, "unlocked");
                        int total = GetInt(p, "total");
                        rec.CurrentAchievements = unlocked;
                        rec.TotalAchievements = total;
                        rec.HasSteamAchievementsFeature = total > 0;
                        if (p.TryGetProperty("vetted", out var vettedEl))
                        {
                            rec.IsProfileLimited = vettedEl.ValueKind == JsonValueKind.False;
                        }
                    }
                }
            }
            catch
            {
                // Individual batch failure shouldn't abort whole sync
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks);
        return games;
    }

    /// <summary>
    /// Batch-fetches official Simplified Chinese & English game titles + localized headers via Steam's
    /// zero-auth IStoreBrowseService/GetItems/v1 endpoint (50 games per call!).
    /// </summary>
    public async Task<Dictionary<int, LocalizedStoreInfo>> BatchFetchLocalizedTitlesAsync(
        IEnumerable<int> appIds,
        CancellationToken ct = default)
    {
        var result = new Dictionary<int, LocalizedStoreInfo>();
        var distinct = appIds.Where(id => id > 0).Distinct().ToList();
        if (distinct.Count == 0) return result;

        const int batchSize = 50;
        var batches = new List<List<int>>();
        for (int i = 0; i < distinct.Count; i += batchSize)
            batches.Add(distinct.Skip(i).Take(batchSize).ToList());

        using var gate = new SemaphoreSlim(4, 4);
        var syncLock = new object();

        var tasks = batches.Select(async batch =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var zhTask = FetchStoreBrowseBatchAsync(batch, "schinese", "CN", includeAssets: true, ct);
                var enTask = FetchStoreBrowseBatchAsync(batch, "english", "US", includeAssets: false, ct);
                await Task.WhenAll(zhTask, enTask);

                var zhMap = zhTask.Result;
                var enMap = enTask.Result;

                lock (syncLock)
                {
                    foreach (var id in batch)
                    {
                        zhMap.TryGetValue(id, out var zh);
                        enMap.TryGetValue(id, out var en);
                        if (zh == null && en == null) continue;

                        result[id] = new LocalizedStoreInfo
                        {
                            AppId = id,
                            NameZh = zh?.Name ?? "",
                            NameEn = en?.Name ?? zh?.Name ?? "",
                            HeaderImage = !string.IsNullOrWhiteSpace(zh?.HeaderImage) ? zh.Value.HeaderImage : (en?.HeaderImage ?? ""),
                            HasAchievementsFeature = (zh?.HasAchievementsFeature ?? false) || (en?.HasAchievementsFeature ?? false)
                        };
                    }
                }
            }
            catch { }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks);
        return result;
    }

    private async Task<Dictionary<int, (string Name, string HeaderImage, bool HasAchievementsFeature)?>> FetchStoreBrowseBatchAsync(
        List<int> appIds, string language, string country, bool includeAssets, CancellationToken ct)
    {
        var map = new Dictionary<int, (string, string, bool)?>();
        try
        {
            var payload = new
            {
                ids = appIds.Select(id => new { appid = id }).ToArray(),
                context = new { language, country_code = country },
                data_request = new { include_assets = includeAssets }
            };
            var json = JsonSerializer.Serialize(payload);
            var url = "https://api.steampowered.com/IStoreBrowseService/GetItems/v1/?input_json=" + Uri.EscapeDataString(json);

            using var doc = await GetJsonAsync(url, ct);
            if (!doc.RootElement.TryGetProperty("response", out var resp) ||
                !resp.TryGetProperty("store_items", out var items) ||
                items.ValueKind != JsonValueKind.Array)
                return map;

            foreach (var item in items.EnumerateArray())
            {
                int id = GetInt(item, "appid");
                if (id <= 0) id = GetInt(item, "id");
                if (id <= 0) continue;

                string name = GetString(item, "name", "");
                bool hasAch = false;
                if (item.TryGetProperty("categories", out var cats) &&
                    cats.TryGetProperty("feature_categoryids", out var feats) &&
                    feats.ValueKind == JsonValueKind.Array)
                {
                    foreach (var f in feats.EnumerateArray())
                    {
                        if (f.ValueKind == JsonValueKind.Number && f.TryGetInt32(out int fid) && fid == 22)
                        {
                            hasAch = true;
                            break;
                        }
                    }
                }

                string headerUrl = "";
                if (includeAssets && item.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Object)
                {
                    var fmt = GetString(assets, "asset_url_format", "");
                    var file = GetString(assets, "header", "");
                    if (string.IsNullOrWhiteSpace(file)) file = GetString(assets, "main_capsule", "");
                    if (!string.IsNullOrWhiteSpace(fmt) && !string.IsNullOrWhiteSpace(file))
                    {
                        headerUrl = "https://shared.fastly.steamstatic.com/store_item_assets/" +
                                    fmt.Replace("${FILENAME}", file);
                    }
                }

                map[id] = (name, headerUrl, hasAch);
            }
        }
        catch { }

        return map;
    }

    /// <summary>
    /// Fetches bilingual achievements (EN + ZH) + global rarity percentages, merging:
    /// 1. Live Steam Community XML (public) OR authenticated Steam Web API (private/token/key)
    /// 2. Local Steam binary VDF schema (so locked hidden achievements STILL have real descriptions!)
    /// 3. Global achievement rarity percentages (zero-auth!)
    /// </summary>
    public async Task<List<CachedSteamAchievement>> FetchGameAchievementsBilingualAsync(
        string steamId64,
        int appId,
        List<CachedSteamAchievement>? localAchievements,
        string? accessToken,
        string? apiKey,
        CancellationToken ct = default)
    {
        var rarityTask = FetchGlobalRarityAsync(appId, ct);

        List<CachedSteamAchievement>? liveList = null;

        // Try authenticated Web API first if user provided an API Key
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            liveList = await TryFetchAchievementsViaWebApiAsync(steamId64, appId, apiKey, ct);
        }

        // Try public Steam Community XML (works with zero auth for all public profiles, returns EN + ZH + exact icons!)
        if (liveList == null || liveList.Count == 0)
        {
            liveList = await TryFetchAchievementsViaCommunityXmlAsync(steamId64, appId, ct);
        }

        // Fallback to IPlayerService/GetGameAchievements if we have access_token (works for private profiles!)
        if ((liveList == null || liveList.Count == 0) && !string.IsNullOrWhiteSpace(accessToken))
        {
            liveList = await TryFetchAchievementsViaAccessTokenAsync(steamId64, appId, accessToken, ct);
        }

        var rarityMap = await rarityTask;

        // Merge Live + Local Schema (local schema often has hidden descriptions AND official Chinese!)
        var merged = MergeAchievements(liveList, localAchievements, rarityMap);
        return merged;
    }

    private static List<CachedSteamAchievement> MergeAchievements(
        List<CachedSteamAchievement>? live,
        List<CachedSteamAchievement>? local,
        Dictionary<string, double> rarityMap)
    {
        List<CachedSteamAchievement> baseList;
        var localMap = (local ?? new List<CachedSteamAchievement>())
            .ToDictionary(a => a.ApiName, StringComparer.OrdinalIgnoreCase);

        if (live != null && live.Count > 0)
        {
            baseList = live;
            foreach (var a in baseList)
            {
                if (localMap.TryGetValue(a.ApiName, out var loc))
                {
                    // Reveal hidden achievement description & hidden flag from local schema!
                    if (loc.IsSecret) a.IsSecret = true;
                    if (string.IsNullOrWhiteSpace(a.DescriptionEn) && !string.IsNullOrWhiteSpace(loc.DescriptionEn))
                        a.DescriptionEn = loc.DescriptionEn;
                    if (string.IsNullOrWhiteSpace(a.NameEn) && !string.IsNullOrWhiteSpace(loc.NameEn))
                        a.NameEn = loc.NameEn;
                    if (!a.HasOfficialZh && loc.HasOfficialZh)
                    {
                        a.NameZh = loc.NameZh;
                        a.DescriptionZh = loc.DescriptionZh;
                        a.HasOfficialZh = true;
                    }
                    else if (string.IsNullOrWhiteSpace(a.DescriptionZh) && !string.IsNullOrWhiteSpace(loc.DescriptionZh))
                    {
                        a.DescriptionZh = loc.DescriptionZh;
                    }
                    if (string.IsNullOrWhiteSpace(a.IconUrl)) a.IconUrl = loc.IconUrl;
                    if (string.IsNullOrWhiteSpace(a.IconGrayUrl)) a.IconGrayUrl = loc.IconGrayUrl;
                    if (!a.IsUnlocked && loc.IsUnlocked)
                    {
                        a.IsUnlocked = true;
                        a.TimeUnlockedUtc ??= loc.TimeUnlockedUtc;
                    }
                }
            }
        }
        else if (local != null && local.Count > 0)
        {
            baseList = local.Select(a => new CachedSteamAchievement
            {
                ApiName = a.ApiName,
                NameEn = a.NameEn,
                DescriptionEn = a.DescriptionEn,
                NameZh = a.NameZh,
                DescriptionZh = a.DescriptionZh,
                HasOfficialZh = a.HasOfficialZh,
                IsMachineTranslatedZh = a.IsMachineTranslatedZh,
                IsUnlocked = a.IsUnlocked,
                TimeUnlockedUtc = a.TimeUnlockedUtc,
                IsSecret = a.IsSecret,
                RarityPercentage = a.RarityPercentage,
                IconUrl = a.IconUrl,
                IconGrayUrl = a.IconGrayUrl
            }).ToList();
        }
        else
        {
            return new List<CachedSteamAchievement>();
        }

        // Apply global rarity percentages
        foreach (var a in baseList)
        {
            if (rarityMap.TryGetValue(a.ApiName, out double pct))
            {
                a.RarityPercentage = Math.Round(pct, 1);
            }
        }

        return baseList;
    }

    private async Task<List<CachedSteamAchievement>?> TryFetchAchievementsViaCommunityXmlAsync(
        string steamId64, int appId, CancellationToken ct)
    {
        try
        {
            var enUrl = $"https://steamcommunity.com/profiles/{steamId64}/stats/appid/{appId}/achievements/?xml=1&l=english";
            var zhUrl = $"https://steamcommunity.com/profiles/{steamId64}/stats/appid/{appId}/achievements/?xml=1&l=schinese";

            var enTask = TryParseCommunityXmlAsync(enUrl, ct);
            var zhTask = TryParseCommunityXmlAsync(zhUrl, ct);
            await Task.WhenAll(enTask, zhTask);

            var enList = enTask.Result;
            var zhList = zhTask.Result;

            if ((enList == null || enList.Count == 0) && (zhList == null || zhList.Count == 0))
                return null;

            var primary = enList is { Count: > 0 } ? enList : zhList!;
            var zhMap = (zhList ?? new List<RawXmlAch>())
                .ToDictionary(x => x.ApiName, StringComparer.OrdinalIgnoreCase);

            var results = new List<CachedSteamAchievement>(primary.Count);
            foreach (var en in primary)
            {
                zhMap.TryGetValue(en.ApiName, out var zh);
                string nameZh = zh?.Name ?? "";
                string descZh = zh?.Description ?? "";

                bool hasOfficialZh =
                    (!string.IsNullOrWhiteSpace(nameZh) && (ContainsCjk(nameZh) || !string.Equals(nameZh, en.Name, StringComparison.OrdinalIgnoreCase))) ||
                    (!string.IsNullOrWhiteSpace(descZh) && (ContainsCjk(descZh) || !string.Equals(descZh, en.Description, StringComparison.OrdinalIgnoreCase)));

                // Steam omits description in public XML when a hidden achievement is still locked!
                bool inferredSecret = !en.IsUnlocked && string.IsNullOrWhiteSpace(en.Description);

                results.Add(new CachedSteamAchievement
                {
                    ApiName = en.ApiName,
                    NameEn = string.IsNullOrWhiteSpace(en.Name) ? en.ApiName : en.Name,
                    DescriptionEn = en.Description,
                    NameZh = hasOfficialZh ? nameZh : "",
                    DescriptionZh = hasOfficialZh ? descZh : "",
                    HasOfficialZh = hasOfficialZh,
                    IsUnlocked = en.IsUnlocked,
                    TimeUnlockedUtc = en.TimeUnlockedUtc,
                    IsSecret = inferredSecret,
                    IconUrl = en.IconClosed,
                    IconGrayUrl = en.IconOpen
                });
            }

            return results;
        }
        catch
        {
            return null;
        }
    }

    private async Task<List<RawXmlAch>?> TryParseCommunityXmlAsync(string url, CancellationToken ct)
    {
        try
        {
            using var resp = await _http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return null;
            var content = await resp.Content.ReadAsStringAsync(ct);
            if (string.IsNullOrWhiteSpace(content) || !content.Contains("<playerstats", StringComparison.OrdinalIgnoreCase))
                return null;

            var doc = XDocument.Parse(content);
            var achsEl = doc.Root?.Element("achievements");
            if (achsEl == null) return null;

            var list = new List<RawXmlAch>();
            foreach (var el in achsEl.Elements("achievement"))
            {
                string apiName = el.Element("apiname")?.Value?.Trim() ?? "";
                if (string.IsNullOrWhiteSpace(apiName)) continue;

                bool closed = el.Attribute("closed")?.Value == "1";
                DateTimeOffset? unlockTime = null;
                var tsRaw = el.Element("unlockTimestamp")?.Value?.Trim();
                if (long.TryParse(tsRaw, out long unix) && unix > 0)
                    unlockTime = DateTimeOffset.FromUnixTimeSeconds(unix);

                list.Add(new RawXmlAch
                {
                    ApiName = apiName,
                    Name = el.Element("name")?.Value?.Trim() ?? "",
                    Description = el.Element("description")?.Value?.Trim() ?? "",
                    IconClosed = el.Element("iconClosed")?.Value?.Trim() ?? "",
                    IconOpen = el.Element("iconOpen")?.Value?.Trim() ?? "",
                    IsUnlocked = closed,
                    TimeUnlockedUtc = unlockTime
                });
            }
            return list;
        }
        catch
        {
            return null;
        }
    }

    private async Task<List<CachedSteamAchievement>?> TryFetchAchievementsViaWebApiAsync(
        string steamId64, int appId, string apiKey, CancellationToken ct)
    {
        try
        {
            var keyEnc = Uri.EscapeDataString(apiKey);
            var playerUrl = $"https://api.steampowered.com/ISteamUserStats/GetPlayerAchievements/v1/?key={keyEnc}&steamid={steamId64}&appid={appId}&l=english";
            var schemaEnUrl = $"https://api.steampowered.com/ISteamUserStats/GetSchemaForGame/v2/?key={keyEnc}&appid={appId}&l=english";
            var schemaZhUrl = $"https://api.steampowered.com/ISteamUserStats/GetSchemaForGame/v2/?key={keyEnc}&appid={appId}&l=schinese";

            var pTask = TryGetJsonAsync(playerUrl, ct);
            var enTask = TryGetJsonAsync(schemaEnUrl, ct);
            var zhTask = TryGetJsonAsync(schemaZhUrl, ct);
            await Task.WhenAll(pTask, enTask, zhTask);

            using var pDoc = pTask.Result;
            using var enDoc = enTask.Result;
            using var zhDoc = zhTask.Result;

            var playerMap = new Dictionary<string, (bool Unlocked, DateTimeOffset? Time)>(StringComparer.OrdinalIgnoreCase);
            if (pDoc != null &&
                pDoc.RootElement.TryGetProperty("playerstats", out var ps) &&
                ps.TryGetProperty("achievements", out var pAchs) &&
                pAchs.ValueKind == JsonValueKind.Array)
            {
                foreach (var pa in pAchs.EnumerateArray())
                {
                    var api = GetString(pa, "apiname", "");
                    if (string.IsNullOrWhiteSpace(api)) continue;
                    bool achieved = GetInt(pa, "achieved") == 1;
                    long ut = GetLong(pa, "unlocktime");
                    playerMap[api] = (achieved, ut > 0 ? DateTimeOffset.FromUnixTimeSeconds(ut) : null);
                }
            }

            var zhMap = new Dictionary<string, (string Name, string Desc)>(StringComparer.OrdinalIgnoreCase);
            if (zhDoc != null &&
                zhDoc.RootElement.TryGetProperty("game", out var gZh) &&
                gZh.TryGetProperty("availableGameStats", out var sZh) &&
                sZh.TryGetProperty("achievements", out var aZh) &&
                aZh.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in aZh.EnumerateArray())
                {
                    var api = GetString(a, "name", "");
                    if (!string.IsNullOrWhiteSpace(api))
                        zhMap[api] = (GetString(a, "displayName", ""), GetString(a, "description", ""));
                }
            }

            if (enDoc == null ||
                !enDoc.RootElement.TryGetProperty("game", out var gEn) ||
                !gEn.TryGetProperty("availableGameStats", out var sEn) ||
                !sEn.TryGetProperty("achievements", out var aEn) ||
                aEn.ValueKind != JsonValueKind.Array)
                return null;

            var results = new List<CachedSteamAchievement>();
            foreach (var a in aEn.EnumerateArray())
            {
                var api = GetString(a, "name", "");
                if (string.IsNullOrWhiteSpace(api)) continue;

                string nameEn = GetString(a, "displayName", api);
                string descEn = GetString(a, "description", "");
                bool isHidden = GetInt(a, "hidden") != 0;
                string icon = GetString(a, "icon", "");
                string iconGray = GetString(a, "icongray", "");

                zhMap.TryGetValue(api, out var zh);
                bool hasZh = (!string.IsNullOrWhiteSpace(zh.Name) && ContainsCjk(zh.Name)) ||
                             (!string.IsNullOrWhiteSpace(zh.Desc) && ContainsCjk(zh.Desc));

                playerMap.TryGetValue(api, out var pState);

                results.Add(new CachedSteamAchievement
                {
                    ApiName = api,
                    NameEn = nameEn,
                    DescriptionEn = descEn,
                    NameZh = hasZh ? zh.Name : "",
                    DescriptionZh = hasZh ? zh.Desc : "",
                    HasOfficialZh = hasZh,
                    IsUnlocked = pState.Unlocked,
                    TimeUnlockedUtc = pState.Time,
                    IsSecret = isHidden,
                    IconUrl = icon,
                    IconGrayUrl = iconGray
                });
            }

            return results;
        }
        catch
        {
            return null;
        }
    }

    private async Task<List<CachedSteamAchievement>?> TryFetchAchievementsViaAccessTokenAsync(
        string steamId64, int appId, string accessToken, CancellationToken ct)
    {
        try
        {
            var tok = Uri.EscapeDataString(accessToken);
            var enUrl = $"https://api.steampowered.com/IPlayerService/GetGameAchievements/v1/?access_token={tok}&appid={appId}&language=english";
            var zhUrl = $"https://api.steampowered.com/IPlayerService/GetGameAchievements/v1/?access_token={tok}&appid={appId}&language=schinese";
            var pUrl = $"https://api.steampowered.com/ISteamUserStats/GetPlayerAchievements/v1/?access_token={tok}&steamid={steamId64}&appid={appId}&l=english";

            var enTask = TryGetJsonAsync(enUrl, ct);
            var zhTask = TryGetJsonAsync(zhUrl, ct);
            var pTask = TryGetJsonAsync(pUrl, ct);
            await Task.WhenAll(enTask, zhTask, pTask);

            using var enDoc = enTask.Result;
            using var zhDoc = zhTask.Result;
            using var pDoc = pTask.Result;

            var playerMap = new Dictionary<string, (bool Unlocked, DateTimeOffset? Time)>(StringComparer.OrdinalIgnoreCase);
            if (pDoc != null &&
                pDoc.RootElement.TryGetProperty("playerstats", out var ps) &&
                ps.TryGetProperty("achievements", out var pAchs) &&
                pAchs.ValueKind == JsonValueKind.Array)
            {
                foreach (var pa in pAchs.EnumerateArray())
                {
                    var api = GetString(pa, "apiname", "");
                    if (string.IsNullOrWhiteSpace(api)) continue;
                    bool achieved = GetInt(pa, "achieved") == 1;
                    long ut = GetLong(pa, "unlocktime");
                    playerMap[api] = (achieved, ut > 0 ? DateTimeOffset.FromUnixTimeSeconds(ut) : null);
                }
            }

            var zhMap = new Dictionary<string, (string Name, string Desc)>(StringComparer.OrdinalIgnoreCase);
            if (zhDoc != null &&
                zhDoc.RootElement.TryGetProperty("response", out var rZh) &&
                rZh.TryGetProperty("achievements", out var aZh) &&
                aZh.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in aZh.EnumerateArray())
                {
                    var api = GetString(a, "internal_name", "");
                    if (!string.IsNullOrWhiteSpace(api))
                        zhMap[api] = (GetString(a, "localized_name", ""), GetString(a, "localized_desc", ""));
                }
            }

            if (enDoc == null ||
                !enDoc.RootElement.TryGetProperty("response", out var rEn) ||
                !rEn.TryGetProperty("achievements", out var aEn) ||
                aEn.ValueKind != JsonValueKind.Array)
                return null;

            var results = new List<CachedSteamAchievement>();
            foreach (var a in aEn.EnumerateArray())
            {
                var api = GetString(a, "internal_name", "");
                if (string.IsNullOrWhiteSpace(api)) continue;

                string nameEn = GetString(a, "localized_name", api);
                string descEn = GetString(a, "localized_desc", "");
                bool isHidden = GetBool(a, "hidden");
                string icon = LocalSteamService.BuildIconUrl(appId, GetString(a, "icon", ""));
                string iconGray = LocalSteamService.BuildIconUrl(appId, GetString(a, "icon_gray", ""));
                double pct = GetDouble(a, "player_percent_unlocked");

                zhMap.TryGetValue(api, out var zh);
                bool hasZh = (!string.IsNullOrWhiteSpace(zh.Name) && ContainsCjk(zh.Name)) ||
                             (!string.IsNullOrWhiteSpace(zh.Desc) && ContainsCjk(zh.Desc));

                playerMap.TryGetValue(api, out var pState);

                results.Add(new CachedSteamAchievement
                {
                    ApiName = api,
                    NameEn = nameEn,
                    DescriptionEn = descEn,
                    NameZh = hasZh ? zh.Name : "",
                    DescriptionZh = hasZh ? zh.Desc : "",
                    HasOfficialZh = hasZh,
                    IsUnlocked = pState.Unlocked,
                    TimeUnlockedUtc = pState.Time,
                    IsSecret = isHidden,
                    RarityPercentage = pct > 0 ? Math.Round(pct, 1) : 0,
                    IconUrl = icon,
                    IconGrayUrl = iconGray
                });
            }

            return results;
        }
        catch
        {
            return null;
        }
    }

    public async Task<Dictionary<string, double>> FetchGlobalRarityAsync(int appId, CancellationToken ct = default)
    {
        var map = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var url = $"https://api.steampowered.com/ISteamUserStats/GetGlobalAchievementPercentagesForApp/v2/?gameid={appId}";
            using var doc = await TryGetJsonAsync(url, ct);
            if (doc != null &&
                doc.RootElement.TryGetProperty("achievementpercentages", out var root) &&
                root.TryGetProperty("achievements", out var arr) &&
                arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    var name = GetString(item, "name", "");
                    var pct = GetDouble(item, "percent");
                    if (!string.IsNullOrWhiteSpace(name))
                        map[name] = pct;
                }
            }
        }
        catch { }
        return map;
    }

    // --- Extensible EN -> Target Translation (Free Auto: Edge -> Google GTX -> MyMemory / DeepL / OpenAI-Compatible) ---
    /// <summary>
    /// On-demand machine translation for games without official Chinese Steam achievement metadata.
    /// Automatically detects and backfills partially translated cached entries too.
    /// </summary>
    public async Task<int> MachineTranslateMissingChineseAsync(
        List<CachedSteamAchievement> achievements,
        TranslatorConfig? config = null,
        CancellationToken ct = default)
    {
        var targets = achievements
            .Where(NeedsChineseTranslation)
            .ToList();

        if (targets.Count == 0) return 0;

        var cfg = config ?? new TranslatorConfig();
        if (string.Equals(cfg.Provider, "deepl", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(cfg.ApiKey))
                throw new AppErrorException("ERR_TRANSLATOR_KEY_MISSING");
            return await TranslateViaDeepLAsync(targets, cfg, ct);
        }

        if (string.Equals(cfg.Provider, "openai_compat", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(cfg.ApiKey))
                throw new AppErrorException("ERR_TRANSLATOR_KEY_MISSING");
            return await TranslateViaOpenAiCompatAsync(targets, cfg, ct);
        }

        // 1. Collect all unique English texts that actually need Chinese translation (deduplicated)
        var uniqueTexts = new List<string>();
        var uniqueSet = new HashSet<string>(StringComparer.Ordinal);
        void AddIfNeeded(string? en, string? zh, bool forceIfNeverTranslated)
        {
            var cleaned = CleanSingleLine(en ?? "");
            if (cleaned == "-" || !HasAsciiLetters(cleaned)) return;
            if (!forceIfNeverTranslated && !IsUntranslatedText(cleaned, zh)) return;
            if (uniqueSet.Add(cleaned))
            {
                uniqueTexts.Add(cleaned);
            }
        }

        foreach (var a in targets)
        {
            bool never = !a.IsMachineTranslatedZh;
            AddIfNeeded(a.NameEn, a.NameZh, never);
            AddIfNeeded(a.DescriptionEn, a.DescriptionZh, never);
        }

        var translatedMap = new Dictionary<string, string>(StringComparer.Ordinal);

        // 2. Tier 1 fast batch engine: Bing Web Translator (LLM-backed, direct access in China & globally)
        if (!IsBingCircuitOpen() && uniqueTexts.Count > 0)
        {
            var bingBatches = BuildTranslationChunks(uniqueTexts, maxItems: 14, maxChars: 820);
            for (int b = 0; b < bingBatches.Count; b++)
            {
                ct.ThrowIfCancellationRequested();
                if (IsBingCircuitOpen()) break;
                if (b > 0) await Task.Delay(120, ct);

                var chunk = bingBatches[b];
                var batchOut = await TranslateIndexedBatchViaBingAsync(chunk, ct);
                if (batchOut.Count == 0 && b == 0)
                {
                    RecordBingFailure();
                    break;
                }
                foreach (var kv in batchOut)
                {
                    if (!IsUntranslatedText(kv.Key, kv.Value))
                    {
                        translatedMap[kv.Key] = kv.Value;
                    }
                }
            }
        }

        // 3. Tier 2 batch engine: Google Translate (dict-chrome-ex primary + gtx fallback, 6s timeout + circuit breaker)
        var remainingAfterBing = uniqueTexts.Where(s => !translatedMap.ContainsKey(s)).ToList();
        if (remainingAfterBing.Count > 0 && !IsGoogleCircuitOpen())
        {
            var batches = BuildTranslationChunks(remainingAfterBing, maxItems: 18, maxChars: 1400);
            for (int b = 0; b < batches.Count; b++)
            {
                ct.ThrowIfCancellationRequested();
                if (IsGoogleCircuitOpen()) break;
                if (b > 0)
                {
                    await Task.Delay(120, ct);
                }

                var chunk = batches[b];
                var batchOut = await TranslateIndexedBatchViaGoogleAsync(chunk, ct);
                foreach (var kv in batchOut)
                {
                    if (!IsUntranslatedText(kv.Key, kv.Value))
                    {
                        translatedMap[kv.Key] = kv.Value;
                    }
                }
            }
        }

        // 4. Tier 3 batch fallback: MyMemory indexed batching (<= 420 chars per call, 3 concurrent, covers ALL remaining items)
        var remainingAfterGoogle = uniqueTexts.Where(s => !translatedMap.ContainsKey(s)).ToList();
        if (remainingAfterGoogle.Count > 0)
        {
            var mmBatches = BuildTranslationChunks(remainingAfterGoogle, maxItems: 8, maxChars: 400);
            using var mmGate = new SemaphoreSlim(3, 3);
            var mmTasks = mmBatches.Select(async chunk =>
            {
                await mmGate.WaitAsync(ct);
                try
                {
                    var batchOut = await TranslateIndexedBatchViaMyMemoryAsync(chunk, ct);
                    if (batchOut.Count > 0)
                    {
                        lock (translatedMap)
                        {
                            foreach (var kv in batchOut)
                            {
                                if (!IsUntranslatedText(kv.Key, kv.Value))
                                    translatedMap[kv.Key] = kv.Value;
                            }
                        }
                    }
                }
                finally
                {
                    mmGate.Release();
                }
            }).ToArray();
            await Task.WhenAll(mmTasks);
        }

        // 5. Tier 4 bounded single-item gap-fill for any straggler whose batch marker got dropped
        var missed = uniqueTexts.Where(s => !translatedMap.ContainsKey(s)).ToList();
        if (missed.Count > 0)
        {
            using var gate = new SemaphoreSlim(3, 3);
            var gapTasks = missed.Take(80).Select(async text =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    var single = await TranslateSingleEnToZhWithFallbackAsync(text, ct);
                    if (!string.IsNullOrWhiteSpace(single) && !IsUntranslatedText(text, single))
                    {
                        lock (translatedMap)
                        {
                            translatedMap[text] = single.Trim();
                        }
                    }
                }
                finally
                {
                    gate.Release();
                }
            }).ToArray();
            await Task.WhenAll(gapTasks);
        }

        // 6. Apply translations back cleanly and mark IsMachineTranslatedZh ONLY when description is not left untranslated
        int translatedCount = 0;
        foreach (var a in targets)
        {
            bool changed = false;

            var nameKey = CleanSingleLine(a.NameEn);
            if (translatedMap.TryGetValue(nameKey, out var nameZh) && !string.IsNullOrWhiteSpace(nameZh))
            {
                a.NameZh = nameZh;
                changed = true;
            }

            var descKey = CleanSingleLine(a.DescriptionEn);
            if (translatedMap.TryGetValue(descKey, out var descZh) && !string.IsNullOrWhiteSpace(descZh))
            {
                a.DescriptionZh = descZh;
                changed = true;
            }

            bool descStillMissing = IsUntranslatedText(a.DescriptionEn, a.DescriptionZh);
            if (changed && !descStillMissing)
            {
                a.IsMachineTranslatedZh = true;
                translatedCount++;
            }
            else if (changed)
            {
                translatedCount++;
            }
        }

        return translatedCount;
    }

    private static bool HasAsciiLetters(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return false;
        int count = 0;
        foreach (char c in s)
        {
            if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'))
            {
                count++;
                if (count >= 2) return true;
            }
        }
        return false;
    }

    private static bool IsUntranslatedText(string? en, string? zh)
    {
        var cleanEn = CleanSingleLine(en ?? "");
        if (cleanEn == "-" || !HasAsciiLetters(cleanEn)) return false;
        if (string.IsNullOrWhiteSpace(zh)) return true;
        var cleanZh = CleanSingleLine(zh);
        return string.Equals(cleanEn, cleanZh, StringComparison.OrdinalIgnoreCase);
    }

    private static bool NeedsChineseTranslation(CachedSteamAchievement a)
    {
        if (a.HasOfficialZh) return false;
        if (!a.IsMachineTranslatedZh) return true;
        if (IsUntranslatedText(a.DescriptionEn, a.DescriptionZh)) return true;
        if (string.IsNullOrWhiteSpace(a.NameZh) && HasAsciiLetters(a.NameEn)) return true;
        return false;
    }

    private static List<List<string>> BuildTranslationChunks(List<string> items, int maxItems, int maxChars)
    {
        var chunks = new List<List<string>>();
        var cur = new List<string>();
        int curChars = 0;

        foreach (var item in items)
        {
            int itemLen = item.Length + 8;
            if (cur.Count > 0 && (cur.Count >= maxItems || curChars + itemLen > maxChars))
            {
                chunks.Add(cur);
                cur = new List<string>();
                curChars = 0;
            }
            cur.Add(item);
            curChars += itemLen;
        }
        if (cur.Count > 0) chunks.Add(cur);
        return chunks;
    }

    private static string BuildIndexedBlock(List<string> chunk)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < chunk.Count; i++)
        {
            if (i > 0) sb.Append('\n');
            sb.Append('[').Append(i).Append("] ").Append(chunk[i]);
        }
        return sb.ToString();
    }

    private static Dictionary<string, string> ParseIndexedBlock(List<string> chunk, string? translated)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (chunk.Count == 0 || string.IsNullOrWhiteSpace(translated)) return result;

        var matches = Regex.Matches(translated, @"(?:\[|【)\s*(\d+)\s*(?:\]|】)\s*");
        if (matches.Count > 0)
        {
            for (int m = 0; m < matches.Count; m++)
            {
                if (!int.TryParse(matches[m].Groups[1].Value, out int idx)) continue;
                if (idx < 0 || idx >= chunk.Count) continue;

                int start = matches[m].Index + matches[m].Length;
                int end = (m + 1 < matches.Count) ? matches[m + 1].Index : translated.Length;
                string seg = translated[start..end].Trim();
                if (!string.IsNullOrWhiteSpace(seg))
                {
                    result[chunk[idx]] = seg;
                }
            }
            return result;
        }

        var lines = translated.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == chunk.Count)
        {
            for (int i = 0; i < chunk.Count; i++)
            {
                var cleaned = lines[i].Trim();
                if (!string.IsNullOrWhiteSpace(cleaned))
                    result[chunk[i]] = cleaned;
            }
        }
        return result;
    }

    private async Task<Dictionary<string, string>> TranslateIndexedBatchViaBingAsync(List<string> chunk, CancellationToken ct)
    {
        if (chunk.Count == 0) return new Dictionary<string, string>(StringComparer.Ordinal);
        var translated = await PostBingTranslateEnToZhAsync(BuildIndexedBlock(chunk), ct);
        return ParseIndexedBlock(chunk, translated);
    }

    private async Task<Dictionary<string, string>> TranslateIndexedBatchViaGoogleAsync(List<string> chunk, CancellationToken ct)
    {
        if (chunk.Count == 0) return new Dictionary<string, string>(StringComparer.Ordinal);
        var translated = await PostGoogleTranslateEnToZhAsync(BuildIndexedBlock(chunk), ct);
        return ParseIndexedBlock(chunk, translated);
    }

    private async Task<Dictionary<string, string>> TranslateIndexedBatchViaMyMemoryAsync(List<string> chunk, CancellationToken ct)
    {
        if (chunk.Count == 0) return new Dictionary<string, string>(StringComparer.Ordinal);
        var block = BuildIndexedBlock(chunk);
        if (block.Length > 480) return new Dictionary<string, string>(StringComparer.Ordinal);
        var translated = await QueryMyMemoryEnToZhAsync(block, ct);
        return ParseIndexedBlock(chunk, translated);
    }

    private async Task<int> TranslateViaDeepLAsync(List<CachedSteamAchievement> targets, TranslatorConfig cfg, CancellationToken ct)
    {
        bool isFreeKey = cfg.ApiKey.Trim().EndsWith(":fx", StringComparison.OrdinalIgnoreCase);
        string endpoint = isFreeKey
            ? "https://api-free.deepl.com/v2/translate"
            : "https://api.deepl.com/v2/translate";
        string targetLang = string.IsNullOrWhiteSpace(cfg.TargetLang) || cfg.TargetLang.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
            ? "ZH"
            : cfg.TargetLang.ToUpperInvariant();

        int translatedCount = 0;
        const int batchSize = 20;

        for (int i = 0; i < targets.Count; i += batchSize)
        {
            ct.ThrowIfCancellationRequested();
            var batch = targets.Skip(i).Take(batchSize).ToList();
            var texts = new List<string>(batch.Count * 2);
            foreach (var a in batch)
            {
                texts.Add(CleanSingleLine(a.NameEn));
                texts.Add(CleanSingleLine(a.DescriptionEn));
            }

            var bodyObj = new { text = texts, target_lang = targetLang };
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
            req.Headers.TryAddWithoutValidation("Authorization", $"DeepL-Auth-Key {cfg.ApiKey.Trim()}");
            req.Content = new StringContent(JsonSerializer.Serialize(bodyObj), Encoding.UTF8, "application/json");

            using var resp = await _translateHttp.SendAsync(req, ct);
            var raw = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                throw new AppErrorException("ERR_TRANSLATOR_API_FAILED", $"DeepL HTTP {(int)resp.StatusCode}");

            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("translations", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                var outTexts = arr.EnumerateArray().Select(e => GetString(e, "text", "")).ToList();
                for (int j = 0; j < batch.Count && j * 2 + 1 < outTexts.Count; j++)
                {
                    var n = outTexts[j * 2].Trim();
                    var d = outTexts[j * 2 + 1].Trim();
                    if (!string.IsNullOrWhiteSpace(n) && n != "-") batch[j].NameZh = n;
                    if (!string.IsNullOrWhiteSpace(d) && d != "-") batch[j].DescriptionZh = d;
                    batch[j].IsMachineTranslatedZh = true;
                    translatedCount++;
                }
            }
        }

        return translatedCount;
    }

    private async Task<int> TranslateViaOpenAiCompatAsync(List<CachedSteamAchievement> targets, TranslatorConfig cfg, CancellationToken ct)
    {
        string baseUrl = string.IsNullOrWhiteSpace(cfg.BaseUrl) ? "https://api.openai.com/v1" : cfg.BaseUrl.TrimEnd('/');
        string endpoint = baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? baseUrl
            : $"{baseUrl}/chat/completions";
        string model = string.IsNullOrWhiteSpace(cfg.Model) ? "gpt-4o-mini" : cfg.Model.Trim();

        int translatedCount = 0;
        const int batchSize = 20;

        for (int i = 0; i < targets.Count; i += batchSize)
        {
            ct.ThrowIfCancellationRequested();
            var batch = targets.Skip(i).Take(batchSize).ToList();
            var itemsPayload = batch.Select((a, idx) => new
            {
                i = idx,
                n = CleanSingleLine(a.NameEn),
                d = CleanSingleLine(a.DescriptionEn)
            }).ToArray();

            var reqBody = new
            {
                model,
                temperature = 0.2,
                messages = new object[]
                {
                    new
                    {
                        role = "system",
                        content = "Translate Steam video game achievements into natural Simplified Chinese. Return ONLY a JSON array matching input indices: [{\"i\":0,\"n\":\"中文名\",\"d\":\"中文说明\"}]. Keep game terminology accurate."
                    },
                    new
                    {
                        role = "user",
                        content = JsonSerializer.Serialize(itemsPayload)
                    }
                }
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
            req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {cfg.ApiKey.Trim()}");
            req.Content = new StringContent(JsonSerializer.Serialize(reqBody), Encoding.UTF8, "application/json");

            using var resp = await _translateHttp.SendAsync(req, ct);
            var raw = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                throw new AppErrorException("ERR_TRANSLATOR_API_FAILED", $"LLM HTTP {(int)resp.StatusCode}");

            using var doc = JsonDocument.Parse(raw);
            string content = "";
            if (doc.RootElement.TryGetProperty("choices", out var choices) &&
                choices.ValueKind == JsonValueKind.Array &&
                choices.GetArrayLength() > 0 &&
                choices[0].TryGetProperty("message", out var msg))
            {
                content = GetString(msg, "content", "");
            }

            // Strip optional markdown code fences
            var jsonMatch = Regex.Match(content, @"\[[\s\S]*\]");
            if (!jsonMatch.Success) continue;

            using var arrDoc = JsonDocument.Parse(jsonMatch.Value);
            if (arrDoc.RootElement.ValueKind != JsonValueKind.Array) continue;

            foreach (var item in arrDoc.RootElement.EnumerateArray())
            {
                int idx = GetInt(item, "i", -1);
                if (idx < 0 || idx >= batch.Count) continue;
                var n = GetString(item, "n", "").Trim();
                var d = GetString(item, "d", "").Trim();
                if (!string.IsNullOrWhiteSpace(n) && n != "-") batch[idx].NameZh = n;
                if (!string.IsNullOrWhiteSpace(d) && d != "-") batch[idx].DescriptionZh = d;
                batch[idx].IsMachineTranslatedZh = true;
                translatedCount++;
            }
        }

        return translatedCount;
    }

    private static bool IsBingCircuitOpen()
        => DateTimeOffset.UtcNow.UtcTicks < Interlocked.Read(ref _bingBlockedUntilTicks);

    private static void RecordBingFailure()
        => Interlocked.Exchange(ref _bingBlockedUntilTicks, DateTimeOffset.UtcNow.AddMinutes(3).UtcTicks);

    private static bool IsGoogleCircuitOpen()
        => DateTimeOffset.UtcNow.UtcTicks < Interlocked.Read(ref _googleBlockedUntilTicks);

    private static void RecordGoogleFailure()
    {
        if (Interlocked.Increment(ref _googleConsecutiveFailures) >= 3)
        {
            Interlocked.Exchange(ref _googleBlockedUntilTicks, DateTimeOffset.UtcNow.AddMinutes(4).UtcTicks);
        }
    }

    private static void RecordGoogleSuccess()
    {
        Interlocked.Exchange(ref _googleConsecutiveFailures, 0);
        Interlocked.Exchange(ref _googleBlockedUntilTicks, 0);
    }

    private async Task<(string Host, string Ig, string Key, string Token)?> GetBingTranslateAuthAsync(bool forceRefresh, CancellationToken ct)
    {
        if (!forceRefresh &&
            !string.IsNullOrWhiteSpace(_bingHost) &&
            !string.IsNullOrWhiteSpace(_bingIg) &&
            !string.IsNullOrWhiteSpace(_bingKey) &&
            !string.IsNullOrWhiteSpace(_bingToken) &&
            DateTimeOffset.UtcNow < _bingTokenExpiresUtc)
        {
            return (_bingHost!, _bingIg!, _bingKey!, _bingToken!);
        }

        await _bingTokenLock.WaitAsync(ct);
        try
        {
            if (!forceRefresh &&
                !string.IsNullOrWhiteSpace(_bingHost) &&
                !string.IsNullOrWhiteSpace(_bingIg) &&
                !string.IsNullOrWhiteSpace(_bingKey) &&
                !string.IsNullOrWhiteSpace(_bingToken) &&
                DateTimeOffset.UtcNow < _bingTokenExpiresUtc)
            {
                return (_bingHost!, _bingIg!, _bingKey!, _bingToken!);
            }

            foreach (var host in new[] { "https://www.bing.com", "https://cn.bing.com" })
            {
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(TimeSpan.FromSeconds(6));
                    using var req = new HttpRequestMessage(HttpMethod.Get, $"{host}/translator");
                    req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36 Edg/131.0.0.0");
                    using var resp = await _translateHttp.SendAsync(req, cts.Token);
                    if (!resp.IsSuccessStatusCode) continue;

                    var html = await resp.Content.ReadAsStringAsync(cts.Token);
                    var igMatch = Regex.Match(html, @"IG:""([^""]+)""");
                    var tokMatch = Regex.Match(html, @"params_AbusePreventionHelper\s*=\s*\[(\d+),""([^""]+)""");
                    if (!igMatch.Success || !tokMatch.Success) continue;

                    _bingHost = host;
                    _bingIg = igMatch.Groups[1].Value;
                    _bingKey = tokMatch.Groups[1].Value;
                    _bingToken = tokMatch.Groups[2].Value;
                    _bingTokenExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(18);
                    return (_bingHost, _bingIg, _bingKey, _bingToken);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { }
            }

            return null;
        }
        finally
        {
            _bingTokenLock.Release();
        }
    }

    private async Task<string?> PostBingTranslateEnToZhAsync(string text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        if (IsBingCircuitOpen()) return null;

        for (int attempt = 0; attempt < 2; attempt++)
        {
            var auth = await GetBingTranslateAuthAsync(forceRefresh: attempt > 0, ct);
            if (!auth.HasValue) return null;

            try
            {
                var (host, ig, key, token) = auth.Value;
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(8));

                using var req = new HttpRequestMessage(
                    HttpMethod.Post,
                    $"{host}/ttranslatev3?isVertical=1&IG={Uri.EscapeDataString(ig)}&IID=translator.5028.1");
                req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36 Edg/131.0.0.0");
                req.Content = new FormUrlEncodedContent(new[]
                {
                    new KeyValuePair<string, string>("fromLang", "en"),
                    new KeyValuePair<string, string>("to", "zh-Hans"),
                    new KeyValuePair<string, string>("text", text),
                    new KeyValuePair<string, string>("token", token),
                    new KeyValuePair<string, string>("key", key)
                });

                using var resp = await _translateHttp.SendAsync(req, cts.Token);
                if (!resp.IsSuccessStatusCode)
                {
                    if (attempt == 0) continue;
                    return null;
                }

                var json = await resp.Content.ReadAsStringAsync(cts.Token);
                using var doc = JsonDocument.Parse(json);
                JsonElement root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
                {
                    root = root[0];
                }
                if (root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("translations", out var trArr) &&
                    trArr.ValueKind == JsonValueKind.Array &&
                    trArr.GetArrayLength() > 0)
                {
                    var val = GetString(trArr[0], "text", "").Trim();
                    if (!string.IsNullOrWhiteSpace(val))
                        return val;
                }
                // Token expired responses return {"statusCode":205}
                if (attempt == 0) continue;
                return null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch
            {
                if (attempt == 0) continue;
                return null;
            }
        }
        return null;
    }

    private async Task<string?> PostGoogleTranslateEnToZhAsync(string text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        if (IsGoogleCircuitOpen()) return null;

        // Primary: dict-chrome-ex endpoints (higher rate limits, rarely 429); fallback: gtx single
        var endpoints = new (string Url, bool IsCompactT)[]
        {
            ("https://translate.googleapis.com/translate_a/t?client=dict-chrome-ex&sl=en&tl=zh-CN", true),
            ("https://clients5.google.com/translate_a/t?client=dict-chrome-ex&sl=en&tl=zh-CN", true),
            ("https://translate.googleapis.com/translate_a/single?client=gtx&sl=en&tl=zh-CN&dt=t", false)
        };

        foreach (var (endpoint, isCompactT) in endpoints)
        {
            if (IsGoogleCircuitOpen()) return null;
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(6));

                using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
                req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
                req.Content = new FormUrlEncodedContent(new[]
                {
                    new KeyValuePair<string, string>("q", text)
                });

                using var resp = await _translateHttp.SendAsync(req, cts.Token);
                if (!resp.IsSuccessStatusCode)
                {
                    RecordGoogleFailure();
                    continue;
                }

                var json = await resp.Content.ReadAsStringAsync(cts.Token);
                using var doc = JsonDocument.Parse(json);
                string? res = null;

                if (isCompactT)
                {
                    if (doc.RootElement.ValueKind == JsonValueKind.String)
                    {
                        res = doc.RootElement.GetString();
                    }
                    else if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
                    {
                        var first = doc.RootElement[0];
                        if (first.ValueKind == JsonValueKind.String)
                            res = first.GetString();
                        else if (first.ValueKind == JsonValueKind.Array && first.GetArrayLength() > 0 && first[0].ValueKind == JsonValueKind.String)
                            res = first[0].GetString();
                    }
                }
                else if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
                {
                    var sb = new StringBuilder();
                    var segments = doc.RootElement[0];
                    if (segments.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var seg in segments.EnumerateArray())
                        {
                            if (seg.ValueKind == JsonValueKind.Array && seg.GetArrayLength() > 0)
                                sb.Append(seg[0].GetString());
                        }
                    }
                    res = sb.ToString();
                }

                if (!string.IsNullOrWhiteSpace(res))
                {
                    RecordGoogleSuccess();
                    return res;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch
            {
                RecordGoogleFailure();
            }
        }

        return null;
    }

    private async Task<string?> QueryMyMemoryEnToZhAsync(string text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 480) return null;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(6));
            var fbUrl = "https://api.mymemory.translated.net/get?langpair=en|zh-CN&q=" + Uri.EscapeDataString(text);
            using var fbResp = await _translateHttp.GetAsync(fbUrl, cts.Token);
            if (fbResp.IsSuccessStatusCode)
            {
                var fbJson = await fbResp.Content.ReadAsStringAsync(cts.Token);
                using var fbDoc = JsonDocument.Parse(fbJson);
                if (fbDoc.RootElement.TryGetProperty("responseData", out var rd) &&
                    rd.TryGetProperty("translatedText", out var tt))
                {
                    var val = tt.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(val) && !val.Contains("MYMEMORY WARNING", StringComparison.OrdinalIgnoreCase))
                        return val;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }
        return null;
    }

    private async Task<string?> TranslateSingleEnToZhWithFallbackAsync(string text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";

        if (!IsGoogleCircuitOpen())
        {
            var gRes = await PostGoogleTranslateEnToZhAsync(text, ct);
            if (!string.IsNullOrWhiteSpace(gRes))
                return gRes.Trim();
        }

        return await QueryMyMemoryEnToZhAsync(text, ct);
    }

    private static string BuildAuthQuery(string? accessToken, string? apiKey)
    {
        if (!string.IsNullOrWhiteSpace(apiKey))
            return "key=" + Uri.EscapeDataString(apiKey);
        if (!string.IsNullOrWhiteSpace(accessToken))
            return "access_token=" + Uri.EscapeDataString(accessToken);
        return "";
    }

    private async Task<JsonDocument?> TryGetJsonAsync(string url, CancellationToken ct)
    {
        try
        {
            return await GetJsonAsync(url, ct);
        }
        catch
        {
            return null;
        }
    }

    private async Task<JsonDocument> GetJsonAsync(string url, CancellationToken ct)
    {
        using var resp = await _http.GetAsync(url, ct);
        var content = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new AppErrorException("ERR_STEAM_API_HTTP", $"HTTP {(int)resp.StatusCode}");
        return JsonDocument.Parse(content);
    }

    private static string CleanSingleLine(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "-";
        return Regex.Replace(s, @"\s+", " ").Trim();
    }

    private static bool ContainsCjk(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (char c in text)
        {
            if (c >= 0x4E00 && c <= 0x9FFF) return true;
        }
        return false;
    }

    private static string GetString(JsonElement el, string prop, string fallback)
    {
        if (!el.TryGetProperty(prop, out var v)) return fallback;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? fallback,
            JsonValueKind.Number => v.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => fallback
        };
    }

    private static int GetInt(JsonElement el, string prop, int fallback = 0)
    {
        if (!el.TryGetProperty(prop, out var v)) return fallback;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i)) return i;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out int si)) return si;
        return fallback;
    }

    private static long GetLong(JsonElement el, string prop, long fallback = 0)
    {
        if (!el.TryGetProperty(prop, out var v)) return fallback;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long l)) return l;
        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out long sl)) return sl;
        return fallback;
    }

    private static double GetDouble(JsonElement el, string prop, double fallback = 0)
    {
        if (!el.TryGetProperty(prop, out var v)) return fallback;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d)) return d;
        if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), CultureInfo.InvariantCulture, out double sd)) return sd;
        return fallback;
    }

    private static bool GetBool(JsonElement el, string prop, bool fallback = false)
    {
        if (!el.TryGetProperty(prop, out var v)) return fallback;
        if (v.ValueKind == JsonValueKind.True) return true;
        if (v.ValueKind == JsonValueKind.False) return false;
        return fallback;
    }

    private sealed class RawXmlAch
    {
        public string ApiName { get; set; } = "";
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public string IconClosed { get; set; } = "";
        public string IconOpen { get; set; } = "";
        public bool IsUnlocked { get; set; }
        public DateTimeOffset? TimeUnlockedUtc { get; set; }
    }
}

public sealed class LocalizedStoreInfo
{
    public int AppId { get; set; }
    public string NameEn { get; set; } = "";
    public string NameZh { get; set; } = "";
    public string HeaderImage { get; set; } = "";
    public bool HasAchievementsFeature { get; set; }
}
