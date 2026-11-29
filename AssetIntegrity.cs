using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DeWebPcShellPoc;

/// <summary>
/// Release-only integrity check for Assets. The manifest is signed with the
/// same offline key as the update manifest; this catches accidental or
/// asset-only tampering. It is not a boundary against same-user malware that
/// can replace the executable and this verifier.
/// </summary>
internal static class AssetIntegrity
{
    private const string PublicKeyBase64 = TrustKeys.UpdatePublicKeyBase64;
    private const int MaxManifestBytes = 128 * 1024;

    public static void VerifyOrThrow()
    {
        var assetsDir = Path.Combine(AppContext.BaseDirectory, "Assets");
        var manifestPath = Path.Combine(assetsDir, "asset-manifest.json");
        if (!File.Exists(manifestPath))
            throw new InvalidOperationException("Assets integrity manifest missing");
        if (new FileInfo(manifestPath).Length > MaxManifestBytes)
            throw new InvalidOperationException("Assets integrity manifest too large");

        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var root = doc.RootElement;
        if (!root.TryGetProperty("files", out var filesEl)
            || filesEl.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("signature", out var sigEl)
            || sigEl.ValueKind != JsonValueKind.String)
            throw new InvalidOperationException("Assets integrity manifest malformed");

        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var prop in filesEl.EnumerateObject())
        {
            var hash = prop.Value.GetString() ?? "";
            if (!prop.Name.StartsWith("Assets/", StringComparison.Ordinal)
                || hash.Length != 64
                || !hash.All(Uri.IsHexDigit))
                throw new InvalidOperationException("Assets integrity entry malformed");
            files[prop.Name] = hash.ToLowerInvariant();
        }
        if (!VerifySignature(files, sigEl.GetString() ?? ""))
            throw new InvalidOperationException("Assets integrity signature invalid");

        foreach (var (key, expected) in files)
        {
            var relative = key["Assets/".Length..];
            if (relative.Length == 0
                || relative.Contains("..", StringComparison.Ordinal)
                || Path.IsPathRooted(relative))
                throw new InvalidOperationException("Assets path escape");
            var path = Path.Combine(assetsDir, relative.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path))
                throw new InvalidOperationException("Asset missing: " + key);
            var actual = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Asset hash mismatch: " + key);
        }

        var expectedKeys = new HashSet<string>(files.Keys, StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(assetsDir, "*", SearchOption.AllDirectories))
        {
            var relative = path[assetsDir.Length..].TrimStart(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Replace(Path.DirectorySeparatorChar, '/');
            var key = "Assets/" + relative;
            if (string.Equals(key, "Assets/asset-manifest.json", StringComparison.Ordinal))
                continue;
            if (!expectedKeys.Contains(key))
                throw new InvalidOperationException("Unexpected asset: " + key);
        }
    }

    private static bool VerifySignature(
        SortedDictionary<string, string> files, string signature)
    {
        try
        {
            var sb = new StringBuilder("v1\n");
            foreach (var (key, hash) in files)
                sb.Append(key).Append('=').Append(hash).Append('\n');
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(
                Convert.FromBase64String(PublicKeyBase64), out _);
            return ecdsa.VerifyData(
                Encoding.UTF8.GetBytes(sb.ToString()),
                Convert.FromBase64String(signature),
                HashAlgorithmName.SHA256,
                DSASignatureFormat.Rfc3279DerSequence);
        }
        catch
        {
            return false;
        }
    }
}
