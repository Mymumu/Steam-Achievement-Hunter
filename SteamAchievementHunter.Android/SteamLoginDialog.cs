using Android.App;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Util;
using Android.Views;
using Android.Webkit;
using Android.Widget;
using SteamAchievementHunter.Services;

namespace SteamAchievementHunter.Android;

/// <summary>
/// Fullscreen native Android Dialog hosting an Android WebView for Steam Community sign-in.
/// Supports Steam Guard / QR / password login and automatically captures the steamLoginSecure
/// cookie to extract (SteamId64, AccessToken) back to AppController.
/// </summary>
internal sealed class SteamLoginDialog : Dialog
{
    private const string SteamLoginUrl = "https://steamcommunity.com/login/home/?goto=";

    private readonly Action<bool, string?, string?, string?> _onCompleted;
    private global::Android.Webkit.WebView? _webView;
    private TextView? _statusLabel;
    private ProgressBar? _spinner;
    private Handler? _pollHandler;
    private Java.Lang.Runnable? _pollRunnable;
    private bool _finished;

    public SteamLoginDialog(Activity owner, Action<bool, string?, string?, string?> onCompleted)
        : base(owner, global::Android.Resource.Style.ThemeDeviceDefaultNoActionBarFullscreen)
    {
        _onCompleted = onCompleted;
    }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        RequestWindowFeature((int)WindowFeatures.NoTitle);

        int dp(int v) => (int)TypedValue.ApplyDimension(ComplexUnitType.Dip, v, Context.Resources!.DisplayMetrics!);

        var root = new LinearLayout(Context)
        {
            Orientation = Orientation.Vertical
        };
        root.SetBackgroundColor(Color.Rgb(11, 18, 27));
        root.SetFitsSystemWindows(true);

        // Header bar
        var header = new LinearLayout(Context) { Orientation = Orientation.Horizontal };
        header.SetBackgroundColor(Color.Rgb(16, 27, 41));
        header.SetGravity(GravityFlags.CenterVertical);
        header.SetPadding(dp(8), dp(8), dp(8), dp(8));

        var cancelBtn = new Button(Context) { Text = "取消" };
        cancelBtn.SetTextColor(Color.Rgb(102, 192, 244));
        cancelBtn.SetBackgroundColor(Color.Transparent);
        cancelBtn.Click += (_, _) => Finish(false, null, null, null);

        var title = new TextView(Context)
        {
            Text = "登录 Steam 账号",
            Gravity = GravityFlags.Center,
            TextSize = 15
        };
        title.SetTextColor(Color.Rgb(230, 241, 251));
        title.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);

        var reloadBtn = new Button(Context) { Text = "刷新" };
        reloadBtn.SetTextColor(Color.Rgb(102, 192, 244));
        reloadBtn.SetBackgroundColor(Color.Transparent);
        reloadBtn.Click += (_, _) => _webView?.Reload();

        header.AddView(cancelBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        header.AddView(title, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        header.AddView(reloadBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));

        // Status strip
        var statusRow = new LinearLayout(Context) { Orientation = Orientation.Horizontal };
        statusRow.SetBackgroundColor(Color.Rgb(19, 36, 56));
        statusRow.SetGravity(GravityFlags.CenterVertical);
        statusRow.SetPadding(dp(12), dp(8), dp(12), dp(8));

        _spinner = new ProgressBar(Context, null, global::Android.Resource.Attribute.ProgressBarStyleSmall);
        _statusLabel = new TextView(Context)
        {
            Text = "请登录 Steam（支持账号密码、令牌或扫码），登录成功后自动返回...",
            TextSize = 12
        };
        _statusLabel.SetTextColor(Color.Rgb(176, 210, 236));
        _statusLabel.SetPadding(dp(8), 0, 0, 0);

        statusRow.AddView(_spinner, new LinearLayout.LayoutParams(dp(18), dp(18)));
        statusRow.AddView(_statusLabel, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

        // WebView
        _webView = new global::Android.Webkit.WebView(Context);
        _webView.SetBackgroundColor(Color.Rgb(11, 18, 27));
        var settings = _webView.Settings;
        settings.JavaScriptEnabled = true;
        settings.DomStorageEnabled = true;
        settings.DatabaseEnabled = true;
        settings.UseWideViewPort = true;
        settings.LoadWithOverviewMode = true;
        settings.SetSupportMultipleWindows(false);
        // Strip "; wv" token so Steam login & QR auth render smoothly like Chrome Mobile
        var ua = settings.UserAgentString ?? "";
        if (!string.IsNullOrWhiteSpace(ua))
        {
            settings.UserAgentString = ua.Replace("; wv)", ")").Replace("wv)", ")");
        }

        var cm = CookieManager.Instance;
        if (cm != null)
        {
            cm.SetAcceptCookie(true);
            cm.SetAcceptThirdPartyCookies(_webView, true);
            // Clear stale Steam cookies so switching accounts works cleanly
            cm.SetCookie("https://steamcommunity.com", "steamLoginSecure=; Max-Age=0; Path=/; Secure");
            cm.SetCookie("https://store.steampowered.com", "steamLoginSecure=; Max-Age=0; Path=/; Secure");
            cm.Flush();
        }

        _webView.SetWebViewClient(new SteamLoginWebViewClient(this));
        _webView.SetWebChromeClient(new WebChromeClient());

        root.AddView(header, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        root.AddView(statusRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        root.AddView(_webView, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));

        SetContentView(root);
        CancelEvent += (_, _) => Finish(false, null, null, null);

        StartCookiePolling();
        _webView.LoadUrl(SteamLoginUrl);
    }

    private void StartCookiePolling()
    {
        _pollHandler = new Handler(Looper.MainLooper!);
        _pollRunnable = new Java.Lang.Runnable(() =>
        {
            if (_finished) return;
            TryCaptureSteamCookie();
            if (!_finished)
            {
                _pollHandler?.PostDelayed(_pollRunnable!, 850);
            }
        });
        _pollHandler.PostDelayed(_pollRunnable, 850);
    }

    private void TryCaptureSteamCookie()
    {
        if (_finished) return;
        try
        {
            var cm = CookieManager.Instance;
            if (cm == null) return;
            cm.Flush();

            var urls = new[] { "https://steamcommunity.com", "https://store.steampowered.com" };
            foreach (var u in urls)
            {
                var cookieHeader = cm.GetCookie(u);
                if (string.IsNullOrWhiteSpace(cookieHeader)) continue;

                foreach (var part in cookieHeader.Split(';'))
                {
                    var trimmed = part.Trim();
                    if (!trimmed.StartsWith("steamLoginSecure=", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var rawVal = trimmed.Substring("steamLoginSecure=".Length).Trim();
                    var parsed = SteamAuthService.ParseSteamLoginSecureCookie(rawVal);
                    if (parsed.HasValue)
                    {
                        if (_statusLabel != null)
                            _statusLabel.Text = "✅ 登录成功！正在返回并同步 Steam 游戏库...";
                        Finish(true, parsed.Value.SteamId64, parsed.Value.AccessToken, null);
                        return;
                    }
                }
            }
        }
        catch { }
    }

    private void OnPageStartedLoading()
    {
        if (_spinner != null) _spinner.Visibility = ViewStates.Visible;
    }

    private void OnPageFinishedLoading()
    {
        if (_spinner != null) _spinner.Visibility = ViewStates.Gone;
        TryCaptureSteamCookie();
    }

    private void Finish(bool ok, string? steamId64, string? accessToken, string? error)
    {
        if (_finished) return;
        _finished = true;

        try
        {
            if (_pollHandler != null && _pollRunnable != null)
                _pollHandler.RemoveCallbacks(_pollRunnable);
        }
        catch { }

        try
        {
            _webView?.StopLoading();
            _webView?.Destroy();
        }
        catch { }

        try { Dismiss(); } catch { }
        _onCompleted(ok, steamId64, accessToken, error);
    }

    private sealed class SteamLoginWebViewClient : WebViewClient
    {
        private readonly SteamLoginDialog _owner;

        public SteamLoginWebViewClient(SteamLoginDialog owner) => _owner = owner;

        public override void OnPageStarted(global::Android.Webkit.WebView? view, string? url, Bitmap? favicon)
        {
            base.OnPageStarted(view, url, favicon);
            _owner.OnPageStartedLoading();
        }

        public override void OnPageFinished(global::Android.Webkit.WebView? view, string? url)
        {
            base.OnPageFinished(view, url);
            _owner.OnPageFinishedLoading();
        }

        public override bool ShouldOverrideUrlLoading(global::Android.Webkit.WebView? view, IWebResourceRequest? request)
        {
            _owner.TryCaptureSteamCookie();
            return false;
        }
    }
}
