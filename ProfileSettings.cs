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
    private static bool strictMainHash;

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

    /// <summary>false = follow the current on-chain main hash (Android mode).</summary>
    public static bool StrictMainHash
    {
        get { lock (Gate) return strictMainHash; }
    }

    public static void SetSharedHostProfile(bool value)
    {
        lock (Gate)
        {
            sharedHost = value;
            Save();
        }
    }

    public static void SetAllowOfflineSiteSession(bool value)
    {
        lock (Gate)
        {
            allowOfflineSiteSession = value;
            Save();
        }
    }

    public static void SetStrictMainHash(bool value)
    {
        lock (Gate)
        {
            strictMainHash = value;
            Save();
        }
    }

    private static void Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(new
            {
                sharedHost,
                allowOfflineSiteSession,
                strictMainHash
            });
            var tmp = FilePath + ".tmp";
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Write("settings: profile mode save failed: " + ex.Message);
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
            strictMainHash =
                root.TryGetProperty("strictMainHash", out var sm)
                && sm.ValueKind == JsonValueKind.True;
        }
        catch
        {
            sharedHost = false;
            allowOfflineSiteSession = false;
            strictMainHash = false;
        }
    }
}
