using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Text;
using Android.Util;
using Android.Views;
using Android.Widget;
using SteamAchievementHunter.Services;
using ClipboardManager = Android.Content.ClipboardManager;
using OperationCanceledException = System.OperationCanceledException;

namespace SteamAchievementHunter.Android;

/// <summary>
/// Native mobile-first Steam sign-in dialog using Valve's official IAuthenticationService API.
/// Supports:
/// 1) Username + Password + Steam Guard (Mobile App 1-tap approval, 5-char Guard code, or Email code)
/// 2) 1-tap Steam Mobile App approval via official BeginAuthSessionViaQR challenge URL
/// No broken desktop WebView layout, clear real-time status &amp; error feedback, and full soft-keyboard support.
/// </summary>
internal sealed class SteamLoginDialog : Dialog
{
    private readonly Activity _owner;
    private readonly Action<bool, string?, string?, string?> _onCompleted;
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _cts = new();

    private bool _finished;

    // Shared UI
    private Button? _tabPasswordBtn;
    private Button? _tabAppBtn;
    private LinearLayout? _passwordPanel;
    private LinearLayout? _guardPanel;
    private LinearLayout? _appAuthPanel;
    private LinearLayout? _statusBox;
    private ProgressBar? _statusSpinner;
    private TextView? _statusText;
    private TextView? _errorBanner;

    // Password panel UI
    private EditText? _usernameInput;
    private EditText? _passwordInput;
    private Button? _submitCredsBtn;

    // Guard 2FA panel UI
    private TextView? _guardTitle;
    private TextView? _guardHint;
    private LinearLayout? _guardCodeRow;
    private EditText? _guardCodeInput;
    private Button? _guardSubmitBtn;
    private Button? _guardBackBtn;

    // App / QR panel UI
    private TextView? _appAuthHint;
    private Button? _openSteamAppBtn;
    private Button? _copyChallengeBtn;
    private Button? _refreshAppAuthBtn;

    // Active auth session state
    private string _clientId = "";
    private string _requestId = "";
    private string _steamId = "";
    private string _challengeUrl = "";
    private int _expectedCodeType = 3; // 3 = DeviceCode (Mobile Guard), 2 = EmailCode
    private int _pollIntervalSec = 3;
    private CancellationTokenSource? _pollCts;

    public SteamLoginDialog(Activity owner, Action<bool, string?, string?, string?> onCompleted)
        : base(owner, global::Android.Resource.Style.ThemeDeviceDefaultNoActionBarFullscreen)
    {
        _owner = owner;
        _onCompleted = onCompleted;
        _http = new HttpClient(new ResilientHttpHandler(), disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        _http.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Linux; Android 14) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Mobile Safari/537.36");
    }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        RequestWindowFeature((int)WindowFeatures.NoTitle);
        Window?.SetSoftInputMode(SoftInput.AdjustResize | SoftInput.StateHidden);

        int dp(int v) => (int)TypedValue.ApplyDimension(ComplexUnitType.Dip, v, Context.Resources!.DisplayMetrics!);

        GradientDrawable MakeRoundedBg(Color fill, Color? stroke = null, int radiusDp = 12, int strokeDp = 1)
        {
            var d = new GradientDrawable();
            d.SetColor(fill);
            d.SetCornerRadius(dp(radiusDp));
            if (stroke.HasValue)
                d.SetStroke(dp(strokeDp), stroke.Value);
            return d;
        }

        var bgCanvas = Color.Rgb(11, 18, 27);
        var bgSurface = Color.Rgb(18, 29, 43);
        var bgInput = Color.Rgb(13, 22, 33);
        var borderCol = Color.Rgb(38, 60, 86);
        var steamBlue = Color.Rgb(26, 159, 255);
        var steamCyan = Color.Rgb(102, 192, 244);
        var textPrimary = Color.Rgb(232, 241, 250);
        var textSecondary = Color.Rgb(147, 174, 200);
        var dangerBg = Color.Rgb(58, 22, 28);
        var dangerBorder = Color.Rgb(168, 56, 70);
        var dangerText = Color.Rgb(255, 165, 175);

        var root = new LinearLayout(Context)
        {
            Orientation = Orientation.Vertical
        };
        root.SetBackgroundColor(bgCanvas);
        root.SetFitsSystemWindows(true);

        // Top Navigation Bar
        var header = new LinearLayout(Context) { Orientation = Orientation.Horizontal };
        header.SetBackgroundColor(Color.Rgb(15, 25, 38));
        header.SetGravity(GravityFlags.CenterVertical);
        header.SetPadding(dp(8), dp(10), dp(12), dp(10));

        var cancelBtn = new Button(Context) { Text = "取消" };
        cancelBtn.SetTextColor(steamCyan);
        cancelBtn.SetBackgroundColor(Color.Transparent);
        cancelBtn.SetAllCaps(false);
        cancelBtn.Click += (_, _) => Finish(false, null, null, null);

        var title = new TextView(Context)
        {
            Text = "登录 Steam 账号",
            Gravity = GravityFlags.Center,
            TextSize = 16
        };
        title.SetTextColor(textPrimary);
        title.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);

        var spacer = new View(Context);
        header.AddView(cancelBtn, new LinearLayout.LayoutParams(dp(64), ViewGroup.LayoutParams.WrapContent));
        header.AddView(title, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        header.AddView(spacer, new LinearLayout.LayoutParams(dp(64), dp(1)));

        // Scrollable Body
        var scroll = new ScrollView(Context) { FillViewport = true };
        var body = new LinearLayout(Context) { Orientation = Orientation.Vertical };
        body.SetPadding(dp(18), dp(18), dp(18), dp(28));

        // Mode Switch Tabs
        var tabRow = new LinearLayout(Context) { Orientation = Orientation.Horizontal };
        tabRow.Background = MakeRoundedBg(bgSurface, borderCol, 12);
        tabRow.SetPadding(dp(4), dp(4), dp(4), dp(4));

        _tabPasswordBtn = new Button(Context) { Text = "🔑 账号密码登录", TextSize = 13.5f };
        _tabPasswordBtn.SetAllCaps(false);
        _tabPasswordBtn.Click += (_, _) => SwitchMode("password");

        _tabAppBtn = new Button(Context) { Text = "📱 Steam App 确认", TextSize = 13.5f };
        _tabAppBtn.SetAllCaps(false);
        _tabAppBtn.Click += (_, _) => SwitchMode("app");

        tabRow.AddView(_tabPasswordBtn, new LinearLayout.LayoutParams(0, dp(40), 1f));
        tabRow.AddView(_tabAppBtn, new LinearLayout.LayoutParams(0, dp(40), 1f));
        body.AddView(tabRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        // Status Box (hidden by default)
        _statusBox = new LinearLayout(Context)
        {
            Orientation = Orientation.Horizontal,
            Visibility = ViewStates.Gone
        };
        _statusBox.Background = MakeRoundedBg(Color.Rgb(19, 39, 60), Color.Rgb(42, 96, 148), 10);
        _statusBox.SetGravity(GravityFlags.CenterVertical);
        _statusBox.SetPadding(dp(12), dp(10), dp(12), dp(10));
        _statusSpinner = new ProgressBar(Context, null, global::Android.Resource.Attribute.ProgressBarStyleSmall);
        _statusText = new TextView(Context) { TextSize = 13 };
        _statusText.SetTextColor(steamCyan);
        _statusText.SetPadding(dp(10), 0, 0, 0);
        _statusBox.AddView(_statusSpinner, new LinearLayout.LayoutParams(dp(18), dp(18)));
        _statusBox.AddView(_statusText, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        var statusLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = dp(12)
        };
        body.AddView(_statusBox, statusLp);

        // Error Banner (hidden by default)
        _errorBanner = new TextView(Context)
        {
            TextSize = 13,
            Visibility = ViewStates.Gone
        };
        _errorBanner.Background = MakeRoundedBg(dangerBg, dangerBorder, 10);
        _errorBanner.SetTextColor(dangerText);
        _errorBanner.SetPadding(dp(12), dp(10), dp(12), dp(10));
        var errLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = dp(12)
        };
        body.AddView(_errorBanner, errLp);

        // ============ PANEL 1: USERNAME & PASSWORD ============
        _passwordPanel = new LinearLayout(Context) { Orientation = Orientation.Vertical };
        _passwordPanel.Background = MakeRoundedBg(bgSurface, borderCol, 14);
        _passwordPanel.SetPadding(dp(16), dp(16), dp(16), dp(18));

        var userLabel = new TextView(Context) { Text = "Steam 账号名称（登录用户名）", TextSize = 12.5f };
        userLabel.SetTextColor(textSecondary);
        _passwordPanel.AddView(userLabel);

        _usernameInput = new EditText(Context)
        {
            Hint = "输入 Steam 登录用户名（非个人昵称）",
            InputType = InputTypes.ClassText | InputTypes.TextFlagNoSuggestions | InputTypes.TextVariationVisiblePassword,
            TextSize = 15
        };
        _usernameInput.SetSingleLine(true);
        _usernameInput.SetTextColor(textPrimary);
        _usernameInput.SetHintTextColor(Color.Rgb(98, 122, 148));
        _usernameInput.Background = MakeRoundedBg(bgInput, borderCol, 10);
        _usernameInput.SetPadding(dp(12), dp(11), dp(12), dp(11));
        _passwordPanel.AddView(_usernameInput, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = dp(6),
            BottomMargin = dp(14)
        });

        var passLabel = new TextView(Context) { Text = "密码", TextSize = 12.5f };
        passLabel.SetTextColor(textSecondary);
        _passwordPanel.AddView(passLabel);

        _passwordInput = new EditText(Context)
        {
            Hint = "输入 Steam 密码",
            InputType = InputTypes.ClassText | InputTypes.TextVariationPassword,
            TextSize = 15
        };
        _passwordInput.SetSingleLine(true);
        _passwordInput.SetTextColor(textPrimary);
        _passwordInput.SetHintTextColor(Color.Rgb(98, 122, 148));
        _passwordInput.Background = MakeRoundedBg(bgInput, borderCol, 10);
        _passwordInput.SetPadding(dp(12), dp(11), dp(12), dp(11));
        _passwordPanel.AddView(_passwordInput, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = dp(6),
            BottomMargin = dp(16)
        });

        _submitCredsBtn = new Button(Context) { Text = "登录 Steam", TextSize = 15 };
        _submitCredsBtn.SetAllCaps(false);
        _submitCredsBtn.SetTextColor(Color.White);
        _submitCredsBtn.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        _submitCredsBtn.Background = MakeRoundedBg(steamBlue, null, 10, 0);
        _submitCredsBtn.Click += async (_, _) => await StartCredentialsLoginAsync();
        _passwordPanel.AddView(_submitCredsBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, dp(46)));

        var secNote = new TextView(Context)
        {
            Text = "🔒 密码使用 Steam 官方 RSA 公钥在本地加密后直连 api.steampowered.com，软件不保存明文密码。",
            TextSize = 11.5f
        };
        secNote.SetTextColor(textSecondary);
        _passwordPanel.AddView(secNote, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = dp(12)
        });

        body.AddView(_passwordPanel, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = dp(14)
        });

        // ============ PANEL 1B: STEAM GUARD 2FA ============
        _guardPanel = new LinearLayout(Context)
        {
            Orientation = Orientation.Vertical,
            Visibility = ViewStates.Gone
        };
        _guardPanel.Background = MakeRoundedBg(bgSurface, Color.Rgb(42, 96, 148), 14);
        _guardPanel.SetPadding(dp(16), dp(16), dp(16), dp(18));

        _guardTitle = new TextView(Context) { Text = "🛡️ Steam 令牌二次验证", TextSize = 16 };
        _guardTitle.SetTextColor(textPrimary);
        _guardTitle.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        _guardPanel.AddView(_guardTitle);

        _guardHint = new TextView(Context) { TextSize = 13 };
        _guardHint.SetTextColor(textSecondary);
        _guardPanel.AddView(_guardHint, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = dp(8),
            BottomMargin = dp(14)
        });

        _guardCodeRow = new LinearLayout(Context) { Orientation = Orientation.Vertical };
        _guardCodeInput = new EditText(Context)
        {
            Hint = "输入 5 位 Steam 令牌验证码",
            Gravity = GravityFlags.Center,
            InputType = InputTypes.ClassText | InputTypes.TextFlagCapCharacters | InputTypes.TextFlagNoSuggestions,
            TextSize = 19
        };
        _guardCodeInput.SetSingleLine(true);
        _guardCodeInput.SetTypeface(Typeface.Monospace, TypefaceStyle.Bold);
        _guardCodeInput.SetTextColor(steamCyan);
        _guardCodeInput.SetHintTextColor(Color.Rgb(98, 122, 148));
        _guardCodeInput.Background = MakeRoundedBg(bgInput, borderCol, 10);
        _guardCodeInput.SetPadding(dp(12), dp(12), dp(12), dp(12));
        _guardCodeRow.AddView(_guardCodeInput, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            BottomMargin = dp(12)
        });

        _guardSubmitBtn = new Button(Context) { Text = "提交验证码并登录", TextSize = 15 };
        _guardSubmitBtn.SetAllCaps(false);
        _guardSubmitBtn.SetTextColor(Color.White);
        _guardSubmitBtn.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        _guardSubmitBtn.Background = MakeRoundedBg(steamBlue, null, 10, 0);
        _guardSubmitBtn.Click += async (_, _) => await SubmitGuardCodeAsync();
        _guardCodeRow.AddView(_guardSubmitBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, dp(46)));
        _guardPanel.AddView(_guardCodeRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        _guardBackBtn = new Button(Context) { Text = "← 返回重新输入账号密码", TextSize = 13 };
        _guardBackBtn.SetAllCaps(false);
        _guardBackBtn.SetTextColor(steamCyan);
        _guardBackBtn.SetBackgroundColor(Color.Transparent);
        _guardBackBtn.Click += (_, _) => ResetToPasswordForm();
        _guardPanel.AddView(_guardBackBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = dp(10)
        });

        body.AddView(_guardPanel, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = dp(14)
        });

        // ============ PANEL 2: STEAM APP 1-TAP / CHALLENGE AUTH ============
        _appAuthPanel = new LinearLayout(Context)
        {
            Orientation = Orientation.Vertical,
            Visibility = ViewStates.Gone
        };
        _appAuthPanel.Background = MakeRoundedBg(bgSurface, borderCol, 14);
        _appAuthPanel.SetPadding(dp(16), dp(18), dp(16), dp(18));

        var appTitle = new TextView(Context) { Text = "📱 使用本机 Steam App 一键确认登录", TextSize = 15.5f };
        appTitle.SetTextColor(textPrimary);
        appTitle.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        _appAuthPanel.AddView(appTitle);

        _appAuthHint = new TextView(Context)
        {
            Text = "点击下方按钮将通过 Steam 官方授权链接唤起本机 Steam 手机应用；在 Steam 中点「批准」后切回本软件即可自动完成登录，无需输入密码。",
            TextSize = 13
        };
        _appAuthHint.SetTextColor(textSecondary);
        _appAuthPanel.AddView(_appAuthHint, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = dp(8),
            BottomMargin = dp(16)
        });

        _openSteamAppBtn = new Button(Context) { Text = "🚀 打开 Steam App 确认登录", TextSize = 15, Enabled = false };
        _openSteamAppBtn.SetAllCaps(false);
        _openSteamAppBtn.SetTextColor(Color.White);
        _openSteamAppBtn.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        _openSteamAppBtn.Background = MakeRoundedBg(steamBlue, null, 10, 0);
        _openSteamAppBtn.Click += (_, _) => OpenChallengeUrlInSteamApp();
        _appAuthPanel.AddView(_openSteamAppBtn, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, dp(48)));

        var appSubRow = new LinearLayout(Context) { Orientation = Orientation.Horizontal };
        _copyChallengeBtn = new Button(Context) { Text = "📋 复制授权链接", TextSize = 13, Enabled = false };
        _copyChallengeBtn.SetAllCaps(false);
        _copyChallengeBtn.SetTextColor(textPrimary);
        _copyChallengeBtn.Background = MakeRoundedBg(bgInput, borderCol, 9);
        _copyChallengeBtn.Click += (_, _) => CopyChallengeUrl();

        _refreshAppAuthBtn = new Button(Context) { Text = "🔄 重新生成", TextSize = 13 };
        _refreshAppAuthBtn.SetAllCaps(false);
        _refreshAppAuthBtn.SetTextColor(steamCyan);
        _refreshAppAuthBtn.Background = MakeRoundedBg(bgInput, borderCol, 9);
        _refreshAppAuthBtn.Click += async (_, _) => await StartQrAppAuthSessionAsync();

        var cLp = new LinearLayout.LayoutParams(0, dp(40), 1f) { RightMargin = dp(8) };
        var rLp = new LinearLayout.LayoutParams(0, dp(40), 1f);
        appSubRow.AddView(_copyChallengeBtn, cLp);
        appSubRow.AddView(_refreshAppAuthBtn, rLp);
        _appAuthPanel.AddView(appSubRow, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = dp(10)
        });

        body.AddView(_appAuthPanel, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = dp(14)
        });

        // Helpful tip footer
        var footerTip = new TextView(Context)
        {
            Text = "💡 提示：如手机无法直连 Steam 验证接口（或开启了复杂验证），也可返回上一页展开「高级选项」，粘贴公开 SteamID64 或 Steam Web API Key 直接同步。",
            TextSize = 12
        };
        footerTip.SetTextColor(textSecondary);
        body.AddView(footerTip, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = dp(16)
        });

        scroll.AddView(body, new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        root.AddView(header, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        root.AddView(scroll, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));

        SetContentView(root);
        CancelEvent += (_, _) => Finish(false, null, null, null);

        SwitchMode("password");
    }

    private void SwitchMode(string mode)
    {
        StopPolling();
        ShowError(null);
        ShowStatus(null);

        int dp(int v) => (int)TypedValue.ApplyDimension(ComplexUnitType.Dip, v, Context.Resources!.DisplayMetrics!);
        GradientDrawable ActiveTabBg()
        {
            var d = new GradientDrawable();
            d.SetColor(Color.Rgb(26, 159, 255));
            d.SetCornerRadius(dp(9));
            return d;
        }

        bool isPass = mode == "password";
        if (_tabPasswordBtn != null)
        {
            _tabPasswordBtn.Background = isPass ? ActiveTabBg() : null;
            _tabPasswordBtn.SetTextColor(isPass ? Color.White : Color.Rgb(147, 174, 200));
        }
        if (_tabAppBtn != null)
        {
            _tabAppBtn.Background = !isPass ? ActiveTabBg() : null;
            _tabAppBtn.SetTextColor(!isPass ? Color.White : Color.Rgb(147, 174, 200));
        }

        if (_passwordPanel != null) _passwordPanel.Visibility = isPass ? ViewStates.Visible : ViewStates.Gone;
        if (_guardPanel != null) _guardPanel.Visibility = ViewStates.Gone;
        if (_appAuthPanel != null) _appAuthPanel.Visibility = !isPass ? ViewStates.Visible : ViewStates.Gone;

        if (!isPass)
        {
            _ = StartQrAppAuthSessionAsync();
        }
    }

    private void ResetToPasswordForm()
    {
        StopPolling();
        ShowError(null);
        ShowStatus(null);
        if (_guardPanel != null) _guardPanel.Visibility = ViewStates.Gone;
        if (_passwordPanel != null) _passwordPanel.Visibility = ViewStates.Visible;
        if (_submitCredsBtn != null) _submitCredsBtn.Enabled = true;
    }

    private void ShowStatus(string? text)
    {
        _owner.RunOnUiThread(() =>
        {
            if (_statusBox == null || _statusText == null) return;
            if (string.IsNullOrWhiteSpace(text))
            {
                _statusBox.Visibility = ViewStates.Gone;
            }
            else
            {
                _statusText.Text = text;
                _statusBox.Visibility = ViewStates.Visible;
            }
        });
    }

    private void ShowError(string? text)
    {
        _owner.RunOnUiThread(() =>
        {
            if (_errorBanner == null) return;
            if (string.IsNullOrWhiteSpace(text))
            {
                _errorBanner.Visibility = ViewStates.Gone;
            }
            else
            {
                _errorBanner.Text = "⚠️ " + text;
                _errorBanner.Visibility = ViewStates.Visible;
            }
        });
    }

    private async Task StartCredentialsLoginAsync()
    {
        var username = (_usernameInput?.Text ?? "").Trim();
        var password = _passwordInput?.Text ?? "";
        ShowError(null);

        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
        {
            ShowError("请输入 Steam 登录用户名和密码。");
            return;
        }

        if (_submitCredsBtn != null) _submitCredsBtn.Enabled = false;
        ShowStatus("正在连接 Steam 获取加密公钥...");

        try
        {
            var ct = _cts.Token;
            // Step 1: Fetch RSA Public Key
            var rsaUrl = "https://api.steampowered.com/IAuthenticationService/GetPasswordRSAPublicKey/v1/?account_name=" +
                         Uri.EscapeDataString(username);
            using var rsaResp = await _http.GetAsync(rsaUrl, ct);
            var rsaBody = await rsaResp.Content.ReadAsStringAsync(ct);
            if (!rsaResp.IsSuccessStatusCode)
            {
                ShowError($"无法连接 Steam 验证接口（HTTP {(int)rsaResp.StatusCode}），请检查网络或代理。");
                return;
            }

            string modHex = "", expHex = "", timestamp = "";
            using (var rsaDoc = JsonDocument.Parse(rsaBody))
            {
                if (rsaDoc.RootElement.TryGetProperty("response", out var resp))
                {
                    modHex = GetStr(resp, "publickey_mod");
                    expHex = GetStr(resp, "publickey_exp");
                    timestamp = GetStr(resp, "timestamp");
                }
            }

            if (string.IsNullOrWhiteSpace(modHex) || string.IsNullOrWhiteSpace(expHex) || string.IsNullOrWhiteSpace(timestamp))
            {
                ShowError("Steam 未返回加密公钥，请确认用户名是否正确。");
                return;
            }

            // Step 2: RSA-PKCS1 encrypt password locally
            string encryptedPassword;
            using (var rsa = RSA.Create())
            {
                rsa.ImportParameters(new RSAParameters
                {
                    Modulus = Convert.FromHexString(modHex),
                    Exponent = Convert.FromHexString(expHex)
                });
                encryptedPassword = Convert.ToBase64String(
                    rsa.Encrypt(Encoding.UTF8.GetBytes(password), RSAEncryptionPadding.Pkcs1));
            }

            // Step 3: BeginAuthSessionViaCredentials
            ShowStatus("正在向 Steam 验证账号密码...");
            var payload = new
            {
                account_name = username,
                encrypted_password = encryptedPassword,
                encryption_timestamp = timestamp,
                remember_login = true,
                platform_type = 2,
                persistence = 1,
                website_id = "Community",
                device_details = new
                {
                    device_friendly_name = "Steam Achievement Hunter Android",
                    platform_type = 2
                }
            };

            var (eResult, errMsg, rootDoc) = await PostSteamAuthJsonAsync(
                "https://api.steampowered.com/IAuthenticationService/BeginAuthSessionViaCredentials/v1/",
                payload,
                ct);

            if (eResult != 1 || rootDoc == null)
            {
                rootDoc?.Dispose();
                ShowError(FormatSteamEResult(eResult, errMsg));
                return;
            }

            using (rootDoc)
            {
                if (!rootDoc.RootElement.TryGetProperty("response", out var resp))
                {
                    ShowError("Steam 登录返回数据为空，请稍后重试。");
                    return;
                }

                _clientId = GetStr(resp, "client_id");
                _requestId = GetStr(resp, "request_id");
                _steamId = GetStr(resp, "steamid");
                var interval = GetDouble(resp, "interval", 3);
                _pollIntervalSec = Math.Clamp((int)Math.Ceiling(interval), 2, 5);

                if (string.IsNullOrWhiteSpace(_clientId) || string.IsNullOrWhiteSpace(_requestId))
                {
                    ShowError("Steam 未创建有效登录会话，请检查账号密码或稍后再试。");
                    return;
                }

                bool hasDeviceConfirm = false;
                bool hasDeviceCode = false;
                bool hasEmailCode = false;
                bool hasEmailConfirm = false;
                bool hasNone = false;
                string emailHint = "";

                if (resp.TryGetProperty("allowed_confirmations", out var confs) && confs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var c in confs.EnumerateArray())
                    {
                        int ctype = GetInt(c, "confirmation_type");
                        string msg = GetStr(c, "associated_message");
                        switch (ctype)
                        {
                            case 1: hasNone = true; break;
                            case 2: hasEmailCode = true; if (!string.IsNullOrWhiteSpace(msg)) emailHint = msg; break;
                            case 3: hasDeviceCode = true; break;
                            case 4: hasDeviceConfirm = true; break;
                            case 5: hasEmailConfirm = true; if (!string.IsNullOrWhiteSpace(msg)) emailHint = msg; break;
                        }
                    }
                }

                if (hasNone && !hasDeviceConfirm && !hasDeviceCode && !hasEmailCode && !hasEmailConfirm)
                {
                    ShowStatus("验证通过，正在获取登录凭据...");
                    StartPollingLoop();
                    return;
                }

                // Transition UI to Steam Guard 2FA panel
                _owner.RunOnUiThread(() =>
                {
                    if (_passwordPanel != null) _passwordPanel.Visibility = ViewStates.Gone;
                    if (_guardPanel != null) _guardPanel.Visibility = ViewStates.Visible;
                    if (_guardCodeInput != null) _guardCodeInput.Text = "";

                    if (hasDeviceConfirm && hasDeviceCode)
                    {
                        _expectedCodeType = 3;
                        if (_guardTitle != null) _guardTitle.Text = "📱 Steam 手机令牌确认";
                        if (_guardHint != null) _guardHint.Text = "请打开 Steam 手机 App 点击「批准登录」（自动检测），或直接在下方输入 5 位 Steam 令牌验证码：";
                        if (_guardCodeInput != null) _guardCodeInput.Hint = "输入 5 位 Steam 令牌验证码";
                        if (_guardCodeRow != null) _guardCodeRow.Visibility = ViewStates.Visible;
                    }
                    else if (hasDeviceConfirm)
                    {
                        _expectedCodeType = 3;
                        if (_guardTitle != null) _guardTitle.Text = "📱 请在 Steam 手机 App 中批准登录";
                        if (_guardHint != null) _guardHint.Text = "已向你的 Steam 手机令牌发送登录确认请求，点击「批准」后将自动完成登录。";
                        if (_guardCodeRow != null) _guardCodeRow.Visibility = ViewStates.Gone;
                    }
                    else if (hasDeviceCode)
                    {
                        _expectedCodeType = 3;
                        if (_guardTitle != null) _guardTitle.Text = "🔐 输入 Steam 令牌验证码";
                        if (_guardHint != null) _guardHint.Text = "请输入 Steam 手机令牌显示的 5 位动态验证码：";
                        if (_guardCodeInput != null) _guardCodeInput.Hint = "输入 5 位 Steam 令牌验证码";
                        if (_guardCodeRow != null) _guardCodeRow.Visibility = ViewStates.Visible;
                    }
                    else if (hasEmailCode)
                    {
                        _expectedCodeType = 2;
                        if (_guardTitle != null) _guardTitle.Text = "📧 输入 Steam 邮箱验证码";
                        if (_guardHint != null) _guardHint.Text = string.IsNullOrWhiteSpace(emailHint)
                            ? "Steam 已向你的绑定邮箱发送了 5 位验证码，请输入后继续："
                            : $"Steam 已向邮箱（{emailHint}）发送了 5 位验证码，请输入后继续：";
                        if (_guardCodeInput != null) _guardCodeInput.Hint = "输入 5 位邮箱验证码";
                        if (_guardCodeRow != null) _guardCodeRow.Visibility = ViewStates.Visible;
                    }
                    else
                    {
                        _expectedCodeType = 2;
                        if (_guardTitle != null) _guardTitle.Text = "📧 请前往邮箱确认登录";
                        if (_guardHint != null) _guardHint.Text = "请打开你的 Steam 绑定邮箱并点击确认链接，完成后这里将自动登录。";
                        if (_guardCodeRow != null) _guardCodeRow.Visibility = ViewStates.Gone;
                    }
                });

                ShowStatus(hasDeviceConfirm
                    ? "⏳ 正在等待 Steam 手机 App 批准（也可直接输入 5 位验证码）..."
                    : "⏳ 等待完成二次验证...");

                if (hasDeviceConfirm || hasEmailConfirm)
                {
                    StartPollingLoop();
                }
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            ShowError($"登录请求失败：{ex.Message}（请检查手机网络或是否需要开启代理）");
        }
        finally
        {
            _owner.RunOnUiThread(() =>
            {
                if (_submitCredsBtn != null) _submitCredsBtn.Enabled = true;
            });
            if (_guardPanel?.Visibility != ViewStates.Visible && !_finished)
            {
                ShowStatus(null);
            }
        }
    }

    private async Task SubmitGuardCodeAsync()
    {
        var code = (_guardCodeInput?.Text ?? "").Trim().ToUpperInvariant();
        ShowError(null);
        if (code.Length < 4)
        {
            ShowError("请输入完整的 5 位 Steam 验证码。");
            return;
        }

        if (_guardSubmitBtn != null) _guardSubmitBtn.Enabled = false;
        ShowStatus("正在校验 Steam 验证码...");

        try
        {
            var payload = new
            {
                client_id = _clientId,
                steamid = _steamId,
                code,
                code_type = _expectedCodeType
            };

            var (eResult, errMsg, doc) = await PostSteamAuthJsonAsync(
                "https://api.steampowered.com/IAuthenticationService/UpdateAuthSessionWithSteamGuardCode/v1/",
                payload,
                _cts.Token);
            doc?.Dispose();

            if (eResult != 1)
            {
                ShowError(FormatSteamEResult(eResult, errMsg));
                return;
            }

            ShowStatus("✅ 验证码通过！正在获取 Steam 登录凭据...");
            StartPollingLoop(immediate: true);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            ShowError($"验证失败：{ex.Message}");
        }
        finally
        {
            _owner.RunOnUiThread(() =>
            {
                if (_guardSubmitBtn != null) _guardSubmitBtn.Enabled = true;
            });
        }
    }

    private async Task StartQrAppAuthSessionAsync()
    {
        StopPolling();
        ShowError(null);
        ShowStatus("正在向 Steam 申请一键确认会话...");
        _owner.RunOnUiThread(() =>
        {
            if (_openSteamAppBtn != null) _openSteamAppBtn.Enabled = false;
            if (_copyChallengeBtn != null) _copyChallengeBtn.Enabled = false;
        });

        try
        {
            var payload = new
            {
                device_friendly_name = "Steam Achievement Hunter Android",
                platform_type = 2
            };

            var (eResult, errMsg, doc) = await PostSteamAuthJsonAsync(
                "https://api.steampowered.com/IAuthenticationService/BeginAuthSessionViaQR/v1/",
                payload,
                _cts.Token);

            if (eResult != 1 || doc == null)
            {
                doc?.Dispose();
                ShowError(FormatSteamEResult(eResult, errMsg));
                ShowStatus(null);
                return;
            }

            using (doc)
            {
                if (!doc.RootElement.TryGetProperty("response", out var resp))
                {
                    ShowError("Steam 未返回有效授权链接，请重试。");
                    ShowStatus(null);
                    return;
                }

                _clientId = GetStr(resp, "client_id");
                _requestId = GetStr(resp, "request_id");
                _challengeUrl = GetStr(resp, "challenge_url");
                _steamId = "";
                var interval = GetDouble(resp, "interval", 4);
                _pollIntervalSec = Math.Clamp((int)Math.Ceiling(interval), 2, 5);

                if (string.IsNullOrWhiteSpace(_challengeUrl))
                {
                    ShowError("未能获取 Steam 授权链接，请点击「重新生成」。");
                    ShowStatus(null);
                    return;
                }

                _owner.RunOnUiThread(() =>
                {
                    if (_openSteamAppBtn != null) _openSteamAppBtn.Enabled = true;
                    if (_copyChallengeBtn != null) _copyChallengeBtn.Enabled = true;
                });

                ShowStatus("⏳ 已就绪！请点击上方按钮在 Steam App 中确认登录...");
                StartPollingLoop();
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            ShowError($"申请授权链接失败：{ex.Message}（请检查手机网络或代理）");
            ShowStatus(null);
        }
    }

    private void OpenChallengeUrlInSteamApp()
    {
        if (string.IsNullOrWhiteSpace(_challengeUrl)) return;
        try
        {
            var intent = new Intent(Intent.ActionView, global::Android.Net.Uri.Parse(_challengeUrl));
            intent.AddFlags(ActivityFlags.NewTask);
            Context.StartActivity(intent);
        }
        catch (Exception ex)
        {
            ShowError($"无法唤起 Steam App：{ex.Message}，请先安装官方 Steam 手机应用或使用账号密码登录。");
        }
    }

    private void CopyChallengeUrl()
    {
        if (string.IsNullOrWhiteSpace(_challengeUrl)) return;
        try
        {
            if (Context.GetSystemService(Context.ClipboardService) is ClipboardManager cm)
            {
                cm.PrimaryClip = ClipData.NewPlainText("Steam Auth URL", _challengeUrl);
                ShowStatus("✅ 授权链接已复制，可在浏览器或 Steam 中打开确认！");
            }
        }
        catch { }
    }

    private void StartPollingLoop(bool immediate = false)
    {
        StopPolling();
        var linked = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        _pollCts = linked;

        _ = Task.Run(async () =>
        {
            var ct = linked.Token;
            if (!immediate)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(_pollIntervalSec), ct); }
                catch { return; }
            }

            while (!ct.IsCancellationRequested && !_finished)
            {
                try
                {
                    var pollPayload = new
                    {
                        client_id = _clientId,
                        request_id = _requestId
                    };

                    var (eResult, _, doc) = await PostSteamAuthJsonAsync(
                        "https://api.steampowered.com/IAuthenticationService/PollAuthSessionStatus/v1/",
                        pollPayload,
                        ct);

                    if (doc != null)
                    {
                        using (doc)
                        {
                            if (doc.RootElement.TryGetProperty("response", out var resp))
                            {
                                var newClientId = GetStr(resp, "new_client_id");
                                var newChallenge = GetStr(resp, "new_challenge_url");
                                if (!string.IsNullOrWhiteSpace(newClientId))
                                    _clientId = newClientId;
                                if (!string.IsNullOrWhiteSpace(newChallenge))
                                    _challengeUrl = newChallenge;

                                var accessToken = GetStr(resp, "access_token");
                                var refreshToken = GetStr(resp, "refresh_token");

                                if (!string.IsNullOrWhiteSpace(accessToken) || !string.IsNullOrWhiteSpace(refreshToken))
                                {
                                    string finalToken = accessToken;
                                    string sid = !string.IsNullOrWhiteSpace(_steamId)
                                        ? _steamId
                                        : (ParseSteamIdFromJwt(accessToken) ?? ParseSteamIdFromJwt(refreshToken) ?? "");

                                    if (string.IsNullOrWhiteSpace(finalToken) &&
                                        !string.IsNullOrWhiteSpace(refreshToken) &&
                                        !string.IsNullOrWhiteSpace(sid))
                                    {
                                        finalToken = await ExchangeRefreshForAccessTokenAsync(refreshToken, sid, ct) ?? "";
                                    }

                                    if (!string.IsNullOrWhiteSpace(finalToken) && !string.IsNullOrWhiteSpace(sid))
                                    {
                                        ShowStatus("✅ Steam 登录成功！正在同步游戏库...");
                                        _owner.RunOnUiThread(() => Finish(true, sid, finalToken, null));
                                        return;
                                    }
                                }
                            }
                        }
                    }

                    if (eResult == 27) // Expired
                    {
                        ShowError("本次登录确认已过期，请重新尝试。");
                        ShowStatus(null);
                        return;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch { }

                try { await Task.Delay(TimeSpan.FromSeconds(_pollIntervalSec), ct); }
                catch { return; }
            }
        }, linked.Token);
    }

    private async Task<string?> ExchangeRefreshForAccessTokenAsync(string refreshToken, string steamId64, CancellationToken ct)
    {
        try
        {
            var payload = new
            {
                refresh_token = refreshToken,
                steamid = steamId64
            };
            var (eResult, _, doc) = await PostSteamAuthJsonAsync(
                "https://api.steampowered.com/IAuthenticationService/GenerateAccessTokenForApp/v1/",
                payload,
                ct);
            using (doc)
            {
                if (eResult == 1 && doc != null && doc.RootElement.TryGetProperty("response", out var resp))
                {
                    var tok = GetStr(resp, "access_token");
                    if (!string.IsNullOrWhiteSpace(tok)) return tok;
                }
            }
        }
        catch { }
        return null;
    }

    private async Task<(int EResult, string ErrorMessage, JsonDocument? Doc)> PostSteamAuthJsonAsync(
        string url,
        object payloadObj,
        CancellationToken ct)
    {
        var inputJson = JsonSerializer.Serialize(payloadObj);
        using var content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("input_json", inputJson)
        });
        using var resp = await _http.PostAsync(url, content, ct);

        int eResult = resp.IsSuccessStatusCode ? 1 : 2;
        if (resp.Headers.TryGetValues("X-eresult", out var erVals))
        {
            if (int.TryParse(erVals.FirstOrDefault(), out int parsed))
                eResult = parsed;
        }
        string errMsg = "";
        if (resp.Headers.TryGetValues("X-error_message", out var emVals))
        {
            errMsg = emVals.FirstOrDefault() ?? "";
        }

        var body = await resp.Content.ReadAsStringAsync(ct);
        JsonDocument? doc = null;
        if (!string.IsNullOrWhiteSpace(body))
        {
            try { doc = JsonDocument.Parse(body); } catch { }
        }
        return (eResult, errMsg, doc);
    }

    private static string? ParseSteamIdFromJwt(string? jwt)
    {
        if (string.IsNullOrWhiteSpace(jwt)) return null;
        try
        {
            var parts = jwt.Split('.');
            if (parts.Length < 2) return null;
            string b64 = parts[1].Replace('-', '+').Replace('_', '/');
            int pad = b64.Length % 4;
            if (pad == 2) b64 += "==";
            else if (pad == 3) b64 += "=";
            var json = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
            using var doc = JsonDocument.Parse(json);
            var sub = GetStr(doc.RootElement, "sub");
            if (sub.Length == 17 && sub.All(char.IsDigit))
                return sub;
        }
        catch { }
        return null;
    }

    private static string FormatSteamEResult(int eResult, string? rawMsg) => eResult switch
    {
        5 => "Steam 账号或密码错误，请检查（注意需填写登录用户名，而非个人昵称）。",
        65 or 88 => "验证码不正确或已过期，请重新输入。",
        84 => "请求过于频繁（Steam 限流），请稍等片刻再试，或切换「Steam App 确认」登录。",
        27 => "登录会话已过期，请重新登录。",
        20 or 2 => "无法连接 Steam 验证服务，请检查手机网络或代理。",
        _ => string.IsNullOrWhiteSpace(rawMsg)
            ? $"Steam 登录失败（错误码 {eResult}），请稍后重试。"
            : $"Steam 登录失败（{eResult}）：{rawMsg}"
    };

    private static string GetStr(JsonElement el, string prop)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var v)) return "";
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? "",
            JsonValueKind.Number => v.GetRawText(),
            _ => ""
        };
    }

    private static int GetInt(JsonElement el, string prop)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i)) return i;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out int si)) return si;
        return 0;
    }

    private static double GetDouble(JsonElement el, string prop, double fallback)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var v)) return fallback;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d)) return d;
        return fallback;
    }

    private void StopPolling()
    {
        try
        {
            _pollCts?.Cancel();
            _pollCts?.Dispose();
        }
        catch { }
        _pollCts = null;
    }

    private void Finish(bool ok, string? steamId64, string? accessToken, string? error)
    {
        if (_finished) return;
        _finished = true;
        StopPolling();
        try { _cts.Cancel(); } catch { }
        try { _http.Dispose(); } catch { }
        try { Dismiss(); } catch { }
        _onCompleted(ok, steamId64, accessToken, error);
    }
}
