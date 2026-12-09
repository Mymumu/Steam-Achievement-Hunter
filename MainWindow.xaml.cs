using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using SteamAchievementHunter.Models;
using SteamAchievementHunter.Services;

namespace SteamAchievementHunter;

public partial class MainWindow : Window
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly LocalSteamService _localSteam;
    private readonly LocaleService _locales;
    private readonly AppController _controller;
    private readonly string _appDataDir;
    private readonly string _webViewDataDir;
    private readonly string _uiAssetsDir;
    private readonly string _themePrefPath;
    private bool _isDarkTheme = true;

    public MainWindow()
    {
        InitializeComponent();

        _appDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SteamAchievementHunter");
        _webViewDataDir = Path.Combine(_appDataDir, "WebView2");
        _uiAssetsDir = Path.Combine(_appDataDir, "ui");
        _themePrefPath = Path.Combine(_appDataDir, "theme.txt");

        _isDarkTheme = LoadIsDarkPreference();
        ApplyNativeTheme(_isDarkTheme);

        _localSteam = new LocalSteamService();
        _locales = new LocaleService(_appDataDir, _uiAssetsDir);
        _controller = new AppController(_appDataDir, _localSteam, ShowSteamLoginAsync, EmitEventToUi);
        Loaded += OnLoaded;
    }

    private bool LoadIsDarkPreference()
    {
        try
        {
            if (File.Exists(_themePrefPath))
            {
                var val = File.ReadAllText(_themePrefPath).Trim();
                return !string.Equals(val, "light", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch { }
        return true;
    }

    private void ApplyNativeTheme(bool isDark)
    {
        _isDarkTheme = isDark;
        WindowThemeHelper.ApplyTitleBarTheme(this, isDark);
        var bgHex = isDark ? "#0B121B" : "#F2F6FA";
        var conv = new System.Windows.Media.BrushConverter();
        var brush = (System.Windows.Media.Brush)conv.ConvertFromString(bgHex)!;
        Background = brush;
        RootGrid.Background = brush;
        SplashOverlay.Background = brush;
        SplashIconRing.Background = (System.Windows.Media.Brush)conv.ConvertFromString(isDark ? "#132438" : "#E5F1FC")!;
        SplashIconRing.BorderBrush = (System.Windows.Media.Brush)conv.ConvertFromString(isDark ? "#255480" : "#9ECAEF")!;
        SplashTitle.Foreground = (System.Windows.Media.Brush)conv.ConvertFromString(isDark ? "#E6F1FB" : "#101E2C")!;
        SplashSubtitle.Foreground = (System.Windows.Media.Brush)conv.ConvertFromString(isDark ? "#6C8AA8" : "#56728E")!;
        SplashProgress.Background = (System.Windows.Media.Brush)conv.ConvertFromString(isDark ? "#172738" : "#D8E6F2")!;
        SplashStatus.Foreground = (System.Windows.Media.Brush)conv.ConvertFromString(isDark ? "#7D98B3" : "#4E6882")!;
        WebView.DefaultBackgroundColor = isDark
            ? System.Drawing.Color.FromArgb(255, 11, 18, 27)
            : System.Drawing.Color.FromArgb(255, 242, 246, 250);
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            SplashStatus.Text = "正在准备本地界面资源...";
            ExtractEmbeddedUiAssets();

            SplashStatus.Text = "正在初始化 WebView2...";
            Directory.CreateDirectory(_webViewDataDir);
            CoreWebView2Environment env;
            try
            {
                env = await CoreWebView2Environment.CreateAsync(null, _webViewDataDir);
                await WebView.EnsureCoreWebView2Async(env);
            }
            catch (Exception wvEx) when (
                wvEx.HResult == unchecked((int)0x800700AA) ||
                wvEx.Message.Contains("0x800700AA", StringComparison.OrdinalIgnoreCase) ||
                wvEx.Message.Contains("in use", StringComparison.OrdinalIgnoreCase))
            {
                var fallbackDir = Path.Combine(_appDataDir, $"WebView2_s{Environment.ProcessId}");
                Directory.CreateDirectory(fallbackDir);
                env = await CoreWebView2Environment.CreateAsync(null, fallbackDir);
                await WebView.EnsureCoreWebView2Async(env);
            }

            var core = WebView.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = true;
            core.Settings.AreDevToolsEnabled = true;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;

            core.SetVirtualHostNameToFolderMapping(
                "app.local",
                _uiAssetsDir,
                CoreWebView2HostResourceAccessKind.Allow);

            // Map Steam's local librarycache folder directly for instant zero-copy cover images!
            var steamLibCache = _localSteam.GetLibraryCachePath();
            if (!string.IsNullOrEmpty(steamLibCache) && Directory.Exists(steamLibCache))
            {
                core.SetVirtualHostNameToFolderMapping(
                    "steamcache.local",
                    steamLibCache,
                    CoreWebView2HostResourceAccessKind.Allow);
            }

            core.WebMessageReceived += OnWebMessageReceived;
            core.NewWindowRequested += (_, args) =>
            {
                if (!string.IsNullOrWhiteSpace(args.Uri))
                {
                    args.Handled = true;
                    OpenExternalUrl(args.Uri);
                }
            };
            core.NavigationCompleted += (_, _) =>
            {
                WebView.Visibility = Visibility.Visible;
                SplashOverlay.Visibility = Visibility.Collapsed;
            };

            core.Navigate("https://app.local/index.html");
        }
        catch (Exception ex)
        {
            SplashStatus.Text = $"启动失败: {ex.Message}";
            MessageBox.Show(
                $"无法启动 WebView2 界面组件，请确认系统已安装 Microsoft Edge WebView2 Runtime。\n\n详细信息: {ex.Message}",
                "Steam 成就猎人 - 启动错误",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void ExtractEmbeddedUiAssets()
    {
        Directory.CreateDirectory(_uiAssetsDir);
        var assembly = Assembly.GetExecutingAssembly();
        var map = new (string resourceName, string fileName)[]
        {
            ("wwwroot.index.html", "index.html"),
            ("wwwroot.styles.css", "styles.css"),
            ("wwwroot.i18n.js", "i18n.js"),
            ("wwwroot.app.js", "app.js"),
            ("wwwroot.app-icon.png", "app-icon.png"),
        };

        foreach (var (res, file) in map)
        {
            using var stream = assembly.GetManifestResourceStream(res);
            if (stream == null) continue;
            var target = Path.Combine(_uiAssetsDir, file);
            using var fs = File.Create(target);
            stream.CopyTo(fs);
        }

        _locales.ExtractBuiltInLocales();
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        var raw = e.WebMessageAsJson;
        _ = Task.Run(() => ProcessWebMessageAsync(raw));
    }

    private async Task ProcessWebMessageAsync(string raw)
    {
        string? requestId = null;
        try
        {
            var request = JsonSerializer.Deserialize<BridgeRequest>(raw, JsonOptions);
            if (request == null || string.IsNullOrWhiteSpace(request.Action))
                return;

            requestId = request.Id;
            object? data;
            if (string.Equals(request.Action, "setTheme", StringComparison.OrdinalIgnoreCase))
            {
                string theme = request.Payload.HasValue && request.Payload.Value.TryGetProperty("theme", out var tEl)
                    ? tEl.GetString() ?? "dark"
                    : "dark";
                bool isDark = !string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase);
                try
                {
                    Directory.CreateDirectory(_appDataDir);
                    File.WriteAllText(_themePrefPath, isDark ? "dark" : "light");
                }
                catch { }
                _ = Dispatcher.BeginInvoke(() => ApplyNativeTheme(isDark));
                data = new { theme = isDark ? "dark" : "light" };
            }
            else if (string.Equals(request.Action, "listLocales", StringComparison.OrdinalIgnoreCase))
            {
                data = new
                {
                    activeCode = _locales.GetSavedLocaleCode(),
                    customDir = _locales.CustomLocalesDir,
                    locales = _locales.ListAvailableLocales()
                };
            }
            else if (string.Equals(request.Action, "getLocale", StringComparison.OrdinalIgnoreCase))
            {
                string code = request.Payload.HasValue && request.Payload.Value.TryGetProperty("code", out var cEl)
                    ? cEl.GetString() ?? "zh-CN"
                    : "zh-CN";
                data = new
                {
                    code,
                    strings = _locales.LoadLocaleStrings(code)
                };
            }
            else if (string.Equals(request.Action, "setLocale", StringComparison.OrdinalIgnoreCase))
            {
                string code = request.Payload.HasValue && request.Payload.Value.TryGetProperty("code", out var cEl)
                    ? cEl.GetString() ?? "zh-CN"
                    : "zh-CN";
                string title = request.Payload.HasValue && request.Payload.Value.TryGetProperty("appTitle", out var tEl)
                    ? tEl.GetString() ?? "Steam Achievement Hunter"
                    : "Steam Achievement Hunter";
                _locales.SaveLocaleCode(code);
                _ = Dispatcher.BeginInvoke(() =>
                {
                    Title = title;
                    SplashTitle.Text = title;
                });
                data = new { code };
            }
            else if (string.Equals(request.Action, "openLocalesFolder", StringComparison.OrdinalIgnoreCase))
            {
                _locales.OpenCustomLocalesFolder();
                data = new { ok = true };
            }
            else
            {
                data = await _controller.HandleRequestAsync(request.Action, request.Payload);
            }

            SendMessage(new BridgeResponse
            {
                Type = "response",
                Id = requestId,
                Ok = true,
                Data = data
            });
        }
        catch (AppErrorException aex)
        {
            SendMessage(new BridgeResponse
            {
                Type = "response",
                Id = requestId,
                Ok = false,
                ErrorCode = aex.ErrorCode,
                ErrorDetail = aex.Detail,
                Error = aex.Message
            });
        }
        catch (Exception ex)
        {
            SendMessage(new BridgeResponse
            {
                Type = "response",
                Id = requestId,
                Ok = false,
                Error = ex.Message
            });
        }
    }

    private void EmitEventToUi(string eventName, object? payload)
    {
        SendMessage(new BridgeResponse
        {
            Type = "event",
            Event = eventName,
            Ok = true,
            Data = payload
        });
    }

    private void SendMessage(BridgeResponse message)
    {
        var json = JsonSerializer.Serialize(message, JsonOptions);
        if (Dispatcher.CheckAccess())
        {
            WebView.CoreWebView2?.PostWebMessageAsJson(json);
        }
        else
        {
            Dispatcher.BeginInvoke(() => WebView.CoreWebView2?.PostWebMessageAsJson(json));
        }
    }

    private Task<(bool Success, string? SteamId64, string? AccessToken, string? Error)> ShowSteamLoginAsync()
    {
        var tcs = new TaskCompletionSource<(bool, string?, string?, string?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.BeginInvoke(() =>
        {
            var loginWin = new LoginWindow(Path.Combine(_webViewDataDir, "SteamLogin"), _isDarkTheme)
            {
                Owner = this
            };
            loginWin.Closed += (_, _) =>
            {
                tcs.TrySetResult((loginWin.LoginSucceeded, loginWin.SteamId64, loginWin.AccessToken, loginWin.ErrorMessage));
            };
            loginWin.Show();
            loginWin.Activate();
        });
        return tcs.Task;
    }

    internal static void OpenExternalUrl(string url)
    {
        try
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == "steam"))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = uri.AbsoluteUri,
                    UseShellExecute = true
                });
            }
        }
        catch { }
    }
}
