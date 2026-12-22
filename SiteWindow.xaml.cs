using Microsoft.Web.WebView2.Core;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace DeWebPcShellPoc;

public partial class SiteWindow : Window
{
    private static readonly HashSet<string> AllowedMethods = new(StringComparer.Ordinal)
    {
        "eth_chainId", "net_version", "eth_accounts", "eth_requestAccounts",
        "wallet_requestPermissions", "wallet_switchEthereumChain",
        "eth_sendTransaction", "personal_sign", "eth_signTypedData_v4",
        "eth_call", "eth_estimateGas", "eth_getBalance", "eth_blockNumber",
        "eth_getTransactionReceipt", "eth_getCode", "eth_getTransactionCount",
        "eth_gasPrice", "eth_feeHistory", "eth_getLogs", "eth_getBlockByNumber",
        "eth_getTransactionByHash", "eth_getBlockByHash", "eth_getStorageAt",
        "eth_maxPriorityFeePerGas"
    };

    private static readonly HashSet<string> ReadMethods = new(StringComparer.Ordinal)
    {
        "eth_call", "eth_estimateGas", "eth_getBalance", "eth_blockNumber",
        "eth_getTransactionReceipt", "eth_getCode", "eth_getTransactionCount",
        "eth_gasPrice", "eth_feeHistory", "eth_getLogs", "eth_getBlockByNumber",
        "eth_getTransactionByHash", "eth_getBlockByHash", "eth_getStorageAt",
        "eth_maxPriorityFeePerGas"
    };

    private static readonly HashSet<string> ApprovalMethods = new(StringComparer.Ordinal)
    {
        "eth_requestAccounts", "wallet_requestPermissions",
        "wallet_switchEthereumChain", "eth_sendTransaction",
        "personal_sign", "eth_signTypedData_v4"
    };

    private sealed class StoredState
    {
        public double Left { get; set; }
        public double Top { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
        public bool Maximized { get; set; }
    }

    private sealed class SiteSession
    {
        public string Address { get; set; } = "";
        public long At { get; set; }
    }

    private static readonly object StateGate = new();
    private static readonly string StateFile =
        AppPaths.FilePath("site-window-state.json");
    private static readonly string SessionFile =
        AppPaths.FilePath("site-sessions.json");
    private static readonly object SessionGate = new();
    private static int sessionEpoch;
    private const string SessionProtectedPrefix = "DPAPI1:";
    private static readonly byte[] SessionEntropy =
        Encoding.UTF8.GetBytes("DeWEB.PC.SiteSessions.v1");
    private static readonly TimeSpan SessionMaxAge = TimeSpan.FromDays(7);
    private static int openCount;

    private static readonly List<WeakReference<SiteWindow>> AllInstances = new();
    private static readonly ConcurrentDictionary<string, Lazy<Task<CoreWebView2Environment>>>
        SiteEnvironments = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object ProfileSlotsGate = new();
    private static readonly Dictionary<string, HashSet<int>> ActiveProfileSlots =
        new(StringComparer.OrdinalIgnoreCase);

    private sealed class ProfileLease
    {
        public string HostKey { get; init; } = "";
        public int Slot { get; init; }
        public string Key { get; init; } = "";
        public bool Shared { get; init; }
    }

    private readonly string startUrl;
    private readonly string stateKey;
    private readonly Func<WalletWindow> walletProvider;
    private readonly string? clickText;
    private readonly string? clickText2;
    private string chainHint;
    private readonly string windowId = "site-" + Guid.NewGuid().ToString("N");
    private string currentOrigin;
    private readonly TaskCompletionSource<bool> ready =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HttpClient publicRpc = new()
    {
        Timeout = TimeSpan.FromSeconds(10)
    };
    private readonly SemaphoreSlim rpcGate = new(4, 4);
    private CoreWebView2? core;
    private ProfileLease? profileLease;
    private Task<CoreWebView2Environment>? environmentTask;
    private readonly Stopwatch loadClock = Stopwatch.StartNew();
    private long lastGestureAt = -100_000;
    private bool loadingRevealed;
    private string chainId = "0x38";
    private int navigationEpoch;
    private string[] accounts = Array.Empty<string>();
    private long lastAccountProbeAt;
    private readonly HashSet<string> nativeApprovedScopes =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim nativeApprovalGate = new(1, 1);
    private static int rpcId;

    public SiteWindow(
        string url, Func<WalletWindow> walletProvider,
        string? clickText = null, string? clickText2 = null,
        string chainHint = "56")
    {
        InitializeComponent();
        startUrl = string.IsNullOrWhiteSpace(url) ? "https://example.com/" : url;
        currentOrigin = OriginOf(startUrl);
        // Start profile + WebView2 environment creation before Show/Loaded;
        // the loading overlay covers the remaining WebView2 startup time.
        profileLease = AcquireProfile(startUrl);
        environmentTask = GetSiteEnvironmentAsync(profileLease.Key);
        this.walletProvider = walletProvider;
        this.clickText = clickText;
        this.clickText2 = clickText2;
        var hint = NormalizeChain(chainHint);
        if (hint.Length == 0) hint = InferChainFromUrl(startUrl);
        this.chainHint = hint.Length == 0 ? "56" : hint;
        chainId = ChainHex(this.chainHint);
        lock (AllInstances)
            AllInstances.Add(new WeakReference<SiteWindow>(this));
        stateKey = StateKeyFor(startUrl);
        AddressBox.Text = startUrl;
        RestoreWindowState();
        LocationChanged += (_, _) => ScheduleStateSave();
        SizeChanged += (_, _) => ScheduleStateSave();
        StateChanged += (_, _) => ScheduleStateSave();
        Closing += (_, _) => SaveWindowState();
        Closed += (_, _) =>
        {
            // A closing site window must not leave an interactive wallet
            // request pending; otherwise the wallet window stays resident and
            // HideIfIdle never runs.
            WalletWindow.CancelCurrentPendingForWindow(windowId);
            saveTimer?.Stop();
            var lease = profileLease;
            profileLease = null;
            if (lease is not null) ReleaseProfile(lease);
            try { SiteWeb.Dispose(); } catch { }
            // Closing a site popup can leave the hidden Desk with no visible
            // windows; the wallet/session windows already ask the Desk to exit.
            MainWindow.NotifySecondaryWindowClosed();
        };
        Loaded += SiteWindow_Loaded;
    }

    /// <summary>Clear provider account state in every live site window.</summary>
    internal static List<SiteWindow> LiveInstances()
    {
        lock (AllInstances)
        {
            var live = AllInstances
                .Select(x => x.TryGetTarget(out var w) ? w : null)
                .Where(x => x is not null)
                .Cast<SiteWindow>()
                .ToList();
            AllInstances.RemoveAll(x => !x.TryGetTarget(out _));
            return live;
        }
    }

    private static long lastWindowOpenAt;
    private const int MaxLiveWindows = 8;

    /// <summary>
    /// One native gesture must not open an unbounded burst of windows.
    /// </summary>
    internal static bool AllowNewWindow()
    {
        if (LiveInstances().Count >= MaxLiveWindows) return false;
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref lastWindowOpenAt);
        if (last != 0 && now - last < 700) return false;
        Interlocked.Exchange(ref lastWindowOpenAt, now);
        return true;
    }

    internal static bool AnyVisibleInstance()
    {
        foreach (var w in LiveInstances())
        {
            try { if (w.IsVisible) return true; } catch { }
        }
        return false;
    }

    internal static void CloseAllInstances()
    {
        foreach (var w in LiveInstances())
        {
            try { w.Close(); } catch { }
        }
    }

    public static void DisconnectAllWallets()
    {
        ClearAllSiteSessions();
        List<SiteWindow> live;
        lock (AllInstances)
        {
            live = AllInstances
                .Select(x => x.TryGetTarget(out var w) ? w : null)
                .Where(x => x is not null)
                .Cast<SiteWindow>()
                .ToList();
            AllInstances.RemoveAll(x => !x.TryGetTarget(out _));
        }
        foreach (var window in live)
        {
            try
            {
                window.Dispatcher.BeginInvoke(() => window.NotifyWalletDisconnected());
            }
            catch { }
        }
    }

    /// <summary>Update every live site window when the wallet account changes.</summary>
    public static void UpdateAllWalletAccounts(string[] accounts)
    {
        if (accounts.Length == 0)
        {
            DisconnectAllWallets();
            return;
        }
        List<SiteWindow> live;
        lock (AllInstances)
        {
            live = AllInstances
                .Select(x => x.TryGetTarget(out var w) ? w : null)
                .Where(x => x is not null)
                .Cast<SiteWindow>()
                .ToList();
            AllInstances.RemoveAll(x => !x.TryGetTarget(out _));
        }
        foreach (var window in live)
        {
            try
            {
                var copy = accounts.ToArray();
                window.Dispatcher.BeginInvoke(() => window.ApplyWalletAccounts(copy));
            }
            catch { }
        }
    }

    private static string OriginOf(string url)
    {
        try
        {
            var uri = new Uri(url);
            return uri.GetComponents(
                UriComponents.SchemeAndServer, UriFormat.UriEscaped);
        }
        catch
        {
            return "";
        }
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

    internal static string NormalizeChain(string? raw)
    {
        var v = (raw ?? "").Trim().ToLowerInvariant();
        if (v.Length == 0) return "";
        if (v.StartsWith("0x", StringComparison.Ordinal))
        {
            if (int.TryParse(v[2..], System.Globalization.NumberStyles.HexNumber, null, out var n))
                return n switch { 56 => "56", 196 => "196", 1 => "1", _ => "" };
            return "";
        }
        return v switch
        {
            "56" or "bsc" or "bnb" => "56",
            "196" or "xlayer" or "x-layer" => "196",
            "1" or "ethereum" or "mainnet" => "1",
            _ => ""
        };
    }

    internal static string ChainHex(string hint) => hint switch
    {
        "196" => "0xc4",
        "1" => "0x1",
        _ => "0x38"
    };

    internal static string WalletHint(string hex) => NormalizeChain(hex) switch
    {
        "196" => "196",
        "1" => "1",
        _ => "56"
    };

    internal static string InferChainFromUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return "";
        var match = Regex.Match(
            uri.Host.ToLowerInvariant(),
            @"^(\d+)-(\d+)-(\d+)\.(?:tapekit\.org|tapeout\.site|tapeout\.net)$",
            RegexOptions.CultureInvariant);
        if (!match.Success) return "";
        return match.Groups[2].Value switch
        {
            "2" => "196",
            "3" => "", // Base gateways are not enabled in this shell yet.
            _ => "56"
        };
    }

    private static string ProfileKeyFor(string url)
    {
        string host;
        try
        {
            host = new Uri(url).Host.ToLowerInvariant();
        }
        catch
        {
            host = "unknown";
        }
        if (host.Length == 0) host = "unknown";
        var readable = new string(host.Select(
            c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' ? c : '_').ToArray());
        if (readable.Length > 48) readable = readable[..48];
        var hash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(host))).ToLowerInvariant()[..12];
        return readable + "-" + hash;
    }

    /// <summary>
    /// Each live site window gets its own profile. Sequential windows for the
    /// same host reuse the lowest free slot, so cookies/logins survive a close
    /// and reopen while concurrent windows remain isolated.
    /// </summary>
    private static ProfileLease AcquireProfile(string url)
    {
        var hostKey = ProfileKeyFor(url);
        if (ProfileSettings.SharedHostProfile)
        {
            // Fast mode: all live windows for one host share one profile and
            // one WebView2 environment. Different hosts remain isolated.
            return new ProfileLease
            {
                HostKey = hostKey,
                Slot = 0,
                Key = hostKey + "-shared",
                Shared = true
            };
        }
        lock (ProfileSlotsGate)
        {
            if (!ActiveProfileSlots.TryGetValue(hostKey, out var used))
            {
                used = new HashSet<int>();
                ActiveProfileSlots[hostKey] = used;
            }
            var slot = 1;
            while (used.Contains(slot)) slot++;
            used.Add(slot);
            return new ProfileLease
            {
                HostKey = hostKey,
                Slot = slot,
                Key = hostKey + (slot == 1 ? "" : "-" + slot)
            };
        }
    }

    private static void ReleaseProfile(ProfileLease lease)
    {
        // Shared profiles are a deliberate per-host cache for fast reopen.
        if (lease.Shared) return;
        lock (ProfileSlotsGate)
        {
            if (ActiveProfileSlots.TryGetValue(lease.HostKey, out var used))
            {
                used.Remove(lease.Slot);
                if (used.Count == 0) ActiveProfileSlots.Remove(lease.HostKey);
            }
        }
        // Each isolated slot key is unique to this window; drop its
        // environment on every release, not only when the host slot count
        // reaches zero (the last-closing slot otherwise leaks earlier keys).
        SiteEnvironments.TryRemove(lease.Key, out _);
    }

    private static async Task<CoreWebView2Environment> GetSiteEnvironmentAsync(string profileKey)
    {
        var lazy = SiteEnvironments.GetOrAdd(profileKey, key => new Lazy<Task<CoreWebView2Environment>>(
            async () =>
            {
                var dataDir = AppPaths.DirPath(
                    Path.Combine("webview2-sites-profiles", key));
                Directory.CreateDirectory(dataDir);
                Log.Write("site: isolated profile " + key);
                return await CoreWebView2Environment.CreateAsync(null, dataDir);
            }));
        try
        {
            return await lazy.Value;
        }
        catch
        {
            if (SiteEnvironments.TryGetValue(profileKey, out var current)
                && ReferenceEquals(current, lazy))
                SiteEnvironments.TryRemove(profileKey, out _);
            throw;
        }
    }

    private static string ApprovalScope(string method) => method switch
    {
        "eth_requestAccounts" or "wallet_requestPermissions" => "connect",
        "wallet_switchEthereumChain" => "switch",
        "eth_sendTransaction" => "tx",
        _ => "sign"
    };

    private static string ScopeKey(string origin, string scope) => origin + "|" + scope;

    private void ForgetNativeApproval(string origin)
    {
        nativeApprovedScopes.RemoveWhere(
            key => key.StartsWith(origin + "|", StringComparison.OrdinalIgnoreCase));
    }

    private async Task<bool> EnsureNativeApprovalAsync(
        string origin, string method, string? targetChain = null)
    {
        var scope = ApprovalScope(method);
        var key = ScopeKey(origin, scope);
        await nativeApprovalGate.WaitAsync();
        try
        {
            if (nativeApprovedScopes.Contains(key)) return true;
            var chainHintForDialog = targetChain is "196" or "1" or "56"
                ? targetChain
                : chainHint;
            var chainLabel = chainHintForDialog == "196" ? "X Layer (196)"
                : chainHintForDialog == "1" ? "Ethereum (1)" : "BSC (56)";
            var allowed = await Dispatcher.InvokeAsync(() =>
            {
                var dialog = new SiteAuthWindow(
                    origin, method, chainLabel,
                    core?.Source ?? startUrl)
                {
                    Owner = this
                };
                return dialog.ShowDialog() == true;
            });
            if (allowed) nativeApprovedScopes.Add(key);
            return allowed;
        }
        finally
        {
            nativeApprovalGate.Release();
        }
    }

    private bool StillCurrentDocument(string origin, int epoch)
    {
        return string.Equals(origin, currentOrigin, StringComparison.OrdinalIgnoreCase)
               && epoch == Volatile.Read(ref navigationEpoch);
    }

    private void ApplyWalletAccounts(string[] next)
    {
        if (next.Length == 0)
        {
            NotifyWalletDisconnected();
            return;
        }

        var origin = OriginOf(core?.Source ?? startUrl);
        if (origin.Length == 0) return;
        var saved = LoadSiteSession(origin);
        var current = accounts.Length > 0 ? accounts[0] : "";
        var switched = (!string.IsNullOrEmpty(saved)
                        && !string.Equals(saved, next[0], StringComparison.OrdinalIgnoreCase))
                       || (!string.IsNullOrEmpty(current)
                           && !next.Contains(current, StringComparer.OrdinalIgnoreCase));
        if (switched)
        {
            // A wallet account switch must not silently hand the new account
            // to every previously authorized site. Revoke even when the
            // in-memory connect scope is missing (e.g. a session restored
            // after restart), otherwise the site keeps reading the old
            // account because accounts is already non-empty.
            RemoveSiteSession(origin);
            ForgetNativeApproval(origin);
            NotifyWalletDisconnected();
            Log.Write("site: account changed; site must re-authorize");
            return;
        }
        if (!nativeApprovedScopes.Contains(ScopeKey(origin, "connect"))) return;
        var epoch = Volatile.Read(ref sessionEpoch);
        var wasConnected = accounts.Length > 0;
        if (!wasConnected && string.IsNullOrEmpty(saved))
            return; // Never auto-connect a site that has not been authorized.
        if (epoch != Volatile.Read(ref sessionEpoch)) return;

        accounts = next.ToArray();
        SaveSiteSession(origin, accounts[0]);
        try
        {
            var json = JsonSerializer.Serialize(accounts);
            core?.ExecuteScriptAsync(
                "window.dispatchEvent(new CustomEvent('deweb-wallet-accounts'," +
                "{detail:" + json + "}));");
        }
        catch (Exception ex)
        {
            Log.Write("site: accounts event failed: " + ex.Message);
        }
    }

    private void NotifyWalletDisconnected()
    {
        accounts = Array.Empty<string>();
        try
        {
            core?.ExecuteScriptAsync(
                "window.dispatchEvent(new Event('deweb-wallet-disconnected'));");
        }
        catch { }
    }

    public static void ClearAllSiteSessions()
    {
        lock (SessionGate)
        {
            Interlocked.Increment(ref sessionEpoch);
            try
            {
                if (File.Exists(SessionFile))
                    File.Delete(SessionFile);
            }
            catch { }
        }
        List<SiteWindow> live;
        lock (AllInstances)
        {
            live = AllInstances
                .Select(x => x.TryGetTarget(out var w) ? w : null)
                .Where(x => x is not null)
                .Cast<SiteWindow>()
                .ToList();
        }
        foreach (var window in live)
        {
            try
            {
                window.Dispatcher.Invoke(() =>
                {
                    window.nativeApprovedScopes.Clear();
                    window.NotifyWalletDisconnected();
                });
            }
            catch { }
        }
    }

    private static void RemoveSiteSession(string origin)
    {
        lock (SessionGate)
        {
            try
            {
                var sessions = LoadSiteSessionsCore();
                if (!sessions.Remove(origin)) return;
                var json = JsonSerializer.Serialize(
                    sessions, new JsonSerializerOptions { WriteIndented = true });
                var raw = Encoding.UTF8.GetBytes(json);
                var protectedBytes = ProtectedData.Protect(
                    raw, SessionEntropy, DataProtectionScope.CurrentUser);
                var text = SessionProtectedPrefix + Convert.ToBase64String(protectedBytes);
                var tmp = SessionFile + ".tmp";
                File.WriteAllText(tmp, text, new UTF8Encoding(false));
                File.Move(tmp, SessionFile, overwrite: true);
            }
            catch { }
        }
    }

    public static void RevokeSiteSession(string origin)
    {
        if (string.IsNullOrWhiteSpace(origin)) return;
        Interlocked.Increment(ref sessionEpoch);
        lock (SessionGate)
        {
            try
            {
                var sessions = LoadSiteSessionsCore();
                if (sessions.Remove(origin))
                {
                    var json = JsonSerializer.Serialize(
                        sessions, new JsonSerializerOptions { WriteIndented = true });
                    var raw = Encoding.UTF8.GetBytes(json);
                    var protectedBytes = ProtectedData.Protect(
                        raw, SessionEntropy, DataProtectionScope.CurrentUser);
                    var text = SessionProtectedPrefix + Convert.ToBase64String(protectedBytes);
                    var tmp = SessionFile + ".tmp";
                    File.WriteAllText(tmp, text, new UTF8Encoding(false));
                    File.Move(tmp, SessionFile, overwrite: true);
                }
            }
            catch { }
        }
        List<SiteWindow> live;
        lock (AllInstances)
        {
            live = AllInstances
                .Select(x => x.TryGetTarget(out var w) ? w : null)
                .Where(x => x is not null)
                .Cast<SiteWindow>()
                .ToList();
        }
        foreach (var window in live)
        {
            try
            {
                window.Dispatcher.Invoke(() =>
                {
                    window.ForgetNativeApproval(origin);
                    if (string.Equals(
                            OriginOf(window.core?.Source ?? ""),
                            origin,
                            StringComparison.OrdinalIgnoreCase))
                        window.NotifyWalletDisconnected();
                });
            }
            catch { }
        }
    }

    private static void SaveSiteSession(string origin, string address)
    {
        if (origin.Length == 0 || !LooksLikeAddress(address)) return;
        lock (SessionGate)
        {
            try
            {
                var sessions = LoadSiteSessionsCore();
                sessions[origin] = new SiteSession
                {
                    Address = address,
                    At = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                };
                var json = JsonSerializer.Serialize(
                    sessions, new JsonSerializerOptions { WriteIndented = true });
                var raw = Encoding.UTF8.GetBytes(json);
                var protectedBytes = ProtectedData.Protect(
                    raw, SessionEntropy, DataProtectionScope.CurrentUser);
                var text = SessionProtectedPrefix + Convert.ToBase64String(protectedBytes);
                var tmp = SessionFile + ".tmp";
                File.WriteAllText(tmp, text, new UTF8Encoding(false));
                File.Move(tmp, SessionFile, overwrite: true);
            }
            catch (Exception ex)
            {
                Log.Write("site: session save failed: " + ex.Message);
            }
        }
    }

    private static string? LoadSiteSession(string origin)
    {
        lock (SessionGate)
        {
            var sessions = LoadSiteSessionsCore();
            if (!sessions.TryGetValue(origin, out var session))
                return null;
            var age = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - session.At;
            if (age < 0 || age > SessionMaxAge.TotalSeconds ||
                string.IsNullOrWhiteSpace(session.Address) ||
                !LooksLikeAddress(session.Address))
                return null;
            return session.Address;
        }
    }

    private static bool LooksLikeAddress(string address) =>
        address.Length == 42
        && address.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
        && address[2..].All(Uri.IsHexDigit);

    private static Dictionary<string, SiteSession> LoadSiteSessionsCore()
    {
        try
        {
            if (!File.Exists(SessionFile))
                return new Dictionary<string, SiteSession>(StringComparer.OrdinalIgnoreCase);
            if (new FileInfo(SessionFile).Length > 256 * 1024)
            {
                Log.Write("site: ignored oversized session file");
                return new Dictionary<string, SiteSession>(StringComparer.OrdinalIgnoreCase);
            }
            var text = File.ReadAllText(SessionFile);
            string json;
            if (!text.StartsWith(SessionProtectedPrefix, StringComparison.Ordinal))
            {
                // Never accept a plaintext session file: it would let a local
                // writer inject eth_accounts without DPAPI integrity.
                Log.Write("site: ignored unprotected session file");
                return new Dictionary<string, SiteSession>(StringComparer.OrdinalIgnoreCase);
            }
            var protectedBytes = Convert.FromBase64String(text[SessionProtectedPrefix.Length..]);
            var raw = ProtectedData.Unprotect(
                protectedBytes, SessionEntropy, DataProtectionScope.CurrentUser);
            json = Encoding.UTF8.GetString(raw);
            return JsonSerializer.Deserialize<Dictionary<string, SiteSession>>(json)
                   ?? new Dictionary<string, SiteSession>(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            Log.Write("site: session load failed (cleared): " + ex.Message);
            return new Dictionary<string, SiteSession>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private DispatcherTimer? saveTimer;

    private static string StateKeyFor(string url)
    {
        try
        {
            return new Uri(url).Host.ToLowerInvariant();
        }
        catch
        {
            return "unknown";
        }
    }

    private void RestoreWindowState()
    {
        var offset = (openCount++ % 6) * 26;
        var states = LoadWindowStates();
        if (states.TryGetValue(stateKey, out var s)
            && s.Width >= 420 && s.Height >= 320)
        {
            Width = s.Width;
            Height = s.Height;
            WindowStartupLocation = WindowStartupLocation.Manual;
            if (IsOnScreen(s.Left, s.Top, s.Width, s.Height))
            {
                Left = s.Left + offset;
                Top = s.Top + offset;
            }
            if (s.Maximized)
                WindowState = WindowState.Maximized;
            return;
        }

        Width = 1080;
        Height = 760;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = Math.Max(0,
            SystemParameters.WorkArea.Left +
            (SystemParameters.WorkArea.Width - Width) / 2 + offset);
        Top = Math.Max(0,
            SystemParameters.WorkArea.Top +
            (SystemParameters.WorkArea.Height - Height) / 2 + offset);
    }

    private static bool IsOnScreen(
        double left, double top, double width, double height)
    {
        var vLeft = SystemParameters.VirtualScreenLeft;
        var vTop = SystemParameters.VirtualScreenTop;
        var vRight = vLeft + SystemParameters.VirtualScreenWidth;
        var vBottom = vTop + SystemParameters.VirtualScreenHeight;
        return left + width > vLeft && left < vRight
               && top + height > vTop && top < vBottom;
    }

    private void ScheduleStateSave()
    {
        if (WindowState == WindowState.Minimized) return;
        if (saveTimer is null)
        {
            saveTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(500)
            };
            saveTimer.Tick += (_, _) =>
            {
                saveTimer?.Stop();
                SaveWindowState();
            };
        }
        saveTimer.Stop();
        saveTimer.Start();
    }

    private void SaveWindowState()
    {
        try
        {
            saveTimer?.Stop();
            var bounds = WindowState == WindowState.Maximized
                ? RestoreBounds
                : new Rect(Left, Top, Width, Height);
            if (bounds.Width < 1 || bounds.Height < 1) return;

            lock (StateGate)
            {
                var states = LoadWindowStatesCore();
                states[stateKey] = new StoredState
                {
                    Left = bounds.Left,
                    Top = bounds.Top,
                    Width = bounds.Width,
                    Height = bounds.Height,
                    Maximized = WindowState == WindowState.Maximized
                };
                var json = JsonSerializer.Serialize(
                    states, new JsonSerializerOptions { WriteIndented = true });
                var tmp = StateFile + ".tmp";
                File.WriteAllText(tmp, json, Encoding.UTF8);
                File.Move(tmp, StateFile, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            Log.Write("site: window state save failed: " + ex.Message);
        }
    }

    private static Dictionary<string, StoredState> LoadWindowStates()
    {
        lock (StateGate)
            return LoadWindowStatesCore();
    }

    private static Dictionary<string, StoredState> LoadWindowStatesCore()
    {
        try
        {
            if (!File.Exists(StateFile))
                return new Dictionary<string, StoredState>(StringComparer.OrdinalIgnoreCase);
            var json = File.ReadAllText(StateFile);
            return JsonSerializer.Deserialize<Dictionary<string, StoredState>>(json)
                   ?? new Dictionary<string, StoredState>(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, StoredState>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private async void SiteWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            ShowLoading("正在准备安全 profile…");
            var env = await (environmentTask
                ?? throw new InvalidOperationException("site environment not started"));
            Log.Write($"site: t={loadClock.ElapsedMilliseconds}ms environment ready");
            await SiteWeb.EnsureCoreWebView2Async(env);
            Log.Write($"site: t={loadClock.ElapsedMilliseconds}ms core ready");
            core = SiteWeb.CoreWebView2;
            try
            {
                // Cloudflare Turnstile needs its challenges.cloudflare.com
                // cookies, which Edge's default tracking prevention can drop.
                // WebView2 exposes this only as a profile-wide switch (there is
                // no per-origin exemption), so tracking prevention is off for
                // every origin in this site window's profile. Accepted
                // trade-off for Turnstile; the main container is untouched.
                core.Profile.PreferredTrackingPreventionLevel =
                    CoreWebView2TrackingPreventionLevel.None;
                Log.Write("site: tracking prevention=none ua=" + core.Settings.UserAgent);
            }
            catch (Exception ex)
            {
                Log.Write("site: tracking prevention setting failed: " + ex.Message);
            }
            try
            {
                core.WebResourceResponseReceived += (_, e) =>
                {
                    try
                    {
                        var uri = e.Request.Uri ?? "";
                        if (uri.Contains("challenges.cloudflare.com", StringComparison.OrdinalIgnoreCase))
                            Log.Write("site: cf response " + e.Response.StatusCode + " " + uri);
                    }
                    catch { }
                };
            }
            catch (Exception ex)
            {
                Log.Write("site: response hook failed: " + ex.Message);
            }
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.IsWebMessageEnabled = true;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            DownloadGuard.Attach(core, "site");
            core.PermissionRequested += (_, args) =>
            {
                args.State = CoreWebView2PermissionState.Deny;
                Log.Write("site: denied permission " + args.PermissionKind);
            };
            core.LaunchingExternalUriScheme += (_, args) =>
            {
                args.Cancel = true;
                if (Uri.TryCreate(args.Uri, UriKind.Absolute, out var external)
                    && IsAllowedExternalUri(external)
                    && Environment.TickCount64 - lastGestureAt < 10_000)
                    OpenExternal(external);
                else
                    Log.Write("site: blocked external scheme " + SafeUriForLog(args.Uri));
            };

            var assets = Path.Combine(AppContext.BaseDirectory, "Assets");
            var shim = await File.ReadAllTextAsync(
                Path.Combine(assets, "site-bridge-shim-pc.js"));
            var bridge = await File.ReadAllTextAsync(
                Path.Combine(assets, "site-bridge.js"));
            // Same order and chain hint as Android SiteActivity: BSC first.
            var bootstrap = "window.__dewebChainHint='" + chainHint + "';\n" +
                            shim + "\n" + bridge;
            await core.AddScriptToExecuteOnDocumentCreatedAsync(bootstrap);

            core.WebMessageReceived += Core_WebMessageReceived;
            core.FrameNavigationStarting += (_, args) =>
            {
                // An iframe (or any sub-frame) to the official Desk host would
                // run the live page in a site profile; block it like top-level
                // navigation. FrameNavigationStarting covers documents only,
                // so images/scripts from that host are unaffected.
                if (Uri.TryCreate(args.Uri, UriKind.Absolute, out var frameUri)
                    && IsOfficialDeskHost(frameUri.Host))
                {
                    args.Cancel = true;
                    Log.Write("site: blocked official Desk frame " + SafeUriForLog(args.Uri));
                }
            };
            core.NavigationStarting += (_, args) =>
            {
                if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var navUri)
                    || !string.Equals(navUri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
                {
                    args.Cancel = true;
                    if (navUri is not null && IsAllowedExternalUri(navUri)
                        && Environment.TickCount64 - lastGestureAt < 10_000)
                        OpenExternal(navUri);
                    else
                        Log.Write("site: blocked non-https navigation " + SafeUriForLog(args.Uri));
                    return;
                }
                if (IsOfficialDeskHost(navUri.Host))
                {
                    args.Cancel = true;
                    Log.Write("site: blocked official Desk host in SiteWindow " + navUri.Host);
                    return;
                }
                if (IsAllowedExternalUri(navUri)
                    && Environment.TickCount64 - lastGestureAt < 10_000)
                {
                    args.Cancel = true;
                    OpenExternal(navUri);
                    return;
                }
                // A full document navigation destroys the page that owns any
                // in-flight wallet request. Cancel those waiters so HideIfIdle
                // can hide the wallet instead of leaving it resident forever.
                // Pure fragment changes keep the same document and are ignored.
                try
                {
                    var sameDocument = false;
                    if (!string.IsNullOrEmpty(core.Source)
                        && Uri.TryCreate(core.Source, UriKind.Absolute, out var oldUri))
                    {
                        sameDocument =
                            string.Equals(oldUri.Scheme, navUri.Scheme, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(oldUri.Host, navUri.Host, StringComparison.OrdinalIgnoreCase)
                            && oldUri.Port == navUri.Port
                            && string.Equals(oldUri.AbsolutePath, navUri.AbsolutePath, StringComparison.Ordinal)
                            && string.Equals(oldUri.Query, navUri.Query, StringComparison.Ordinal);
                    }
                    if (!sameDocument)
                        WalletWindow.CancelCurrentPendingForWindow(windowId);
                }
                catch { }
                ShowLoading("正在加载站点…");
                loadingRevealed = false;
                AddressBox.Text = args.Uri;
                SiteStatus.Text = "加载中…";
                Interlocked.Increment(ref navigationEpoch);
                var nextOrigin = OriginOf(args.Uri);
                if (!string.Equals(nextOrigin, currentOrigin, StringComparison.OrdinalIgnoreCase))
                {
                    currentOrigin = nextOrigin;
                    accounts = Array.Empty<string>();
                    Log.Write("site: origin changed; accounts reset · " + nextOrigin);
                }
            };
            core.NavigationCompleted += (_, args) =>
            {
                SiteStatus.Text = args.IsSuccess ? "已打开" : "打开失败";
                UpdateNavButtons();
                if (!string.IsNullOrEmpty(core.Source))
                    AddressBox.Text = core.Source;
                if (args.IsSuccess)
                {
                    ready.TrySetResult(true);
                    // DOMContentLoaded normally reveals the page earlier;
                    // this is the fallback for documents that never fire it.
                    RevealLoadingOnce();
                    if (!string.IsNullOrWhiteSpace(clickText))
                        _ = ClickTextAsync(clickText, clickText2);
                }
                else
                {
                    ShowLoadingError("页面加载失败 · " + args.WebErrorStatus);
                    ready.TrySetException(new InvalidOperationException(
                        "site navigation failed: " + args.WebErrorStatus));
                }
            };
            core.DOMContentLoaded += (_, _) => RevealLoadingOnce();
            core.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                if (!args.IsUserInitiated)
                {
                    Log.Write("site: blocked non-user popup");
                    return;
                }
                if (Uri.TryCreate(args.Uri, UriKind.Absolute, out var child)
                    && string.Equals(child.Scheme, "https", StringComparison.OrdinalIgnoreCase))
                {
                    if (IsOfficialDeskHost(child.Host))
                    {
                        Log.Write("site: blocked official Desk popup " + child.Host);
                        return;
                    }
                    if (!AllowNewWindow())
                    {
                        Log.Write("site: popup blocked by window cap/rate limit");
                        return;
                    }
                    new SiteWindow(args.Uri, walletProvider, chainHint: chainHint).Show();
                }
                else if (child is not null && IsAllowedExternalUri(child)
                         && Environment.TickCount64 - lastGestureAt < 10_000)
                    OpenExternal(child);
                else
                    Log.Write("site: blocked popup " + args.Uri);
            };
            Log.Write($"site: t={loadClock.ElapsedMilliseconds}ms navigate {SafeLogUrl(startUrl)}");
            core.Navigate(startUrl);
        }
        catch (Exception ex)
        {
            SiteStatus.Text = "init failed: " + ex.Message;
            ShowLoadingError("初始化失败：" + ex.Message);
        }
    }

    private async void Core_WebMessageReceived(
        object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            var source = e.Source;
            if (!Uri.TryCreate(source, UriKind.Absolute, out var sourceUri)
                || !string.Equals(sourceUri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrEmpty(sourceUri.Host))
                return;
            if (!string.Equals(sourceUri.GetLeftPart(UriPartial.Authority),
                    currentOrigin, StringComparison.OrdinalIgnoreCase))
            {
                Log.Write("site: rejected message from non-top origin " + sourceUri.Host);
                return;
            }
            if (e.WebMessageAsJson.Length > 64 * 1024)
            {
                Log.Write("site: rejected oversized bridge message");
                return;
            }

            var root = ParsePayload(e.WebMessageAsJson);
            var method = root.TryGetProperty("method", out var m)
                ? m.GetString() ?? ""
                : "";
            var id = root.TryGetProperty("id", out var i)
                ? i.GetString() ?? ""
                : "";

            if (method == "deweb_user_gesture")
            {
                if (RecentNativeInput())
                    lastGestureAt = Environment.TickCount64;
                else
                    Log.Write("site: ignored page gesture without native input");
                return;
            }

            if (method == "deweb_open_site")
            {
                if (!RecentNativeInput())
                {
                    Log.Write("site: ignored open_site without native input");
                    return;
                }
                var url = FirstStringParam(root);
                var hint = StringParam(root, 1);
                if (IsSafeSiteUrl(url)
                    && Uri.TryCreate(url, UriKind.Absolute, out var openUri))
                {
                    if (IsOfficialDeskHost(openUri.Host))
                    {
                        Log.Write("site: blocked official Desk open_site " + openUri.Host);
                        return;
                    }
                    if (!AllowNewWindow())
                    {
                        Log.Write("site: open_site blocked by window cap/rate limit");
                        return;
                    }
                    new SiteWindow(url, walletProvider,
                        chainHint: string.IsNullOrWhiteSpace(hint) ? chainHint : hint).Show();
                }
                return;
            }

            if (method == "deweb_open_pro")
                return;

            if (id.Length == 0 || id.Length > 160 || !AllowedMethods.Contains(method))
            {
                SendError(id, "unsupported wallet method");
                return;
            }

            // Android SiteActivity refuses interactive requests without a real
            // page gesture; keep that behavior to prevent page-load popups.
            if (method != "wallet_switchEthereumChain" && WalletWindow.IsInteractiveMethod(method)
                && Environment.TickCount64 - lastGestureAt > 10_000)
            {
                SendError(id, "请先在页面上点击连接");
                return;
            }

            var origin = sourceUri.GetLeftPart(UriPartial.Authority);
            var sessionEpochAtRequest = Volatile.Read(ref sessionEpoch);
            var navigationEpochAtRequest = Volatile.Read(ref navigationEpoch);
            var parameters = ParseParams(root);

            // Read-only methods must never pop the wallet window. Pages often
            // probe eth_accounts/eth_chainId during load.
            if (method == "eth_chainId")
            {
                SendResult(id, JsonSerializer.SerializeToElement(chainId));
                return;
            }
            if (method == "net_version")
            {
                SendResult(id, JsonSerializer.SerializeToElement(
                    int.Parse(chainId[2..], System.Globalization.NumberStyles.HexNumber)
                        .ToString()));
                return;
            }
            if (method == "eth_accounts")
            {
                if (accounts.Length == 0)
                {
                    var saved = LoadSiteSession(origin);
                    if (!string.IsNullOrEmpty(saved))
                    {
                        var live = await WalletWindow.TryGetLiveAccountsAsync();
                        if (!StillCurrentDocument(origin, navigationEpochAtRequest)
                            || sessionEpochAtRequest != Volatile.Read(ref sessionEpoch))
                        {
                            Log.Write("site: dropped eth_accounts after navigation/disconnect");
                            return;
                        }
                        // Strict default: a saved address is only restored
                        // when the live wallet is reachable and contains it.
                        if (live is not null)
                        {
                            if (live.Length == 0
                                || !live.Contains(saved, StringComparer.OrdinalIgnoreCase))
                            {
                                RemoveSiteSession(origin);
                                saved = null;
                            }
                        }
                        else if (!ProfileSettings.AllowOfflineSiteSession)
                        {
                            // Wallet unreachable: fail closed for THIS request
                            // but keep the saved session; a transient wallet
                            // failure must not wipe every site login.
                            saved = null;
                        }
                    }
                    if (!string.IsNullOrEmpty(saved))
                        accounts = new[] { saved };
                }
                else if (Environment.TickCount64 - lastAccountProbeAt > 5000)
                {
                    // The accounts event can be missed (wallet page closed, OKX
                    // reconnect, an event dropped). Re-check the live wallet
                    // occasionally instead of serving a stale address forever.
                    lastAccountProbeAt = Environment.TickCount64;
                    var live = await WalletWindow.TryGetLiveAccountsAsync();
                    if (!StillCurrentDocument(origin, navigationEpochAtRequest)
                        || sessionEpochAtRequest != Volatile.Read(ref sessionEpoch))
                    {
                        Log.Write("site: dropped eth_accounts probe after navigation/disconnect");
                        return;
                    }
                    if (live is not null)
                    {
                        var stillThere = live.Any(l => accounts.Any(a =>
                            string.Equals(a, l, StringComparison.OrdinalIgnoreCase)));
                        if (!stillThere)
                        {
                            RemoveSiteSession(origin);
                            ForgetNativeApproval(origin);
                            NotifyWalletDisconnected();
                            Log.Write("site: account changed without event; site must re-authorize");
                        }
                    }
                }
                SendResult(id, JsonSerializer.SerializeToElement(accounts));
                return;
            }
            if (ReadMethods.Contains(method))
            {
                if (method == "eth_getLogs"
                    && !IsAllowedLogsRange(parameters, out var rangeError))
                {
                    SendError(id, rangeError, -32602);
                    return;
                }
                try
                {
                    var result = await PublicRpcAsync(method, parameters);
                    if (!StillCurrentDocument(origin, navigationEpochAtRequest))
                    {
                        Log.Write("site: dropped RPC result after navigation");
                        return;
                    }
                    SendResult(id, result);
                }
                catch (Exception ex)
                {
                    if (StillCurrentDocument(origin, navigationEpochAtRequest))
                        SendError(id, ex.Message);
                }
                return;
            }

            if (method != "wallet_switchEthereumChain" && WalletWindow.IsInteractiveMethod(method)
                && Environment.TickCount64 - lastGestureAt > 10_000)
            {
                SendError(id, "请先在页面上点击连接");
                return;
            }

            WalletWindow? interactiveWallet = null;
            try
            {
                var switchHex = method == "wallet_switchEthereumChain" ? ChainIdParam(root) : "";
                var switchHint = switchHex.Length == 0 ? "" : NormalizeChain(switchHex);
                if (method == "wallet_switchEthereumChain" && switchHint.Length == 0)
                {
                    SendError(id, "不支持的钱包网络", 4902);
                    return;
                }
                var requestHint = method == "wallet_switchEthereumChain"
                    ? switchHint
                    : WalletHint(chainId);
                if (ApprovalMethods.Contains(method)
                    && !await EnsureNativeApprovalAsync(
                        origin, method,
                        method == "wallet_switchEthereumChain" ? requestHint : null))
                {
                    SendError(id, "用户拒绝站点授权", 4001);
                    return;
                }
                if (!StillCurrentDocument(origin, navigationEpochAtRequest))
                {
                    Log.Write("site: dropped wallet request after navigation");
                    return;
                }
                var siteApproved = nativeApprovedScopes.Contains(
                    ScopeKey(origin, "connect"));
                var wallet = walletProvider();
                if (WalletWindow.IsInteractiveMethod(method)) interactiveWallet = wallet;
                wallet.Activate();
                var result = await wallet.RequestAsync(
                    method, parameters, origin,
                    strict: true, forceConnect: false,
                    chainHint: requestHint,
                    windowId: windowId,
                    siteApproved: siteApproved, nativeConfirmed: false);
                if (!StillCurrentDocument(origin, navigationEpochAtRequest))
                {
                    Log.Write("site: dropped wallet response after navigation");
                    return;
                }

                if (method == "eth_requestAccounts"
                    && result.ValueKind == JsonValueKind.Array)
                {
                    if (sessionEpochAtRequest != Volatile.Read(ref sessionEpoch))
                    {
                        SendError(id, "钱包会话已断开", 4900);
                        return;
                    }
                    accounts = result.EnumerateArray()
                        .Where(x => x.ValueKind == JsonValueKind.String)
                        .Select(x => x.GetString() ?? "")
                        .Where(x => x.Length > 0)
                        .ToArray();
                    if (accounts.Length > 0)
                        SaveSiteSession(origin, accounts[0]);
                }
                else if (method == "wallet_requestPermissions")
                {
                    if (sessionEpochAtRequest != Volatile.Read(ref sessionEpoch))
                    {
                        SendError(id, "钱包会话已断开", 4900);
                        return;
                    }
                    var acc = await wallet.RequestAsync(
                        "eth_accounts", Array.Empty<object?>(), origin,
                        strict: true, forceConnect: false,
                        chainHint: WalletHint(chainId),
                        windowId: windowId,
                        siteApproved: true, nativeConfirmed: true);
                    if (!StillCurrentDocument(origin, navigationEpochAtRequest))
                    {
                        Log.Write("site: dropped permissions response after navigation");
                        return;
                    }
                    if (acc.ValueKind == JsonValueKind.Array)
                        accounts = acc.EnumerateArray()
                            .Where(x => x.ValueKind == JsonValueKind.String)
                            .Select(x => x.GetString() ?? "")
                            .Where(x => x.Length > 0)
                            .ToArray();
                    if (sessionEpochAtRequest != Volatile.Read(ref sessionEpoch))
                    {
                        accounts = Array.Empty<string>();
                        SendError(id, "钱包会话已断开", 4900);
                        return;
                    }
                    if (accounts.Length > 0)
                        SaveSiteSession(origin, accounts[0]);
                }
                else if (method == "wallet_switchEthereumChain")
                {
                    if (!StillCurrentDocument(origin, navigationEpochAtRequest))
                    {
                        Log.Write("site: dropped chain switch after navigation");
                        return;
                    }
                    chainHint = switchHint;
                    chainId = ChainHex(switchHint);
                    Log.Write("site: chain switched " + chainId + " hint=" + chainHint);
                }
                SendResult(id, result);
            }
            catch (Exception ex)
            {
                Log.Write("site: wallet method failed " + method + ": " + ex.Message);
                if (!StillCurrentDocument(origin, navigationEpochAtRequest))
                    return;
                var code = ex is WalletRequestException wre ? wre.Code : -32603;
                SendError(id, ex.Message, code);
            }
            finally
            {
                interactiveWallet?.HideIfIdle();
            }
        }
        catch (Exception ex)
        {
            SiteStatus.Text = "bridge failed: " + ex.Message;
        }
    }

    private void SendResult(string id, JsonElement result)
    {
        var web = core;
        if (web is null) return;
        web.PostWebMessageAsJson(JsonSerializer.Serialize(new
        {
            id,
            result
        }));
    }

    private void SendError(string id, string message, int code = -32603)
    {
        var web = core;
        if (web is null || id.Length == 0) return;
        web.PostWebMessageAsJson(JsonSerializer.Serialize(new
        {
            id,
            error = new { code, message }
        }));
    }

    private void ShowLoading(string text)
    {
        // WebView2 is an HWND host and paints above WPF. Hide it while the
        // branded loading layer is visible; show it only after first paint.
        SiteWeb.Visibility = Visibility.Collapsed;
        LoadingOverlay.BeginAnimation(OpacityProperty, null);
        LoadingOverlay.Opacity = 1;
        LoadingOverlay.Visibility = Visibility.Visible;
        LoadingText.Text = text;
        LoadingBar.Visibility = Visibility.Visible;
        RetryButton.Visibility = Visibility.Collapsed;
    }

    private void RevealLoadingOnce()
    {
        if (loadingRevealed) return;
        loadingRevealed = true;
        _ = HideLoadingAfterPaintAsync();
    }

    private async Task HideLoadingAfterPaintAsync()
    {
        var web = core;
        if (web is not null)
        {
            try { await WaitForFirstPaintAsync(web); }
            catch (Exception ex) { Log.Write("site: first paint probe failed: " + ex.Message); }
        }
        Log.Write($"site: t={loadClock.ElapsedMilliseconds}ms first paint");
        await Task.Delay(80);
        await HideLoadingAsync();
    }

    private static async Task WaitForFirstPaintAsync(CoreWebView2 web)
    {
        const string arm = """
            (function(){
              try{
                if (document.documentElement.getAttribute('data-deweb-paint')==='1') return;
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
        await web.ExecuteScriptAsync(arm);
        for (var i = 0; i < 40; i++)
        {
            var p = await web.ExecuteScriptAsync(
                "document.documentElement&&document.documentElement.getAttribute('data-deweb-paint')==='1'?'1':'0'");
            if (p == "1") return;
            await Task.Delay(16);
        }
    }

    private Task HideLoadingAsync()
    {
        SiteWeb.Visibility = Visibility.Visible;
        LoadingOverlay.Visibility = Visibility.Collapsed;
        LoadingOverlay.Opacity = 1;
        return Task.CompletedTask;
    }

    private void ShowLoadingError(string text)
    {
        SiteWeb.Visibility = Visibility.Collapsed;
        LoadingOverlay.BeginAnimation(OpacityProperty, null);
        LoadingOverlay.Opacity = 1;
        LoadingOverlay.Visibility = Visibility.Visible;
        LoadingText.Text = text;
        LoadingBar.Visibility = Visibility.Collapsed;
        RetryButton.Visibility = Visibility.Visible;
    }

    private void Retry_Click(object sender, RoutedEventArgs e)
    {
        ShowLoading("正在重试…");
        if (core is null)
        {
            ShowLoadingError("WebView2 尚未初始化");
            return;
        }
        core.Reload();
    }

    private void Go_Click(object sender, RoutedEventArgs e) => NavigateToAddress();

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (core?.CanGoBack == true) core.GoBack();
    }

    private void Forward_Click(object sender, RoutedEventArgs e)
    {
        if (core?.CanGoForward == true) core.GoForward();
    }

    private void Reload_Click(object sender, RoutedEventArgs e)
    {
        ShowLoading("正在重新加载…");
        core?.Reload();
    }

    private void UpdateNavButtons()
    {
        BackButton.IsEnabled = core?.CanGoBack == true;
        ForwardButton.IsEnabled = core?.CanGoForward == true;
    }

    private void Address_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter)
        {
            e.Handled = true;
            NavigateToAddress();
        }
    }

    private void NavigateToAddress()
    {
        var url = AddressBox.Text.Trim();
        if (!IsSafeSiteUrl(url))
        {
            SiteStatus.Text = "只支持 https://";
            return;
        }
        core?.Navigate(url);
    }

    public async Task RunSelfTestAsync()
    {
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var web = core ?? throw new InvalidOperationException("site WebView2 is not ready");
        var type = await web.ExecuteScriptAsync("typeof window.ethereum");
        Log.Write("site: window.ethereum=" + type);
        var chain = await AwaitPromiseAsync(
            web, "window.ethereum.request({method:'eth_chainId'})");
        Log.Write("site: eth_chainId=" + chain);
        const string accountEventProbe = """
            (function(){
              try{
                window.__dewebAccountProbe = [];
                window.ethereum.on('accountsChanged', function(a){
                  window.__dewebAccountProbe.push(a);
                });
                window.dispatchEvent(new CustomEvent('deweb-wallet-accounts',
                  {detail:['0x1111111111111111111111111111111111111111']}));
                return JSON.stringify({
                  selected: window.ethereum.selectedAddress,
                  events: window.__dewebAccountProbe
                });
              }catch(e){return 'err:'+String((e&&e.message)||e);}
            })()
            """;
        var accountEvent = await web.ExecuteScriptAsync(accountEventProbe);
        Log.Write("site: accounts event probe length=" + accountEvent.Length);
    }

    private async Task LogEthereumAsync()
    {
        try
        {
            var web = core;
            if (web is null) return;
            var type = await web.ExecuteScriptAsync("typeof window.ethereum");
            Log.Write("site: window.ethereum=" + type + " · " + SafeLogUrl(startUrl));
        }
        catch (Exception ex)
        {
            Log.Write("site: ethereum probe failed: " + ex.Message);
        }
    }

    private async Task ClickTextAsync(string text, string? text2)
    {
        try
        {
            var web = core;
            if (web is null) return;
            await Task.Delay(1800);
            var first = await ClickByTextAsync(web, text);
            Log.Write("site click: " + (first.StartsWith("clicked:", StringComparison.Ordinal)
                ? "clicked" : first));
            if (first.StartsWith("clicked:", StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(text2))
            {
                await Task.Delay(900);
                var second = await ClickByTextAsync(web, text2);
                Log.Write("site click2: " + (second.StartsWith("clicked:", StringComparison.Ordinal)
                    ? "clicked" : second));
            }
            await Task.Delay(2500);
        }
        catch (Exception ex)
        {
            Log.Write("site click failed: " + ex.Message);
        }
    }

    private static async Task<string> ClickByTextAsync(
        CoreWebView2 web, string text)
    {
        var js = "(function(){var t=" + JsonSerializer.Serialize(text) + ";" +
                 "var els=Array.prototype.slice.call(document.querySelectorAll(" +
                 "'button,a,[role=button],input[type=button]'));" +
                 "var el=els.find(function(e){return ((e.innerText||e.value||'')" +
                 ".trim()).indexOf(t)>=0;});" +
                 "if(!el)return 'not-found';" +
                 "try{el.dispatchEvent(new PointerEvent('pointerdown'," +
                 "{bubbles:true,cancelable:true,pointerId:1,pointerType:'mouse'}));}catch(e){}" +
                 "el.click();return 'clicked:'+((el.innerText||el.value||'').trim().slice(0,60));" +
                 "})()";
        var result = await web.ExecuteScriptAsync(js);
        return UnwrapJsonString(result);
    }

    private async Task LogPageAsync()
    {
        // Intentionally disabled: page text/dialogs can contain wallet, KYC or
        // private material. Only non-content navigation status is logged.
        await Task.CompletedTask;
    }

    private static async Task<string> AwaitPromiseAsync(
        CoreWebView2 web, string expression)
    {
        var js = "window.__dewebSiteProbe='';" +
                 "(async()=>{try{const v=await (" + expression + ");" +
                 "window.__dewebSiteProbe=JSON.stringify({ok:true,value:v});}" +
                 "catch(e){window.__dewebSiteProbe=JSON.stringify(" +
                 "{ok:false,error:String((e&&e.message)||e)});}})();'started'";
        await web.ExecuteScriptAsync(js);
        for (var i = 0; i < 100; i++)
        {
            await Task.Delay(100);
            var probe = await web.ExecuteScriptAsync(
                "window.__dewebSiteProbe || ''");
            var text = UnwrapJsonString(probe);
            if (!string.IsNullOrEmpty(text))
                return text;
        }
        return "timeout";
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

    private string RpcUrl => chainId switch
    {
        "0xc4" => "https://rpc.xlayer.tech",
        "0x1" => "https://ethereum-rpc.publicnode.com",
        _ => "https://bsc-rpc.publicnode.com"
    };

    private async Task<JsonElement> PublicRpcAsync(string method, object?[] parameters)
    {
        if (!await rpcGate.WaitAsync(0))
            throw new InvalidOperationException("RPC busy");
        try
        {
            var body = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = Interlocked.Increment(ref rpcId),
                method,
                @params = parameters
            });
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            using var request = new HttpRequestMessage(HttpMethod.Post, RpcUrl)
            {
                Content = content
            };
            using var response = await publicRpc.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead);
            if (response.Content.Headers.ContentLength is > 4 * 1024 * 1024)
                throw new InvalidOperationException("RPC response too large");
            string text;
            await using (var stream = await response.Content.ReadAsStreamAsync())
            using (var buffer = new MemoryStream())
            {
                var chunk = new byte[16384];
                while (true)
                {
                    var read = await stream.ReadAsync(chunk);
                    if (read == 0) break;
                    if (buffer.Length + read > 4 * 1024 * 1024)
                        throw new InvalidOperationException("RPC response too large");
                    buffer.Write(chunk, 0, read);
                }
                text = Encoding.UTF8.GetString(buffer.ToArray());
            }
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException("RPC HTTP " + (int)response.StatusCode);
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var error))
                throw new InvalidOperationException(
                    error.TryGetProperty("message", out var m)
                        ? m.GetString() ?? "RPC error"
                        : "RPC error");
            if (!root.TryGetProperty("result", out var result))
                throw new InvalidOperationException("RPC result missing");
            return result.Clone();
        }
        finally
        {
            rpcGate.Release();
        }
    }

    private static string ChainIdParam(JsonElement root)
    {
        if (!root.TryGetProperty("params", out var paramsEl)
            || paramsEl.ValueKind != JsonValueKind.Array
            || paramsEl.GetArrayLength() == 0
            || paramsEl[0].ValueKind != JsonValueKind.Object
            || !paramsEl[0].TryGetProperty("chainId", out var id)
            || id.ValueKind != JsonValueKind.String)
            return "";
        var value = id.GetString() ?? "";
        return value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? value.ToLowerInvariant()
            : "";
    }

    private static object?[] ParseParams(JsonElement root)
    {
        if (!root.TryGetProperty("params", out var paramsEl)
            || paramsEl.ValueKind != JsonValueKind.Array)
            return Array.Empty<object?>();
        return paramsEl.EnumerateArray().Select(x => (object?)x.Clone()).ToArray();
    }

    private static string FirstStringParam(JsonElement root)
    {
        return StringParam(root, 0);
    }

    private static string StringParam(JsonElement root, int index)
    {
        if (!root.TryGetProperty("params", out var paramsEl)
            || paramsEl.ValueKind != JsonValueKind.Array
            || paramsEl.GetArrayLength() <= index)
            return "";
        var item = paramsEl[index];
        return item.ValueKind == JsonValueKind.String
            ? item.GetString() ?? ""
            : "";
    }

    internal static bool IsSafeSiteUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Length > 4096) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        return string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
               && !string.IsNullOrEmpty(uri.Host)
               && uri.UserInfo.Length == 0;
    }

    private static string SafeUriForLog(string? raw)
    {
        try
        {
            if (Uri.TryCreate(raw, UriKind.Absolute, out var uri))
                return uri.GetLeftPart(UriPartial.Path);
        }
        catch { }
        return "(invalid uri)";
    }

    /** Official Desk hosts run only in the hash-verified main container. */
    internal static bool IsOfficialDeskHost(string? host)
    {
        host = (host ?? "").TrimEnd('.').ToLowerInvariant();
        return host == "app.dewebdesk.link"
               || host == "dewebdesk.link"
               || host == "appassets.androidplatform.net";
    }

    private bool RecentNativeInput()
    {
        try
        {
            if (!IsActive && !IsKeyboardFocusWithin) return false;
            var info = new LASTINPUTINFO
            {
                cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>()
            };
            if (!GetLastInputInfo(ref info)) return false;
            var idle = unchecked((uint)Environment.TickCount - info.dwTime);
            return idle < 2000;
        }
        catch
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    private static bool TryParseHexBlock(string? raw, out long value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? raw[2..]
            : raw;
        return s.Length > 0
               && long.TryParse(s, System.Globalization.NumberStyles.HexNumber,
                   System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    private static bool IsAllowedLogsRange(object?[] parameters, out string error)
    {
        error = "";
        if (parameters.Length == 0 || parameters[0] is not JsonElement filter
            || filter.ValueKind != JsonValueKind.Object)
        {
            error = "eth_getLogs filter must be an object";
            return false;
        }
        if (filter.TryGetProperty("blockHash", out var blockHash)
            && blockHash.ValueKind == JsonValueKind.String
            && !string.IsNullOrEmpty(blockHash.GetString()))
        {
            var hash = blockHash.GetString() ?? "";
            if (hash.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                && hash.Length == 66
                && hash[2..].All(Uri.IsHexDigit))
                return true;
            error = "eth_getLogs blockHash must be 32-byte hex";
            return false;
        }
        if (!filter.TryGetProperty("fromBlock", out var fromEl)
            || !filter.TryGetProperty("toBlock", out var toEl)
            || fromEl.ValueKind != JsonValueKind.String
            || toEl.ValueKind != JsonValueKind.String)
        {
            error = "eth_getLogs requires both fromBlock and toBlock (max 2000 blocks)";
            return false;
        }
        if (!TryParseHexBlock(fromEl.GetString(), out var from)
            || !TryParseHexBlock(toEl.GetString(), out var to))
        {
            error = "eth_getLogs block range must be hex numbers (max 2000 blocks)";
            return false;
        }
        if (to < from || to - from > 2000)
        {
            error = "eth_getLogs block range too large (max 2000 blocks)";
            return false;
        }
        return true;
    }

    internal static bool IsAllowedExternalUri(Uri uri)
    {
        var scheme = uri.Scheme.ToLowerInvariant();
        if (scheme is "okx" or "okxwallet" or "okxweb3" or "metamask" or "wc" or "mailto")
            return true;
        if (!string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase))
            return false;
        var host = uri.Host.ToLowerInvariant();
        if (host is "okx.com" or "www.okx.com" or "link.okx.com" or "web3link.okx.com")
            return true;
        return host == "web3.okx.com"
               && uri.AbsolutePath.StartsWith("/ul/connect", StringComparison.OrdinalIgnoreCase);
    }

    private static void OpenExternal(Uri uri)
    {
        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            Log.Write("site: opened external " + uri.Scheme);
        }
        catch (Exception ex)
        {
            Log.Write("site: external open failed: " + ex.Message);
        }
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
}
