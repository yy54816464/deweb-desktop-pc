using System.Windows;

namespace DeWebPcShellPoc;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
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
            AppPaths.CleanupAllData();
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
        if (ProfileSettings.StrictMainHash)
            _ = MainHashPolicy.PrefetchAsync();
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
    }
}
