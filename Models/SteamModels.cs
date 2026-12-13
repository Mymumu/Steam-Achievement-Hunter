using System.Text.Json;

namespace SteamAchievementHunter.Models;

public sealed class AppErrorException : Exception
{
    public string ErrorCode { get; }
    public string? Detail { get; }

    public AppErrorException(string errorCode, string? detail = null)
        : base(string.IsNullOrWhiteSpace(detail) ? errorCode : $"{errorCode}: {detail}")
    {
        ErrorCode = errorCode;
        Detail = detail;
    }
}

public sealed class BridgeRequest
{
    public string? Id { get; set; }
    public string Action { get; set; } = "";
    public JsonElement? Payload { get; set; }
}

public sealed class BridgeResponse
{
    public string Type { get; set; } = "response";
    public string? Id { get; set; }
    public string? Event { get; set; }
    public bool Ok { get; set; }
    public object? Data { get; set; }
    public string? Error { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorDetail { get; set; }
}

public sealed class PersistedSteamSession
{
    public string SteamId64 { get; set; } = "";
    public string AccountName { get; set; } = "";
    public string PersonaName { get; set; } = "";
    public string AccessToken { get; set; } = "";
    public string WebApiKey { get; set; } = "";
    public string AuthMode { get; set; } = "local";
    public DateTimeOffset SavedUtc { get; set; } = DateTimeOffset.MinValue;
}

public sealed class TranslatorConfig
{
    /// <summary>
    /// "free_auto" (Google GTX + MyMemory), "deepl" (DeepL Free/Pro), or "openai_compat" (OpenAI / DeepSeek / Ollama).
    /// </summary>
    public string Provider { get; set; } = "free_auto";
    public string ApiKey { get; set; } = "";
    public string BaseUrl { get; set; } = "https://api.openai.com/v1";
    public string Model { get; set; } = "gpt-4o-mini";
    public string TargetLang { get; set; } = "zh-CN";
}

public sealed class TranslatorConfigDto
{
    public string Provider { get; set; } = "free_auto";
    public bool HasApiKey { get; set; }
    public string ApiKeyPreview { get; set; } = "";
    public string BaseUrl { get; set; } = "https://api.openai.com/v1";
    public string Model { get; set; } = "gpt-4o-mini";
    public string TargetLang { get; set; } = "zh-CN";
}

public sealed class LocalSteamAccountDto
{
    public string SteamId64 { get; set; } = "";
    public uint SteamId32 { get; set; }
    public string AccountName { get; set; } = "";
    public string PersonaName { get; set; } = "";
    public bool IsAutoLogin { get; set; }
    public bool IsActiveProcess { get; set; }
    public string LastLoginUtc { get; set; } = "";
}

public sealed class UserProfileCache
{
    public string SteamId64 { get; set; } = "";
    public string PersonaName { get; set; } = "";
    public string AvatarUrl { get; set; } = "";
    public string ProfileUrl { get; set; } = "";
    public string PrivacyState { get; set; } = "";
    public string OnlineState { get; set; } = "";
    public string AuthMode { get; set; } = "local";
    public bool HasCloudAuth { get; set; }
    public DateTimeOffset LastUpdatedUtc { get; set; } = DateTimeOffset.MinValue;
}

public sealed class CachedSteamGame
{
    public int AppId { get; set; }
    public string NameEn { get; set; } = "";
    public string NameZh { get; set; } = "";
    public string HeaderImage { get; set; } = "";
    public DateTimeOffset LastTimePlayedUtc { get; set; } = DateTimeOffset.MinValue;

    public int CurrentAchievements { get; set; }
    public int TotalAchievements { get; set; }
    public double ProgressPercentage { get; set; }
    public int? MinutesPlayed { get; set; }
    public int? MinutesPlayed2Weeks { get; set; }
    public bool HasSteamAchievementsFeature { get; set; }

    // Steam "Profile Features Limited" status (true = does not count toward Steam profile Perfect Games)
    public bool IsProfileLimited { get; set; }

    // User Ignore / Hide list (excluded from library stats, In Progress, Perfect counts)
    public bool IsIgnored { get; set; }

    // Historical 100% completion tracking to catch DLC / newly added achievements!
    public bool EverCompleted100 { get; set; }
    public int PeakCompletedAchievements { get; set; }
    public DateTimeOffset? FirstCompleted100Utc { get; set; }
    public bool LostCompletionAlert { get; set; }
    public bool WatchlistPinned { get; set; }
    public int NewAchievementsAddedSince100 { get; set; }

    // Achievement detail cache state
    public DateTimeOffset AchievementsSyncedUtc { get; set; } = DateTimeOffset.MinValue;
    public int AchievementsCacheCurrentCount { get; set; } = -1;
    public int AchievementsCacheTotalCount { get; set; } = -1;
    public bool HasRarityLoaded { get; set; }
    public List<CachedSteamAchievement> Achievements { get; set; } = new();

    public bool HasAchievements => TotalAchievements > 0 || CurrentAchievements > 0 || HasSteamAchievementsFeature;

    public bool IsCompleted100 =>
        TotalAchievements > 0 && CurrentAchievements >= TotalAchievements;

    public bool NeedsAchievementsRefresh =>
        Achievements.Count == 0 ||
        AchievementsCacheCurrentCount != CurrentAchievements ||
        AchievementsCacheTotalCount != TotalAchievements ||
        !HasRarityLoaded;
}

public sealed class CachedSteamAchievement
{
    public string ApiName { get; set; } = "";
    public string NameEn { get; set; } = "";
    public string DescriptionEn { get; set; } = "";
    public string NameZh { get; set; } = "";
    public string DescriptionZh { get; set; } = "";
    public bool HasOfficialZh { get; set; }
    public bool IsMachineTranslatedZh { get; set; }

    public bool IsUnlocked { get; set; }
    public DateTimeOffset? TimeUnlockedUtc { get; set; }
    public bool IsSecret { get; set; }
    public double RarityPercentage { get; set; }
    public string IconUrl { get; set; } = "";
    public string IconGrayUrl { get; set; } = "";
}

public sealed class LocalCacheDocument
{
    public int SchemaVersion { get; set; } = 1;
    public string SteamId64 { get; set; } = "";
    public UserProfileCache? Profile { get; set; }
    public DateTimeOffset LastFullLibrarySyncUtc { get; set; } = DateTimeOffset.MinValue;
    public List<CachedSteamGame> Games { get; set; } = new();
    public Dictionary<int, List<CachedSteamAchievement>> PreviewAchievements { get; set; } = new();
}

public sealed class GameSummaryDto
{
    public int AppId { get; set; }
    public string NameEn { get; set; } = "";
    public string NameZh { get; set; } = "";
    public string HeaderImage { get; set; } = "";
    public string LastTimePlayedUtc { get; set; } = "";
    public int CurrentAchievements { get; set; }
    public int TotalAchievements { get; set; }
    public double ProgressPercentage { get; set; }
    public int? MinutesPlayed { get; set; }
    public int? MinutesPlayed2Weeks { get; set; }
    public bool HasAchievements { get; set; }
    public bool IsCompleted100 { get; set; }
    public bool EverCompleted100 { get; set; }
    public bool LostCompletionAlert { get; set; }
    public bool WatchlistPinned { get; set; }
    public bool IsIgnored { get; set; }
    public bool IsProfileLimited { get; set; }
    public int NewAchievementsAddedSince100 { get; set; }
    public bool HasCachedDetails { get; set; }
    public string AchievementsSyncedUtc { get; set; } = "";
}

public sealed class LocalInstalledSteamGameDto
{
    public int AppId { get; set; }
    public string DisplayName { get; set; } = "";
    public string InstallDir { get; set; } = "";
    public string InstallPath { get; set; } = "";
    public string DriveLetter { get; set; } = "";
    public long SizeOnDiskBytes { get; set; }
    public string LastPlayedUtc { get; set; } = "";
    public string LocalCoverUrl { get; set; } = "";
}

public sealed class AppBootstrapDto
{
    public string AppVersion { get; set; } = "1.2.0";
    public string Platform { get; set; } = "windows";
    public bool SupportsLocalGames { get; set; } = true;
    public bool IsConnected { get; set; }
    public bool HasCloudAuth { get; set; }
    public string AuthMode { get; set; } = "local";
    public string? AuthError { get; set; }
    public string SteamInstallPath { get; set; } = "";
    public UserProfileCache? Profile { get; set; }
    public string LastSyncUtc { get; set; } = "";
    public string CachePath { get; set; } = "";
    public List<LocalSteamAccountDto> LocalAccounts { get; set; } = new();
    public List<GameSummaryDto> Games { get; set; } = new();
    public List<LocalInstalledSteamGameDto> InstalledGames { get; set; } = new();
}

public sealed class SteamGameSyncRecord
{
    public int AppId { get; set; }
    public string NameEn { get; set; } = "";
    public string NameZh { get; set; } = "";
    public string HeaderImage { get; set; } = "";
    public DateTimeOffset LastTimePlayedUtc { get; set; } = DateTimeOffset.MinValue;
    public int? MinutesPlayed { get; set; }
    public int? MinutesPlayed2Weeks { get; set; }
    public int? CurrentAchievements { get; set; }
    public int? TotalAchievements { get; set; }
    public bool? HasSteamAchievementsFeature { get; set; }
    public bool? IsProfileLimited { get; set; }
    public List<CachedSteamAchievement>? LocalAchievements { get; set; }
}

public sealed class TimelineAchievementDto
{
    public int AppId { get; set; }
    public string GameNameEn { get; set; } = "";
    public string GameNameZh { get; set; } = "";
    public string GameHeaderImage { get; set; } = "";
    public string ApiName { get; set; } = "";
    public string AchNameEn { get; set; } = "";
    public string AchNameZh { get; set; } = "";
    public string AchDescEn { get; set; } = "";
    public string AchDescZh { get; set; } = "";
    public string IconUrl { get; set; } = "";
    public double RarityPercentage { get; set; }
    public string TimeUnlockedUtc { get; set; } = "";
}

public sealed class MonthlyActivityDto
{
    public string MonthKey { get; set; } = ""; // YYYY-MM
    public int Count { get; set; }
}

public sealed class CompletedGameStatDto
{
    public int AppId { get; set; }
    public string NameEn { get; set; } = "";
    public string NameZh { get; set; } = "";
    public string HeaderImage { get; set; } = "";
    public int TotalAchievements { get; set; }
    public int? MinutesPlayed { get; set; }
    public string CompletedAtUtc { get; set; } = "";
    public bool IsExactTimestamp { get; set; }
    public bool IsProfileLimited { get; set; }
}

public sealed class TopPlayedGameDto
{
    public int AppId { get; set; }
    public string NameEn { get; set; } = "";
    public string NameZh { get; set; } = "";
    public string HeaderImage { get; set; } = "";
    public int MinutesPlayed { get; set; }
    public int CurrentAchievements { get; set; }
    public int TotalAchievements { get; set; }
    public double ProgressPercentage { get; set; }
    public bool IsCompleted100 { get; set; }
}

public sealed class YearlyTopGameDto
{
    public int AppId { get; set; }
    public string NameEn { get; set; } = "";
    public string NameZh { get; set; } = "";
    public string HeaderImage { get; set; } = "";
    public int AchievementsInYear { get; set; }
    public bool IsCompleted100 { get; set; }
}

public sealed class YearlyRecapDto
{
    public int Year { get; set; }
    public int AchievementsUnlocked { get; set; }
    public int PerfectCompleted { get; set; }
    public int GamesPlayedCount { get; set; }
    public long EstimatedMinutesPlayed { get; set; }
    public int BusiestMonth { get; set; }
    public int BusiestMonthCount { get; set; }
    public int LongestStreakDays { get; set; }
    public int[] MonthlyCounts { get; set; } = new int[12];
    public TimelineAchievementDto? RarestUnlock { get; set; }
    public YearlyTopGameDto? TopAchievementsGame { get; set; }
    public List<TopPlayedGameDto> TopPlayedGames { get; set; } = new();
    public List<CompletedGameStatDto> CompletedGames { get; set; } = new();
}

public sealed class StatsOverviewDto
{
    public int TotalGames { get; set; }
    public int GamesWithAchievements { get; set; }
    public int PerfectGames { get; set; }
    public int EligiblePerfectGames { get; set; }
    public int ProfileLimitedPerfectGames { get; set; }
    public int NextPerfectMilestone { get; set; }
    public int InProgressGames { get; set; }
    public int IgnoredGames { get; set; }
    public int TotalUnlockedAchievements { get; set; }
    public int TotalMinutesPlayed { get; set; }
    public double AvgCompletionRate { get; set; }
    public int CachedDetailGamesCount { get; set; }
    public int UncachedPlayedGamesCount { get; set; }
    public List<TimelineAchievementDto> RecentUnlocks { get; set; } = new();
    public List<TimelineAchievementDto> RarestUnlocks { get; set; } = new();
    public List<CompletedGameStatDto> CompletedTimeline { get; set; } = new();
    public List<TopPlayedGameDto> TopPlayedAllTime { get; set; } = new();
    public List<MonthlyActivityDto> MonthlyActivity { get; set; } = new();
    public List<YearlyRecapDto> YearlyRecaps { get; set; } = new();
}
