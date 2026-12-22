using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Windows;

namespace DeWebPcShellPoc;

public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\DeWEB.Desktop.Shell";
    private const string SingleInstancePipeName = "DeWEB.Desktop.Shell";
    private static Mutex? singleInstanceMutex;
    private static CancellationTokenSource? pipeCts;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // An exception in a UI async-void handler used to terminate the whole
        // shell with only a Windows error dialog and no log line.
        DispatcherUnhandledException += (_, args) =>
        {
            Log.Write("app: unhandled UI exception: " + args.Exception);
            args.Handled = true;
        };
        var selfTest = e.Args.Any(a =>
            string.Equals(a, "--selftest", StringComparison.OrdinalIgnoreCase));
        var cloudLogin = e.Args.Any(a =>
            string.Equals(a, "--cloud-login", StringComparison.OrdinalIgnoreCase));
        var siteSelfTest = e.Args.Any(a =>
            string.Equals(a, "--site-selftest", StringComparison.OrdinalIgnoreCase));
        var cleanup = e.Args.Any(a =>
            string.Equals(a, "--cleanup", StringComparison.OrdinalIgnoreCase));
        if (cleanup)
        {
            // N1 product decision: MSI uninstall keeps running
            // `--cleanup --quiet` and deletes the runtime data even if the
            // app is running. Do not add a running-instance guard here.
            AppPaths.CleanupAllData();
            Shutdown(0);
            return;
        }
        // Explicit, user-run hygiene: remove per-site WebView2 profiles
        // (cookies/logins included). Never runs automatically; refuse while
        // the shell is running so a profile in use is not deleted.
        var cleanupProfiles = e.Args.Any(a =>
            string.Equals(a, "--cleanup-profiles", StringComparison.OrdinalIgnoreCase));
        if (cleanupProfiles)
        {
            Mutex? profileProbe = null;
            try
            {
                profileProbe = new Mutex(false, SingleInstanceMutexName, out var profileOwner);
                if (!profileOwner)
                {
                    Log.Write("cleanup-profiles refused: another instance is running");
                    Shutdown(2);
                    return;
                }
            }
            catch { }
            try
            {
                var dir = AppPaths.DirPath("webview2-sites-profiles");
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, true);
                    Log.Write("site profiles deleted (--cleanup-profiles)");
                }
                else
                {
                    Log.Write("cleanup-profiles: no site profiles");
                }
            }
            catch (Exception ex)
            {
                Log.Write("cleanup-profiles failed: " + ex.Message);
                Shutdown(1);
                return;
            }
            finally
            {
                // Hold the mutex through the delete: releasing it before the
                // recursive delete let a new primary start mid-cleanup.
                try { profileProbe?.Dispose(); } catch { }
            }
            Shutdown(0);
            return;
        }
        // Operational escape hatch: a legitimate container migration could lower
        // updatedAt, which the rollback watermark would reject forever.
        var resetWatermark = e.Args.Any(a =>
            string.Equals(a, "--reset-chain-watermark", StringComparison.OrdinalIgnoreCase));
        if (resetWatermark)
        {
            // Refuse while another instance is running: it holds the old
            // watermark in memory and would write it back after our delete,
            // making a "successful" reset silently revert.
            try
            {
                using var probe = new Mutex(false, SingleInstanceMutexName, out var resetOwner);
                if (!resetOwner)
                {
                    Log.Write("chain watermark reset refused: another instance is running");
                    Shutdown(2);
                    return;
                }
            }
            catch { }
            try
            {
                var file = AppPaths.FilePath("chain-watermark.json");
                if (File.Exists(file)) File.Delete(file);
                var tmp = file + ".tmp";
                if (File.Exists(tmp)) File.Delete(tmp);
                Log.Write("chain watermark reset (--reset-chain-watermark)");
            }
            catch (Exception ex)
            {
                Log.Write("chain watermark reset failed: " + ex.Message);
            }
            Shutdown(0);
            return;
        }
        if (!TryStartSingleInstance(e.Args))
        {
            Shutdown(0);
            return;
        }
        AppPaths.Ensure();
        AppPaths.MigrateLegacyData();
#if !DEBUG
        try
        {
            AssetIntegrity.VerifyOrThrow();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                "应用资源完整性校验失败，已拒绝启动。\n\n" + ex.Message +
                "\n\n请从官方渠道重新下载完整安装包。",
                "DeWEB 资源校验失败",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }
#endif
        string? siteUrl = null;
        string? siteClick = null;
        string? siteClick2 = null;
        string? siteChain = null;
        for (var i = 0; i + 1 < e.Args.Length; i++)
        {
            if (string.Equals(e.Args[i], "--site", StringComparison.OrdinalIgnoreCase))
            {
                siteUrl = e.Args[i + 1];
            }
            else if (string.Equals(e.Args[i], "--site-click", StringComparison.OrdinalIgnoreCase))
            {
                siteClick = e.Args[i + 1];
            }
            else if (string.Equals(e.Args[i], "--site-click2", StringComparison.OrdinalIgnoreCase))
            {
                siteClick2 = e.Args[i + 1];
            }
            else if (string.Equals(e.Args[i], "--chain", StringComparison.OrdinalIgnoreCase))
            {
                siteChain = e.Args[i + 1];
            }
        }
#if DEBUG
        var skipConsent = selfTest || siteSelfTest;
#else
        var skipConsent = false;
#endif
        if (!skipConsent && !LegalConsentStore.IsAccepted())
        {
            var consent = new LegalConsentWindow();
            if (consent.ShowDialog() != true)
            {
                Shutdown(0);
                return;
            }
            if (!LegalConsentStore.Accept())
                Log.Write("legal: consent could not be persisted");
        }
        var window = new MainWindow(
            selfTest, cloudLogin, siteSelfTest, siteUrl, siteClick, siteClick2, siteChain);
        MainWindow = window;
        window.Show();
        // Test/probe processes bypass the single-instance check, so starting a
        // server here only races the real instance's pipe and logs a retry
        // storm every ~150 ms for the whole self-test.
        if (!selfTest && !siteSelfTest && !cloudLogin)
            StartSingleInstanceServer(window);
    }

    private static bool TryStartSingleInstance(string[] args)
    {
        // Isolated test/probe processes must not be forwarded to the UI shell.
        if (args.Any(a =>
                string.Equals(a, "--selftest", StringComparison.OrdinalIgnoreCase)
                || string.Equals(a, "--site-selftest", StringComparison.OrdinalIgnoreCase)
                || string.Equals(a, "--cloud-login", StringComparison.OrdinalIgnoreCase)))
            return true;
        try
        {
            singleInstanceMutex = new Mutex(false, SingleInstanceMutexName, out var createdNew);
            if (createdNew) return true;
            var site = GetArg(args, "--site");
            var chain = GetArg(args, "--chain");
            if (ForwardToPrimary(site, chain)) return false;
            MessageBox.Show(
                "DeWEB Desk 已在运行，但无法连接现有窗口。\n请从任务栏打开，或稍后重试。",
                "DeWEB Desk", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        catch (Exception ex)
        {
            // Fail open: never block the app because IPC/mutex failed.
            Log.Write("single-instance: " + ex.Message);
            return true;
        }
    }

    private static string GetArg(string[] args, string name)
    {
        for (var i = 0; i + 1 < args.Length; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return "";
    }

    private static bool ForwardToPrimary(string site, string chain)
    {
        var payload = JsonSerializer.Serialize(new { site, chain });
        for (var attempt = 0; attempt < 15; attempt++)
        {
            try
            {
                using var client = new NamedPipeClientStream(
                    ".", SingleInstancePipeName, PipeDirection.Out, PipeOptions.None);
                client.Connect(100);
                using var writer = new StreamWriter(client, new UTF8Encoding(false)) { AutoFlush = true };
                writer.WriteLine(payload);
                return true;
            }
            catch (TimeoutException) { Thread.Sleep(80); }
            catch (IOException) { Thread.Sleep(80); }
        }
        return false;
    }

    private static void StartSingleInstanceServer(MainWindow window)
    {
        pipeCts = new CancellationTokenSource();
        var token = pipeCts.Token;
        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        SingleInstancePipeName, PipeDirection.In, 1,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync(token);
                    using var reader = new StreamReader(server, Encoding.UTF8);
                    using var connCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    connCts.CancelAfter(TimeSpan.FromSeconds(5));
                    var line = await ReadLineLimitedAsync(reader, 64 * 1024, connCts.Token);
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    string site = "", chain = "";
                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        site = doc.RootElement.TryGetProperty("site", out var s)
                               && s.ValueKind == JsonValueKind.String
                            ? s.GetString() ?? "" : "";
                        chain = doc.RootElement.TryGetProperty("chain", out var c)
                                && c.ValueKind == JsonValueKind.String
                            ? c.GetString() ?? "" : "";
                    }
                    catch (JsonException) { }
                    window.Dispatcher.Invoke(() => window.OpenFromSecondInstance(site, chain));
                }
                catch (OperationCanceledException)
                {
                    if (token.IsCancellationRequested) break;
                    continue;
                }
                catch (Exception ex)
                {
                    Log.Write("single-instance: server " + ex.Message);
                    try { await Task.Delay(200, token); } catch { break; }
                }
            }
        }, token);
    }

    private static async Task<string?> ReadLineLimitedAsync(
        StreamReader reader, int maxChars, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var buf = new char[1024];
        while (sb.Length < maxChars)
        {
            var n = await reader.ReadAsync(
                buf.AsMemory(0, Math.Min(buf.Length, maxChars - sb.Length)), ct);
            if (n <= 0) return sb.Length == 0 ? null : sb.ToString();
            for (var i = 0; i < n; i++)
            {
                if (buf[i] == '\n') return sb.ToString();
                if (buf[i] != '\r') sb.Append(buf[i]);
            }
        }
        return null;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { pipeCts?.Cancel(); } catch { }
        try { pipeCts?.Dispose(); } catch { }
        try { singleInstanceMutex?.Dispose(); } catch { }
        base.OnExit(e);
    }
}
