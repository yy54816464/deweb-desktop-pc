using Microsoft.Web.WebView2.Core;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;

namespace DeWebPcShellPoc;

public partial class MainWindow : Window
{
    private const string MainUrl = "https://app.dewebdesk.link/";
    private const string AppOrigin = "https://app.dewebdesk.link";
    private const string ApiOrigin = "https://api.dewebdesk.link";
    private const string CloudAuthOrigin = "https://cloud.dewebdesk.link";
    private const string SessionCookie = "__Host-deweb_session";
    private const string LegacyCookie = "deweb_session";

    private readonly TapeChainReader chain = new();
    private readonly HttpClient cloudHttp = new(new HttpClientHandler { UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(12)
    };
    private readonly SemaphoreSlim cloudAuthGate = new(1, 1);
    private readonly SemaphoreSlim walletResetGate = new(1, 1);
    private static readonly string WalletResetMarker =
        AppPaths.FilePath("wallet-reset-pending");
    private readonly bool autoSelfTest;
    private readonly bool cloudLogin;
    private readonly bool siteSelfTest;
    private readonly string? initialSiteUrl;
    private readonly string? initialSiteClickText;
    private readonly string? initialSiteClickText2;
    private readonly string? initialSiteChain;
    private CoreWebView2? core;
    private WalletWindow? walletWindow;
    private readonly List<SiteWindow> siteWindows = new();
    private SessionDiagnosticsWindow? sessionWindow;
    private TapeFileResult? lastRead;
    private bool selfTestStarted;
    private bool cloudLoginStarted;
    private int cloudSignCloseWatch;
    private CancellationTokenSource? cloudWatchCts;
    private bool siteSelfTestStarted;
    private bool initialSiteOpened;

    public MainWindow(
        bool autoSelfTest = false, bool cloudLogin = false,
        bool siteSelfTest = false, string? initialSiteUrl = null,
        string? initialSiteClickText = null, string? initialSiteClickText2 = null,
        string? initialSiteChain = null)
    {
        InitializeComponent();
        this.autoSelfTest = autoSelfTest;
        this.cloudLogin = cloudLogin;
        this.siteSelfTest = siteSelfTest;
        this.initialSiteUrl = initialSiteUrl;
        this.initialSiteClickText = initialSiteClickText;
        this.initialSiteClickText2 = initialSiteClickText2;
        this.initialSiteChain = initialSiteChain;
        Loaded += MainWindow_Loaded;
    }

    /// <summary>True when the last API request carried a DeWEB session cookie.</summary>
    public bool LastApiHadSessionCookie { get; private set; }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var runtime = CoreWebView2Environment.GetAvailableBrowserVersionString();
            Log.Write("main: WebView2 runtime " + runtime);

            var dataDir = AppPaths.DirPath("webview2-data");
            var env = await CoreWebView2Environment.CreateAsync(null, dataDir);
            await MainWeb.EnsureCoreWebView2Async(env);
            core = MainWeb.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.IsWebMessageEnabled = true;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            DownloadGuard.Attach(core, "main");
            core.PermissionRequested += (_, args) =>
            {
                args.State = CoreWebView2PermissionState.Deny;
                Log.Write("main: denied permission " + args.PermissionKind);
            };
            core.LaunchingExternalUriScheme += (_, args) =>
            {
                args.Cancel = true;
                if (!args.IsUserInitiated)
                {
                    Log.Write("main: blocked non-user external scheme");
                    return;
                }
                if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var ext)
                    || !SiteWindow.IsAllowedExternalUri(ext))
                {
                    Log.Write("main: blocked external scheme " + SafeLogUrl(args.Uri));
                    return;
                }
                try
                {
                    System.Diagnostics.Process.Start(
                        new System.Diagnostics.ProcessStartInfo(args.Uri) { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    Log.Write("main: external open failed: " + ex.Message);
                }
            };
            core.NavigationStarting += (_, args) =>
            {
                if (string.Equals(args.Uri, "about:blank", StringComparison.OrdinalIgnoreCase))
                    return;
                if (!IsMainOrigin(args.Uri))
                {
                    args.Cancel = true;
                    if (SiteWindow.IsSafeSiteUrl(args.Uri))
                        OpenSiteWindow(args.Uri);
                    else
                        Log.Write("main: blocked navigation " + SafeLogUrl(args.Uri));
                }
            };

            var bridgePath = Path.Combine(
                AppContext.BaseDirectory, "Assets", "cloud-auth-bridge-pc.js");
            var shimPath = Path.Combine(
                AppContext.BaseDirectory, "Assets", "site-bridge-shim-pc.js");
            var backgroundPath = Path.Combine(
                AppContext.BaseDirectory, "Assets", "main-background-bridge.js");
            var bootstrap = new List<string>();
            if (File.Exists(shimPath))
                bootstrap.Add(await File.ReadAllTextAsync(shimPath));
            if (File.Exists(backgroundPath))
                bootstrap.Add(await File.ReadAllTextAsync(backgroundPath));
            if (File.Exists(bridgePath))
                bootstrap.Add(await File.ReadAllTextAsync(bridgePath));
            if (bootstrap.Count > 0)
                await core.AddScriptToExecuteOnDocumentCreatedAsync(
                    string.Join("\n", bootstrap));
            Log.Write("main: injected bridge pieces=" + bootstrap.Count);

            core.AddWebResourceRequestedFilter(
                "https://app.dewebdesk.link/*", CoreWebView2WebResourceContext.All);
            core.AddWebResourceRequestedFilter(
                "https://api.dewebdesk.link/*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += Core_WebResourceRequested;
            core.WebResourceResponseReceived += Core_WebResourceResponseReceived;
            core.NavigationCompleted += Core_NavigationCompleted;
            core.WebMessageReceived += Core_WebMessageReceived;
            core.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                if (SiteWindow.IsSafeSiteUrl(args.Uri))
                    OpenSiteWindow(args.Uri);
            };

            Log.Write("main: WebView2 ready; reading on-chain main document");
            SetStatus("WebView2 ready · 正在从 X Layer 读取主容器…");
            core.Navigate(MainUrl);
        }
        catch (Exception ex)
        {
            Log.Write("main: WebView2 init failed: " + ex.Message);
            if (ex is WebView2RuntimeNotFoundException
                || ex.Message.Contains("WebView2", StringComparison.OrdinalIgnoreCase)
                && ex.Message.Contains("runtime", StringComparison.OrdinalIgnoreCase))
            {
                SetStatus("需要 Microsoft Edge WebView2 Runtime");
                if (!autoSelfTest)
                {
                    MessageBox.Show(
                        "DeWEB 需要 Microsoft Edge WebView2 Runtime。\n\n" +
                        "Windows 10/11 通常已安装；如果缺失，会打开微软官方下载页。",
                        "DeWEB — WebView2 Runtime",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    try
                    {
                        Process.Start(new ProcessStartInfo(
                            "https://go.microsoft.com/fwlink/p/?LinkId=2124703")
                        {
                            UseShellExecute = true
                        });
                    }
                    catch { }
                }
                if (autoSelfTest) ShutdownSelfTest(6);
                return;
            }
            SetStatus("WebView2 init failed: " + ex.Message);
            if (autoSelfTest) ShutdownSelfTest(2);
        }
    }

    private async void Core_WebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var deferral = e.GetDeferral();
        try
        {
            if (e.Request.Uri.Length > 8192 ||
                !Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var uri))
            {
                Log.Write("request: blocked oversized/invalid URI");
                try
                {
                    if (core?.Environment is not null)
                    {
                        using var empty = new MemoryStream();
                        e.Response = core.Environment.CreateWebResourceResponse(
                            empty, 400, "Bad Request", "Content-Type: text/plain");
                    }
                }
                catch { }
                return;
            }

            if (string.Equals(uri.Host, "api.dewebdesk.link", StringComparison.OrdinalIgnoreCase))
            {
                var hasCookie = e.Request.Headers.Contains("Cookie");
                var cookieHeader = hasCookie ? e.Request.Headers.GetHeader("Cookie") : "";
                var hasSession = cookieHeader.Contains("__Host-deweb_session=", StringComparison.Ordinal);
                var hasLegacy = cookieHeader
                    .Split(';', StringSplitOptions.TrimEntries)
                    .Any(part => part.StartsWith("deweb_session=", StringComparison.Ordinal));
                LastApiHadSessionCookie = hasSession || hasLegacy;
                Log.Write($"api request {uri.AbsolutePath}: " +
                          $"cookie={hasCookie} session={LastApiHadSessionCookie}");
                return;
            }

            if (!string.Equals(uri.Host, "app.dewebdesk.link", StringComparison.OrdinalIgnoreCase))
                return;

            var web = core;
            if (web is null) return;

            var isDocument =
                e.ResourceContext == CoreWebView2WebResourceContext.Document;
            try
            {
                if (isDocument)
                {
                    var requested = uri.AbsolutePath;
                    var result = await chain.ReadFileAsync(
                        requested,
                        requirePinned: true);
                    // App routes without a matching file fall back to the pinned
                    // main document, while real multi-file sites serve their own
                    // file and content type.
                    result ??= await chain.ReadMainAsync();
                    lastRead = result;
                    SetStatus("已校验 · X Layer");
                    Log.Write($"main: served on-chain {result.Path} {result.Sha256[..12]}… · " +
                              $"{result.Bytes.Length} B");
                    e.Response = web.Environment.CreateWebResourceResponse(
                        new MemoryStream(result.Bytes), 200, "OK",
                        "Content-Type: " + SafeContentType(result.ContentType, result.Path) + "\r\n" +
                        "Cache-Control: no-store\r\n" +
                        "X-DeWeb-Read: xlayer-chain");
                    return;
                }

                var file = await chain.ReadFileAsync(uri.AbsolutePath);
                if (file is null)
                {
                    Log.Write($"main: chain 404 {uri.AbsolutePath}");
                    e.Response = web.Environment.CreateWebResourceResponse(
                        new MemoryStream(Array.Empty<byte>()), 404, "Not Found",
                        "Content-Type: text/plain; charset=utf-8\r\n" +
                        "Cache-Control: no-store\r\n" +
                        "X-DeWeb-Read: xlayer-chain");
                    return;
                }

                Log.Write($"main: served on-chain {file.Path} {file.Sha256[..12]}… · " +
                          $"{file.Bytes.Length} B");
                e.Response = web.Environment.CreateWebResourceResponse(
                    new MemoryStream(file.Bytes), 200, "OK",
                    "Content-Type: " + SafeContentType(file.ContentType, file.Path) + "\r\n" +
                    "Cache-Control: no-store\r\n" +
                    "X-DeWeb-Read: xlayer-chain");
            }
            catch (Exception ex)
            {
                Log.Write("main: on-chain read blocked: " + ex.Message);
                SetStatus("链上主容器读取失败");
                var error = Encoding.UTF8.GetBytes(
                    isDocument ? ErrorPage("链上主容器读取失败", ex.Message) : ex.Message);
                e.Response = web.Environment.CreateWebResourceResponse(
                    new MemoryStream(error), 502, "Blocked",
                    "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store");
            }
        }
        catch (Exception ex)
        {
            Log.Write("main: request handler failed: " + ex.Message);
            SetStatus("request handler failed: " + ex.Message);
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void Core_WebResourceResponseReceived(
        object? sender, CoreWebView2WebResourceResponseReceivedEventArgs e)
    {
        try
        {
            if (e.Request.Uri.Length > 8192 ||
                !Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var uri))
            {
                Log.Write("api response: ignored oversized/invalid URI");
                return;
            }
            if (!string.Equals(uri.Host, "api.dewebdesk.link", StringComparison.OrdinalIgnoreCase))
                return;

            var setCookie = false;
            try { setCookie = e.Response.Headers.Contains("Set-Cookie"); } catch { }
            var status = e.Response.StatusCode;
            sessionWindow?.AddApiEvent(uri.AbsolutePath, status, setCookie);
            Log.Write($"api response {uri.AbsolutePath}: HTTP {status} setCookie={setCookie}");
            if (string.Equals(uri.AbsolutePath, "/api/auth/verify", StringComparison.Ordinal)
                && status == 200)
            {
                Log.Write("cloud login: verify 200 observed; scheduling wallet close");
                _ = CloseWalletAfterVerifyAsync();
            }
        }
        catch (Exception ex)
        {
            Log.Write("api response observer failed: " + ex.Message);
        }
    }

    private async void Core_NavigationCompleted(
        object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (!e.IsSuccess)
        {
            Log.Write("main: navigation failed: " + e.WebErrorStatus);
            SetStatus("主容器打开失败");
            ShowMainLoadingError("主容器打开失败：" + e.WebErrorStatus);
            if (autoSelfTest) ShutdownSelfTest(3);
            return;
        }

        await HideMainLoadingAfterPaintAsync();
        SetStatus(lastRead is null ? "已打开 · X Layer" : "已校验 · X Layer");
        Log.Write("main: navigation completed");

        if (!autoSelfTest && cloudLogin && !cloudLoginStarted)
        {
            await StartCloudLoginAsync();
            return;
        }

        if (!autoSelfTest && siteSelfTest && !siteSelfTestStarted)
        {
            siteSelfTestStarted = true;
            await RunSiteSelfTestAsync();
            return;
        }

        if (!autoSelfTest && !cloudLogin && !siteSelfTest
            && !initialSiteOpened && !string.IsNullOrWhiteSpace(initialSiteUrl))
        {
            initialSiteOpened = true;
            OpenSiteWindow(initialSiteUrl, initialSiteClickText, initialSiteClickText2,
                initialSiteChain ?? "");
        }

        if (!autoSelfTest || selfTestStarted) return;
        selfTestStarted = true;
        await Task.Delay(700);
        await RunSelfTestAsync();
    }

    private async void Core_WebMessageReceived(
        object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            Log.Write("cloud auth: message source=" + (e.Source ?? "(null)") +
                      " jsonLen=" + e.WebMessageAsJson.Length);
            if (e.WebMessageAsJson.Length > 64 * 1024) return;
            if (!IsMainOrigin(e.Source)) return;
            var root = ParsePayload(e.WebMessageAsJson);
            var method = root.TryGetProperty("method", out var methodEl)
                ? methodEl.GetString() ?? ""
                : "";
            var id = root.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
            if (id.Length == 0 || id.Length > 128) return;

            if (method == "deweb_open_site")
            {
                OpenDesktopSite(root);
                return;
            }
            if (method == "deweb_open_settings")
            {
                if (!HasProBridgeVersion(root)) return;
                OpenSettings_Click(this, new RoutedEventArgs());
                return;
            }
            if (method == "deweb_disconnect_all")
            {
                if (!HasProBridgeVersion(root)) return;
                await DisconnectAllWalletsAsync();
                return;
            }
            if (method == "deweb_open_pro")
            {
                if (!HasProBridgeVersion(root)) return;
                await OpenProAsync();
                return;
            }

            if (method == "disconnect")
            {
                await HandleCloudDisconnectAsync(id);
                return;
            }
            if (method != "connect" && method != "sign") return;

            if (!await cloudAuthGate.WaitAsync(0))
            {
                await PostCloudAuthResultAsync(id, "", "", "钱包登录已在进行中");
                return;
            }

            try
            {
                if (method == "connect")
                {
                    var wallet = GetOrCreateWalletWindow();
                    var result = await wallet.RequestAsync(
                        "eth_requestAccounts", Array.Empty<object?>(), CloudAuthOrigin,
                        strict: false, forceConnect: false);
                    var address = FirstAddress(result);
                    if (address.Length == 0)
                    {
                        await PostCloudAuthResultAsync(id, "", "", "未获取到钱包地址");
                        return;
                    }
                    await PostCloudAuthResultAsync(id, address, "", "");
                    return;
                }

                var message = root.TryGetProperty("message", out var msgEl)
                    ? msgEl.GetString() ?? ""
                    : "";
                if (!IsValidCloudSignMessage(message))
                {
                    Log.Write("cloud auth: rejected sign message");
                    await PostCloudAuthResultAsync(id, "", "", "签名消息格式不允许");
                    return;
                }
                var signAddress = CloudMessageAddress(message);
                var walletSign = GetOrCreateWalletWindow();
                var current = await walletSign.RequestAsync(
                    "eth_accounts", Array.Empty<object?>(), CloudAuthOrigin,
                    strict: false, forceConnect: false);
                var connected = FirstAddress(current);
                if (!string.Equals(connected, signAddress, StringComparison.OrdinalIgnoreCase))
                {
                    var connect = await walletSign.RequestAsync(
                        "eth_requestAccounts", Array.Empty<object?>(), CloudAuthOrigin,
                        strict: true, forceConnect: true);
                    connected = FirstAddress(connect);
                }
                if (connected.Length == 0 ||
                    !string.Equals(connected, signAddress, StringComparison.OrdinalIgnoreCase))
                {
                    Log.Write("cloud auth: address mismatch message=sent");
                    if (connected.Length > 0)
                    {
                        await SyncLiveWalletAddressAsync(connected);
                        await PostCloudAuthResultAsync(id, "", "",
                            "钱包地址与登录消息不一致；已切到当前钱包 " +
                            ShortAddr(connected) + "，请再点一次登录");
                    }
                    else
                    {
                        await PostCloudAuthResultAsync(id, "", "", "未获取到钱包地址");
                    }
                    return;
                }
                var signed = await walletSign.RequestAsync(
                    "personal_sign", new object?[] { message, signAddress }, CloudAuthOrigin,
                    strict: true, forceConnect: false);
                var signature = signed.ValueKind == JsonValueKind.String
                    ? signed.GetString() ?? ""
                    : "";
                if (signature.Length == 0)
                {
                    await PostCloudAuthResultAsync(id, "", "", "签名结果为空");
                    return;
                }
                await PostCloudAuthResultAsync(id, connected, signature, "");
                StartCloudSignCloseWatch();
            }
            catch (Exception ex)
            {
                Log.Write("cloud auth: wallet request failed: " + ex.Message);
                await PostCloudAuthResultAsync(id, "", "", ex.Message);
            }
            finally
            {
                cloudAuthGate.Release();
            }
        }
        catch (Exception ex)
        {
            Log.Write("cloud auth: handler failed: " + ex.Message);
        }
    }

    private async Task HandleCloudDisconnectAsync(string id)
    {
        try
        {
            Log.Write("cloud auth: disconnect");
            await DisconnectAllWalletsAsync();
            await PostCloudAuthResultAsync(id, "", "", "");
        }
        catch (Exception ex)
        {
            Log.Write("cloud auth: disconnect failed: " + ex.Message);
            await PostCloudAuthResultAsync(id, "", "", ex.Message);
        }
    }

    private async Task ExpireCloudSessionCookiesAsync()
    {
        var web = core;
        if (web is null) return;

        string cookieName = "";
        string cookieValue = "";
        try
        {
            var cookies = await web.CookieManager.GetCookiesAsync(ApiOrigin + "/");
            var session = cookies.FirstOrDefault(c =>
                c.Value.Length > 0 &&
                (string.Equals(c.Name, SessionCookie, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(c.Name, LegacyCookie, StringComparison.OrdinalIgnoreCase)));
            if (session is not null)
            {
                cookieName = session.Name;
                cookieValue = session.Value;
            }
        }
        catch (Exception ex)
        {
            Log.Write("cloud auth: cookie read failed: " + ex.Message);
        }

        if (cookieName.Length > 0)
        {
            try
            {
                using var request = new HttpRequestMessage(
                    HttpMethod.Post, ApiOrigin + "/api/auth/logout");
                request.Headers.TryAddWithoutValidation(
                    "Cookie", cookieName + "=" + cookieValue);
                request.Headers.TryAddWithoutValidation("Origin", AppOrigin);
                using var response = await cloudHttp.SendAsync(request);
                Log.Write("cloud auth: logout HTTP " + (int)response.StatusCode);
            }
            catch (Exception ex)
            {
                Log.Write("cloud auth: logout best-effort failed: " + ex.Message);
            }
        }

        try
        {
            foreach (var origin in new[] { ApiOrigin + "/", AppOrigin + "/" })
            {
                var cookies = await web.CookieManager.GetCookiesAsync(origin);
                foreach (var c in cookies.Where(c =>
                             string.Equals(c.Name, SessionCookie, StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(c.Name, LegacyCookie, StringComparison.OrdinalIgnoreCase)))
                    web.CookieManager.DeleteCookie(c);
            }
            LastApiHadSessionCookie = false;
            var remaining = new List<string>();
            for (var attempt = 0; attempt < 5; attempt++)
            {
                await Task.Delay(attempt == 0 ? 100 : 200);
                remaining.Clear();
                foreach (var origin in new[] { ApiOrigin + "/", AppOrigin + "/" })
                {
                    var cookies = await web.CookieManager.GetCookiesAsync(origin);
                    foreach (var c in cookies.Where(c =>
                                 string.Equals(c.Name, SessionCookie, StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(c.Name, LegacyCookie, StringComparison.OrdinalIgnoreCase)))
                    {
                        remaining.Add(c.Name);
                        web.CookieManager.DeleteCookie(c);
                    }
                }
                if (remaining.Count == 0) break;
            }
            if (remaining.Count > 0)
            {
                await Task.Delay(300);
                remaining.Clear();
                foreach (var origin in new[] { ApiOrigin + "/", AppOrigin + "/" })
                {
                    var cookies = await web.CookieManager.GetCookiesAsync(origin);
                    remaining.AddRange(cookies
                        .Where(c => string.Equals(c.Name, SessionCookie, StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(c.Name, LegacyCookie, StringComparison.OrdinalIgnoreCase))
                        .Select(c => c.Name));
                }
            }
            if (remaining.Count == 0)
                Log.Write("cloud auth: session cookies verified absent");
            else
                Log.Write("cloud auth: session cookie deletion incomplete: " +
                          string.Join(",", remaining.Distinct()));
        }
        catch (Exception ex)
        {
            Log.Write("cloud auth: cookie delete failed: " + ex.Message);
        }
    }

    private async Task PostCloudAuthResultAsync(
        string id, string address, string signature, string error)
    {
        var web = core;
        if (web is null || !IsMainOrigin(web.Source)) return;
        try
        {
            var js = "window.__dewebLiveWalletAddress=" + JsonSerializer.Serialize(address) + ";" +
                     "window.__dewebCloudAuthResult(" +
                     JsonSerializer.Serialize(id) + "," +
                     JsonSerializer.Serialize(address) + "," +
                     JsonSerializer.Serialize(signature) + "," +
                     JsonSerializer.Serialize(error) + ");";
            await web.ExecuteScriptAsync(js);
        }
        catch (Exception ex)
        {
            Log.Write("cloud auth: result post failed: " + ex.Message);
        }
    }

    private WalletWindow GetOrCreateWalletWindow()
    {
        if (walletWindow is not null)
        {
            if (!walletWindow.IsVisible)
                walletWindow.Show();
            walletWindow.Activate();
            return walletWindow;
        }
        walletWindow = new WalletWindow();
        walletWindow.AccountsChanged += accounts =>
        {
            if (accounts.Length == 0)
                SiteWindow.DisconnectAllWallets();
            else
                SiteWindow.UpdateAllWalletAccounts(accounts);
        };
        walletWindow.DisconnectAllRequested += () => _ = DisconnectAllWalletsAsync();
        walletWindow.Closed += (_, _) => walletWindow = null;
        walletWindow.Show();
        walletWindow.Activate();
        return walletWindow;
    }

    private async Task CloseWalletAfterVerifyAsync()
    {
        await Task.Delay(700);
        CloseWalletAfterCloudLogin();
    }

    private void CloseWalletAfterCloudLogin()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(CloseWalletAfterCloudLogin);
            return;
        }
        var wallet = walletWindow;
        if (wallet is null || !wallet.IsVisible)
            return;
        if (wallet.PendingCount > 0)
        {
            Log.Write("cloud login: wallet has pending request; not auto-closing");
            return;
        }
        try
        {
            wallet.Close();
            Log.Write("cloud login: wallet window auto-closed");
        }
        catch (Exception ex)
        {
            Log.Write("cloud login: wallet auto-close failed: " + ex.Message);
        }
    }

    private static string ShortAddr(string address)
    {
        if (string.IsNullOrEmpty(address)) return "(none)";
        return address.Length <= 14
            ? address
            : address[..6] + "…" + address[^4..];
    }

    private static string SafeLogUrl(string? url)
    {
        try
        {
            return Uri.TryCreate(url, UriKind.Absolute, out var uri)
                ? uri.GetLeftPart(UriPartial.Path)
                : "(invalid)";
        }
        catch
        {
            return "(invalid)";
        }
    }

    private async Task SyncLiveWalletAddressAsync(string address)
    {
        if (core is null || !IsMainOrigin(core.Source) || string.IsNullOrEmpty(address)) return;
        try
        {
            var js = "(function(a){try{window.__dewebLiveWalletAddress=a;" +
                     "window.__dewebWalletDisconnected=false;return 'ok'}" +
                     "catch(e){return 'err:'+e.message}})(" +
                     JsonSerializer.Serialize(address.ToLowerInvariant()) + ")";
            var result = await core.ExecuteScriptAsync(js);
            Log.Write("cloud auth: live wallet synced · " + result);
        }
        catch (Exception ex)
        {
            Log.Write("cloud auth: live wallet sync failed: " + ex.Message);
        }
    }

    private async Task OpenProAsync()
    {
        if (core is null || !IsMainOrigin(core.Source)) return;
        try
        {
            // The web shell's openPro() posts deweb_open_pro and returns before
            // showing its own modal. Temporarily hide the bridge, click the
            // existing Pro button, then restore it: this lets the page's local
            // buildPro() render the same Pro/membership panel as mobile.
            const string js = """
                (function(){
                  try{
                    var btn = document.getElementById('deskPro');
                    if (!btn) return 'no-button';
                    var old = window.dewebBridge;
                    try{
                      window.dewebBridge = null;
                      btn.click();
                      return 'clicked';
                    } finally {
                      try{ window.dewebBridge = old; }catch(e){}
                    }
                  }catch(e){ return 'err:'+String((e&&e.message)||e); }
                })()
                """;
            var result = await core.ExecuteScriptAsync(js);
            Log.Write("main: openPro " + result);
        }
        catch (Exception ex)
        {
            Log.Write("main: openPro failed: " + ex.Message);
        }
    }

    private void OpenPro_Click(object sender, RoutedEventArgs e)
    {
        _ = OpenProAsync();
    }

    private async Task DisconnectAllWalletsAsync()
    {
        await walletResetGate.WaitAsync();
        try
        {
            Log.Write("main: disconnect all wallets");
            cloudLoginStarted = false;
            try { cloudWatchCts?.Cancel(); } catch { }
            try { File.WriteAllText(WalletResetMarker, DateTimeOffset.UtcNow.ToString("O")); } catch { }

            // Local state first: never wait for a network logout before the
            // user-visible wallet and site state is cleared.
            if (core is not null && IsMainOrigin(core.Source))
            {
                try
                {
                    await core.ExecuteScriptAsync(
                        "(function(){try{" +
                        "window.__dewebLiveWalletAddress='';" +
                        "window.__dewebCloudAddress='';" +
                        "window.__dewebWalletDisconnected=true;" +
                        "try{localStorage.removeItem('deweb.cloud.membership.token.v1');}catch(e){}" +
                        "try{if(typeof window.disconnectWallet==='function')window.disconnectWallet().catch(function(){});}catch(e){}" +
                        "window.dispatchEvent(new Event('deweb-wallet-disconnected'));" +
                        "window.dispatchEvent(new Event('deweb-cloud-disconnected'));" +
                        "return 'ok'}catch(e){return 'err:'+e.message}})()");
                }
                catch (Exception ex)
                {
                    Log.Write("main: main-page disconnect failed: " + ex.Message);
                }
            }
            if (walletWindow is not null)
            {
                walletWindow.CancelPending();
                await walletWindow.DisconnectWalletAsync();
                walletWindow.ReloadWithReset();
            }
            SiteWindow.DisconnectAllWallets();
            SetStatus("钱包与站点钱包会话已断开");

            // The server logout is best effort and deliberately last.
            await ExpireCloudSessionCookiesAsync();
            SetStatus("所有钱包与站点钱包会话已断开");
        }
        catch (Exception ex)
        {
            Log.Write("main: disconnect all failed: " + ex.Message);
            SetStatus("断开失败: " + ex.Message);
        }
        finally
        {
            walletResetGate.Release();
        }
    }

    private void MenuButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new System.Windows.Controls.ContextMenu
        {
            PlacementTarget = MenuButton,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
        };
        var settings = new System.Windows.Controls.MenuItem { Header = "设置与诊断" };
        settings.Click += (_, _) => OpenSettings_Click(this, new RoutedEventArgs());
        var wallet = new System.Windows.Controls.MenuItem { Header = "钱包页" };
        wallet.Click += (_, _) => OpenWallet_Click(this, new RoutedEventArgs());
        var disconnect = new System.Windows.Controls.MenuItem { Header = "断开全部钱包" };
        disconnect.Click += async (_, _) => await DisconnectAllWalletsAsync();
        var exit = new System.Windows.Controls.MenuItem { Header = "退出" };
        exit.Click += (_, _) => Close();
        menu.Items.Add(settings);
        menu.Items.Add(wallet);
        menu.Items.Add(new System.Windows.Controls.Separator());
        menu.Items.Add(disconnect);
        menu.Items.Add(new System.Windows.Controls.Separator());
        menu.Items.Add(exit);
        menu.IsOpen = true;
    }

    private async Task<string?> TryGetApprovedSitesIfWalletOpenAsync()
    {
        var wallet = walletWindow;
        if (wallet is null) return null;
        return await wallet.GetApprovedSitesJsonAsync();
    }

    private async Task RevokeApprovedSiteAsync(string origin)
    {
        var wallet = GetOrCreateWalletWindow();
        await wallet.RevokeApprovedSiteAsync(origin);
        SiteWindow.RevokeSiteSession(origin);
    }

    private void OpenSettings_Click(object sender, RoutedEventArgs e)
    {        try
        {
            new SettingsWindow(
                wallet: () => OpenWallet_Click(this, new RoutedEventArgs()),
                cloudLogin: StartCloudLoginAsync,
                session: () => OpenSession_Click(this, new RoutedEventArgs()),
                verify: () => Verify_Click(this, new RoutedEventArgs()),
                bridgeTest: () => BridgeTest_Click(this, new RoutedEventArgs()),
                disconnectAll: DisconnectAllWalletsAsync,
                approvedSites: TryGetApprovedSitesIfWalletOpenAsync,
                revokeSite: RevokeApprovedSiteAsync)
            { Owner = this }.ShowDialog();
        }
        catch (Exception ex)
        {
            Log.Write("settings: open failed: " + ex.Message);
        }
    }

    private static string FirstAddress(JsonElement result)
    {
        try
        {
            if (result.ValueKind == JsonValueKind.Array && result.GetArrayLength() > 0)
                return result[0].GetString() ?? "";
            if (result.ValueKind == JsonValueKind.String)
                return result.GetString() ?? "";
        }
        catch { }
        return "";
    }

    private static bool IsMainOrigin(string? source)
    {
        if (!Uri.TryCreate(source, UriKind.Absolute, out var uri)) return false;
        return string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
               && uri.IsDefaultPort
               && string.Equals(uri.Host, "app.dewebdesk.link", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasProBridgeVersion(JsonElement root)
    {
        if (!root.TryGetProperty("bridgeVersion", out var version)
            || version.ValueKind != JsonValueKind.Number
            || !version.TryGetInt32(out var n) || n != 1)
            return false;
        if (root.TryGetProperty("params", out var parameters)
            && parameters.ValueKind == JsonValueKind.Array
            && parameters.GetArrayLength() > 0)
            return false;
        return true;
    }

    private static bool IsValidCloudSignMessage(string message)
    {
        if (message.Length == 0 || message.Length > 420) return false;
        return Regex.IsMatch(
            message,
            "^DeWEB Cloud Sync\\nAddress: 0x[0-9a-fA-F]{40}\\nNonce: [0-9a-fA-F]{32}\\n" +
            "Issued At: [^\\n]+\\n(?:Origin: [^\\n]{1,200}\\n)?Chain: BSC$",
            RegexOptions.CultureInvariant);
    }

    private static string CloudMessageAddress(string message)
    {
        var match = Regex.Match(message, "(?m)^Address: (0x[0-9a-fA-F]{40})$");
        return match.Success ? match.Groups[1].Value : "";
    }

    private static JsonElement ParsePayload(string raw)
    {
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.String)
        {
            using var inner = JsonDocument.Parse(root.GetString() ?? "{}");
            return inner.RootElement.Clone();
        }
        return root.Clone();
    }

    private async Task RunSiteSelfTestAsync()
    {
        try
        {
            Log.Write("site selftest: start");
            var url = string.IsNullOrWhiteSpace(initialSiteUrl)
                ? "https://example.com/"
                : initialSiteUrl;
            var site = new SiteWindow(url, GetOrCreateWalletWindow, chainHint: initialSiteChain ?? "");
            site.Show();
            var site2 = new SiteWindow(url, GetOrCreateWalletWindow, chainHint: initialSiteChain ?? "");
            site2.Show();
            await Task.WhenAll(site.RunSelfTestAsync(), site2.RunSelfTestAsync());
            Log.Write("site selftest: two same-host windows isolated");
            Log.Write("site selftest: done");
            site.Close();
            site2.Close();
            await Task.Delay(400);
            ShutdownSelfTest(0);
        }
        catch (Exception ex)
        {
            Log.Write("site selftest: failed: " + ex.Message);
            ShutdownSelfTest(5);
        }
    }

    private async Task RunSelfTestAsync()
    {
        try
        {
            Log.Write("selftest: start");
            if (lastRead is not null)
                Log.Write($"selftest: main {lastRead.Sha256} size={lastRead.Bytes.Length} " +
                          $"chunks={lastRead.ChunkCount}");
            else
                Log.Write("selftest: main was not chain-verified");

            try
            {
                var manifest = await chain.ReadManifestAsync();
                Log.Write("selftest: manifest paths=" +
                          string.Join(",", manifest.Paths) +
                          " fallback=" + (manifest.Fallback.Length == 0 ? "(none)" : manifest.Fallback));
                foreach (var subPath in manifest.Paths.Where(
                             p => !string.Equals(p, "index.html", StringComparison.OrdinalIgnoreCase)))
                {
                    var sub = await chain.ReadFileAsync(subPath);
                    Log.Write("selftest: subresource " + subPath + "=" +
                              (sub is null
                                  ? "404"
                                  : sub.Sha256[..12] + "… · " + sub.Bytes.Length + " B"));
                }
                var missing = await chain.ReadFileAsync("__deweb_poc_missing__");
                Log.Write("selftest: missing subresource=" +
                          (missing is null ? "404" : "UNEXPECTED 200"));
            }
            catch (Exception ex)
            {
                Log.Write("selftest: manifest read failed: " + ex.Message);
            }

            var bridge = await core!.ExecuteScriptAsync("typeof window.dewebCloudAuth");
            Log.Write("selftest: cloud bridge=" + bridge);
            var nativeOpen = await core.ExecuteScriptAsync(
                "typeof (window.dewebNative && window.dewebNative.openSite)");
            Log.Write("selftest: desktop openSite=" + nativeOpen);
            var openProbe = await core.ExecuteScriptAsync(
                "(function(){try{window.dewebNative.openSite(" +
                "'https://example.com/','bsc');return 'sent'}" +
                "catch(e){return 'err:'+e.message}})()");
            Log.Write("selftest: desktop openSite probe=" + openProbe);
            await Task.Delay(900);
            var deskActions = await core.ExecuteScriptAsync(
                "(function(){return JSON.stringify({settings:!!document.getElementById('deskSettings')," +
                "disconnect:!!document.getElementById('deskDisconnectAll')});})()");
            Log.Write("selftest: desktop tray actions=" + deskActions);
            await OpenProAsync();
            await Task.Delay(350);
            var proMask = await core.ExecuteScriptAsync(
                "(function(){var m=document.getElementById('proMask');" +
                "return JSON.stringify({exists:!!m,on:!!(m&&m.classList.contains('on'))});})()");
            Log.Write("selftest: pro modal=" + proMask);
            Log.Write("selftest: site windows=" + siteWindows.Count);
            var webviewType = await core.ExecuteScriptAsync(
                "JSON.stringify({chrome:typeof chrome,wv:typeof (window.chrome&&chrome.webview)," +
                "post:typeof (window.chrome&&chrome.webview&&chrome.webview.postMessage)})");
            Log.Write("selftest: chrome.webview=" + webviewType);
            var direct = await core.ExecuteScriptAsync(
                "(function(){try{chrome.webview.postMessage(JSON.stringify(" +
                "{id:'poc-direct',method:'sign',message:'ATTACK'}));return 'ok'}" +
                "catch(e){return 'err:'+e.message}})()");
            Log.Write("selftest: direct webview post=" + direct);

            // Validate the native -> wallet page -> native request/response path
            // without opening a QR/signing flow.
            try
            {
                var wallet = GetOrCreateWalletWindow();
                var chainId = await wallet.RequestAsync(
                    "eth_chainId", Array.Empty<object?>(), CloudAuthOrigin,
                    strict: false, forceConnect: false);
                Log.Write("selftest: wallet eth_chainId=" + chainId);
                wallet.Close();
            }
            catch (Exception ex)
            {
                Log.Write("selftest: wallet bridge failed: " + ex.Message);
            }

            var bad = await core.ExecuteScriptAsync(
                "(function(){try{window.dewebCloudAuth.sign('poc-bad','ATTACK');" +
                "return 'sent'}catch(e){return 'err:'+e.message}})()");
            Log.Write("selftest: bad sign probe=" + bad);
            await Task.Delay(250);

            var diag = new SessionDiagnosticsWindow(
                () => core, NavigateToApp, () => LastApiHadSessionCookie);
            await diag.RunHeadlessSelfTestAsync();
            Log.Write("selftest: last API request had session cookie=" +
                      LastApiHadSessionCookie);
            diag.Close();

            var realSession = false;
            try
            {
                var cookies = await core.CookieManager.GetCookiesAsync(ApiOrigin + "/");
                realSession = cookies.Any(c =>
                    c.Value.Length > 0 &&
                    (string.Equals(c.Name, SessionCookie, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(c.Name, LegacyCookie, StringComparison.OrdinalIgnoreCase)));
            }
            catch { }

            if (realSession)
            {
                Log.Write("selftest: real session present; disconnect probe skipped");
            }
            else
            {
                var disco = await core.ExecuteScriptAsync(
                    "(function(){try{window.dewebCloudAuth.disconnect('poc-disconnect');" +
                    "return 'sent'}catch(e){return 'err:'+e.message}})()");
                Log.Write("selftest: disconnect probe=" + disco);
                await Task.Delay(400);
            }

            Log.Write("selftest: done");
            await Task.Delay(500);
            ShutdownSelfTest(0);
        }
        catch (Exception ex)
        {
            Log.Write("selftest: failed: " + ex.Message);
            ShutdownSelfTest(4);
        }
    }

    private static void ShutdownSelfTest(int code)
    {
        try { Application.Current.Shutdown(code); } catch { }
    }

    private void OpenDesktopSite(JsonElement root)
    {
        try
        {
            if (!root.TryGetProperty("params", out var parameters)
                || parameters.ValueKind != JsonValueKind.Array
                || parameters.GetArrayLength() == 0)
                return;
            var url = parameters[0].ValueKind == JsonValueKind.String
                ? parameters[0].GetString() ?? ""
                : "";
            var chain = parameters.GetArrayLength() > 1
                        && parameters[1].ValueKind == JsonValueKind.String
                ? parameters[1].GetString() ?? ""
                : "web";
            if (!SiteWindow.IsSafeSiteUrl(url))
            {
                Log.Write("main: desktop openSite rejected invalid URL");
                return;
            }
            var hint = SiteWindow.NormalizeChain(chain);
            // Empty hint means "let SiteWindow infer from the URL"; never
            // silently convert an unknown/web hint into BSC here.
            Log.Write($"main: desktop openSite {SafeLogUrl(url)} chain={chain}");
            OpenSiteWindow(url, chainHint: hint);
        }
        catch (Exception ex)
        {
            Log.Write("main: desktop openSite failed: " + ex.Message);
        }
    }

    private async void CloudLogin_Click(object sender, RoutedEventArgs e)
    {
        await StartCloudLoginAsync();
    }

    private async Task StartCloudLoginAsync()
    {
        if (cloudLoginStarted)
        {
            SetStatus("云同步登录已在进行中…");
            return;
        }
        cloudLoginStarted = true;
        try
        {
            var web = core;
            if (web is null || !IsMainOrigin(web.Source))
            {
                SetStatus("主容器尚未加载完成");
                cloudLoginStarted = false;
                return;
            }

            var existing = await FindSessionCookieAsync();
            if (existing is not null)
            {
                Log.Write("cloud login: existing session cookie found · " +
                          existing.Value.Length + " chars · " +
                          $"httpOnly={existing.IsHttpOnly} secure={existing.IsSecure} " +
                          $"sameSite={existing.SameSite} host={existing.Domain}");
                if (await CheckCloudSessionAsync(existing))
                    return;
                Log.Write("cloud login: existing cookie rejected; clearing it");
                await ExpireCloudSessionCookiesAsync();
            }

            const string js = """
                              (function(){
                                try{
                                  if(!window.DeWEBCloudMembership) return 'no-cloud';
                                  window.DeWEBCloudMembership.refresh();
                                  var n=0;
                                  var t=setInterval(function(){
                                    var b=document.getElementById('cmLogin');
                                    if(b && !b.disabled){
                                      clearInterval(t);
                                      b.click();
                                      window.__dewebPocCloudLogin='clicked';
                                    } else if(++n>150){
                                      clearInterval(t);
                                      window.__dewebPocCloudLogin='timeout';
                                    }
                                  },100);
                                  return 'scheduled';
                                }catch(e){return 'err:'+e.message}
                              })()
                              """;
            var result = await web.ExecuteScriptAsync(js);
            Log.Write("cloud login: trigger=" + result);
            SetStatus("云同步登录：请打开钱包页扫码并在 OKX 中确认签名…");
            cloudWatchCts?.Cancel();
            cloudWatchCts?.Dispose();
            cloudWatchCts = new CancellationTokenSource();
            await WatchCloudLoginAsync(cloudWatchCts.Token);
        }
        catch (Exception ex)
        {
            Log.Write("cloud login: start failed: " + ex.Message);
            SetStatus("云同步登录启动失败: " + ex.Message);
        }
        finally
        {
            cloudLoginStarted = false;
        }
    }

    private void StartCloudSignCloseWatch()
    {
        if (Interlocked.Exchange(ref cloudSignCloseWatch, 1) == 1)
            return;
        _ = WatchCloudSignCloseAsync();
    }

    private async Task WatchCloudSignCloseAsync()
    {
        try
        {
            // Page-driven cloud login calls native connect/sign directly, so
            // StartCloudLoginAsync's watcher is not running. Poll the session
            // cookie briefly after a successful signature and close the wallet
            // window as Android's CloudAuthActivity does.
            for (var i = 0; i < 15; i++)
            {
                await Task.Delay(1000);
                var cookie = await FindSessionCookieAsync();
                if (cookie is not null && await CheckCloudSessionAsync(cookie))
                {
                    Log.Write("cloud login: session verified after sign; closing wallet");
                    CloseWalletAfterCloudLogin();
                    return;
                }
            }
            Log.Write("cloud login: no session after sign within 15s; wallet kept open");
        }
        finally
        {
            Interlocked.Exchange(ref cloudSignCloseWatch, 0);
        }
    }

    private async Task WatchCloudLoginAsync(CancellationToken ct)
    {
        for (var i = 0; i < 150; i++)
        {
            try { await Task.Delay(2000, ct); }
            catch (OperationCanceledException) { return; }
            if (ct.IsCancellationRequested) return;
            var cookie = await FindSessionCookieAsync();
            if (cookie is not null)
            {
                Log.Write("cloud login: session cookie present · " +
                          cookie.Value.Length + " chars · " +
                          $"httpOnly={cookie.IsHttpOnly} secure={cookie.IsSecure} " +
                          $"sameSite={cookie.SameSite} host={cookie.Domain}");
                await Task.Delay(400);
                if (await CheckCloudSessionAsync(cookie))
                {
                    SetStatus("CLOUD LOGIN OK · /auth/session verified");
                    await Task.Delay(500);
                    CloseWalletAfterCloudLogin();
                    return;
                }
                Log.Write("cloud login: cookie present but /auth/session failed; waiting…");
            }
            if (i % 5 == 0)
                Log.Write("cloud login: waiting for OKX scan/signature…");
        }
        Log.Write("cloud login: timed out after 5 minutes");
        SetStatus("云同步登录超时；请重试或检查 OKX App");
    }

    private async Task<CoreWebView2Cookie?> FindSessionCookieAsync()
    {
        var web = core;
        if (web is null) return null;
        try
        {
            var cookies = await web.CookieManager.GetCookiesAsync(ApiOrigin + "/");
            return cookies.FirstOrDefault(c =>
                c.Value.Length > 0 &&
                (string.Equals(c.Name, SessionCookie, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(c.Name, LegacyCookie, StringComparison.OrdinalIgnoreCase)));
        }
        catch (Exception ex)
        {
            Log.Write("cloud login: cookie read failed: " + ex.Message);
            return null;
        }
    }

    private async Task<bool> CheckCloudSessionAsync(CoreWebView2Cookie cookie)
    {
        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get, ApiOrigin + "/api/auth/session");
            request.Headers.TryAddWithoutValidation(
                "Cookie", cookie.Name + "=" + cookie.Value);
            request.Headers.TryAddWithoutValidation("Origin", AppOrigin);
            using var response = await cloudHttp.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            var detail = "";
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("address", out var addr))
                {
                    var a = addr.GetString() ?? "";
                    detail = a.Length > 14 ? " · " + a[..8] + "…" + a[^6..] : "";
                }
                else if (doc.RootElement.TryGetProperty("error", out var err))
                {
                    detail = " · " + err.GetString();
                }
            }
            catch { }
            Log.Write($"cloud login: native /auth/session HTTP {(int)response.StatusCode}{detail}");
            if (response.IsSuccessStatusCode)
                SetStatus("CLOUD LOGIN OK · /auth/session HTTP 200" + detail);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            Log.Write("cloud login: session check failed: " + ex.Message);
            return false;
        }
    }

    private async void Verify_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SetStatus("正在重新读取链上主容器…");
            var result = await chain.ReadMainAsync(forceRefresh: true);
            lastRead = result;
            SetStatus("已校验 · X Layer");
            Log.Write("main: manual chain re-verify OK");
            core?.Reload();
        }
        catch (Exception ex)
        {
            Log.Write("main: manual chain re-verify failed: " + ex.Message);
            SetStatus("重新校验失败：" + ex.Message);
        }
    }

    private void OpenWallet_Click(object sender, RoutedEventArgs e)
    {
        GetOrCreateWalletWindow();
    }

    private void OpenSite_Click(object sender, RoutedEventArgs e)
    {
        OpenSiteWindow("https://example.com/");
    }

    private void OpenSiteWindow(
        string url, string? clickText = null, string? clickText2 = null,
        string chainHint = "")
    {
        var window = new SiteWindow(
            url, GetOrCreateWalletWindow, clickText, clickText2, chainHint);
        siteWindows.Add(window);
        window.Closed += (_, _) => siteWindows.Remove(window);
        window.Show();
    }

    private void OpenSession_Click(object sender, RoutedEventArgs e)
    {
        if (sessionWindow is { IsVisible: true })
        {
            sessionWindow.Activate();
            return;
        }
        sessionWindow = new SessionDiagnosticsWindow(
            () => core, NavigateToApp, () => LastApiHadSessionCookie)
        {
            Owner = this
        };
        sessionWindow.Closed += (_, _) => sessionWindow = null;
        sessionWindow.Show();
    }

    private void NavigateToApp()
    {
        if (core is null) return;
        if (string.Equals(core.Source, MainUrl, StringComparison.OrdinalIgnoreCase))
            core.Reload();
        else
            core.Navigate(MainUrl);
    }

    private void BridgeTest_Click(object sender, RoutedEventArgs e)
    {
        if (walletWindow == null)
        {
            SetStatus("先打开钱包页再测桥");
            return;
        }
        walletWindow.SendPocPing("hello from WPF shell");
        SetStatus("bridge: ping sent to wallet");
    }

    private async Task HideMainLoadingAfterPaintAsync()
    {
        if (core is not null)
        {
            try
            {
                const string arm = """
                    (function(){
                      try{
                        if(document.documentElement.getAttribute('data-deweb-paint')==='1') return;
                        var mark=function(){
                          requestAnimationFrame(function(){
                            requestAnimationFrame(function(){
                              document.documentElement.setAttribute('data-deweb-paint','1');
                            });
                          });
                        };
                        if(document.readyState!=='loading') mark();
                        else document.addEventListener('DOMContentLoaded',mark,{once:true});
                      }catch(e){}
                    })()
                    """;
                await core.ExecuteScriptAsync(arm);
                for (var i = 0; i < 40; i++)
                {
                    var p = await core.ExecuteScriptAsync(
                        "document.documentElement&&document.documentElement.getAttribute('data-deweb-paint')==='1'?'1':'0'");
                    if (p == "1") break;
                    await Task.Delay(16);
                }
            }
            catch (Exception ex)
            {
                Log.Write("main: first paint probe failed: " + ex.Message);
            }
        }
        await HideMainLoadingAsync();
    }

    private async Task HideMainLoadingAsync()
    {
        await Task.Delay(80);
        MainWeb.Visibility = Visibility.Visible;
        MainLoading.Visibility = Visibility.Collapsed;
    }

    private void ShowMainLoadingError(string text)
    {
        MainLoading.Visibility = Visibility.Visible;
        MainLoadingText.Text = text;
        MainLoadingBar.Visibility = Visibility.Collapsed;
        MainRetryButton.Visibility = Visibility.Visible;
        MainWeb.Visibility = Visibility.Collapsed;
    }

    private void MainRetry_Click(object sender, RoutedEventArgs e)
    {
        MainLoadingText.Text = "正在重试读取链上主容器…";
        MainLoadingBar.Visibility = Visibility.Visible;
        MainRetryButton.Visibility = Visibility.Collapsed;
        NavigateToApp();
    }

    internal void SetStatus(string text)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => SetStatus(text));
            return;
        }
        StatusText.Text = text.Length <= 220 ? text : text[..220] + "…";
    }

    private static string SafeContentType(string? declared, string path)
    {
        var fallback = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".html" or ".htm" => "text/html; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".js" or ".mjs" => "application/javascript; charset=utf-8",
            ".json" => "application/json; charset=utf-8",
            ".svg" => "image/svg+xml",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".woff" => "font/woff",
            ".woff2" => "font/woff2",
            ".txt" => "text/plain; charset=utf-8",
            _ => "application/octet-stream"
        };
        if (string.IsNullOrWhiteSpace(declared)) return fallback;
        var value = declared.Split(';')[0].Trim().ToLowerInvariant();
        if (value.Length == 0 || value.Contains('\r') || value.Contains('\n'))
            return fallback;
        var allowed = value.StartsWith("text/", StringComparison.Ordinal)
                      || value is "application/javascript" or "application/json"
                          or "application/octet-stream" or "image/svg+xml"
                          or "image/png" or "image/jpeg" or "image/gif"
                          or "image/webp" or "font/woff" or "font/woff2";
        if (!allowed) return fallback;
        return value.StartsWith("text/", StringComparison.Ordinal)
            ? value + "; charset=utf-8"
            : value;
    }

    private static string ErrorPage(string title, string detail) =>
        "<!doctype html><html><meta charset=\"utf-8\"><body style=\"background:#07110c;color:#e8f5ec;font:14px system-ui;padding:32px\">" +
        "<h2 style=\"color:#ff8e7a\">" + System.Net.WebUtility.HtmlEncode(title) + "</h2>" +
        "<pre style=\"white-space:pre-wrap;color:#91aa9a\">" + System.Net.WebUtility.HtmlEncode(detail) + "</pre>" +
        "</body></html>";
}


