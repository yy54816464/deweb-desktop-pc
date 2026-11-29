using Microsoft.Web.WebView2.Core;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;

namespace DeWebPcShellPoc;

/// <summary>
/// Read-only-ish cloud session diagnostics. It can inspect the HttpOnly
/// __Host-deweb_session cookie via WebView2's CookieManager, verify that the
/// cookie is attached to a browser request, and clear the session. Cookie values
/// are never rendered or logged; only names and lengths are shown.
/// </summary>
public partial class SessionDiagnosticsWindow : Window
{
    private const string ApiOrigin = "https://api.dewebdesk.link";
    private const string AppOrigin = "https://app.dewebdesk.link";
    private const string SessionCookie = "__Host-deweb_session";
    private const string LegacyCookie = "deweb_session";

    private readonly Func<CoreWebView2?> getCore;
    private readonly Action openCloud;
    private readonly Func<bool>? sessionCookieObserver;
    private readonly HttpClient http = new(new HttpClientHandler { UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(12)
    };
    private readonly List<string> apiEvents = new();

    public SessionDiagnosticsWindow(
        Func<CoreWebView2?> getCore, Action openCloud, Func<bool>? sessionCookieObserver = null)
    {
        InitializeComponent();
        this.getCore = getCore;
        this.openCloud = openCloud;
        this.sessionCookieObserver = sessionCookieObserver;
        Loaded += async (_, _) => await RefreshCookiesAsync();
    }

    public void AddApiEvent(string path, int status, bool hasSetCookie)
    {
        var line = $"{DateTime.Now:HH:mm:ss}  {path}  -> {status}" +
                   (hasSetCookie ? "  [Set-Cookie]" : "");
        apiEvents.Insert(0, line);
        while (apiEvents.Count > 30) apiEvents.RemoveAt(apiEvents.Count - 1);
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(RefreshApiLog);
            return;
        }
        RefreshApiLog();
    }

    private void RefreshApiLog()
    {
        ApiLogText.Text = apiEvents.Count == 0 ? "API events…" : string.Join(Environment.NewLine, apiEvents);
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshCookiesAsync();

    private async Task RefreshCookiesAsync()
    {
        try
        {
            SetBusy(true);
            var core = getCore();
            if (core is null)
            {
                ReportText.Text = "WebView2 尚未初始化。";
                return;
            }

            var sb = new StringBuilder();
            sb.AppendLine("CORE COOKIES");
            sb.AppendLine("============");
            foreach (var uri in new[] { ApiOrigin + "/", AppOrigin + "/" })
            {
                sb.AppendLine();
                sb.AppendLine(uri);
                var cookies = await core.CookieManager.GetCookiesAsync(uri);
                if (cookies.Count == 0)
                {
                    sb.AppendLine("  (none)");
                    continue;
                }
                foreach (var c in cookies.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                {
                    var expires = c.IsSession ? "session" : c.Expires.ToString("u");
                    sb.AppendLine(
                        $"  {c.Name}  domain={c.Domain}  path={c.Path}  " +
                        $"secure={c.IsSecure}  httpOnly={c.IsHttpOnly}  " +
                        $"sameSite={c.SameSite}  expires={expires}");
                    sb.AppendLine($"      value=<hidden {c.Value.Length} chars>");
                }
            }

            var apiSession = await FindSessionCookieAsync(core, ApiOrigin + "/");
            sb.AppendLine();
            sb.AppendLine("SESSION STATE");
            sb.AppendLine("=============");
            sb.AppendLine(apiSession is null
                ? "  no __Host-deweb_session for api.dewebdesk.link"
                : $"  {apiSession.Name} present · {apiSession.Value.Length} chars · " +
                  $"httpOnly={apiSession.IsHttpOnly} · secure={apiSession.IsSecure} · " +
                  $"sameSite={apiSession.SameSite}");

            ReportText.Text = sb.ToString();
            SetStatus("cookie snapshot refreshed");
            Log.Write("cookie: snapshot refreshed; session=" + (apiSession is null ? "absent" : "present"));
        }
        catch (Exception ex)
        {
            ReportText.Text = "Cookie 读取失败：" + ex.Message;
            SetStatus("cookie read failed");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void Test_Click(object sender, RoutedEventArgs e) => await TestSessionAsync(false);

    private async Task TestSessionAsync(bool headless)
    {
        try
        {
            SetBusy(true);
            var core = getCore();
            if (core is null)
            {
                ReportText.Text = "WebView2 尚未初始化。";
                return;
            }

            var sb = new StringBuilder();
            sb.AppendLine("SESSION TEST");
            sb.AppendLine("============");

            // 1. Does CookieManager expose the HttpOnly session cookie?
            var cookie = await FindSessionCookieAsync(core, ApiOrigin + "/");
            sb.AppendLine(cookie is null
                ? "cookie manager: no session cookie"
                : $"cookie manager: {cookie.Name} present ({cookie.Value.Length} chars, value hidden)");

            // 2. Native HTTP read of /auth/session, with the cookie copied from WebView2.
            if (cookie is not null)
            {
                using var request = new HttpRequestMessage(
                    HttpMethod.Get, ApiOrigin + "/api/auth/session");
                request.Headers.TryAddWithoutValidation(
                    "Cookie", cookie.Name + "=" + cookie.Value);
                request.Headers.TryAddWithoutValidation("Origin", AppOrigin);
                using var response = await http.SendAsync(request);
                var body = await response.Content.ReadAsStringAsync();
                sb.AppendLine($"native GET /api/auth/session: HTTP {(int)response.StatusCode} " +
                              DescribeSessionBody(body));
                Log.Write("cookie: native /auth/session HTTP " + (int)response.StatusCode);
            }
            else
            {
                sb.AppendLine("native GET /api/auth/session: skipped (no cookie; expected 401)");
            }

            // 3. Browser fetch from the main document origin. This exercises the real
            //    page origin, credentials:include, CORS, and the WebView2 network stack.
            //    ExecuteScriptAsync does not await a returned Promise, so the page
            //    stores its result and native polls for it.
            var raw = await RunBrowserSessionFetchAsync(core);
            sb.AppendLine("browser fetch /api/auth/session: " + DescribeBrowserResult(raw));
            Log.Write("cookie: browser fetch completed (body not logged)");

            if (sessionCookieObserver is not null)
            {
                var attached = sessionCookieObserver();
                sb.AppendLine("request observer: session cookie attached=" + attached);
                Log.Write("cookie: request observer session cookie=" + attached);
            }

            // 4. CookieManager round-trip with a harmless, non-session probe cookie.
            var probeName = "deweb_poc_probe";
            try
            {
                var existing = (await core.CookieManager.GetCookiesAsync(ApiOrigin + "/"))
                    .FirstOrDefault(c => c.Name == probeName);
                if (existing is not null) core.CookieManager.DeleteCookie(existing);
                var probe = core.CookieManager.CreateCookie(
                    probeName, "1", "api.dewebdesk.link", "/");
                probe.IsSecure = true;
                probe.IsHttpOnly = false;
                probe.SameSite = CoreWebView2CookieSameSiteKind.Lax;
                core.CookieManager.AddOrUpdateCookie(probe);
                var readBack = (await core.CookieManager.GetCookiesAsync(ApiOrigin + "/"))
                    .FirstOrDefault(c => c.Name == probeName);
                sb.AppendLine("cookie manager round-trip: " + (readBack is null ? "FAILED" : "OK"));
                if (readBack is not null) core.CookieManager.DeleteCookie(readBack);
            }
            catch (Exception ex)
            {
                sb.AppendLine("cookie manager round-trip: ERROR " + ex.Message);
            }

            if (cookie is null)
            {
                sb.AppendLine();
                sb.AppendLine("未登录状态符合预期：没有 Cookie 时 /auth/session 应返回 401。");
                sb.AppendLine("端到端登录需要打开钱包页，在 OKX App 中扫码并签名；签名成功后");
                sb.AppendLine("Worker 会 Set-Cookie（HttpOnly / Secure / SameSite=Lax / Path=/）。");
            }

            ReportText.Text = sb.ToString();
            SetStatus(headless ? "session self-test done" : "session test done");
        }
        catch (Exception ex)
        {
            ReportText.Text = "会话测试失败：" + ex.Message;
            SetStatus("session test failed");
            Log.Write("cookie: test failed: " + ex.Message);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private static async Task<string> RunBrowserSessionFetchAsync(CoreWebView2 core)
    {
        const string js = """
                         (async () => {
                           window.__dewebPocSessionResult = '';
                           try {
                             const r = await fetch('https://api.dewebdesk.link/api/auth/session',
                               { credentials: 'include', cache: 'no-store' });
                             let body = '';
                             try { body = (await r.text()).slice(0, 300); } catch (e) {}
                             window.__dewebPocSessionResult =
                               JSON.stringify({ status: r.status, body });
                           } catch (e) {
                             window.__dewebPocSessionResult =
                               JSON.stringify({ error: String((e && e.message) || e) });
                           }
                         })();
                         'started'
                         """;
        await core.ExecuteScriptAsync(js);
        for (var i = 0; i < 50; i++)
        {
            await Task.Delay(100);
            var probe = await core.ExecuteScriptAsync(
                "window.__dewebPocSessionResult || ''");
            var text = UnwrapJsonString(probe);
            if (!string.IsNullOrEmpty(text))
                return text;
        }
        return """{"error":"timeout waiting for fetch"}""";
    }

    private static string UnwrapJsonString(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.ValueKind == JsonValueKind.String
                ? doc.RootElement.GetString() ?? ""
                : raw;
        }
        catch
        {
            return raw;
        }
    }

    /// <summary>Used by --selftest after the main document has loaded.</summary>
    public async Task RunHeadlessSelfTestAsync()
    {
        await RefreshCookiesAsync();
        await TestSessionAsync(true);

        var core = getCore();
        if (core is null) return;

        // With no real login available, prove that WebView2 can store a
        // __Host- HttpOnly/Secure cookie and that the browser attaches it to an
        // API request. The value is deliberately invalid; it is deleted below.
        if (await FindSessionCookieAsync(core, ApiOrigin + "/") is not null)
        {
            Log.Write("selftest: real session cookie present; synthetic host-cookie test skipped");
            return;
        }

        var probeValue = "poc-invalid-" + Guid.NewGuid().ToString("N");
        try
        {
            var probe = core.CookieManager.CreateCookie(
                SessionCookie, probeValue, "api.dewebdesk.link", "/");
            probe.IsHttpOnly = true;
            probe.IsSecure = true;
            probe.SameSite = CoreWebView2CookieSameSiteKind.Lax;
            // Short expiry limits the fallout if the process dies before cleanup.
            probe.Expires = DateTime.Now.AddMinutes(2);
            core.CookieManager.AddOrUpdateCookie(probe);

            var stored = await FindSessionCookieAsync(core, ApiOrigin + "/");
            Log.Write("selftest: synthetic __Host cookie stored=" + (stored is not null));
            if (stored is not null)
                await TestSessionAsync(true);
        }
        catch (Exception ex)
        {
            Log.Write("selftest: synthetic __Host cookie failed: " + ex.Message);
        }
        finally
        {
            try
            {
                var cookies = await core.CookieManager.GetCookiesAsync(ApiOrigin + "/");
                foreach (var c in cookies.Where(c =>
                             c.Name == SessionCookie && c.Value == probeValue))
                    core.CookieManager.DeleteCookie(c);

                CoreWebView2Cookie? stillThere = null;
                for (var i = 0; i < 10; i++)
                {
                    await Task.Delay(100);
                    stillThere = await FindSessionCookieAsync(core, ApiOrigin + "/");
                    if (stillThere is null) break;
                }
                Log.Write("selftest: synthetic __Host cookie cleared=" + (stillThere is null));
            }
            catch (Exception ex)
            {
                Log.Write("selftest: synthetic cookie cleanup failed: " + ex.Message);
            }
            await RefreshCookiesAsync();
        }
    }

    private async void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(
                "清除本机 DeWEB 云会话 Cookie？\n\n只会删除 __Host-deweb_session 和 deweb_session，" +
                "不会断开钱包，也不会删除云端数据。",
                "DeWEB", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;

        try
        {
            SetBusy(true);
            var core = getCore();
            if (core is null) return;

            var cookie = await FindSessionCookieAsync(core, ApiOrigin + "/");
            if (cookie is not null)
            {
                try
                {
                    using var request = new HttpRequestMessage(
                        HttpMethod.Post, ApiOrigin + "/api/auth/logout");
                    request.Headers.TryAddWithoutValidation(
                        "Cookie", cookie.Name + "=" + cookie.Value);
                    request.Headers.TryAddWithoutValidation("Origin", AppOrigin);
                    using var response = await http.SendAsync(request);
                    Log.Write("cookie: logout HTTP " + (int)response.StatusCode);
                }
                catch (Exception ex)
                {
                    Log.Write("cookie: logout failed (cookie still cleared): " + ex.Message);
                }
            }

            foreach (var origin in new[] { ApiOrigin + "/", AppOrigin + "/" })
            {
                var cookies = await core.CookieManager.GetCookiesAsync(origin);
                foreach (var c in cookies.Where(c => IsSessionCookie(c.Name)))
                    core.CookieManager.DeleteCookie(c);
            }
            await RefreshCookiesAsync();
            SetStatus("session cookies cleared");
        }
        catch (Exception ex)
        {
            SetStatus("clear failed: " + ex.Message);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void Cloud_Click(object sender, RoutedEventArgs e)
    {
        openCloud();
        SetStatus("main window navigated to app.dewebdesk.link");
    }

    private static async Task<CoreWebView2Cookie?> FindSessionCookieAsync(
        CoreWebView2 core, string uri)
    {
        var cookies = await core.CookieManager.GetCookiesAsync(uri);
        return cookies.FirstOrDefault(c => IsSessionCookie(c.Name) && c.Value.Length > 0);
    }

    private static bool IsSessionCookie(string name) =>
        string.Equals(name, SessionCookie, StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, LegacyCookie, StringComparison.OrdinalIgnoreCase);

    private static string DescribeSessionBody(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("address", out var addr))
                return "address=" + RedactAddress(addr.GetString());
            if (root.TryGetProperty("error", out var error))
                return "error=" + error.GetString();
        }
        catch
        {
            // fall through
        }
        return "body=" + Truncate(body, 120);
    }

    private static string DescribeBrowserResult(string raw)
    {
        try
        {
            using var outer = JsonDocument.Parse(raw);
            var inner = outer.RootElement.ValueKind == JsonValueKind.String
                ? outer.RootElement.GetString() ?? "{}"
                : raw;
            using var doc = JsonDocument.Parse(inner);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var error))
                return "error=" + error.GetString();
            var status = root.TryGetProperty("status", out var s) ? s.GetInt32() : 0;
            var body = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
            return $"HTTP {status} {DescribeSessionBody(body)}";
        }
        catch
        {
            return Truncate(raw, 160);
        }
    }

    private static string RedactAddress(string? address)
    {
        if (string.IsNullOrEmpty(address) || address.Length < 14) return "(none)";
        return address[..8] + "…" + address[^6..];
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max] + "…";

    private void SetStatus(string text)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => SetStatus(text));
            return;
        }
        StatusText.Text = text;
    }

    private void SetBusy(bool busy)
    {
        RefreshButton.IsEnabled = !busy;
        TestButton.IsEnabled = !busy;
        ClearButton.IsEnabled = !busy;
        CloudButton.IsEnabled = !busy;
    }
}
