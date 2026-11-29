using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DeWebPcShellPoc;

internal sealed record UpdateCheckResult(
    bool HasUpdate, string CurrentVersion, string LatestVersion,
    string Notes, string DownloadUrl, string Sha256, string? Error);

internal static class UpdateChecker
{
    // Public half of the PC update signing key.
    private const string PublicKeyBase64 = TrustKeys.UpdatePublicKeyBase64;
    private const string ManifestUrl = "https://download.dewebdesk.link/pc-latest.json";
    private const string AllowedHost = "download.dewebdesk.link";
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false
    })
    {
        Timeout = TimeSpan.FromSeconds(10)
    };

    public static string CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);
            return v.Revision > 0 ? v.ToString() : v.ToString(3);
        }
    }

    public static async Task<UpdateCheckResult> CheckAsync()
    {
        try
        {
            using var response = await Http.GetAsync(
                ManifestUrl, HttpCompletionOption.ResponseHeadersRead);
            if (!response.IsSuccessStatusCode)
                return Fail("更新清单 HTTP " + (int)response.StatusCode);
            if (response.Content.Headers.ContentLength is > 64 * 1024)
                return Fail("更新清单过大");
            string raw;
            await using (var stream = await response.Content.ReadAsStreamAsync())
            using (var buffer = new MemoryStream())
            {
                var chunk = new byte[8192];
                while (true)
                {
                    var read = await stream.ReadAsync(chunk);
                    if (read == 0) break;
                    if (buffer.Length + read > 64 * 1024)
                        return Fail("更新清单过大");
                    buffer.Write(chunk, 0, read);
                }
                raw = Encoding.UTF8.GetString(buffer.ToArray());
            }
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            var version = root.TryGetProperty("version", out var v) ? v.GetString() ?? "" : "";
            var url = root.TryGetProperty("downloadUrl", out var u) ? u.GetString() ?? "" : "";
            var sha = (root.TryGetProperty("sha256", out var s) ? s.GetString() ?? "" : "").ToLowerInvariant();
            var notes = root.TryGetProperty("notes", out var n) ? n.GetString() ?? "" : "";
            var sig = root.TryGetProperty("signature", out var g) ? g.GetString() ?? "" : "";

            if (version.Length == 0 || url.Length == 0 || !sha.All(Uri.IsHexDigit) || sha.Length != 64)
                return Fail("更新清单字段不完整");
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
                || !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(uri.Host, AllowedHost, StringComparison.OrdinalIgnoreCase))
                return Fail("更新下载地址不在允许范围");
            if (!VerifySignature(version, url, sha, notes, sig))
                return Fail("更新清单签名无效，已拒绝");

            var current = CurrentVersion;
            var hasUpdate = IsNewer(version, current);
            return new UpdateCheckResult(hasUpdate, current, version, notes, url, sha, null);
        }
        catch (Exception ex)
        {
            return Fail("检查更新失败：" + ex.Message);
        }
    }

    public static bool OpenDownload(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Host, AllowedHost, StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            Log.Write("update: open download failed: " + ex.Message);
            return false;
        }
    }

    private static bool VerifySignature(
        string version, string url, string sha, string notes, string signature)
    {
        try
        {
            var canonical = version + "\n" + url + "\n" + sha + "\n" + notes;
            var pub = Convert.FromBase64String(PublicKeyBase64);
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(pub, out _);
            return ecdsa.VerifyData(
                Encoding.UTF8.GetBytes(canonical),
                Convert.FromBase64String(signature),
                HashAlgorithmName.SHA256,
                DSASignatureFormat.Rfc3279DerSequence);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsNewer(string latest, string current)
    {
        return Version.TryParse(latest.TrimStart('v', 'V'), out var a)
               && Version.TryParse(current.TrimStart('v', 'V'), out var b)
               && a > b;
    }

    private static UpdateCheckResult Fail(string error) =>
        new(false, CurrentVersion, "", "", "", "", error);
}
