using System.IO;
using System.Text;
using System.Text.Json;

namespace DeWebPcShellPoc;

internal static class LegalConsentStore
{
    public const string Version = "2026-11-18-v1";
    private static readonly string FilePath =
        AppPaths.FilePath("legal-consent.json");

    public static bool IsAccepted()
    {
        try
        {
            if (!File.Exists(FilePath)) return false;
            if (new FileInfo(FilePath).Length > 8 * 1024) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(FilePath));
            return doc.RootElement.TryGetProperty("version", out var v)
                   && string.Equals(v.GetString(), Version, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    public static bool Accept()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var json = JsonSerializer.Serialize(new
            {
                version = Version,
                acceptedAt = DateTimeOffset.UtcNow.ToString("O")
            });
            File.WriteAllText(FilePath, json, new UTF8Encoding(false));
            return true;
        }
        catch
        {
            return false;
        }
    }
}
