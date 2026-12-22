using System.IO;
using System.Text;
using System.Text.Json;

namespace DeWebPcShellPoc;

/// <summary>Persisted, low-risk UI setting for site WebView2 profiles.</summary>
internal static class ProfileSettings
{
    private static readonly object Gate = new();
    private static readonly string FilePath = AppPaths.FilePath("profile-settings.json");
    private static bool sharedHost;
    private static bool allowOfflineSiteSession;

    static ProfileSettings()
    {
        Load();
    }

    public static bool SharedHostProfile
    {
        get { lock (Gate) return sharedHost; }
    }

    public static bool AllowOfflineSiteSession
    {
        get { lock (Gate) return allowOfflineSiteSession; }
    }

    public static bool SetSharedHostProfile(bool value)
    {
        lock (Gate)
        {
            sharedHost = value;
            return Save();
        }
    }

    public static bool SetAllowOfflineSiteSession(bool value)
    {
        lock (Gate)
        {
            allowOfflineSiteSession = value;
            return Save();
        }
    }

    private static bool Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(new
            {
                sharedHost,
                allowOfflineSiteSession
            });
            var tmp = FilePath + ".tmp";
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, FilePath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            Log.Write("settings: profile mode save failed: " + ex.Message);
            return false;
        }
    }

    private static void Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return;
            if (new FileInfo(FilePath).Length > 64 * 1024) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(FilePath));
            var root = doc.RootElement;
            sharedHost = root.TryGetProperty("sharedHost", out var v)
                         && v.ValueKind == JsonValueKind.True;
            allowOfflineSiteSession =
                root.TryGetProperty("allowOfflineSiteSession", out var o)
                && o.ValueKind == JsonValueKind.True;
        }
        catch
        {
            sharedHost = false;
            allowOfflineSiteSession = false;
        }
    }
}
