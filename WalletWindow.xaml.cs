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
    private bool bootstrapReady;
    private bool processFailed;
    private ulong navigationId;
    private TaskCompletionSource<bool> ready = NewReady();

    private static TaskCompletionSource<bool> NewReady() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> pending = new();
    private readonly ConcurrentDictionary<string, string> pendingWindows = new();

    public event Action<string[]>? AccountsChanged;
    public event Action? DisconnectAllRequested;
    public int PendingCount => pending.Count;

    /// <summary>Log a wallet URL without its query/fragment (may carry tokens).</summary>
    private static string SafeUriForLog(string raw)
    {
        raw ??= "";
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var u))
            return raw.Length > 120 ? raw[..120] + "…" : raw;
        var path = u.AbsolutePath.Length > 80 ? u.AbsolutePath[..80] + "…" : u.AbsolutePath;
        return u.Scheme + "://" + u.Host + path;
    }

    public static void HideCurrentIfIdle()
    {
        WalletWindow? wallet = null;
        lock (CurrentGate) current?.TryGetTarget(out wallet);
        if (wallet is null) return;
        try { wallet.HideIfIdle(); } catch { }
    }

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
            var script = wallet.WalletWeb.CoreWebView2.ExecuteScriptAsync(
                "(function(){try{return JSON.stringify(" +
                "typeof window.__dewebWalletGetAccounts==='function'" +
                "?window.__dewebWalletGetAccounts():null)}catch(e){return 'null'}})()");
            var completed = await Task.WhenAny(script, Task.Delay(2000));
            if (completed != script)
            {
                _ = script.ContinueWith(t => { _ = t.Exception; }, TaskScheduler.Default);
                Log.Write("wallet: live accounts probe timed out");
                return null;
            }
            var raw = await script;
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
                navigationId = args.NavigationId;
                if (!IsWalletUrl(args.Uri))
                {
                    args.Cancel = true;
                    if (IsAllowedExternal(args.Uri)) OpenExternal(args.Uri);
                    else Log.Write("wallet: blocked navigation " + SafeUriForLog(args.Uri));
                }
            };
            core.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                if (IsAllowedExternal(args.Uri)) OpenExternal(args.Uri);
                else Log.Write("wallet: blocked popup " + SafeUriForLog(args.Uri));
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
                else Log.Write("wallet: blocked external scheme " + SafeUriForLog(args.Uri));
            };

            var walletDir = Path.Combine(AppContext.BaseDirectory, "Assets", "wallet");
            core.SetVirtualHostNameToFolderMapping(
                "wallet.dewebdesk.local", walletDir, CoreWebView2HostResourceAccessKind.Allow);

            var shim = await File.ReadAllTextAsync(Path.Combine(walletDir, "wallet-shim-pc.js"));
            await core.AddScriptToExecuteOnDocumentCreatedAsync(shim);

            core.WebMessageReceived += Core_WebMessageReceived;
            core.ProcessFailed += (_, args) =>
            {
                var kind = args.ProcessFailedKind;
                if (kind is not (CoreWebView2ProcessFailedKind.BrowserProcessExited or
                                 CoreWebView2ProcessFailedKind.RenderProcessExited or
                                 CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)) return;

                if (kind == CoreWebView2ProcessFailedKind.BrowserProcessExited) bootstrapReady = false;
                processFailed = true;
                var error = new InvalidOperationException(
                    "钱包进程已中断，操作结果未知。请先在钱包中确认结果，再决定是否重试。");
                InvalidateWallet(error);
                WalletWeb.Visibility = Visibility.Collapsed;
                WalletLoading.Visibility = Visibility.Visible;
                WalletLoadingBar.Visibility = Visibility.Collapsed;
                WalletLoadingText.Text = error.Message + (bootstrapReady
                    ? "\n可点下方重试加载钱包"
                    : "\n请关闭本窗口后重新打开钱包");
                WalletRetryButton.Visibility = bootstrapReady ? Visibility.Visible : Visibility.Collapsed;
                Log.Write("wallet: process failed " + kind);
            };
            core.NavigationCompleted += (_, args) =>
            {
                // A new navigation (e.g. the reset reload) may have started
                // while the old one was failing; never let that old failure
                // fault the ready task for the document we are now loading.
                if (processFailed || args.NavigationId != navigationId) return;
                if (args.IsSuccess)
                {
                    if (resetOnLoad)
                    {
                        resetOnLoad = false;
                        try { File.Delete(ResetMarker); } catch { }
                    }
                    WalletWeb.Visibility = Visibility.Visible;
                    WalletLoading.Visibility = Visibility.Collapsed;
                    WalletLoadingBar.Visibility = Visibility.Visible;
                    WalletRetryButton.Visibility = Visibility.Collapsed;
                    ready.TrySetResult(true);
                    Log.Write("wallet: page loaded");
                    SetStatus("wallet page loaded");
                }
                else
                {
                    WalletLoadingText.Text = "OKX Connect 加载失败：" + args.WebErrorStatus +
                                             "\n可点下方重试，或关闭本窗口后重新打开";
                    WalletLoadingBar.Visibility = Visibility.Collapsed;
                    WalletRetryButton.Visibility = Visibility.Visible;
                    Log.Write("wallet: navigation failed " + args.WebErrorStatus);
                    ready.TrySetException(new InvalidOperationException(
                        "wallet navigation failed: " + args.WebErrorStatus));
                    SetStatus("wallet navigation failed");
                }
            };
            bootstrapReady = true;
            SetStatus("loading OKX Connect…");
            core.Navigate(WalletUrl + (resetOnLoad ? "?reset=1" : ""));
        }
        catch (Exception ex)
        {
            ready.TrySetException(ex);
            WalletLoading.Visibility = Visibility.Visible;
            WalletWeb.Visibility = Visibility.Collapsed;
            WalletLoadingText.Text = "OKX Connect 初始化失败：" + ex.Message +
                (bootstrapReady ? "\n可点重试，或关闭本窗口后重新打开" : "\n请关闭本窗口后重新打开");
            WalletLoadingBar.Visibility = Visibility.Collapsed;
            // A retry only navigates; it cannot re-run shim injection or
            // handler subscription. Only offer it after bootstrap completed.
            WalletRetryButton.Visibility = bootstrapReady ? Visibility.Visible : Visibility.Collapsed;
            SetStatus("wallet init failed: " + ex.Message);
        }
    }

    private void WalletRetry_Click(object sender, RoutedEventArgs e)
    {
        // Navigation failures can be retried in place. Environment-creation
        // failures have no CoreWebView2 yet; the only safe retry there is a
        // fresh window, so keep the hint instead of pretending to retry.
        if (!bootstrapReady || WalletWeb.CoreWebView2 is null)
        {
            WalletLoadingText.Text = "OKX Connect 尚未初始化；请关闭本窗口后重新打开";
            return;
        }
        WalletLoading.Visibility = Visibility.Visible;
        WalletWeb.Visibility = Visibility.Collapsed;
        WalletLoadingBar.Visibility = Visibility.Visible;
        WalletRetryButton.Visibility = Visibility.Collapsed;
        WalletLoadingText.Text = "正在重新加载 OKX Connect…";
        ready = NewReady();
        processFailed = false;
        try
        {
            WalletWeb.CoreWebView2.Navigate(WalletUrl + (resetOnLoad ? "?reset=1" : ""));
        }
        catch (Exception ex)
        {
            ready.TrySetException(ex);
            WalletLoadingText.Text = "重试失败：" + ex.Message;
            WalletLoadingBar.Visibility = Visibility.Collapsed;
            WalletRetryButton.Visibility = Visibility.Visible;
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
        // Register before the readiness wait/probe so Close/InvalidateWallet/
        // process-failure can see and fault this request too.
        var id = "cloud-" + method + "-" + Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<JsonElement>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        if (!pending.TryAdd(id, tcs))
            throw new InvalidOperationException("duplicate wallet request id");
        pendingWindows[id] = windowId;

        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
            if (processFailed) await ready.Task;
            var core = WalletWeb.CoreWebView2
                       ?? throw new InvalidOperationException("wallet WebView2 is not ready");
            var probeTask = core.ExecuteScriptAsync("typeof window.__dewebWalletRequest");
            string probe;
            try
            {
                probe = await probeTask.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (TimeoutException)
            {
                _ = probeTask.ContinueWith(
                    t => { _ = t.Exception; }, TaskScheduler.Default);
                throw new InvalidOperationException("wallet service is not ready");
            }
            if (!string.Equals(probe, "\"function\"", StringComparison.Ordinal))
                throw new InvalidOperationException("wallet service is not ready");
            if (processFailed)
                throw new InvalidOperationException("wallet process failed");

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
            return IsInteractiveMethod(method)
                ? await tcs.Task
                : await tcs.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            pending.TryRemove(id, out _);
            pendingWindows.TryRemove(id, out _);
        }
    }

    internal static bool IsInteractiveMethod(string method) => method is
        "eth_requestAccounts" or "wallet_requestPermissions" or "wallet_switchEthereumChain" or
        "eth_sendTransaction" or "personal_sign" or "eth_signTypedData_v4";

    private void InvalidateWallet(Exception error)
    {
        if (ready.Task.IsCompleted) ready = NewReady();
        ready.TrySetException(error);
        foreach (var waiter in pending.Values)
            waiter.TrySetException(error);
        pendingWindows.Clear();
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
            if (!bootstrapReady) return;
            processFailed = false;
            // A failed navigation faulted the old TCS permanently; a reset must
            // start a fresh readiness gate or the wallet stays unusable until
            // the window is closed.
            var previous = ready;
            ready = NewReady();
            var error = new InvalidOperationException("钱包正在重置，未完成的操作结果未知。");
            previous.TrySetException(error);
            foreach (var waiter in pending.Values) waiter.TrySetException(error);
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
        try
        {
            // IsVisible is a WPF DispatcherObject property; read it only on
            // the UI thread. This method is called from wallet-request
            // continuations, which are not guaranteed to be on the UI thread.
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(HideIfIdle));
                return;
            }
            Log.Write($"wallet: HideIfIdle pending={pending.Count} visible={IsVisible}");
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
        if (processFailed) await ready.Task;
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
        if (processFailed) await ready.Task;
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
        pendingWindows.Clear();
    }

    public void CancelPendingForWindow(string windowId)
    {
        if (string.IsNullOrEmpty(windowId)) return;
        foreach (var kv in pendingWindows)
        {
            if (!string.Equals(kv.Value, windowId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (pending.TryRemove(kv.Key, out var waiter))
                waiter.TrySetException(new WalletRequestException("site window navigated or closed", -32603));
            pendingWindows.TryRemove(kv.Key, out _);
        }
    }

    public static void CancelCurrentPendingForWindow(string windowId)
    {
        WalletWindow? wallet = null;
        lock (CurrentGate) current?.TryGetTarget(out wallet);
        if (wallet is null) return;
        try { wallet.CancelPendingForWindow(windowId); } catch { }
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
                pendingWindows.TryRemove(id, out _);
                if (pending.TryRemove(id, out var waiter))
                {
                    if (root.TryGetProperty("error", out var err))
                    {
                        var text = err.ValueKind == JsonValueKind.Object
                            && err.TryGetProperty("message", out var em)
                            ? em.GetString() ?? "wallet error"
                            : err.ToString();
                        var code = -32603;
                        if (err.ValueKind == JsonValueKind.Object
                            && err.TryGetProperty("code", out var ec)
                            && ec.ValueKind == JsonValueKind.Number)
                            code = ec.GetInt32();
                        Log.Write("wallet: response error " + text);
                        waiter.TrySetException(new WalletRequestException(text, code));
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
        if (host is "okx.com" or "www.okx.com" or "link.okx.com" or "web3link.okx.com")
            return true;
        // Keep the same narrow path restriction as the Android wallet page.
        return host == "web3.okx.com"
               && uri.AbsolutePath.StartsWith("/ul/connect", StringComparison.OrdinalIgnoreCase);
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
        processFailed = true;
        InvalidateWallet(new InvalidOperationException("wallet window closed"));
        pending.Clear();
        pendingWindows.Clear();
        try { WalletWeb.Dispose(); } catch { }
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
    public int Code { get; }
    public WalletRequestException(string message, int code = -32603) : base(message)
    {
        Code = code;
    }
}
