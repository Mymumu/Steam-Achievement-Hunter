using System.Diagnostics;
using System.IO;
using System.Text.Json;
using SteamAchievementHunter.Models;

namespace SteamAchievementHunter.Services;

public sealed class PlatformHostOptions
{
    public string Platform { get; init; } = "windows";
    public bool SupportsLocalGames { get; init; } = true;
    public Action<string>? OpenExternalUrl { get; init; }
    public Action<string>? RevealOrShareFile { get; init; }
    public Action<string>? OpenFolder { get; init; }
}

public sealed class AppController
{
    public const string CurrentAppVersion = "1.2.0";

    private readonly SteamAuthService _auth;
    private readonly SteamApiService _api;
    private readonly LocalCacheService _cache;
    private readonly LocalSteamService _localSteam;
    private readonly TranslatorConfigService _translatorConfig;
    private readonly Func<Task<(bool Success, string? SteamId64, string? AccessToken, string? Error)>> _showSteamLoginDialog;
    private readonly Action<string, object?> _emitEvent;
    private readonly string _appDataDir;
    private readonly PlatformHostOptions _platform;

    private CancellationTokenSource? _hydrationCts;

    public AppController(
        string appDataDir,
        LocalSteamService localSteam,
        Func<Task<(bool Success, string? SteamId64, string? AccessToken, string? Error)>> showSteamLoginDialog,
        Action<string, object?> emitEvent,
        PlatformHostOptions? platformOptions = null)
    {
        _appDataDir = appDataDir;
        _localSteam = localSteam;
        DataProtectionHelper.Initialize(appDataDir);
        _auth = new SteamAuthService(appDataDir);
        _api = new SteamApiService();
        _cache = new LocalCacheService(appDataDir);
        _translatorConfig = new TranslatorConfigService(appDataDir);
        _showSteamLoginDialog = showSteamLoginDialog;
        _emitEvent = emitEvent;
        _platform = platformOptions ?? new PlatformHostOptions();
    }

    public async Task<object?> HandleRequestAsync(string action, JsonElement? payload)
    {
        return action switch
        {
            "bootstrap" => await BootstrapAsync(),
            "connectLocalAccount" => await ConnectLocalAccountAsync(GetStringArg(payload, "steamId64")),
            "loginSteamWeb" => await LoginSteamWebAsync(),
            "loginApiKey" => await LoginWithApiKeyAsync(
                GetStringArg(payload, "steamInput"),
                GetStringArg(payload, "apiKey")),
            "loginPublicId" => await LoginWithPublicIdAsync(GetStringArg(payload, "steamInput")),
            "logout" => Logout(),
            "syncLibrary" => await SyncLibraryAsync(hydrateRecent: GetBoolArg(payload, "hydrateRecent", true)),
            "getGameAchievements" => await GetGameAchievementsAsync(
                GetIntArg(payload, "appId", 0),
                forceRefresh: GetBoolArg(payload, "forceRefresh", false)),
            "translateGameAchievements" => await TranslateGameAchievementsAsync(GetIntArg(payload, "appId", 0)),
            "toggleWatchlist" => ToggleWatchlist(GetIntArg(payload, "appId", 0)),
            "toggleIgnore" => ToggleIgnore(GetIntArg(payload, "appId", 0)),
            "markPreviouslyCompleted" => MarkPreviouslyCompleted(GetIntArg(payload, "appId", 0)),
            "getStatsOverview" => _cache.BuildStatsOverview(),
            "hydrateMissingStatsGames" => await HydrateMissingStatsGamesAsync(),
            "saveRecapImage" => SaveRecapImage(GetStringArg(payload, "fileName"), GetStringArg(payload, "dataUrl")),
            "exportReport" => ExportReport(GetStringArg(payload, "format")),
            "getTranslatorConfig" => _translatorConfig.GetPublicDto(),
            "saveTranslatorConfig" => _translatorConfig.SaveConfig(
                GetStringArg(payload, "provider"),
                GetStringArg(payload, "apiKey"),
                GetBoolArg(payload, "clearApiKey", false),
                GetStringArg(payload, "baseUrl"),
                GetStringArg(payload, "model"),
                GetStringArg(payload, "targetLang")),
            "hydrateRecentGames" => await HydrateRecentGamesAsync(GetIntArg(payload, "count", 12)),
            "scanLocalGames" => await Task.Run(() => _localSteam.ScanInstalledGames()),
            "launchLocalGame" => LaunchLocalGame(GetIntArg(payload, "appId", 0)),
            "uninstallLocalGame" => UninstallLocalGame(GetIntArg(payload, "appId", 0)),
            "openInstallFolder" => OpenInstallFolder(GetStringArg(payload, "installPath")),
            "openUrl" => OpenExternalUrl(GetStringArg(payload, "url")),
            "openCacheFolder" => OpenCacheFolder(),
            "clearCache" => ClearCache(),
            _ => throw new AppErrorException("ERR_UNKNOWN_ACTION", action)
        };
    }

    private async Task<AppBootstrapDto> BootstrapAsync()
    {
        List<LocalInstalledSteamGameDto> installed;
        List<LocalSteamAccountDto> localAccounts;
        if (_platform.SupportsLocalGames)
        {
            var installedTask = Task.Run(() => _localSteam.ScanInstalledGames());
            var localAccountsTask = Task.Run(() => _localSteam.DetectLocalAccounts());
            await Task.WhenAll(installedTask, localAccountsTask);
            installed = installedTask.Result;
            localAccounts = localAccountsTask.Result;
        }
        else
        {
            installed = new List<LocalInstalledSteamGameDto>();
            localAccounts = new List<LocalSteamAccountDto>();
        }

        var session = _auth.CurrentSession;

        // Zero-friction UX on Windows: if no saved session yet, auto-connect to detected active local Steam account
        if (session == null && localAccounts.Count > 0)
        {
            var primary = localAccounts[0];
            session = _auth.SaveSession(new PersistedSteamSession
            {
                SteamId64 = primary.SteamId64,
                AccountName = primary.AccountName,
                PersonaName = primary.PersonaName,
                AuthMode = "local"
            });
        }

        if (session == null || string.IsNullOrWhiteSpace(session.SteamId64))
        {
            return new AppBootstrapDto
            {
                AppVersion = CurrentAppVersion,
                Platform = _platform.Platform,
                SupportsLocalGames = _platform.SupportsLocalGames,
                IsConnected = false,
                HasCloudAuth = false,
                AuthMode = "none",
                SteamInstallPath = _platform.SupportsLocalGames ? _localSteam.GetSteamInstallPath() : "",
                CachePath = _appDataDir,
                LocalAccounts = localAccounts,
                InstalledGames = installed
            };
        }

        // Load local cache immediately so UI paints in < 100ms!
        var doc = _cache.LoadForAccount(session.SteamId64);
        var profile = doc.Profile ?? new UserProfileCache
        {
            SteamId64 = session.SteamId64,
            PersonaName = string.IsNullOrWhiteSpace(session.PersonaName) ? session.SteamId64 : session.PersonaName,
            ProfileUrl = $"https://steamcommunity.com/profiles/{session.SteamId64}/",
            AuthMode = session.AuthMode,
            HasCloudAuth = _auth.HasCloudAuth
        };
        profile.AuthMode = session.AuthMode;
        profile.HasCloudAuth = _auth.HasCloudAuth;

        return new AppBootstrapDto
        {
            AppVersion = CurrentAppVersion,
            Platform = _platform.Platform,
            SupportsLocalGames = _platform.SupportsLocalGames,
            IsConnected = true,
            HasCloudAuth = _auth.HasCloudAuth,
            AuthMode = session.AuthMode,
            SteamInstallPath = _platform.SupportsLocalGames ? _localSteam.GetSteamInstallPath() : "",
            Profile = profile,
            LastSyncUtc = doc.LastFullLibrarySyncUtc == DateTimeOffset.MinValue ? "" : doc.LastFullLibrarySyncUtc.ToString("O"),
            CachePath = _cache.CurrentCachePath,
            LocalAccounts = localAccounts,
            Games = _cache.GetGameSummaries(),
            InstalledGames = installed
        };
    }

    private async Task<AppBootstrapDto> ConnectLocalAccountAsync(string steamId64)
    {
        var accounts = await Task.Run(() => _localSteam.DetectLocalAccounts());
        var target = string.IsNullOrWhiteSpace(steamId64)
            ? accounts.FirstOrDefault()
            : accounts.FirstOrDefault(a => a.SteamId64 == steamId64);

        if (target == null)
            throw new AppErrorException("ERR_NO_LOCAL_STEAM_ACCOUNT");

        var existing = _auth.CurrentSession;
        bool sameAccount = existing != null && existing.SteamId64 == target.SteamId64;

        _auth.SaveSession(new PersistedSteamSession
        {
            SteamId64 = target.SteamId64,
            AccountName = target.AccountName,
            PersonaName = target.PersonaName,
            AccessToken = sameAccount ? existing!.AccessToken : "",
            WebApiKey = sameAccount ? existing!.WebApiKey : "",
            AuthMode = sameAccount ? existing!.AuthMode : "local"
        });

        _cache.LoadForAccount(target.SteamId64);
        return await SyncLibraryAsync(hydrateRecent: true);
    }

    private async Task<AppBootstrapDto> LoginSteamWebAsync()
    {
        var (success, steamId64, accessToken, error) = await _showSteamLoginDialog();
        if (!success || string.IsNullOrWhiteSpace(steamId64) || string.IsNullOrWhiteSpace(accessToken))
        {
            throw new AppErrorException("ERR_LOGIN_CANCELLED", error);
        }

        var existing = _auth.CurrentSession;
        string preservedKey = existing != null && existing.SteamId64 == steamId64 ? existing.WebApiKey : "";

        _auth.SaveSession(new PersistedSteamSession
        {
            SteamId64 = steamId64,
            AccessToken = accessToken,
            WebApiKey = preservedKey,
            AuthMode = "steam_login"
        });

        _cache.LoadForAccount(steamId64);
        return await SyncLibraryAsync(hydrateRecent: true);
    }

    private async Task<AppBootstrapDto> LoginWithApiKeyAsync(string steamInput, string apiKey)
    {
        apiKey = (apiKey ?? "").Trim();
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new AppErrorException("ERR_MISSING_API_KEY");

        // Allow empty steamInput if we already have an active account
        string effectiveInput = !string.IsNullOrWhiteSpace(steamInput)
            ? steamInput
            : (_auth.CurrentSession?.SteamId64 ?? _localSteam.DetectLocalAccounts().FirstOrDefault()?.SteamId64 ?? "");

        if (string.IsNullOrWhiteSpace(effectiveInput))
            throw new AppErrorException("ERR_INVALID_STEAM_INPUT");

        var profile = await _api.ResolveProfileAsync(effectiveInput, apiKey);
        _auth.SaveSession(new PersistedSteamSession
        {
            SteamId64 = profile.SteamId64,
            PersonaName = profile.PersonaName,
            WebApiKey = apiKey,
            AuthMode = "api_key"
        });

        _cache.LoadForAccount(profile.SteamId64);
        _cache.UpdateProfile(profile);
        return await SyncLibraryAsync(hydrateRecent: true);
    }

    private async Task<AppBootstrapDto> LoginWithPublicIdAsync(string steamInput)
    {
        var profile = await _api.ResolveProfileAsync(steamInput);
        _auth.SaveSession(new PersistedSteamSession
        {
            SteamId64 = profile.SteamId64,
            PersonaName = profile.PersonaName,
            AuthMode = "public_id"
        });

        _cache.LoadForAccount(profile.SteamId64);
        _cache.UpdateProfile(profile);
        return await SyncLibraryAsync(hydrateRecent: true);
    }

    private object Logout()
    {
        _hydrationCts?.Cancel();
        _auth.Logout();
        return new { ok = true };
    }

    private async Task<AppBootstrapDto> SyncLibraryAsync(bool hydrateRecent)
    {
        var session = _auth.CurrentSession
            ?? throw new AppErrorException("ERR_NO_ACCOUNT");

        _cache.LoadForAccount(session.SteamId64);

        _emitEvent("syncProgress", new { stage = "local", code = "SYNC_LOCAL" });
        var installedTask = Task.Run(() => _localSteam.ScanInstalledGames());
        var localAccountsTask = Task.Run(() => _localSteam.DetectLocalAccounts());
        var profileTask = TryFetchProfileAsync(session);

        var installed = await installedTask;
        var localStatsTask = Task.Run(() => _localSteam.ScanLocalGameStats(session.SteamId64, installed));
        var publicRecentTask = _api.FetchPublicRecentGamesAsync(session.SteamId64);

        await Task.WhenAll(localStatsTask, publicRecentTask, profileTask, localAccountsTask);

        var mergedInput = new List<SteamGameSyncRecord>();
        mergedInput.AddRange(localStatsTask.Result);

        // Merge public recent games from profile HTML
        foreach (var rec in publicRecentTask.Result)
        {
            mergedInput.Add(rec);
        }

        // If user has Cloud Auth (Steam Login JWT or Steam Web API Key), fetch 100% of owned games + exact achievement progress!
        string? cloudWarning = null;
        if (_auth.HasCloudAuth)
        {
            try
            {
                var cloudGames = await _api.FetchCloudOwnedGamesWithProgressAsync(
                    session.SteamId64,
                    session.AccessToken,
                    session.WebApiKey,
                    msg => _emitEvent("syncProgress", new { stage = "cloud", code = msg }));

                mergedInput.AddRange(cloudGames);
            }
            catch (Exception ex)
            {
                cloudWarning = ex.Message;
                if (ex.Message.Contains("401") || ex.Message.Contains("403"))
                {
                    if (!string.IsNullOrWhiteSpace(session.AccessToken) && string.IsNullOrWhiteSpace(session.WebApiKey))
                    {
                        _auth.ClearCloudTokenKeepAccount();
                        session = _auth.CurrentSession ?? session;
                        cloudWarning = "ERR_CLOUD_TOKEN_EXPIRED";
                    }
                }
            }
        }

        // Update profile
        var profile = profileTask.Result;
        profile.AuthMode = session.AuthMode;
        profile.HasCloudAuth = _auth.HasCloudAuth;
        _cache.UpdateProfile(profile);

        // Merge all game progress & check 100% DLC regression alerts
        var mergeResult = _cache.MergeGames(mergedInput);

        // Batch-fetch official Simplified Chinese + English game names & localized covers for games missing Chinese titles!
        try
        {
            var docNow = _cache.Snapshot();
            var needTitles = docNow.Games
                .Where(g => string.IsNullOrWhiteSpace(g.NameZh) || string.IsNullOrWhiteSpace(g.NameEn) || g.NameEn.StartsWith("App "))
                .Take(1000)
                .Select(g => g.AppId)
                .ToList();

            if (needTitles.Count > 0)
            {
                _emitEvent("syncProgress", new { stage = "titles", code = "SYNC_TITLES", count = needTitles.Count });
                var storeInfo = await _api.BatchFetchLocalizedTitlesAsync(needTitles);
                _cache.ApplyLocalizedStoreInfo(storeInfo);
            }
        }
        catch { }

        var doc = _cache.Snapshot();

        if (mergeResult.NewlyLostCompletionTitles.Count > 0)
        {
            _emitEvent("lostCompletionAlert", new { titles = mergeResult.NewlyLostCompletionTitles });
        }

        if (hydrateRecent)
        {
            StartBackgroundRecentHydration(8);
        }

        return new AppBootstrapDto
        {
            AppVersion = CurrentAppVersion,
            Platform = _platform.Platform,
            SupportsLocalGames = _platform.SupportsLocalGames,
            IsConnected = true,
            HasCloudAuth = _auth.HasCloudAuth,
            AuthMode = session.AuthMode,
            AuthError = cloudWarning,
            SteamInstallPath = _platform.SupportsLocalGames ? _localSteam.GetSteamInstallPath() : "",
            Profile = profile,
            LastSyncUtc = doc.LastFullLibrarySyncUtc == DateTimeOffset.MinValue ? "" : doc.LastFullLibrarySyncUtc.ToString("O"),
            CachePath = _cache.CurrentCachePath,
            LocalAccounts = localAccountsTask.Result,
            Games = _cache.GetGameSummaries(),
            InstalledGames = installed
        };
    }

    private async Task<UserProfileCache> TryFetchProfileAsync(PersistedSteamSession session)
    {
        try
        {
            return await _api.ResolveProfileAsync(session.SteamId64, session.WebApiKey);
        }
        catch
        {
            var existing = _cache.Snapshot().Profile;
            return existing ?? new UserProfileCache
            {
                SteamId64 = session.SteamId64,
                PersonaName = string.IsNullOrWhiteSpace(session.PersonaName) ? session.SteamId64 : session.PersonaName,
                ProfileUrl = $"https://steamcommunity.com/profiles/{session.SteamId64}/",
                LastUpdatedUtc = DateTimeOffset.UtcNow
            };
        }
    }

    private async Task<object> GetGameAchievementsAsync(int appId, bool forceRefresh)
    {
        if (appId <= 0)
            throw new AppErrorException("ERR_INVALID_APPID");

        var session = _auth.CurrentSession
            ?? throw new AppErrorException("ERR_NO_ACCOUNT");

        var game = _cache.GetGame(appId);
        if (game == null)
        {
            // Installed game not yet in play history: use/fill preview cache without polluting play history stats!
            var cachedPreview = !forceRefresh ? _cache.GetPreviewAchievements(appId) : null;
            bool previewFromCache = cachedPreview != null;
            var localSchema = await Task.Run(() => _localSteam.ReadLocalAchievementsForApp(session.SteamId64, appId, out _));
            var previewList = cachedPreview ?? await _api.FetchGameAchievementsBilingualAsync(
                session.SteamId64, appId, localSchema, session.AccessToken, session.WebApiKey);

            if (!previewFromCache && previewList.Count > 0)
                _cache.SavePreviewAchievements(appId, previewList);

            return new
            {
                fromCache = previewFromCache,
                game = BuildPreviewSummary(appId, previewList),
                achievements = previewList
            };
        }

        bool fromCache = true;
        if (forceRefresh || game.NeedsAchievementsRefresh)
        {
            var localSchema = await Task.Run(() => _localSteam.ReadLocalAchievementsForApp(session.SteamId64, appId, out _));
            var fresh = await _api.FetchGameAchievementsBilingualAsync(
                session.SteamId64, appId, localSchema, session.AccessToken, session.WebApiKey);

            if (fresh.Count > 0)
            {
                game = _cache.UpdateGameAchievements(appId, fresh) ?? game;
                fromCache = false;
            }
        }

        return new
        {
            fromCache,
            game = LocalCacheService.ToSummaryDto(game),
            achievements = game.Achievements
        };
    }

    private async Task<object> TranslateGameAchievementsAsync(int appId)
    {
        if (appId <= 0)
            throw new AppErrorException("ERR_INVALID_APPID");

        var session = _auth.CurrentSession
            ?? throw new AppErrorException("ERR_NO_ACCOUNT");

        var game = _cache.GetGame(appId);
        if (game == null)
        {
            var previewList = _cache.GetPreviewAchievements(appId);
            if (previewList == null || previewList.Count == 0)
            {
                var localSchema = await Task.Run(() => _localSteam.ReadLocalAchievementsForApp(session.SteamId64, appId, out _));
                previewList = await _api.FetchGameAchievementsBilingualAsync(
                    session.SteamId64, appId, localSchema, session.AccessToken, session.WebApiKey);
            }

            int translatedPreview = await _api.MachineTranslateMissingChineseAsync(previewList, _translatorConfig.GetConfig());
            _cache.SavePreviewAchievements(appId, previewList);

            return new
            {
                translatedCount = translatedPreview,
                game = BuildPreviewSummary(appId, previewList),
                achievements = previewList
            };
        }

        if (game.Achievements.Count == 0)
        {
            var localSchema = await Task.Run(() => _localSteam.ReadLocalAchievementsForApp(session.SteamId64, appId, out _));
            var fresh = await _api.FetchGameAchievementsBilingualAsync(
                session.SteamId64, appId, localSchema, session.AccessToken, session.WebApiKey);
            game = _cache.UpdateGameAchievements(appId, fresh) ?? game;
        }

        int translated = await _api.MachineTranslateMissingChineseAsync(game.Achievements, _translatorConfig.GetConfig());
        _cache.SaveCurrent();

        return new
        {
            translatedCount = translated,
            game = LocalCacheService.ToSummaryDto(game),
            achievements = game.Achievements
        };
    }

    private static GameSummaryDto BuildPreviewSummary(int appId, List<CachedSteamAchievement> list)
    {
        int unlocked = list.Count(a => a.IsUnlocked);
        int total = list.Count;
        return new GameSummaryDto
        {
            AppId = appId,
            HeaderImage = LocalSteamService.BuildCdnHeaderUrl(appId),
            CurrentAchievements = unlocked,
            TotalAchievements = total,
            ProgressPercentage = total > 0 ? Math.Round((double)unlocked * 100.0 / total, 1) : 0,
            HasAchievements = total > 0,
            IsCompleted100 = total > 0 && unlocked >= total,
            HasCachedDetails = true
        };
    }

    private object ToggleWatchlist(int appId)
    {
        var updated = _cache.ToggleWatchlist(appId)
            ?? throw new AppErrorException("ERR_GAME_NOT_FOUND");
        return LocalCacheService.ToSummaryDto(updated);
    }

    private object ToggleIgnore(int appId)
    {
        var updated = _cache.ToggleIgnored(appId)
            ?? throw new AppErrorException("ERR_GAME_NOT_FOUND");
        return LocalCacheService.ToSummaryDto(updated);
    }

    private object MarkPreviouslyCompleted(int appId)
    {
        var updated = _cache.MarkAsPreviouslyCompleted(appId)
            ?? throw new AppErrorException("ERR_GAME_NOT_FOUND");
        return LocalCacheService.ToSummaryDto(updated);
    }

    private async Task<object> HydrateMissingStatsGamesAsync()
    {
        var session = _auth.CurrentSession ?? throw new AppErrorException("ERR_NO_ACCOUNT");
        var doc = _cache.Snapshot();
        var targets = doc.Games
            .Where(g => !g.IsIgnored && g.HasAchievements && g.TotalAchievements > 0 && g.CurrentAchievements > 0 && g.Achievements.Count == 0)
            .OrderByDescending(g => g.IsCompleted100)
            .ThenByDescending(g => g.LastTimePlayedUtc)
            .Take(30)
            .ToList();

        if (targets.Count == 0)
            return new { hydratedCount = 0, stats = _cache.BuildStatsOverview() };

        int done = 0;
        using var gate = new SemaphoreSlim(4, 4);
        var tasks = targets.Select(async game =>
        {
            await gate.WaitAsync();
            try
            {
                var localSchema = _localSteam.ReadLocalAchievementsForApp(session.SteamId64, game.AppId, out _);
                var fresh = await _api.FetchGameAchievementsBilingualAsync(
                    session.SteamId64, game.AppId, localSchema, session.AccessToken, session.WebApiKey);
                if (fresh.Count > 0)
                {
                    var updated = _cache.UpdateGameAchievements(game.AppId, fresh);
                    if (updated != null)
                    {
                        Interlocked.Increment(ref done);
                        _emitEvent("gameUpdated", LocalCacheService.ToSummaryDto(updated));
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
        return new { hydratedCount = done, stats = _cache.BuildStatsOverview() };
    }

    private object SaveRecapImage(string fileName, string dataUrl)
    {
        if (string.IsNullOrWhiteSpace(dataUrl))
            throw new AppErrorException("ERR_UNKNOWN_ACTION", "empty image");

        int comma = dataUrl.IndexOf(',');
        string base64 = comma >= 0 ? dataUrl.Substring(comma + 1) : dataUrl;
        byte[] bytes = Convert.FromBase64String(base64);

        var exportsDir = Path.Combine(_appDataDir, "exports");
        Directory.CreateDirectory(exportsDir);
        string safeName = string.IsNullOrWhiteSpace(fileName)
            ? $"Steam_Year_Recap_{DateTime.Now:yyyyMMdd_HHmmss}.png"
            : new string(fileName.Where(c => !Path.GetInvalidFileNameChars().Contains(c)).ToArray());
        if (!safeName.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            safeName += ".png";

        var fullPath = Path.Combine(exportsDir, safeName);
        File.WriteAllBytes(fullPath, bytes);

        RevealOrShareExportedFile(fullPath);

        return new { filePath = fullPath, fileName = safeName };
    }

    private object ExportReport(string format)
    {
        bool isCsv = string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase);
        var content = _cache.ExportLibraryReport(isCsv ? "csv" : "md");
        var exportsDir = Path.Combine(_appDataDir, "exports");
        Directory.CreateDirectory(exportsDir);
        var fileName = $"steam_achievements_{DateTime.Now:yyyyMMdd_HHmmss}.{(isCsv ? "csv" : "md")}";
        var fullPath = Path.Combine(exportsDir, fileName);
        File.WriteAllText(fullPath, content, System.Text.Encoding.UTF8);

        RevealOrShareExportedFile(fullPath);

        return new { filePath = fullPath, fileName, content };
    }

    private void RevealOrShareExportedFile(string fullPath)
    {
        try
        {
            if (_platform.RevealOrShareFile != null)
            {
                _platform.RevealOrShareFile(fullPath);
                return;
            }
#if WINDOWS
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{fullPath}\"",
                UseShellExecute = true
            });
#endif
        }
        catch { }
    }

    private async Task<object> HydrateRecentGamesAsync(int count)
    {
        var hydrated = await RunHydrationAsync(Math.Clamp(count, 1, 30), CancellationToken.None);
        return new
        {
            hydratedCount = hydrated,
            games = _cache.GetGameSummaries()
        };
    }

    private void StartBackgroundRecentHydration(int count)
    {
        _hydrationCts?.Cancel();
        var cts = new CancellationTokenSource();
        _hydrationCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await RunHydrationAsync(count, cts.Token);
            }
            catch { }
        });
    }

    private async Task<int> RunHydrationAsync(int count, CancellationToken ct)
    {
        var session = _auth.CurrentSession;
        if (session == null || string.IsNullOrWhiteSpace(session.SteamId64)) return 0;

        var doc = _cache.Snapshot();
        var targets = doc.Games
            .Where(g => !g.IsIgnored && g.HasAchievements && (g.NeedsAchievementsRefresh || !g.HasRarityLoaded))
            .Take(count)
            .ToList();

        if (targets.Count == 0) return 0;

        int done = 0;
        using var gate = new SemaphoreSlim(3, 3);
        var tasks = targets.Select(async game =>
        {
            await gate.WaitAsync(ct);
            try
            {
                ct.ThrowIfCancellationRequested();
                var localSchema = _localSteam.ReadLocalAchievementsForApp(session.SteamId64, game.AppId, out _);
                var fresh = await _api.FetchGameAchievementsBilingualAsync(
                    session.SteamId64, game.AppId, localSchema, session.AccessToken, session.WebApiKey, ct);
                if (fresh.Count > 0)
                {
                    var updated = _cache.UpdateGameAchievements(game.AppId, fresh);
                    if (updated != null)
                    {
                        Interlocked.Increment(ref done);
                        _emitEvent("gameUpdated", LocalCacheService.ToSummaryDto(updated));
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
        return done;
    }

    private static object LaunchLocalGame(int appId)
    {
        LocalSteamService.LaunchSteamGame(appId);
        return new { ok = true };
    }

    private static object UninstallLocalGame(int appId)
    {
        LocalSteamService.UninstallSteamGame(appId);
        return new { ok = true };
    }

    private static object OpenInstallFolder(string installPath)
    {
        LocalSteamService.OpenInstallFolder(installPath);
        return new { ok = true };
    }

    private object OpenExternalUrl(string url)
    {
        if (_platform.OpenExternalUrl != null)
        {
            _platform.OpenExternalUrl(url);
            return new { ok = true };
        }
#if WINDOWS
        MainWindow.OpenExternalUrl(url);
#endif
        return new { ok = true };
    }

    private object OpenCacheFolder()
    {
        Directory.CreateDirectory(_appDataDir);
        if (_platform.OpenFolder != null)
        {
            _platform.OpenFolder(_appDataDir);
            return new { ok = true };
        }
#if WINDOWS
        Process.Start(new ProcessStartInfo
        {
            FileName = _appDataDir,
            UseShellExecute = true
        });
#endif
        return new { ok = true };
    }

    private object ClearCache()
    {
        _cache.ClearCurrentCache();
        return new { ok = true };
    }

    private static string GetStringArg(JsonElement? payload, string name)
    {
        if (payload == null || payload.Value.ValueKind != JsonValueKind.Object) return "";
        return payload.Value.TryGetProperty(name, out var el) ? el.GetString() ?? "" : "";
    }

    private static bool GetBoolArg(JsonElement? payload, string name, bool fallback)
    {
        if (payload == null || payload.Value.ValueKind != JsonValueKind.Object) return fallback;
        if (!payload.Value.TryGetProperty(name, out var el)) return fallback;
        return el.ValueKind == JsonValueKind.True || (el.ValueKind != JsonValueKind.False && fallback);
    }

    private static int GetIntArg(JsonElement? payload, string name, int fallback)
    {
        if (payload == null || payload.Value.ValueKind != JsonValueKind.Object) return fallback;
        if (!payload.Value.TryGetProperty(name, out var el)) return fallback;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v)) return v;
        if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out int sv)) return sv;
        return fallback;
    }
}
