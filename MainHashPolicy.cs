using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DeWebPcShellPoc;

/// <summary>
/// Signed allow-list for an updated on-chain main document. The policy is
/// signed over the raw payload bytes with a separate policy key. The compiled
/// hash remains a root only when no valid policy is available.
/// </summary>
internal static class MainHashPolicy
{
    private const string PolicyUrl = "https://download.dewebdesk.link/pc-main-policy.json";
    private const string AllowedHost = "download.dewebdesk.link";
    private const string Domain = "DeWEB-PC-MAIN-POLICY/v1\n";
    private const int MaxOuterBytes = 64 * 1024;
    private const int MaxPayloadBytes = 16 * 1024;
    private const int MaxPrevious = 4;
    private const int MaxRevoked = 64;
    private const long MaxPolicySeconds = 90L * 24 * 3600;
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false
    })
    {
        Timeout = TimeSpan.FromSeconds(8)
    };
    private static readonly SemaphoreSlim RefreshGate = new(1, 1);
    private static readonly object Gate = new();
    private static Policy? snapshot;
    private static DateTimeOffset snapshotAt;
    private static long floorSerial;

    public static async Task PrefetchAsync(CancellationToken ct = default)
    {
        try { await GetPolicyAsync(ct, refreshRemote: true); } catch { }
    }

    /// <summary>True only for a valid, current, signed policy snapshot.</summary>
    internal static bool HasCachedPolicy()
    {
        var policy = LoadCachedPolicy();
        return policy is not null && policy.IsCurrent(DateTimeOffset.UtcNow);
    }

    /// <summary>Offline cache candidates from a valid, signed policy snapshot.</summary>
    internal static HashSet<string> CachedAcceptedHashes()
    {
        var policy = LoadCachedPolicy();
        var now = DateTimeOffset.UtcNow;
        if (policy is null || !policy.IsCurrent(now))
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return new HashSet<string>(policy.Accepted, StringComparer.OrdinalIgnoreCase);
    }

    public static async Task<bool> IsAllowedAsync(
        string actualHash, CancellationToken ct = default)
    {
        if (!IsHex64(actualHash)) return false;

        // The compiled root is accepted without network only while no policy
        // snapshot exists. Once a policy exists it is authoritative, including
        // the right to revoke the root.
        var cached = LoadCachedPolicy();
        if (string.Equals(actualHash, TrustKeys.ExpectedSha256,
                StringComparison.OrdinalIgnoreCase))
        {
            if (cached is null)
            {
                _ = PrefetchAsync();
                return true;
            }
            // Do not block the root page on a policy network refresh; the
            // startup prefetch persists any newer/revoking policy. An expired
            // cached policy is not authority.
            _ = PrefetchAsync();
            return cached.IsCurrent(DateTimeOffset.UtcNow)
                   && cached.Accepts(actualHash);
        }

        var policy = await GetPolicyAsync(ct, refreshRemote: true);
        if (policy is null)
            return false;
        return policy.Accepts(actualHash);
    }

    private static async Task<Policy?> GetPolicyAsync(
        CancellationToken ct, bool refreshRemote = false)
    {
        await RefreshGate.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
            lock (Gate)
            {
                if (!refreshRemote && snapshot is not null
                    && now - snapshotAt < TimeSpan.FromMinutes(5))
                    return snapshot;
            }

            var cached = LoadCachedPolicy();
            if (!refreshRemote && cached is not null && cached.IsCurrent(now))
            {
                lock (Gate)
                {
                    snapshot = cached;
                    snapshotAt = now;
                }
                return cached;
            }

            Policy? remote = null;
            try { remote = await FetchRemoteAsync(ct); } catch { }
            var floor = LoadFloor();
            if (remote is not null && remote.Serial < floor) remote = null;
            var best = BestPolicy(cached, remote);
            if (best is not null && best.Serial < floor) best = null;
            if (best is not null)
            {
                if (best.IsCurrent(now))
                {
                    SavePolicy(best);
                    lock (Gate)
                    {
                        snapshot = best;
                        snapshotAt = now;
                    }
                    return best;
                }
            }
            if (cached is not null && cached.IsCurrent(now))
            {
                lock (Gate)
                {
                    snapshot = cached;
                    snapshotAt = now;
                }
                return cached;
            }
            return null;
        }
        finally
        {
            RefreshGate.Release();
        }
    }

    private static Policy? BestPolicy(Policy? cached, Policy? remote)
    {
        if (cached is null) return remote;
        if (remote is null) return cached;
        return remote.Serial >= cached.Serial ? remote : cached;
    }

    private static async Task<Policy?> FetchRemoteAsync(CancellationToken ct)
    {
        using var response = await Http.GetAsync(
            PolicyUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) return null;
        if (response.Content.Headers.ContentLength is > MaxOuterBytes) return null;
        string raw;
        await using (var stream = await response.Content.ReadAsStreamAsync(ct))
        using (var buffer = new MemoryStream())
        {
            var chunk = new byte[8192];
            while (true)
            {
                var read = await stream.ReadAsync(chunk, ct);
                if (read == 0) break;
                if (buffer.Length + read > MaxOuterBytes) return null;
                buffer.Write(chunk, 0, read);
            }
            raw = Encoding.UTF8.GetString(buffer.ToArray());
        }
        return TryParse(raw, out var policy) ? policy : null;
    }

    private static Policy? LoadCachedPolicy()
    {
        try
        {
            var path = AppPaths.FilePath("main-policy.json");
            if (!File.Exists(path)) return null;
            if (new FileInfo(path).Length > MaxOuterBytes) return null;
            var raw = File.ReadAllText(path);
            if (!TryParse(raw, out var policy)) return null;
            var floor = LoadFloor();
            if (policy.Serial < floor) return null;
            return policy;
        }
        catch
        {
            return null;
        }
    }

    private static long LoadFloor()
    {
        try
        {
            var path = AppPaths.FilePath("main-policy-floor.json");
            if (!File.Exists(path)) return 0;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.TryGetProperty("serial", out var s)
                   && s.TryGetInt64(out var v) ? v : 0;
        }
        catch
        {
            return 0;
        }
    }

    private static void SavePolicy(Policy policy)
    {
        try
        {
            AppPaths.Ensure();
            lock (Gate)
            {
                floorSerial = Math.Max(floorSerial, LoadFloor());
                if (policy.Serial < floorSerial) return;
                floorSerial = policy.Serial;
                var floorPath = AppPaths.FilePath("main-policy-floor.json");
                var floorTmp = floorPath + ".tmp";
                File.WriteAllText(floorTmp,
                    JsonSerializer.Serialize(new { serial = policy.Serial }),
                    new UTF8Encoding(false));
                File.Move(floorTmp, floorPath, overwrite: true);
            }
            var path = AppPaths.FilePath("main-policy.json");
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, policy.RawOuter, new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
        }
        catch { }
    }

    internal static bool VerifyPolicyForTest(string rawOuter) =>
        TryParse(rawOuter, out _);

    private static bool TryParse(string rawOuter, out Policy policy)
    {
        policy = null!;
        try
        {
            if (rawOuter.Length > MaxOuterBytes) return false;
            using var outer = JsonDocument.Parse(rawOuter);
            var root = outer.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("payload", out var payloadEl)
                || payloadEl.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("signature", out var sigEl)
                || sigEl.ValueKind != JsonValueKind.String)
                return false;
            foreach (var prop in root.EnumerateObject())
                if (prop.Name is not ("payload" or "signature")) return false;

            var payloadBytes = Convert.FromBase64String(payloadEl.GetString() ?? "");
            if (payloadBytes.Length == 0 || payloadBytes.Length > MaxPayloadBytes)
                return false;
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(
                Convert.FromBase64String(TrustKeys.PolicyPublicKeyBase64), out _);
            if (!ecdsa.VerifyData(
                    Combine(Domain, payloadBytes),
                    Convert.FromBase64String(sigEl.GetString() ?? ""),
                    HashAlgorithmName.SHA256,
                    DSASignatureFormat.Rfc3279DerSequence))
                return false;

            using var doc = JsonDocument.Parse(payloadBytes);
            var p = doc.RootElement;
            if (p.ValueKind != JsonValueKind.Object) return false;
            var allowedNames = new HashSet<string>(StringComparer.Ordinal)
            {
                "schema", "keyId", "product", "channel", "chainId",
                "registry", "container", "path", "serial", "issuedAt",
                "notAfter", "current", "previous", "revoked", "notes"
            };
            foreach (var prop in p.EnumerateObject())
                if (!allowedNames.Contains(prop.Name)) return false;

            var schema = p.TryGetProperty("schema", out var sc) && sc.TryGetInt32(out var sv) ? sv : 0;
            var keyId = p.TryGetProperty("keyId", out var ki) ? ki.GetString() ?? "" : "";
            var product = p.TryGetProperty("product", out var pr) ? pr.GetString() ?? "" : "";
            var channel = p.TryGetProperty("channel", out var ch) ? ch.GetString() ?? "" : "";
            var chainId = p.TryGetProperty("chainId", out var ci) && ci.TryGetInt64(out var cv) ? cv : 0;
            var registry = p.TryGetProperty("registry", out var rg) ? rg.GetString() ?? "" : "";
            var container = p.TryGetProperty("container", out var co) ? co.GetString() ?? "" : "";
            var path = p.TryGetProperty("path", out var pa) ? pa.GetString() ?? "" : "";
            var serial = p.TryGetProperty("serial", out var se) && se.TryGetInt64(out var sv2) ? sv2 : 0;
            var issued = p.TryGetProperty("issuedAt", out var iss) && iss.TryGetInt64(out var iv) ? iv : 0;
            var notAfter = p.TryGetProperty("notAfter", out var na) && na.TryGetInt64(out var nv) ? nv : 0;
            var current = (p.TryGetProperty("current", out var cu) ? cu.GetString() ?? "" : "").ToLowerInvariant();
            var notes = p.TryGetProperty("notes", out var no) ? no.GetString() ?? "" : "";
            if (schema != 1
                || !string.Equals(keyId, TrustKeys.PolicyKeyId, StringComparison.Ordinal)
                || !string.Equals(product, "deweb-pc", StringComparison.Ordinal)
                || !string.Equals(channel, "release", StringComparison.Ordinal)
                || chainId != 196
                || !string.Equals(registry, TrustKeys.Registry, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(container, TrustKeys.Container, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(path, TrustKeys.MainPath, StringComparison.Ordinal)
                || serial < 1
                || issued < 1 || notAfter <= issued
                || notAfter - issued > MaxPolicySeconds
                || notes.Length > 2000
                || !IsHex64(current))
                return false;

            var previous = ReadHashes(p, "previous", MaxPrevious);
            var revoked = ReadHashes(p, "revoked", MaxRevoked);
            if (previous is null || revoked is null) return false;
            var accepted = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { current };
            foreach (var h in previous) accepted.Add(h);
            if (revoked.Contains(current) || previous.Any(revoked.Contains))
                return false;
            if (accepted.Count == 0) return false;

            policy = new Policy(
                serial, issued, notAfter, current, previous, revoked,
                accepted, rawOuter);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static HashSet<string>? ReadHashes(JsonElement root, string name, int max)
    {
        if (!root.TryGetProperty(name, out var el)
            || el.ValueKind != JsonValueKind.Array)
            return null;
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in el.EnumerateArray())
        {
            var hash = (item.GetString() ?? "").ToLowerInvariant();
            if (!IsHex64(hash) || !set.Add(hash) || set.Count > max)
                return null;
        }
        return set;
    }

    private static byte[] Combine(string domain, byte[] payload)
    {
        var a = Encoding.UTF8.GetBytes(domain);
        var all = new byte[a.Length + payload.Length];
        Buffer.BlockCopy(a, 0, all, 0, a.Length);
        Buffer.BlockCopy(payload, 0, all, a.Length, payload.Length);
        return all;
    }

    private static bool IsHex64(string value) =>
        value.Length == 64 && value.All(Uri.IsHexDigit);

    private sealed record Policy(
        long Serial, long IssuedAt, long NotAfter,
        string Current, HashSet<string> Previous, HashSet<string> Revoked,
        HashSet<string> Accepted, string RawOuter)
    {
        public bool IsCurrent(DateTimeOffset now)
        {
            var unix = now.ToUnixTimeSeconds();
            return IssuedAt <= unix + 300 && NotAfter > unix;
        }

        public bool Accepts(string hash) =>
            Accepted.Contains(hash) && !Revoked.Contains(hash);
    }
}
