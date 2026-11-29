using Microsoft.Web.WebView2.Core;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace DeWebPcShellPoc;

public partial class SettingsWindow : Window
{
    private readonly Action? openWallet;
    private readonly Func<Task>? cloudLogin;
    private readonly Action? openSession;
    private readonly Action? verifyMain;
    private readonly Action? bridgeTest;
    private readonly Func<Task>? disconnectAll;
    private readonly Func<Task<string?>>? approvedSites;
    private readonly Func<string, Task>? revokeSite;
    private bool settingsLoading;

    public SettingsWindow(
        Action? wallet = null,
        Func<Task>? cloudLogin = null,
        Action? session = null,
        Action? verify = null,
        Action? bridgeTest = null,
        Func<Task>? disconnectAll = null,
        Func<Task<string?>>? approvedSites = null,
        Func<string, Task>? revokeSite = null)
    {
        InitializeComponent();
        openWallet = wallet;
        this.cloudLogin = cloudLogin;
        openSession = session;
        verifyMain = verify;
        this.bridgeTest = bridgeTest;
        this.disconnectAll = disconnectAll;
        this.approvedSites = approvedSites;
        this.revokeSite = revokeSite;

        var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown";
        VersionText.Text = "DeWEB PC Shell " + version;
        try
        {
            RuntimeText.Text = CoreWebView2Environment.GetAvailableBrowserVersionString();
        }
        catch (Exception ex)
        {
            RuntimeText.Text = "不可用 · " + ex.Message;
        }
        DataText.Text = AppContext.BaseDirectory;
        LogText.Text = AppPaths.FilePath("poc.log");

        var shared = ProfileSettings.SharedHostProfile;
        settingsLoading = true;
        SharedProfileRadio.IsChecked = shared;
        IndependentProfileRadio.IsChecked = !shared;
        AllowOfflineCheck.IsChecked = ProfileSettings.AllowOfflineSiteSession;
        StrictMainHashCheck.IsChecked = ProfileSettings.StrictMainHash;
        settingsLoading = false;
        UpdateProfileModeNote();
#if !DEBUG
        BridgeTestButton.Visibility = Visibility.Collapsed;
#endif
        Loaded += async (_, _) => await RefreshApprovedAsync();
    }

    private void ProfileMode_Checked(object sender, RoutedEventArgs e)
    {
        if (settingsLoading) return;
        if (SharedProfileRadio.IsChecked == true)
            ProfileSettings.SetSharedHostProfile(true);
        else if (IndependentProfileRadio.IsChecked == true)
            ProfileSettings.SetSharedHostProfile(false);
        UpdateProfileModeNote();
    }

    private void AllowOffline_Changed(object sender, RoutedEventArgs e)
    {
        if (settingsLoading) return;
        ProfileSettings.SetAllowOfflineSiteSession(AllowOfflineCheck.IsChecked == true);
    }

    private void StrictMainHash_Changed(object sender, RoutedEventArgs e)
    {
        if (settingsLoading) return;
        ProfileSettings.SetStrictMainHash(StrictMainHashCheck.IsChecked == true);
    }

    private void UpdateProfileModeNote()
    {
        if (ProfileModeNote is null) return;
        ProfileModeNote.Text = SharedProfileRadio.IsChecked == true
            ? "快速模式：对之后打开的站点窗口生效；同 host 窗口共享 Cookie/Cache，跨 host 仍隔离。"
            : "独立模式：对之后打开的站点窗口生效；每个窗口独立 Cookie/Cache，隔离更强但冷启动更慢。";
    }

    private async void RefreshApproved_Click(object sender, RoutedEventArgs e)
    {
        await RefreshApprovedAsync();
    }

    private async Task RefreshApprovedAsync()
    {
        if (approvedSites is null) return;
        try
        {
            var json = await approvedSites();
            ApprovedList.Children.Clear();
            if (json is null)
            {
                ApprovedList.Children.Add(new TextBlock
                {
                    Text = "钱包页尚未打开。打开钱包页后点“刷新”。",
                    Foreground = new System.Windows.Media.SolidColorBrush(
                        (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#7e8f85")),
                    FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                    FontSize = 10,
                    TextWrapping = TextWrapping.Wrap
                });
                return;
            }
            using var doc = JsonDocument.Parse(json);
            var count = 0;
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    var origin = item.TryGetProperty("origin", out var o)
                        ? o.GetString() ?? ""
                        : "";
                    if (origin.Length == 0) continue;
                    var expiry = item.TryGetProperty("expiry", out var ex)
                                 && ex.TryGetInt64(out var ms)
                        ? DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime().ToString("yyyy-MM-dd")
                        : "—";
                    var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
                    var revoke = new Button
                    {
                        Content = "撤销",
                        Padding = new Thickness(8, 2, 8, 2),
                        FontSize = 10,
                        Margin = new Thickness(8, 0, 0, 0)
                    };
                    revoke.Click += async (_, _) =>
                    {
                        revoke.IsEnabled = false;
                        try
                        {
                            if (revokeSite is not null)
                                await revokeSite(origin);
                            await RefreshApprovedAsync();
                        }
                        catch (Exception ex)
                        {
                            ActionStatus.Text = "撤销失败：" + ex.Message;
                        }
                    };
                    DockPanel.SetDock(revoke, Dock.Right);
                    row.Children.Add(revoke);
                    row.Children.Add(new TextBlock
                    {
                        Text = origin + "  ·  到期 " + expiry,
                        Foreground = System.Windows.Media.Brushes.LightGray,
                        FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                        FontSize = 10,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                    ApprovedList.Children.Add(row);
                    count++;
                }
            }
            if (count == 0)
                ApprovedList.Children.Add(new TextBlock
                {
                    Text = "暂无已授权站点。",
                    Foreground = System.Windows.Media.Brushes.Gray,
                    FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                    FontSize = 10
                });
        }
        catch (Exception ex)
        {
            ApprovedList.Children.Clear();
            ApprovedList.Children.Add(new TextBlock
            {
                Text = "读取授权列表失败：" + ex.Message,
                Foreground = System.Windows.Media.Brushes.Salmon,
                FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                FontSize = 10,
                TextWrapping = TextWrapping.Wrap
            });
        }
    }

    private void OpenData_Click(object sender, RoutedEventArgs e)
    {
        OpenFolder(AppContext.BaseDirectory);
    }

    private void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        var log = AppPaths.FilePath("poc.log");
        try
        {
            if (File.Exists(log))
                Process.Start(new ProcessStartInfo(log) { UseShellExecute = true });
            else
                OpenFolder(AppContext.BaseDirectory);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "打开日志失败");
        }
    }

    private static void OpenFolder(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true });
        }
        catch { }
    }

    private void CopyInfo_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(
                "DeWEB PC Shell\r\n" +
                VersionText.Text + "\r\n" +
                "WebView2: " + RuntimeText.Text + "\r\n" +
                "Data: " + DataText.Text + "\r\n" +
                "Log: " + LogText.Text);
        }
        catch { }
    }

    private void Wallet_Click(object sender, RoutedEventArgs e)
    {
        openWallet?.Invoke();
    }

    private async void CloudLogin_Click(object sender, RoutedEventArgs e)
    {
        if (cloudLogin is null) return;
        ActionStatus.Text = "正在打开云同步登录…";
        try
        {
            await cloudLogin();
            ActionStatus.Text = "云同步登录已触发，请按钱包提示操作。";
        }
        catch (Exception ex)
        {
            ActionStatus.Text = "云同步登录失败：" + ex.Message;
        }
    }

    private void Session_Click(object sender, RoutedEventArgs e)
    {
        openSession?.Invoke();
    }

    private void Verify_Click(object sender, RoutedEventArgs e)
    {
        verifyMain?.Invoke();
    }

    private void BridgeTest_Click(object sender, RoutedEventArgs e)
    {
        bridgeTest?.Invoke();
    }

    private async void DisconnectAll_Click(object sender, RoutedEventArgs e)
    {
        if (disconnectAll is null) return;
        ActionStatus.Text = "正在断开全部钱包…";
        try
        {
            await disconnectAll();
            ActionStatus.Text = "全部钱包、站点钱包会话与云同步 Cookie 已断开。";
        }
        catch (Exception ex)
        {
            ActionStatus.Text = "断开失败：" + ex.Message;
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void Legal_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            new LegalWindow { Owner = this }.ShowDialog();
        }
        catch (Exception ex)
        {
            ActionStatus.Text = "打开法律文本失败：" + ex.Message;
        }
    }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            ActionStatus.Text = "正在检查签名更新清单…";
            var result = await UpdateChecker.CheckAsync();
            if (!IsVisible) return;
            ActionStatus.Text = result.Error is null
                ? "当前 " + result.CurrentVersion + " · 最新 " + result.LatestVersion
                : result.Error;
            if (result.Error is not null || !result.HasUpdate) return;
            var answer = MessageBox.Show(
                this,
                (string.IsNullOrWhiteSpace(result.Notes) ? "发现新版本。" : result.Notes) +
                "\n\n版本：" + result.LatestVersion +
                "\nZIP SHA-256：" + result.Sha256 +
                "\n\n将打开官方下载页；应用不会自动下载或安装。",
                "发现新版本 " + result.LatestVersion,
                MessageBoxButton.YesNo,
                MessageBoxImage.Information,
                MessageBoxResult.No);
            if (answer == MessageBoxResult.Yes
                && !UpdateChecker.OpenDownload(result.DownloadUrl))
                ActionStatus.Text = "无法打开下载页，请手动访问官方下载地址。";
        }
        catch (Exception ex)
        {
            ActionStatus.Text = "检查更新失败：" + ex.Message;
        }
    }
}
