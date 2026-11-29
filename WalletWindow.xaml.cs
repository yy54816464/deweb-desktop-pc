using Microsoft.Web.WebView2.Core;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;

namespace DeWebPcShellPoc;

public partial class WalletWindow : Window
{
    private const string WalletOrigin = "https://wallet.dewebdesk.local";
    private const string WalletUrl = WalletOrigin + "/android-wallet.html";

    private static readonly string ResetMarker =
        AppPaths.FilePath("wallet-reset-pending");
    private bool resetOnLoad;
    private bool initialized;
    private readonly TaskCompletionSource<bool> ready =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> pending = new();

    public event Action<string[]>? AccountsChanged;
    public event Action? DisconnectAllRequested;
    public int PendingCount => pending.Count;

    public static async Task<string[]?> TryGetLiveAccountsAsync()
    {
        WalletWindow? wallet = null;
        lock (CurrentGate)
            current?.TryGetTarget(out wallet);
        if (wallet is null || wallet.WalletWeb.CoreWebView2 is null
            || !wallet.ready.Task.IsCompletedSuccessfully)
            return null;
        try
        {
            var raw = await wallet.WalletWeb.CoreWebView2.ExecuteScriptAsync(
                "(function(){try{return JSON.stringify(" +
                "typeof window.__dewebWalletGetAccounts==='function'" +
                "?window.__dewebWalletGetAccounts():null)}catch(e){return 'null'}})()");
            using var doc = JsonDocument.Parse(raw);
            var text = doc.RootElement.ValueKind == JsonValueKind.String
                ? doc.RootElement.GetString()
                : raw;
            if (string.IsNullOrWhiteSpace(text) || text == "null") return null;
            using var inner = JsonDocument.Parse(text);
            if (inner.RootElement.ValueKind != JsonValueKind.Array) return null;
            return inner.RootElement.EnumerateArray()
                .Where(x => x.ValueKind == JsonValueKind.String)
                .Select(x => (x.GetString() ?? "").ToLowerInvariant())
                .Where(x => x.Length > 0)
                .ToArray();
        }
        catch (Exception ex)
        {
            Log.Write("wallet: live accounts probe failed: " + ex.Message);
            return null;
        }
    }

    private static readonly object CurrentGate = new();
    private static WeakReference<WalletWindow>? current;

    public WalletWindow()
    {
        InitializeComponent();
        lock (CurrentGate) current = new WeakReference<WalletWindow>(this);
        Loaded += WalletWindow_Loaded;
        Closing += (_, e) =>
        {
            if (pending.Count == 0) return;
            var answer = MessageBox.Show(
                this,
                "钱包请求还在进行中。关闭会中断当前登录/签名，确定关闭？",
                "DeWEB Wallet",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes)
                e.Cancel = true;
        };
    }

    private async void WalletWindow_Loaded(object sender, RoutedEventArgs e)
    {
        if (initialized) return;
        initialized = true;
        try
        {
            WalletLoading.Visibility = Visibility.Visible;
            WalletWeb.Visibility = Visibility.Collapsed;
            WalletLoadingText.Text = "正在加载 OKX Connect…";
            resetOnLoad = File.Exists(ResetMarker);
            var dataDir = AppPaths.DirPath("webview2-wallet");
            var env = await CoreWebView2Environment.CreateAsync(null, dataDir);
            await WalletWeb.EnsureCoreWebView2Async(env);
            var core = WalletWeb.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.IsWebMessageEnabled = true;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            DownloadGuard.Attach(core, "wallet");
            core.NavigationStarting += (_, args) =>
            {
                if (!IsWalletUrl(args.Uri))
                {
                    args.Cancel = true;
                    Log.Write("wallet: blocked navigation " + args.Uri);
                }
            };
            core.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                if (IsAllowedExternal(args.Uri)) OpenExternal(args.Uri);
                else Log.Write("wallet: blocked popup " + args.Uri);
            };
            core.PermissionRequested += (_, args) =>
            {
                args.State = CoreWebView2PermissionState.Deny;
                Log.Write("wallet: denied permission " + args.PermissionKind);
            };
            core.LaunchingExternalUriScheme += (_, args) =>
            {
                args.Cancel = true;
                if (IsAllowedExternal(args.Uri)) OpenExternal(args.Uri);
                else Log.Write("wallet: blocked external scheme " + args.Uri);
            };

            var walletDir = Path.Combine(AppContext.BaseDirectory, "Assets", "wallet");
            core.SetVirtualHostNameToFolderMapping(
                "wallet.dewebdesk.local", walletDir, CoreWebView2HostResourceAccessKind.Allow);

            var shim = await File.ReadAllTextAsync(Path.Combine(walletDir, "wallet-shim-pc.js"));
            await core.AddScriptToExecuteOnDocumentCreatedAsync(shim);

            core.WebMessageReceived += Core_WebMessageReceived;
            core.NavigationCompleted += (_, args) =>
            {
                if (args.IsSuccess)
                {
                    if (resetOnLoad)
                    {
                        resetOnLoad = false;
                        try { File.Delete(ResetMarker); } catch { }
                    }
                    WalletWeb.Visibility = Visibility.Visible;
                    WalletLoading.Visibility = Visibility.Collapsed;
                    ready.TrySetResult(true);
                    Log.Write("wallet: page loaded");
                    SetStatus("wallet page loaded");
                }
                else
                {
                    WalletLoadingText.Text = "OKX Connect 加载失败：" + args.WebErrorStatus;
                    Log.Write("wallet: navigation failed " + args.WebErrorStatus);
                    ready.TrySetException(new InvalidOperationException(
                        "wallet navigation failed: " + args.WebErrorStatus));
                    SetStatus("wallet navigation failed");
                }
            };
            SetStatus("loading OKX Connect…");
            core.Navigate(WalletUrl + (resetOnLoad ? "?reset=1" : ""));
        }
        catch (Exception ex)
        {
            ready.TrySetException(ex);
            SetStatus("wallet init failed: " + ex.Message);
        }
    }

    public void SendPocPing(string message)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                __walletNative = true,
                payload = new { type = "poc", message }
            });
            WalletWeb.CoreWebView2?.PostWebMessageAsJson(payload);
        }
        catch (Exception ex)
        {
            SetStatus("bridge send failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Sends a wallet request to the embedded OKX Connect page and waits for the
    /// page's sendWalletResponse. Requests are deliberately narrow: cloud auth
    /// only needs eth_requestAccounts and personal_sign.
    /// </summary>
    public async Task<JsonElement> RequestAsync(
        string method,
        object?[] parameters,
        string origin,
        bool strict,
        bool forceConnect,
        string chainHint = "56",
        string windowId = "deweb-cloud",
        bool siteApproved = true,
        bool nativeConfirmed = true)
    {
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var core = WalletWeb.CoreWebView2
                   ?? throw new InvalidOperationException("wallet WebView2 is not ready");

        var id = "cloud-" + method + "-" + Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<JsonElement>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        if (!pending.TryAdd(id, tcs))
            throw new InvalidOperationException("duplicate wallet request id");

        try
        {
            var request = new Dictionary<string, object?>
            {
                ["id"] = id,
                ["origin"] = origin,
                ["method"] = method,
                ["params"] = parameters,
                ["chainHint"] = chainHint,
                ["strict"] = strict,
                ["forceConnect"] = forceConnect,
                ["siteApproved"] = siteApproved,
                ["nativeConfirmed"] = nativeConfirmed,
                ["windowId"] = windowId
            };
            var message = JsonSerializer.Serialize(new
            {
                __walletNative = true,
                payload = request
            });
            SetStatus(method is "personal_sign" or "eth_signTypedData_v4" or "eth_sendTransaction"
                ? "请在 OKX App 中确认…"
                : "正在打开钱包…");
            Log.Write("wallet: request " + method);
            core.PostWebMessageAsJson(message);
            return await tcs.Task.WaitAsync(TimeSpan.FromMinutes(5));
        }
        finally
        {
            pending.TryRemove(id, out _);
        }
    }

    public async Task DisconnectWalletAsync()
    {
        try
        {
            var core = WalletWeb.CoreWebView2;
            if (core is null) return;
            await core.ExecuteScriptAsync(
                "(function(){window.__dewebWalletDisconnectResult='running';" +
                "(async()=>{try{if(window.__dewebWalletDisconnectAll)" +
                "await window.__dewebWalletDisconnectAll();" +
                "window.__dewebWalletDisconnectResult='ok'}catch(e){" +
                "window.__dewebWalletDisconnectResult='err:'+e.message}})();" +
                "return 'started'})()");
            var completed = false;
            for (var i = 0; i < 60; i++)
            {
                await Task.Delay(100);
                var raw = await core.ExecuteScriptAsync(
                    "window.__dewebWalletDisconnectResult || ''");
                var value = raw.Trim('"');
                if (value == "ok") { completed = true; break; }
                if (value.StartsWith("err:", StringComparison.Ordinal)) break;
            }
            if (!completed)
            {
                SetStatus("wallet disconnect incomplete");
                Log.Write("wallet: disconnect did not complete");
                return;
            }
            SetStatus("wallet disconnected");
            AccountsChanged?.Invoke(Array.Empty<string>());
        }
        catch (Exception ex)
        {
            SetStatus("wallet disconnect failed: " + ex.Message);
            Log.Write("wallet: disconnect failed: " + ex.Message);
        }
    }

    /// <summary>Reload the wallet page with ?reset=1 to clear OKX/WC caches.</summary>
    public void ReloadWithReset()
    {
        try
        {
            resetOnLoad = true;
            WalletWeb.CoreWebView2?.Navigate(WalletUrl + "?reset=1");
            SetStatus("wallet cache reset");
        }
        catch (Exception ex)
        {
            Log.Write("wallet: reset navigation failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Site windows hide the wallet after each interactive request, like
    /// Android's hideWallet(); the same WebView2 session is reused next time.
    /// </summary>
    public void HideIfIdle()
    {
        Log.Write($"wallet: HideIfIdle pending={pending.Count} visible={IsVisible}");
        if (pending.Count > 0) return;
        try
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(HideIfIdle));
                return;
            }
            if (pending.Count > 0 || !IsVisible) return;
            Hide();
            Log.Write("wallet: auto-hidden after site request");
        }
        catch (Exception ex)
        {
            Log.Write("wallet: auto-hide failed: " + ex.Message);
        }
    }

    public async Task<string> GetApprovedSitesJsonAsync()
    {
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var core = WalletWeb.CoreWebView2
                   ?? throw new InvalidOperationException("wallet WebView2 is not ready");
        var raw = await core.ExecuteScriptAsync("""
            (function(){
              try{
                var a = JSON.parse(localStorage.getItem('deweb.electron.wc.origins') || '[]');
                var e = JSON.parse(localStorage.getItem('deweb.electron.wc.origins.exp') || '{}');
                return JSON.stringify(a.map(function(o){ return {origin:o, expiry:Number(e[o]||0)}; })
                  .sort(function(x,y){ return x.origin < y.origin ? -1 : x.origin > y.origin ? 1 : 0; }));
              }catch(err){ return '[]'; }
            })()
            """);
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.ValueKind == JsonValueKind.String
                ? doc.RootElement.GetString() ?? "[]"
                : raw;
        }
        catch { return "[]"; }
    }

    public async Task RevokeApprovedSiteAsync(string origin)
    {
        if (string.IsNullOrWhiteSpace(origin)) return;
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var core = WalletWeb.CoreWebView2
                   ?? throw new InvalidOperationException("wallet WebView2 is not ready");
        var arg = JsonSerializer.Serialize(origin);
        await core.ExecuteScriptAsync(
            "(function(o){try{" +
            "var a=JSON.parse(localStorage.getItem('deweb.electron.wc.origins')||'[]');" +
            "a=a.filter(function(x){return x!==o;});" +
            "var e=JSON.parse(localStorage.getItem('deweb.electron.wc.origins.exp')||'{}');" +
            "delete e[o];" +
            "var c=JSON.parse(localStorage.getItem('deweb.electron.wc.originchain')||'{}');" +
            "delete c[o];" +
            "localStorage.setItem('deweb.electron.wc.origins',JSON.stringify(a));" +
            "localStorage.setItem('deweb.electron.wc.origins.exp',JSON.stringify(e));" +
            "localStorage.setItem('deweb.electron.wc.originchain',JSON.stringify(c));" +
            "return 'ok'}catch(x){return 'err:'+x.message}})(" + arg + ")");
        Log.Write("wallet: revoked site " + origin);
    }

    private void DisconnectAll_Click(object sender, RoutedEventArgs e)
    {
        DisconnectAllRequested?.Invoke();
    }

    public void CancelPending()
    {
        foreach (var waiter in pending.Values)
            waiter.TrySetException(new WalletRequestException("wallet disconnected"));
        pending.Clear();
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

    private void Core_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            if (!IsWalletUrl(e.Source))
            {
                Log.Write("wallet: rejected message from " + e.Source);
                return;
            }
            if (e.WebMessageAsJson.Length > 64 * 1024)
            {
                Log.Write("wallet: rejected oversized bridge message");
                return;
            }
            var root = ParsePayload(e.WebMessageAsJson);

            if (root.TryGetProperty("id", out var idEl)
                && idEl.ValueKind == JsonValueKind.String)
            {
                var id = idEl.GetString() ?? "";
                if (pending.TryRemove(id, out var waiter))
                {
                    if (root.TryGetProperty("error", out var err))
                    {
                        var text = err.ValueKind == JsonValueKind.Object
                            && err.TryGetProperty("message", out var em)
                            ? em.GetString() ?? "wallet error"
                            : err.ToString();
                        Log.Write("wallet: response error " + text);
                        waiter.TrySetException(new WalletRequestException(text));
                    }
                    else if (root.TryGetProperty("result", out var result))
                    {
                        waiter.TrySetResult(result.Clone());
                    }
                    else
                    {
                        // OKX Connect sometimes returns only {id} for
                        // wallet_switchEthereumChain; EIP-1193 success is null.
                        Log.Write("wallet: response has no result; treating as null");
                        waiter.TrySetResult(JsonSerializer.SerializeToElement<object?>(null));
                    }
                }
                return;
            }

            var type = root.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
            switch (type)
            {
                case "debug":
                    Log.Write("wallet debug: " +
                              (root.TryGetProperty("message", out var m) ? m.GetString() : "debug"));
                    break;
                case "poc":
                    SetStatus("BRIDGE OK: " + (root.TryGetProperty("message", out var pm) ? pm.GetString() : "pong"));
                    break;
                case "accounts":
                {
                    var liveAccounts = root.TryGetProperty("accounts", out var acc)
                                       && acc.ValueKind == JsonValueKind.Array
                        ? acc.EnumerateArray()
                            .Where(x => x.ValueKind == JsonValueKind.String)
                            .Select(x => x.GetString() ?? "")
                            .Where(x => x.Length > 0)
                            .ToArray()
                        : Array.Empty<string>();
                    AccountsChanged?.Invoke(liveAccounts);
                    SetStatus("wallet: accounts event");
                    break;
                }
                case "chain":
                    SetStatus("wallet: chain event");
                    break;
                case "open_url":
                    OpenExternal(root.TryGetProperty("url", out var u) ? u.GetString() : null);
                    break;
                case "error":
                    SetStatus("wallet error: " + (root.TryGetProperty("message", out var em2) ? em2.GetString() : ""));
                    break;
                case "focus":
                    Activate();
                    break;
            }
        }
        catch (Exception ex)
        {
            SetStatus("bridge parse failed: " + ex.Message);
        }
    }

    private static bool IsWalletUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        return string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
               && string.Equals(uri.Host, "wallet.dewebdesk.local", StringComparison.OrdinalIgnoreCase)
               && string.Equals(uri.AbsolutePath, "/android-wallet.html", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAllowedExternal(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        var scheme = uri.Scheme.ToLowerInvariant();
        if (scheme is "okx" or "okxwallet" or "okxweb3" or "metamask")
            return true;
        if (!string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase))
            return false;
        var host = uri.Host.ToLowerInvariant();
        return host is "okx.com" or "www.okx.com"
            or "web3.okx.com" or "link.okx.com";
    }

    private void OpenExternal(string? url)
    {
        if (!IsAllowedExternal(url))
        {
            Log.Write("wallet: blocked external " + (url ?? "(null)").Split('?')[0]);
            SetStatus("blocked external link");
            return;
        }
        try
        {
            var target = url!;
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
            SetStatus("opened external: " + target[..Math.Min(target.Length, 48)]);
        }
        catch (Exception ex)
        {
            SetStatus("open external failed: " + ex.Message);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        lock (CurrentGate)
        {
            if (current is not null && current.TryGetTarget(out var live)
                && ReferenceEquals(live, this))
                current = null;
        }
        foreach (var waiter in pending.Values)
            waiter.TrySetException(new InvalidOperationException("wallet window closed"));
        pending.Clear();
        base.OnClosed(e);
    }

    private void SetStatus(string text)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => SetStatus(text));
            return;
        }
        WalletStatus.Text = text.Length <= 220 ? text : text[..220] + "…";
    }
}

public sealed class WalletRequestException : Exception
{
    public WalletRequestException(string message) : base(message) { }
}
