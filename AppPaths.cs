using System.IO;

namespace DeWebPcShellPoc;

/// <summary>User-writable runtime data lives outside the install directory.</summary>
internal static class AppPaths
{
    public static string Root { get; } = ResolveRoot();

    public static string FilePath(string name) => Path.Combine(Root, name);

    public static string DirPath(string name) => Path.Combine(Root, name);

    public static void Ensure()
    {
        try { Directory.CreateDirectory(Root); } catch { }
    }

    private static string ResolveRoot()
    {
        var local = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrEmpty(local)
            ? AppContext.BaseDirectory
            : Path.Combine(local, "DeWEB");
    }

    /// <summary>One-time move from the old portable layout into LocalAppData.</summary>
    public static void MigrateLegacyData()
    {
        Ensure();
        var baseDir = AppContext.BaseDirectory;
        if (string.Equals(
                Path.GetFullPath(baseDir).TrimEnd('\\'),
                Path.GetFullPath(Root).TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase))
            return;

        foreach (var name in new[]
                 {
                     "webview2-data", "webview2-sites-profiles",
                     "webview2-wallet", "chain-cache"
                 })
        {
            TryMoveDirectory(Path.Combine(baseDir, name), DirPath(name));
        }
        foreach (var name in new[]
                 {
                     "site-sessions.json", "site-window-state.json",
                     "profile-settings.json", "poc.log", "poc.log.1",
                     "wallet-reset-pending", "legal-consent.json"
                 })
        {
            TryMoveFile(Path.Combine(baseDir, name), FilePath(name));
        }
    }

    /// <summary>Only removes known runtime data; never program/assets.</summary>
    public static void CleanupAllData()
    {
        try
        {
            var full = Path.GetFullPath(Root).TrimEnd('\\');
            if (!full.EndsWith(
                    Path.Combine("AppData", "Local", "DeWEB"),
                    StringComparison.OrdinalIgnoreCase))
                return;
            if (Directory.Exists(full))
                DeleteDirectoryWithRetry(full);
        }
        catch { }

        var baseDir = AppContext.BaseDirectory;
        foreach (var name in new[]
                 {
                     "webview2-data", "webview2-sites-profiles",
                     "webview2-wallet", "chain-cache"
                 })
        {
            try
            {
                var path = Path.Combine(baseDir, name);
                if (Directory.Exists(path)) DeleteDirectoryWithRetry(path);
            }
            catch { }
        }
        foreach (var name in new[]
                 {
                     "site-sessions.json", "site-sessions.json.tmp",
                     "site-window-state.json", "site-window-state.json.tmp",
                     "profile-settings.json", "profile-settings.json.tmp",
                     "poc.log", "poc.log.1", "wallet-reset-pending",
                     "legal-consent.json"
                 })
        {
            try
            {
                var path = Path.Combine(baseDir, name);
                if (File.Exists(path)) File.Delete(path);
            }
            catch { }
        }
    }

    private static void DeleteDirectoryWithRetry(string path)
    {
        for (var i = 0; i < 12; i++)
        {
            try
            {
                if (!Directory.Exists(path)) return;
                Directory.Delete(path, recursive: true);
            }
            catch { }
            Thread.Sleep(250);
        }
    }

    private static void TryMoveDirectory(string from, string to)
    {
        try
        {
            if (!Directory.Exists(from) || Directory.Exists(to)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            Directory.Move(from, to);
        }
        catch { }
    }

    private static void TryMoveFile(string from, string to)
    {
        try
        {
            if (!File.Exists(from) || File.Exists(to)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Move(from, to);
        }
        catch { }
    }
}
