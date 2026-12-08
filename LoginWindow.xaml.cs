using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using SteamAchievementHunter.Services;

namespace SteamAchievementHunter;

public partial class LoginWindow : Window
{
    private readonly string _userDataDir;
    private readonly DispatcherTimer _cookiePollTimer;
    private bool _captured;

    public bool LoginSucceeded { get; private set; }
    public string? SteamId64 { get; private set; }
    public string? AccessToken { get; private set; }
    public string? ErrorMessage { get; private set; }

    public LoginWindow(string userDataDir, bool isDarkTheme)
    {
        InitializeComponent();
        _userDataDir = userDataDir;
        WindowThemeHelper.ApplyTitleBarTheme(this, isDarkTheme);

        _cookiePollTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(900)
        };
        _cookiePollTimer.Tick += async (_, _) => await TryCaptureSteamCookieAsync();

        Loaded += OnLoaded;
        Closed += (_, _) => _cookiePollTimer.Stop();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_userDataDir);
            var env = await CoreWebView2Environment.CreateAsync(null, _userDataDir);
            await LoginWebView.EnsureCoreWebView2Async(env);

            var core = LoginWebView.CoreWebView2;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDevToolsEnabled = false;

            // Clear stale steamLoginSecure cookie so the user can sign in cleanly / switch accounts
            try
            {
                var oldCookies = await core.CookieManager.GetCookiesAsync("https://steamcommunity.com");
                foreach (var c in oldCookies)
                {
                    if (string.Equals(c.Name, "steamLoginSecure", StringComparison.OrdinalIgnoreCase))
                        core.CookieManager.DeleteCookie(c);
                }
            }
            catch { }

            core.NavigationCompleted += async (_, _) => await TryCaptureSteamCookieAsync();
            core.SourceChanged += async (_, _) => await TryCaptureSteamCookieAsync();

            _cookiePollTimer.Start();
            core.Navigate("https://steamcommunity.com/login/home/?goto=");
        }
        catch (Exception ex)
        {
            ErrorMessage = $"无法打开 Steam 登录窗口：{ex.Message}";
            Close();
        }
    }

    private async Task TryCaptureSteamCookieAsync()
    {
        if (_captured || LoginWebView.CoreWebView2 == null) return;
        try
        {
            var cookies = await LoginWebView.CoreWebView2.CookieManager.GetCookiesAsync("https://steamcommunity.com");
            var secure = cookies.FirstOrDefault(c =>
                string.Equals(c.Name, "steamLoginSecure", StringComparison.OrdinalIgnoreCase));

            if (secure != null && !string.IsNullOrWhiteSpace(secure.Value))
            {
                var parsed = SteamAuthService.ParseSteamLoginSecureCookie(secure.Value);
                if (parsed.HasValue)
                {
                    _captured = true;
                    _cookiePollTimer.Stop();
                    SteamId64 = parsed.Value.SteamId64;
                    AccessToken = parsed.Value.AccessToken;
                    LoginSucceeded = true;
                    StatusText.Text = "登录成功！正在返回并同步游戏库...";
                    Close();
                }
            }
        }
        catch { }
    }
}
