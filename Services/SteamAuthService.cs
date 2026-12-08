using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SteamAchievementHunter.Models;

namespace SteamAchievementHunter.Services;

/// <summary>
/// Persists the active Steam session (local auto-detected account, WebView2 Steam Login JWT access_token,
/// or optional Steam Web API Key) encrypted locally using Windows DPAPI (CurrentUser scope).
/// </summary>
public sealed class SteamAuthService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _sessionPath;
    private readonly object _lock = new();
    private PersistedSteamSession? _session;

    public SteamAuthService(string appDataDir)
    {
        Directory.CreateDirectory(appDataDir);
        _sessionPath = Path.Combine(appDataDir, "steam_session.dat");
        _session = LoadSession();
    }

    public PersistedSteamSession? CurrentSession
    {
        get { lock (_lock) return _session; }
    }

    public bool HasCloudAuth
    {
        get
        {
            lock (_lock)
            {
                return _session != null &&
                       (!string.IsNullOrWhiteSpace(_session.AccessToken) ||
                        !string.IsNullOrWhiteSpace(_session.WebApiKey));
            }
        }
    }

    public PersistedSteamSession SaveSession(PersistedSteamSession session)
    {
        session.SavedUtc = DateTimeOffset.UtcNow;
        lock (_lock)
        {
            _session = session;
            PersistUnlocked(session);
            return session;
        }
    }

    public void Logout()
    {
        lock (_lock)
        {
            _session = null;
            try
            {
                if (File.Exists(_sessionPath))
                    File.Delete(_sessionPath);
            }
            catch { }
        }
    }

    public void ClearCloudTokenKeepAccount()
    {
        lock (_lock)
        {
            if (_session == null) return;
            _session.AccessToken = "";
            _session.WebApiKey = "";
            _session.AuthMode = "local";
            PersistUnlocked(_session);
        }
    }

    /// <summary>
    /// Extracts SteamID64 and JWT access_token from Steam's steamLoginSecure cookie value
    /// (format: "{steamId64}%7C%7C{jwt}" or "{steamId64}||{jwt}").
    /// </summary>
    public static (string SteamId64, string AccessToken)? ParseSteamLoginSecureCookie(string rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue)) return null;
        string decoded;
        try
        {
            decoded = Uri.UnescapeDataString(rawValue.Trim());
        }
        catch
        {
            decoded = rawValue.Trim();
        }

        int sep = decoded.IndexOf("||", StringComparison.Ordinal);
        if (sep <= 0) return null;

        string sid = decoded.Substring(0, sep).Trim();
        string token = decoded.Substring(sep + 2).Trim();
        if (sid.Length == 17 && sid.All(char.IsDigit) && token.Length > 20)
        {
            return (sid, token);
        }
        return null;
    }

    private PersistedSteamSession? LoadSession()
    {
        try
        {
            if (!File.Exists(_sessionPath)) return null;
            var encrypted = File.ReadAllBytes(_sessionPath);
            var plain = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            var json = Encoding.UTF8.GetString(plain);
            return JsonSerializer.Deserialize<PersistedSteamSession>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private void PersistUnlocked(PersistedSteamSession session)
    {
        try
        {
            var json = JsonSerializer.Serialize(session, JsonOptions);
            var plain = Encoding.UTF8.GetBytes(json);
            var encrypted = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
            var tmp = _sessionPath + ".tmp";
            File.WriteAllBytes(tmp, encrypted);
            File.Move(tmp, _sessionPath, overwrite: true);
        }
        catch { }
    }
}
