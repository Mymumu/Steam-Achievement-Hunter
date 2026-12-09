using System.IO;
using System.Text.Json;
using SteamAchievementHunter.Models;

namespace SteamAchievementHunter.Services;

public sealed class LocalCacheService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _appDataDir;
    private readonly object _lock = new();
    private LocalCacheDocument _doc = new();
    private string _currentPath = "";

    public LocalCacheService(string appDataDir)
    {
        _appDataDir = appDataDir;
        Directory.CreateDirectory(appDataDir);
        _currentPath = Path.Combine(_appDataDir, "cache.json");
    }

    public string CurrentCachePath => _currentPath;

    public LocalCacheDocument LoadForAccount(string steamId64)
    {
        lock (_lock)
        {
            var safeId = string.IsNullOrWhiteSpace(steamId64) ? "default" : SanitizeFilePart(steamId64);
            _currentPath = Path.Combine(_appDataDir, $"cache_{safeId}.json");

            if (File.Exists(_currentPath))
            {
                try
                {
                    var json = File.ReadAllText(_currentPath);
                    var loaded = JsonSerializer.Deserialize<LocalCacheDocument>(json, JsonOptions);
                    if (loaded != null)
                    {
                        loaded.PreviewAchievements ??= new Dictionary<int, List<CachedSteamAchievement>>();
                        _doc = loaded;
                        return _doc;
                    }
                }
                catch { }
            }

            _doc = new LocalCacheDocument { SteamId64 = steamId64 };
            return _doc;
        }
    }

    public LocalCacheDocument Snapshot()
    {
        lock (_lock) return _doc;
    }

    public void UpdateProfile(UserProfileCache profile)
    {
        lock (_lock)
        {
            _doc.SteamId64 = profile.SteamId64;
            _doc.Profile = profile;
            SaveUnlocked();
        }
    }

    /// <summary>
    /// Merges synced Steam games (from local stats, public recent games, and/or cloud Web API)
    /// while preserving historical 100% completion snapshots (to catch newly added DLC achievements!),
    /// watchlist stars, machine-translated Chinese, and rarity caches.
    /// </summary>
    public SyncMergeResult MergeGames(List<SteamGameSyncRecord> freshGames)
    {
        lock (_lock)
        {
            var existingMap = _doc.Games.ToDictionary(g => g.AppId);
            var newlyBroken100 = new List<string>();
            int updatedCount = 0;

            foreach (var fresh in freshGames)
            {
                if (fresh.AppId <= 0) continue;

                if (!existingMap.TryGetValue(fresh.AppId, out var game))
                {
                    game = new CachedSteamGame { AppId = fresh.AppId };
                    _doc.Games.Add(game);
                    existingMap[fresh.AppId] = game;
                }

                if (!string.IsNullOrWhiteSpace(fresh.NameEn))
                    game.NameEn = fresh.NameEn;
                if (!string.IsNullOrWhiteSpace(fresh.NameZh))
                    game.NameZh = fresh.NameZh;
                if (!string.IsNullOrWhiteSpace(fresh.HeaderImage))
                    game.HeaderImage = fresh.HeaderImage;
                if (fresh.LastTimePlayedUtc > game.LastTimePlayedUtc)
                    game.LastTimePlayedUtc = fresh.LastTimePlayedUtc;
                if (fresh.MinutesPlayed.HasValue && (game.MinutesPlayed == null || fresh.MinutesPlayed.Value >= game.MinutesPlayed.Value))
                    game.MinutesPlayed = fresh.MinutesPlayed.Value;
                if (fresh.MinutesPlayed2Weeks.HasValue)
                    game.MinutesPlayed2Weeks = fresh.MinutesPlayed2Weeks.Value;
                if (fresh.HasSteamAchievementsFeature == true)
                    game.HasSteamAchievementsFeature = true;
                if (fresh.IsProfileLimited.HasValue)
                    game.IsProfileLimited = fresh.IsProfileLimited.Value;

                int prevCur = game.CurrentAchievements;
                int prevTot = game.TotalAchievements;

                if (fresh.TotalAchievements.HasValue && fresh.TotalAchievements.Value > 0)
                {
                    game.TotalAchievements = fresh.TotalAchievements.Value;
                    game.HasSteamAchievementsFeature = true;
                }
                if (fresh.CurrentAchievements.HasValue && fresh.CurrentAchievements.Value >= 0)
                {
                    // Take higher unlocked count when merging local vs cloud if total matches, otherwise take fresh
                    if (fresh.TotalAchievements.HasValue && fresh.TotalAchievements.Value > 0)
                        game.CurrentAchievements = fresh.CurrentAchievements.Value;
                    else
                        game.CurrentAchievements = Math.Max(game.CurrentAchievements, fresh.CurrentAchievements.Value);
                }

                if (game.TotalAchievements > 0)
                {
                    game.ProgressPercentage = Math.Round((double)game.CurrentAchievements * 100.0 / game.TotalAchievements, 1);
                }

                if (prevCur != game.CurrentAchievements || prevTot != game.TotalAchievements)
                    updatedCount++;

                // Populate local achievement details immediately for normal games (skip huge >250 achievement-spam games until opened on demand)
                if (fresh.LocalAchievements is { Count: > 0 and <= 250 } &&
                    (game.Achievements.Count == 0 || game.Achievements.Count != fresh.LocalAchievements.Count))
                {
                    MergeAchievementListPreservingExtras(game, fresh.LocalAchievements, preserveRarityFromExisting: true);
                    game.AchievementsCacheCurrentCount = game.CurrentAchievements;
                    game.AchievementsCacheTotalCount = game.TotalAchievements;
                }

                // --- Historical 100% Completion & New DLC Achievement Detection ---
                if (game.IsCompleted100)
                {
                    if (!game.EverCompleted100)
                    {
                        game.EverCompleted100 = true;
                        game.FirstCompleted100Utc = DateTimeOffset.UtcNow;
                    }
                    game.PeakCompletedAchievements = Math.Max(game.PeakCompletedAchievements, game.TotalAchievements);
                    game.LostCompletionAlert = false;
                    game.NewAchievementsAddedSince100 = 0;
                }
                else if (game.EverCompleted100 && game.TotalAchievements > 0)
                {
                    bool wasAlerted = game.LostCompletionAlert;
                    game.LostCompletionAlert = true;
                    game.NewAchievementsAddedSince100 = Math.Max(0, game.TotalAchievements - game.PeakCompletedAchievements);
                    if (!wasAlerted)
                    {
                        newlyBroken100.Add(!string.IsNullOrWhiteSpace(game.NameZh) ? game.NameZh : game.NameEn);
                    }
                }
            }

            _doc.Games.Sort((a, b) =>
            {
                int cmp = b.LastTimePlayedUtc.CompareTo(a.LastTimePlayedUtc);
                if (cmp != 0) return cmp;
                return (b.MinutesPlayed ?? 0).CompareTo(a.MinutesPlayed ?? 0);
            });
            _doc.LastFullLibrarySyncUtc = DateTimeOffset.UtcNow;
            SaveUnlocked();

            return new SyncMergeResult
            {
                TotalGames = _doc.Games.Count,
                UpdatedGames = updatedCount,
                NewlyLostCompletionTitles = newlyBroken100
            };
        }
    }

    public void ApplyLocalizedStoreInfo(Dictionary<int, LocalizedStoreInfo> infoMap)
    {
        if (infoMap.Count == 0) return;
        lock (_lock)
        {
            bool changed = false;
            foreach (var game in _doc.Games)
            {
                if (!infoMap.TryGetValue(game.AppId, out var info)) continue;

                if (!string.IsNullOrWhiteSpace(info.NameZh) && game.NameZh != info.NameZh)
                {
                    game.NameZh = info.NameZh;
                    changed = true;
                }
                if (!string.IsNullOrWhiteSpace(info.NameEn) && (string.IsNullOrWhiteSpace(game.NameEn) || game.NameEn.StartsWith("App ")))
                {
                    game.NameEn = info.NameEn;
                    changed = true;
                }
                else if (!string.IsNullOrWhiteSpace(info.NameEn) && game.NameEn != info.NameEn)
                {
                    game.NameEn = info.NameEn;
                    changed = true;
                }
                if (!string.IsNullOrWhiteSpace(info.HeaderImage) &&
                    (string.IsNullOrWhiteSpace(game.HeaderImage) || !game.HeaderImage.StartsWith("https://steamcache.local/", StringComparison.OrdinalIgnoreCase)))
                {
                    game.HeaderImage = info.HeaderImage;
                    changed = true;
                }
                if (info.HasAchievementsFeature && !game.HasSteamAchievementsFeature)
                {
                    game.HasSteamAchievementsFeature = true;
                    changed = true;
                }
            }
            if (changed) SaveUnlocked();
        }
    }

    public CachedSteamGame? GetGame(int appId)
    {
        lock (_lock) return _doc.Games.FirstOrDefault(g => g.AppId == appId);
    }

    public List<CachedSteamAchievement>? GetPreviewAchievements(int appId)
    {
        lock (_lock)
        {
            return _doc.PreviewAchievements.TryGetValue(appId, out var list) && list.Count > 0 ? list : null;
        }
    }

    public void SavePreviewAchievements(int appId, List<CachedSteamAchievement> achievements)
    {
        lock (_lock)
        {
            if (_doc.PreviewAchievements.TryGetValue(appId, out var existing) && existing.Count > 0)
            {
                PreserveTranslations(existing, achievements);
            }
            _doc.PreviewAchievements[appId] = achievements;
            SaveUnlocked();
        }
    }

    public CachedSteamGame? UpdateGameAchievements(int appId, List<CachedSteamAchievement> achievements)
    {
        lock (_lock)
        {
            var game = _doc.Games.FirstOrDefault(g => g.AppId == appId);
            if (game == null) return null;

            MergeAchievementListPreservingExtras(game, achievements, preserveRarityFromExisting: false);
            game.AchievementsSyncedUtc = DateTimeOffset.UtcNow;
            game.HasRarityLoaded = achievements.Any(a => a.RarityPercentage > 0);

            if (achievements.Count > 0)
            {
                game.TotalAchievements = achievements.Count;
                game.CurrentAchievements = achievements.Count(a => a.IsUnlocked);
                game.HasSteamAchievementsFeature = true;
                game.ProgressPercentage = Math.Round((double)game.CurrentAchievements * 100.0 / game.TotalAchievements, 1);
                game.AchievementsCacheCurrentCount = game.CurrentAchievements;
                game.AchievementsCacheTotalCount = game.TotalAchievements;

                var latestUnlock = achievements
                    .Where(a => a.TimeUnlockedUtc.HasValue)
                    .Select(a => a.TimeUnlockedUtc!.Value)
                    .DefaultIfEmpty(DateTimeOffset.MinValue)
                    .Max();
                if (latestUnlock > game.LastTimePlayedUtc)
                    game.LastTimePlayedUtc = latestUnlock;

                if (game.IsCompleted100)
                {
                    if (!game.EverCompleted100)
                    {
                        game.EverCompleted100 = true;
                        game.FirstCompleted100Utc = DateTimeOffset.UtcNow;
                    }
                    game.PeakCompletedAchievements = Math.Max(game.PeakCompletedAchievements, game.TotalAchievements);
                    game.LostCompletionAlert = false;
                    game.NewAchievementsAddedSince100 = 0;
                }
                else if (game.EverCompleted100)
                {
                    game.LostCompletionAlert = true;
                    game.NewAchievementsAddedSince100 = Math.Max(0, game.TotalAchievements - game.PeakCompletedAchievements);
                }
            }

            SaveUnlocked();
            return game;
        }
    }

    private void MergeAchievementListPreservingExtras(
        CachedSteamGame game,
        List<CachedSteamAchievement> freshList,
        bool preserveRarityFromExisting)
    {
        var oldMap = game.Achievements.ToDictionary(a => a.ApiName, StringComparer.OrdinalIgnoreCase);
        if (_doc.PreviewAchievements.TryGetValue(game.AppId, out var previewList))
        {
            foreach (var p in previewList) oldMap.TryAdd(p.ApiName, p);
        }

        foreach (var fresh in freshList)
        {
            if (oldMap.TryGetValue(fresh.ApiName, out var prev))
            {
                if (!fresh.HasOfficialZh && prev.IsMachineTranslatedZh)
                {
                    fresh.NameZh = prev.NameZh;
                    fresh.DescriptionZh = prev.DescriptionZh;
                    fresh.IsMachineTranslatedZh = true;
                }
                if (preserveRarityFromExisting && fresh.RarityPercentage <= 0 && prev.RarityPercentage > 0)
                {
                    fresh.RarityPercentage = prev.RarityPercentage;
                }
                if (prev.IsSecret) fresh.IsSecret = true;
                if (string.IsNullOrWhiteSpace(fresh.DescriptionEn) && !string.IsNullOrWhiteSpace(prev.DescriptionEn))
                    fresh.DescriptionEn = prev.DescriptionEn;
                if (string.IsNullOrWhiteSpace(fresh.DescriptionZh) && !string.IsNullOrWhiteSpace(prev.DescriptionZh))
                    fresh.DescriptionZh = prev.DescriptionZh;
            }
        }

        game.Achievements = freshList;
    }

    private static void PreserveTranslations(List<CachedSteamAchievement> existing, List<CachedSteamAchievement> freshList)
    {
        var oldMap = existing.ToDictionary(a => a.ApiName, StringComparer.OrdinalIgnoreCase);
        foreach (var fresh in freshList)
        {
            if (!fresh.HasOfficialZh &&
                oldMap.TryGetValue(fresh.ApiName, out var prev) &&
                prev.IsMachineTranslatedZh)
            {
                fresh.NameZh = prev.NameZh;
                fresh.DescriptionZh = prev.DescriptionZh;
                fresh.IsMachineTranslatedZh = true;
            }
        }
    }

    public CachedSteamGame? ToggleWatchlist(int appId)
    {
        lock (_lock)
        {
            var game = _doc.Games.FirstOrDefault(g => g.AppId == appId);
            if (game == null) return null;
            game.WatchlistPinned = !game.WatchlistPinned;
            SaveUnlocked();
            return game;
        }
    }

    public CachedSteamGame? ToggleIgnored(int appId)
    {
        lock (_lock)
        {
            var game = _doc.Games.FirstOrDefault(g => g.AppId == appId);
            if (game == null) return null;
            game.IsIgnored = !game.IsIgnored;
            SaveUnlocked();
            return game;
        }
    }

    public StatsOverviewDto BuildStatsOverview()
    {
        lock (_lock)
        {
            var activeGames = _doc.Games.Where(g => !g.IsIgnored).ToList();
            var withAch = activeGames.Where(g => g.HasAchievements && g.TotalAchievements > 0).ToList();
            var perfect = withAch.Where(g => g.IsCompleted100).ToList();
            var eligiblePerfect = perfect.Where(g => !g.IsProfileLimited).ToList();
            var limitedPerfect = perfect.Where(g => g.IsProfileLimited).ToList();
            var inProgress = withAch.Where(g => g.CurrentAchievements > 0 && !g.IsCompleted100).ToList();
            var started = withAch.Where(g => g.CurrentAchievements > 0).ToList();

            double avgPct = started.Count > 0
                ? Math.Round(started.Average(g => Math.Min(100.0, g.ProgressPercentage)), 1)
                : 0;

            var allUnlocked = new List<(TimelineAchievementDto Dto, DateTimeOffset? LocalTime)>();
            int cachedDetailGames = 0;
            int uncachedPlayedGames = 0;

            foreach (var g in activeGames)
            {
                if (g.Achievements.Count > 0)
                    cachedDetailGames++;
                else if (g.HasAchievements && g.TotalAchievements > 0 && g.CurrentAchievements > 0)
                    uncachedPlayedGames++;

                string header = string.IsNullOrWhiteSpace(g.HeaderImage)
                    ? LocalSteamService.BuildCdnHeaderUrl(g.AppId)
                    : g.HeaderImage;

                foreach (var a in g.Achievements)
                {
                    if (!a.IsUnlocked) continue;
                    DateTimeOffset? localTime = a.TimeUnlockedUtc.HasValue && a.TimeUnlockedUtc.Value.Year >= 2005
                        ? a.TimeUnlockedUtc.Value.ToLocalTime()
                        : null;

                    allUnlocked.Add((new TimelineAchievementDto
                    {
                        AppId = g.AppId,
                        GameNameEn = g.NameEn,
                        GameNameZh = g.NameZh,
                        GameHeaderImage = header,
                        ApiName = a.ApiName,
                        AchNameEn = a.NameEn,
                        AchNameZh = a.NameZh,
                        AchDescEn = a.DescriptionEn,
                        AchDescZh = a.DescriptionZh,
                        IconUrl = !string.IsNullOrWhiteSpace(a.IconUrl) ? a.IconUrl : a.IconGrayUrl,
                        RarityPercentage = a.RarityPercentage,
                        TimeUnlockedUtc = a.TimeUnlockedUtc.HasValue ? a.TimeUnlockedUtc.Value.ToString("O") : ""
                    }, localTime));
                }
            }

            var recentUnlocks = allUnlocked
                .Where(x => !string.IsNullOrEmpty(x.Dto.TimeUnlockedUtc))
                .OrderByDescending(x => x.Dto.TimeUnlockedUtc, StringComparer.Ordinal)
                .Take(60)
                .Select(x => x.Dto)
                .ToList();

            var rarestUnlocks = allUnlocked
                .Where(x => x.Dto.RarityPercentage > 0)
                .OrderBy(x => x.Dto.RarityPercentage)
                .Take(15)
                .Select(x => x.Dto)
                .ToList();

            // 100% Perfect completions timeline sorted by completion timestamp desc
            var completedEntries = new List<(CompletedGameStatDto Dto, DateTimeOffset? LocalCompletedAt)>();
            foreach (var g in perfect)
            {
                DateTimeOffset? maxUnlock = null;
                foreach (var a in g.Achievements)
                {
                    if (a.IsUnlocked && a.TimeUnlockedUtc.HasValue && a.TimeUnlockedUtc.Value.Year >= 2005)
                    {
                        if (!maxUnlock.HasValue || a.TimeUnlockedUtc.Value > maxUnlock.Value)
                            maxUnlock = a.TimeUnlockedUtc.Value;
                    }
                }

                bool isExact = maxUnlock.HasValue;
                DateTimeOffset? effectiveUtc = maxUnlock
                    ?? (g.LastTimePlayedUtc.Year >= 2005 ? (DateTimeOffset?)g.LastTimePlayedUtc : null)
                    ?? (g.FirstCompleted100Utc.HasValue && g.FirstCompleted100Utc.Value.Year >= 2005 ? g.FirstCompleted100Utc : null);

                completedEntries.Add((new CompletedGameStatDto
                {
                    AppId = g.AppId,
                    NameEn = g.NameEn,
                    NameZh = g.NameZh,
                    HeaderImage = string.IsNullOrWhiteSpace(g.HeaderImage) ? LocalSteamService.BuildCdnHeaderUrl(g.AppId) : g.HeaderImage,
                    TotalAchievements = g.TotalAchievements > 0 ? g.TotalAchievements : g.CurrentAchievements,
                    MinutesPlayed = g.MinutesPlayed,
                    CompletedAtUtc = effectiveUtc.HasValue ? effectiveUtc.Value.ToString("O") : "",
                    IsExactTimestamp = isExact,
                    IsProfileLimited = g.IsProfileLimited
                }, effectiveUtc?.ToLocalTime()));
            }

            var completedTimeline = completedEntries
                .OrderByDescending(x => x.LocalCompletedAt ?? DateTimeOffset.MinValue)
                .ThenByDescending(x => x.Dto.TotalAchievements)
                .Select(x => x.Dto)
                .ToList();

            // Top 15 All-Time Most Played games
            var topPlayedAllTime = activeGames
                .Where(g => (g.MinutesPlayed ?? 0) > 0)
                .OrderByDescending(g => g.MinutesPlayed ?? 0)
                .Take(15)
                .Select(g => new TopPlayedGameDto
                {
                    AppId = g.AppId,
                    NameEn = g.NameEn,
                    NameZh = g.NameZh,
                    HeaderImage = string.IsNullOrWhiteSpace(g.HeaderImage) ? LocalSteamService.BuildCdnHeaderUrl(g.AppId) : g.HeaderImage,
                    MinutesPlayed = g.MinutesPlayed ?? 0,
                    CurrentAchievements = g.CurrentAchievements,
                    TotalAchievements = g.TotalAchievements,
                    ProgressPercentage = g.ProgressPercentage,
                    IsCompleted100 = g.IsCompleted100
                })
                .ToList();

            // Last 12 months unlock counts (local time)
            var now = DateTimeOffset.Now;
            var monthCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var orderedMonths = new List<string>(12);
            for (int m = 11; m >= 0; m--)
            {
                var key = now.AddMonths(-m).ToString("yyyy-MM");
                orderedMonths.Add(key);
                monthCounts[key] = 0;
            }

            foreach (var x in allUnlocked)
            {
                if (x.LocalTime.HasValue)
                {
                    var key = x.LocalTime.Value.ToString("yyyy-MM");
                    if (monthCounts.ContainsKey(key))
                        monthCounts[key]++;
                }
            }

            var monthly = orderedMonths.Select(k => new MonthlyActivityDto
            {
                MonthKey = k,
                Count = monthCounts[k]
            }).ToList();

            // Yearly Recaps ("My Year on Steam") with accurate historical year attribution
            var yearsSet = new HashSet<int>();
            int maxValidYear = now.Year + 1;
            foreach (var x in allUnlocked)
            {
                if (x.LocalTime.HasValue && x.LocalTime.Value.Year >= 2005 && x.LocalTime.Value.Year <= maxValidYear)
                    yearsSet.Add(x.LocalTime.Value.Year);
            }
            foreach (var c in completedEntries)
            {
                if (c.LocalCompletedAt.HasValue && c.LocalCompletedAt.Value.Year >= 2005 && c.LocalCompletedAt.Value.Year <= maxValidYear)
                    yearsSet.Add(c.LocalCompletedAt.Value.Year);
            }
            foreach (var g in started)
            {
                if (g.LastTimePlayedUtc.Year >= 2005 && g.LastTimePlayedUtc.Year <= maxValidYear)
                    yearsSet.Add(g.LastTimePlayedUtc.ToLocalTime().Year);
            }

            var gameById = activeGames.ToDictionary(g => g.AppId);
            var completedYearByAppId = new Dictionary<int, int>();
            foreach (var c in completedEntries)
            {
                if (c.LocalCompletedAt.HasValue)
                    completedYearByAppId[c.Dto.AppId] = c.LocalCompletedAt.Value.Year;
            }

            var yearlyRecaps = new List<YearlyRecapDto>();
            foreach (int year in yearsSet.OrderByDescending(y => y))
            {
                var yearUnlocks = allUnlocked
                    .Where(x => x.LocalTime.HasValue && x.LocalTime.Value.Year == year)
                    .ToList();

                var yearMonths = new int[12];
                var unlockDays = new SortedSet<DateOnly>();
                var achByApp = new Dictionary<int, int>();

                foreach (var u in yearUnlocks)
                {
                    var lt = u.LocalTime!.Value;
                    yearMonths[lt.Month - 1]++;
                    unlockDays.Add(DateOnly.FromDateTime(lt.Date));
                    achByApp[u.Dto.AppId] = achByApp.GetValueOrDefault(u.Dto.AppId) + 1;
                }

                // Include uncached started games whose completion/last-played falls in this year
                int uncachedYearAch = 0;
                foreach (var g in started)
                {
                    if (g.Achievements.Count > 0) continue;
                    int effYear = completedYearByAppId.TryGetValue(g.AppId, out var cy)
                        ? cy
                        : (g.LastTimePlayedUtc.Year >= 2005 ? g.LastTimePlayedUtc.ToLocalTime().Year : 0);
                    if (effYear == year)
                    {
                        uncachedYearAch += g.CurrentAchievements;
                        if (!achByApp.ContainsKey(g.AppId))
                            achByApp[g.AppId] = g.CurrentAchievements;
                    }
                }

                int longestStreak = 0, curStreak = 0;
                DateOnly? prevDay = null;
                foreach (var day in unlockDays)
                {
                    if (prevDay.HasValue && day.DayNumber == prevDay.Value.DayNumber + 1)
                        curStreak++;
                    else
                        curStreak = 1;
                    if (curStreak > longestStreak) longestStreak = curStreak;
                    prevDay = day;
                }

                int busiestMonth = 0, busiestMonthCount = 0;
                for (int i = 0; i < 12; i++)
                {
                    if (yearMonths[i] > busiestMonthCount)
                    {
                        busiestMonthCount = yearMonths[i];
                        busiestMonth = i + 1;
                    }
                }

                var yearRarest = yearUnlocks
                    .Where(u => u.Dto.RarityPercentage > 0)
                    .OrderBy(u => u.Dto.RarityPercentage)
                    .Select(u => u.Dto)
                    .FirstOrDefault()
                    ?? yearUnlocks.Select(u => u.Dto).FirstOrDefault();

                var yearCompletedGames = completedEntries
                    .Where(c => c.LocalCompletedAt.HasValue && c.LocalCompletedAt.Value.Year == year)
                    .OrderByDescending(c => c.LocalCompletedAt!.Value)
                    .Select(c => c.Dto)
                    .ToList();

                var activeYearAppIds = new HashSet<int>(achByApp.Keys);
                foreach (var c in yearCompletedGames) activeYearAppIds.Add(c.AppId);
                foreach (var g in activeGames)
                {
                    if ((g.CurrentAchievements > 0 || (g.MinutesPlayed ?? 0) > 0) &&
                        g.LastTimePlayedUtc.Year >= 2005 &&
                        g.LastTimePlayedUtc.ToLocalTime().Year == year)
                    {
                        activeYearAppIds.Add(g.AppId);
                    }
                }

                var attributedGames = activeGames
                    .Where(g =>
                    {
                        if ((g.MinutesPlayed ?? 0) <= 0) return false;
                        int attrYear = completedYearByAppId.TryGetValue(g.AppId, out var cy)
                            ? cy
                            : (g.LastTimePlayedUtc.Year >= 2005 ? g.LastTimePlayedUtc.ToLocalTime().Year : 0);
                        return attrYear == year;
                    })
                    .ToList();

                long estMins = attributedGames.Sum(g => (long)(g.MinutesPlayed ?? 0));
                var topPlayedYear = attributedGames
                    .OrderByDescending(g => g.MinutesPlayed ?? 0)
                    .Take(5)
                    .Select(g => new TopPlayedGameDto
                    {
                        AppId = g.AppId,
                        NameEn = g.NameEn,
                        NameZh = g.NameZh,
                        HeaderImage = string.IsNullOrWhiteSpace(g.HeaderImage) ? LocalSteamService.BuildCdnHeaderUrl(g.AppId) : g.HeaderImage,
                        MinutesPlayed = g.MinutesPlayed ?? 0,
                        CurrentAchievements = g.CurrentAchievements,
                        TotalAchievements = g.TotalAchievements,
                        ProgressPercentage = g.ProgressPercentage,
                        IsCompleted100 = g.IsCompleted100
                    })
                    .ToList();

                YearlyTopGameDto? topAchGame = null;
                if (achByApp.Count > 0)
                {
                    var best = achByApp.OrderByDescending(kv => kv.Value).First();
                    if (gameById.TryGetValue(best.Key, out var bg))
                    {
                        topAchGame = new YearlyTopGameDto
                        {
                            AppId = bg.AppId,
                            NameEn = bg.NameEn,
                            NameZh = bg.NameZh,
                            HeaderImage = string.IsNullOrWhiteSpace(bg.HeaderImage) ? LocalSteamService.BuildCdnHeaderUrl(bg.AppId) : bg.HeaderImage,
                            AchievementsInYear = best.Value,
                            IsCompleted100 = bg.IsCompleted100
                        };
                    }
                }

                yearlyRecaps.Add(new YearlyRecapDto
                {
                    Year = year,
                    AchievementsUnlocked = yearUnlocks.Count + uncachedYearAch,
                    PerfectCompleted = yearCompletedGames.Count,
                    GamesPlayedCount = activeYearAppIds.Count,
                    EstimatedMinutesPlayed = estMins,
                    BusiestMonth = busiestMonth,
                    BusiestMonthCount = busiestMonthCount,
                    LongestStreakDays = longestStreak,
                    MonthlyCounts = yearMonths,
                    RarestUnlock = yearRarest,
                    TopAchievementsGame = topAchGame,
                    TopPlayedGames = topPlayedYear,
                    CompletedGames = yearCompletedGames
                });
            }

            int[] milestones = { 5, 10, 25, 50, 100, 150, 200, 250, 300, 400, 500, 750, 1000 };
            int nextMilestone = milestones.FirstOrDefault(m => m > perfect.Count);
            if (nextMilestone == 0) nextMilestone = ((perfect.Count / 100) + 1) * 100;

            return new StatsOverviewDto
            {
                TotalGames = activeGames.Count,
                GamesWithAchievements = withAch.Count,
                PerfectGames = perfect.Count,
                EligiblePerfectGames = eligiblePerfect.Count,
                ProfileLimitedPerfectGames = limitedPerfect.Count,
                NextPerfectMilestone = nextMilestone,
                InProgressGames = inProgress.Count,
                IgnoredGames = _doc.Games.Count(g => g.IsIgnored),
                TotalUnlockedAchievements = withAch.Sum(g => g.CurrentAchievements),
                TotalMinutesPlayed = activeGames.Sum(g => g.MinutesPlayed ?? 0),
                AvgCompletionRate = avgPct,
                CachedDetailGamesCount = cachedDetailGames,
                UncachedPlayedGamesCount = uncachedPlayedGames,
                RecentUnlocks = recentUnlocks,
                RarestUnlocks = rarestUnlocks,
                CompletedTimeline = completedTimeline,
                TopPlayedAllTime = topPlayedAllTime,
                MonthlyActivity = monthly,
                YearlyRecaps = yearlyRecaps
            };
        }
    }

    public string ExportLibraryReport(string format)
    {
        lock (_lock)
        {
            var active = _doc.Games
                .Where(g => !g.IsIgnored && g.HasAchievements && g.TotalAchievements > 0)
                .OrderByDescending(g => g.IsCompleted100)
                .ThenByDescending(g => g.ProgressPercentage)
                .ThenByDescending(g => g.MinutesPlayed ?? 0)
                .ToList();

            var sb = new System.Text.StringBuilder();
            if (string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase))
            {
                sb.AppendLine("AppID,NameEn,NameZh,Unlocked,Total,CompletionPct,MinutesPlayed,Perfect100,ProfileLimited,LastPlayedUtc");
                foreach (var g in active)
                {
                    sb.Append(g.AppId).Append(',')
                      .Append(CsvEscape(g.NameEn)).Append(',')
                      .Append(CsvEscape(g.NameZh)).Append(',')
                      .Append(g.CurrentAchievements).Append(',')
                      .Append(g.TotalAchievements).Append(',')
                      .Append(g.ProgressPercentage.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(',')
                      .Append(g.MinutesPlayed ?? 0).Append(',')
                      .Append(g.IsCompleted100 ? "true" : "false").Append(',')
                      .Append(g.IsProfileLimited ? "true" : "false").Append(',')
                      .Append(g.LastTimePlayedUtc == DateTimeOffset.MinValue ? "" : g.LastTimePlayedUtc.ToString("O"))
                      .AppendLine();
                }
            }
            else
            {
                var profileName = _doc.Profile?.PersonaName ?? _doc.SteamId64;
                int perfectCount = active.Count(g => g.IsCompleted100);
                int eligibleCount = active.Count(g => g.IsCompleted100 && !g.IsProfileLimited);
                int totalUnlocked = active.Sum(g => g.CurrentAchievements);

                sb.AppendLine($"# Steam Achievement Hunter Report — {profileName}");
                sb.AppendLine();
                sb.AppendLine($"- **Generated**: {DateTimeOffset.Now:yyyy-MM-dd HH:mm}");
                sb.AppendLine($"- **Perfect Games (100%)**: {perfectCount} (Profile-Eligible: {eligibleCount})");
                sb.AppendLine($"- **Total Unlocked Achievements**: {totalUnlocked:N0}");
                sb.AppendLine($"- **Tracked Games with Achievements**: {active.Count}");
                sb.AppendLine();
                sb.AppendLine("## 🏆 100% Perfect Games");
                sb.AppendLine();
                sb.AppendLine("| Game | AppID | Achievements | Playtime (hrs) | Profile Status |");
                sb.AppendLine("| --- | ---: | ---: | ---: | --- |");
                foreach (var g in active.Where(g => g.IsCompleted100))
                {
                    string title = !string.IsNullOrWhiteSpace(g.NameZh) && g.NameZh != g.NameEn
                        ? $"{g.NameZh} ({g.NameEn})"
                        : (g.NameEn ?? $"App {g.AppId}");
                    string hrs = g.MinutesPlayed.HasValue ? (g.MinutesPlayed.Value / 60.0).ToString("0.1") : "-";
                    string status = g.IsProfileLimited ? "Profile Limited" : "Eligible";
                    sb.AppendLine($"| {title.Replace("|", "\\|")} | {g.AppId} | {g.CurrentAchievements}/{g.TotalAchievements} | {hrs} | {status} |");
                }
            }

            return sb.ToString();
        }
    }

    private static string CsvEscape(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        if (s.Contains(',') || s.Contains('"') || s.Contains('\n'))
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        return s;
    }

    public CachedSteamGame? MarkAsPreviouslyCompleted(int appId)
    {
        lock (_lock)
        {
            var game = _doc.Games.FirstOrDefault(g => g.AppId == appId);
            if (game == null) return null;
            game.EverCompleted100 = true;
            if (game.PeakCompletedAchievements == 0)
                game.PeakCompletedAchievements = game.CurrentAchievements;
            if (!game.IsCompleted100 && game.TotalAchievements > 0)
            {
                game.LostCompletionAlert = true;
                game.NewAchievementsAddedSince100 = Math.Max(0, game.TotalAchievements - game.PeakCompletedAchievements);
            }
            SaveUnlocked();
            return game;
        }
    }

    public void SaveCurrent()
    {
        lock (_lock) SaveUnlocked();
    }

    public void ClearCurrentCache()
    {
        lock (_lock)
        {
            _doc = new LocalCacheDocument { SteamId64 = _doc.SteamId64 };
            if (File.Exists(_currentPath))
                File.Delete(_currentPath);
        }
    }

    public List<GameSummaryDto> GetGameSummaries()
    {
        lock (_lock) return _doc.Games.Select(ToSummaryDto).ToList();
    }

    public static GameSummaryDto ToSummaryDto(CachedSteamGame g) => new()
    {
        AppId = g.AppId,
        NameEn = g.NameEn,
        NameZh = g.NameZh,
        HeaderImage = string.IsNullOrWhiteSpace(g.HeaderImage)
            ? LocalSteamService.BuildCdnHeaderUrl(g.AppId)
            : g.HeaderImage,
        LastTimePlayedUtc = g.LastTimePlayedUtc == DateTimeOffset.MinValue ? "" : g.LastTimePlayedUtc.ToString("O"),
        CurrentAchievements = g.CurrentAchievements,
        TotalAchievements = g.TotalAchievements,
        ProgressPercentage = g.ProgressPercentage,
        MinutesPlayed = g.MinutesPlayed,
        MinutesPlayed2Weeks = g.MinutesPlayed2Weeks,
        HasAchievements = g.HasAchievements,
        IsCompleted100 = g.IsCompleted100,
        EverCompleted100 = g.EverCompleted100,
        LostCompletionAlert = g.LostCompletionAlert,
        WatchlistPinned = g.WatchlistPinned,
        IsIgnored = g.IsIgnored,
        IsProfileLimited = g.IsProfileLimited,
        NewAchievementsAddedSince100 = g.NewAchievementsAddedSince100,
        HasCachedDetails = g.Achievements.Count > 0,
        AchievementsSyncedUtc = g.AchievementsSyncedUtc == DateTimeOffset.MinValue ? "" : g.AchievementsSyncedUtc.ToString("O")
    };

    private void SaveUnlocked()
    {
        try
        {
            var json = JsonSerializer.Serialize(_doc, JsonOptions);
            var tmp = _currentPath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _currentPath, overwrite: true);
        }
        catch { }
    }

    private static string SanitizeFilePart(string s)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(s.Where(c => !invalid.Contains(c)).ToArray());
    }
}

public sealed class SyncMergeResult
{
    public int TotalGames { get; set; }
    public int UpdatedGames { get; set; }
    public List<string> NewlyLostCompletionTitles { get; set; } = new();
}
