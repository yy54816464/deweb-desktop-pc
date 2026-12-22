using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DeWebPcShellPoc;

/// <summary>
/// Reads the DeWEB container directly from the X Layer SiteRegistry.
/// Metadata is cross-checked by independent RPC operators; every returned file
/// is hashed against its on-chain sha256 before WebView2 sees it.
/// </summary>
internal sealed class TapeChainReader
{
    public const string MainPath = TrustKeys.MainPath;
    public const string Registry = TrustKeys.Registry;
    public const string Container = TrustKeys.Container;

    private const int RangeBytes = 96 * 1024;
    private const ulong MaxFileBytes = 350UL * 24_000UL;
    private const ulong MaxManifestPaths = 5_000;
    private static readonly TimeSpan MetadataTimeout = TimeSpan.FromSeconds(9);
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RangeCallTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(60);
    private static readonly string ChainCacheDir =
        AppPaths.DirPath("chain-cache");

    private static readonly RpcEndpoint[] Endpoints =
    {
        new("https://rpc.xlayer.tech", "okx"),
        new("https://xlayer.drpc.org", "drpc"),
        new("https://196.rpc.thirdweb.com", "thirdweb"),
        new("https://xlayerrpc.okx.com", "okx")
    };

    private readonly HttpClient http = new(new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        UseCookies = false
    })
    {
        Timeout = TimeSpan.FromSeconds(20)
    };

    private readonly SemaphoreSlim readGate = new(1, 1);
    private readonly Dictionary<string, (TapeFileResult File, DateTime At)> fileCache = new();
    private readonly Dictionary<string, ulong> updatedAtWatermark = LoadWatermarks();
    private TapeManifest? manifestCache;
    private DateTime manifestAtUtc;

    public TapeChainReader()
    {
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("DeWEB-PC-PoC", "0.1"));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    private static Dictionary<string, ulong> LoadWatermarks()
    {
        try
        {
            var file = AppPaths.FilePath("chain-watermark.json");
            if (!File.Exists(file)) return new(StringComparer.OrdinalIgnoreCase);
            var data = JsonSerializer.Deserialize<Dictionary<string, ulong>>(File.ReadAllText(file));
            return data is null
                ? new(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, ulong>(data, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void SaveWatermarks()
    {
        try
        {
            var file = AppPaths.FilePath("chain-watermark.json");
            var tmp = file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(updatedAtWatermark), new UTF8Encoding(false));
            File.Move(tmp, file, overwrite: true);
        }
        catch { }
    }

    private void EnforceWatermark(string path, Abi.FileInfo info)
    {
        if (info.UpdatedAt == 0) return;
        if (updatedAtWatermark.TryGetValue(path, out var seen) && info.UpdatedAt < seen)
            throw new InvalidDataException(
                $"chain rollback rejected for {path}: updatedAt {info.UpdatedAt} < {seen}");
    }

    private void UpdateWatermark(string path, Abi.FileInfo info)
    {
        if (info.UpdatedAt == 0) return;
        if (updatedAtWatermark.TryGetValue(path, out var seen) && info.UpdatedAt <= seen) return;
        updatedAtWatermark[path] = info.UpdatedAt;
        SaveWatermarks();
    }

    public async Task<TapeFileResult> ReadMainAsync(
        bool forceRefresh = false, CancellationToken ct = default)
    {
        var file = await ReadFileAsync(MainPath, forceRefresh, requirePinned: true, ct);
        if (file is null)
            throw new InvalidDataException("chain manifest has no index.html");
        return file;
    }

    public async Task<TapeManifest> ReadManifestAsync(
        bool forceRefresh = false, CancellationToken ct = default)
    {
        await readGate.WaitAsync(ct);
        try
        {
            return await GetManifestCoreAsync(forceRefresh, ct);
        }
        finally
        {
            readGate.Release();
        }
    }

    /// <summary>
    /// Resolve a URL path through the chain manifest, read its bytes, and verify
    /// the on-chain sha256. Returns null when the path is not in the container.
    /// </summary>
    public async Task<TapeFileResult?> ReadFileAsync(
        string requestedPath, bool forceRefresh = false,
        bool requirePinned = false, CancellationToken ct = default)
    {
        await readGate.WaitAsync(ct);
        try
        {
            var manifest = await GetManifestCoreAsync(forceRefresh, ct);
            var path = ResolvePath(requestedPath, manifest);
            if (path is null) return null;

            var pin = requirePinned || string.Equals(path, MainPath, StringComparison.Ordinal);
            var info = await QueryFileInfoConsensusAsync(path, ct);
            if (info.ChunkCount == 0)
                return null;
            ValidateInfo(info);
            EnforceWatermark(path, info);
            var cacheKey = path + "|" + info.Sha256.ToLowerInvariant();
            if (!forceRefresh
                && !IsMainRequest(path)
                && fileCache.TryGetValue(cacheKey, out var hit)
                && DateTime.UtcNow - hit.At < CacheTtl)
            {
                // Cached bytes were verified under this sha; safe to advance.
                UpdateWatermark(path, info);
                return hit.File;
            }
            if (!forceRefresh
                && IsMainRequest(requestedPath)
                && TryReadAnyMainCache(info.Sha256, out var currentCached))
            {
                // TryReadAnyMainCache re-hashes the file before returning.
                UpdateWatermark(path, info);
                return currentCached;
            }
            var bytes = await ReadAllBytesAsync(path, info.Size, ct);
            var actual = Sha256Hex(bytes);
            if ((ulong)bytes.Length != info.Size)
                throw new InvalidDataException(
                    $"{path}: on-chain size {info.Size} != decoded {bytes.Length}");
            if (!string.Equals(actual, info.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    $"{path}: on-chain sha256 {info.Sha256[..12]}… != decoded {actual[..12]}…");
            // Advance the rollback watermark only after the bytes are verified.
            UpdateWatermark(path, info);

            var result = new TapeFileResult(
                path, bytes, actual, info.Size, info.ChunkCount, info.ContentType);
            fileCache[cacheKey] = (result, DateTime.UtcNow);
            // The cache previously lived until a manual forceRefresh. Bound it
            // so a long-lived shell does not keep every visited asset forever.
            if (fileCache.Count > 256)
            {
                var cutoff = DateTime.UtcNow - CacheTtl;
                foreach (var stale in fileCache
                             .Where(kv => kv.Value.At < cutoff)
                             .Select(kv => kv.Key)
                             .ToList())
                    fileCache.Remove(stale);
                if (fileCache.Count > 256) fileCache.Clear();
            }
            if (pin && string.Equals(path, MainPath, StringComparison.Ordinal))
                TryWriteMainCache(actual, bytes);
            Log.Write($"chain: verified {path} {actual[..12]}… · " +
                      $"{bytes.Length} B · {info.ChunkCount} chunks · {info.ContentType}");
            return result;
        }
        finally
        {
            readGate.Release();
        }
    }

    private static bool IsMainRequest(string path)
    {
        var p = (path ?? "").Trim();
        return p.Length == 0
            || p == "/"
            || string.Equals(p, "index.html", StringComparison.OrdinalIgnoreCase)
            || string.Equals(p, "/index.html", StringComparison.OrdinalIgnoreCase);
    }

    private static string MainCacheFileFor(string hash) =>
        Path.Combine(ChainCacheDir, "index-" + hash.ToLowerInvariant() + ".html");

    private static bool TryReadAnyMainCache(string hash, out TapeFileResult? result)
    {
        result = null;
        try
        {
            if (hash.Length != 64 || !hash.All(Uri.IsHexDigit)) return false;
            var path = MainCacheFileFor(hash);
            if (!File.Exists(path)) return false;
            var bytes = File.ReadAllBytes(path);
            var actual = Sha256Hex(bytes);
            if (!string.Equals(actual, hash, StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(path); } catch { }
                Log.Write("chain: rejected tampered main cache");
                return false;
            }
            result = new TapeFileResult(
                MainPath, bytes, actual, (ulong)bytes.Length,
                (ulong)Math.Ceiling(bytes.Length / (double)RangeBytes), "text/html");
            Log.Write("chain: main cache hit · " + bytes.Length + " B");
            return true;
        }
        catch (Exception ex)
        {
            Log.Write("chain: main cache read failed: " + ex.Message);
            return false;
        }
    }

    private static void TryWriteMainCache(string hash, byte[] bytes)
    {
        try
        {
            Directory.CreateDirectory(ChainCacheDir);
            var dest = MainCacheFileFor(hash);
            var tmp = dest + "." + Environment.ProcessId + "." +
                      Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, dest, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Write("chain: main cache write failed: " + ex.Message);
        }
    }

    private async Task<TapeManifest> GetManifestCoreAsync(
        bool forceRefresh, CancellationToken ct)
    {
        if (!forceRefresh && manifestCache is { } cached
            && DateTime.UtcNow - manifestAtUtc < CacheTtl)
            return cached;

        if (forceRefresh)
            fileCache.Clear();

        var countCall = Abi.PathCountCall(Registry, Container);
        var fallbackCall = Abi.FallbackPathCall(Registry, Container);
        var pathsCall = Abi.PathsRangeCall(Registry, Container, 0, MaxManifestPaths);

        var countTask = CallConsensusAsync(countCall, ct);
        var fallbackTask = CallConsensusAsync(fallbackCall, ct);
        var pathsTask = CallConsensusAsync(pathsCall, ct);
        await Task.WhenAll(countTask, fallbackTask, pathsTask);

        var count = Abi.DecodeUInt(await countTask);
        if (count > MaxManifestPaths)
            throw new InvalidDataException("manifest has too many paths: " + count);
        var fallback = Abi.DecodeString(await fallbackTask);
        var paths = Abi.DecodeStringArray(await pathsTask);
        if ((ulong)paths.Count < count)
            throw new InvalidDataException(
                $"manifest paths truncated: got {paths.Count}, expected {count}");

        var manifest = new TapeManifest(fallback, paths);
        manifestCache = manifest;
        manifestAtUtc = DateTime.UtcNow;
        Log.Write($"chain: manifest {paths.Count} path(s), fallback=" +
                  (string.IsNullOrEmpty(fallback) ? "(none)" : fallback) +
                  " [" + string.Join(", ", paths.Take(8)) +
                  (paths.Count > 8 ? ", …" : "") + "]");
        return manifest;
    }

    private static string? ResolvePath(string requestedPath, TapeManifest manifest)
    {
        var path = NormalizePath(requestedPath);
        if (path is null) return null;
        if (manifest.Paths.Contains(path, StringComparer.Ordinal))
            return path;
        if (string.IsNullOrWhiteSpace(manifest.Fallback))
            return null;
        // Only an app route (extensionless or .html) may fall back to the
        // pinned document. A missing .js/.css/.png must stay a 404: serving
        // the HTML fallback made the 404 branch dead and hid missing assets.
        var ext = Path.GetExtension(path);
        if (ext.Length > 0
            && !ext.Equals(".html", StringComparison.OrdinalIgnoreCase)
            && !ext.Equals(".htm", StringComparison.OrdinalIgnoreCase))
            return null;
        return NormalizePath(manifest.Fallback);
    }

    private static string? NormalizePath(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return MainPath;
        var value = raw;
        var cut = value.IndexOfAny(new[] { '?', '#' });
        if (cut >= 0) value = value[..cut];
        try { value = Uri.UnescapeDataString(value); }
        catch { return null; }
        value = value.Replace('\\', '/').TrimStart('/');
        if (value.Length == 0) return MainPath;
        if (value.IndexOf('\0') >= 0) return null;

        var segments = value.Split('/');
        if (segments.Length == 0) return null;
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment == "." || segment == ".."
                || segment.Length > 1024)
                return null;
        }
        return string.Join('/', segments);
    }

    private async Task<Abi.FileInfo> QueryFileInfoConsensusAsync(
        string path, CancellationToken ct)
    {
        var hex = await CallConsensusAsync(
            Abi.FileInfoCall(Registry, Container, path), ct);
        return Abi.DecodeFileInfo(hex);
    }

    private async Task<string> CallConsensusAsync(string data, CancellationToken outerCt)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        timeout.CancelAfter(MetadataTimeout);

        var tasks = Endpoints
            .Select(e => QueryHexOneAsync(e, data, outerCt, timeout.Token))
            .ToList();
        // Return as soon as two independent operators agree. With four
        // endpoints this is at least half, so it cannot prefer a minority
        // group; the old code waited for every endpoint (up to 9 s) even
        // after the consensus threshold was already met.
        var results = new List<(RpcEndpoint Endpoint, string? Hex, string? Error)>();
        var operatorsByHex = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        string? early = null;
        while (tasks.Count > 0)
        {
            var done = await Task.WhenAny(tasks);
            tasks.Remove(done);
            var result = await done;
            results.Add(result);
            if (result.Hex is null) continue;
            var key = result.Hex.ToLowerInvariant();
            if (!operatorsByHex.TryGetValue(key, out var operators))
            {
                operators = new HashSet<string>(StringComparer.Ordinal);
                operatorsByHex[key] = operators;
            }
            operators.Add(result.Endpoint.Operator);
            if (operators.Count >= 2)
            {
                early = result.Hex;
                break;
            }
        }
        if (early is not null)
        {
            timeout.Cancel();
            try { await Task.WhenAll(tasks); }
            catch (OperationCanceledException) when (outerCt.IsCancellationRequested) { throw; }
            catch { }
            return early;
        }
        if (tasks.Count > 0)
        {
            var rest = await Task.WhenAll(tasks);
            results.AddRange(rest);
        }
        outerCt.ThrowIfCancellationRequested();

        var group = results
            .Where(r => r.Hex is not null)
            .GroupBy(r => r.Hex!.ToLowerInvariant())
            .Select(g => new
            {
                Hex = g.First().Hex!,
                Operators = g.Select(x => x.Endpoint.Operator)
                    .Distinct(StringComparer.Ordinal).Count(),
                Endpoints = g.Select(x => x.Endpoint.Url).ToArray()
            })
            .Where(g => g.Operators >= 2)
            .OrderByDescending(g => g.Operators)
            .ThenByDescending(g => g.Endpoints.Length)
            .FirstOrDefault();

        if (group is null)
        {
            var detail = string.Join("; ", results.Select(r =>
                r.Hex is null
                    ? $"{r.Endpoint.Url}: {r.Error}"
                    : $"{r.Endpoint.Url}: {r.Hex[..Math.Min(18, r.Hex.Length)]}…"));
            throw new InvalidOperationException(
                "链上信息 RPC 共识不足（需要 2 家独立运营方）：" + detail);
        }
        return group.Hex;
    }

    private async Task<(RpcEndpoint Endpoint, string? Hex, string? Error)> QueryHexOneAsync(
        RpcEndpoint endpoint, string data, CancellationToken outerCt, CancellationToken callCt)
    {
        try
        {
            return (endpoint, await CallAsync(endpoint, data, callCt), null);
        }
        catch (OperationCanceledException) when (outerCt.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (endpoint, null, ex.Message);
        }
    }

    private static void ValidateInfo(Abi.FileInfo info)
    {
        if (info.ChunkCount == 0)
            throw new InvalidDataException("fileInfo chunkCount is 0");
        if (info.Size == 0 || info.Size > MaxFileBytes)
            throw new InvalidDataException("fileInfo size out of range: " + info.Size);
        if (info.Sha256.Length != 64 || info.Sha256.Any(c => !Uri.IsHexDigit(c)))
            throw new InvalidDataException("fileInfo sha256 is not 32 bytes");
        // A future-dated updatedAt must not be able to advance (poison) the
        // rollback watermark; allow one hour of clock skew at most.
        var nowSec = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (info.UpdatedAt > nowSec + 3600UL)
            throw new InvalidDataException("fileInfo updatedAt is in the future: " + info.UpdatedAt);
    }

    private async Task<byte[]> ReadAllBytesAsync(
        string path, ulong size, CancellationToken ct)
    {
        var chunks = new List<(ulong Start, int Length)>();
        for (ulong offset = 0; offset < size; offset += RangeBytes)
        {
            var length = (int)Math.Min((ulong)RangeBytes, size - offset);
            chunks.Add((offset, length));
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ReadTimeout);
        using var gate = new SemaphoreSlim(3, 3);
        var jobs = chunks.Select(async chunk =>
        {
            await gate.WaitAsync(timeout.Token);
            try
            {
                return await ReadRangeWithFallbackAsync(
                    path, chunk.Start, chunk.Length, timeout.Token);
            }
            finally
            {
                gate.Release();
            }
        }).ToArray();

        var parts = await Task.WhenAll(jobs);
        var total = parts.Sum(p => p.Length);
        if ((ulong)total != size)
            throw new InvalidDataException($"decoded {total} B, expected {size} B");

        var bytes = new byte[total];
        var at = 0;
        foreach (var part in parts)
        {
            Buffer.BlockCopy(part, 0, bytes, at, part.Length);
            at += part.Length;
        }
        return bytes;
    }

    private async Task<byte[]> ReadRangeWithFallbackAsync(
        string path, ulong start, int length, CancellationToken ct)
    {
        Exception? last = null;
        foreach (var endpoint in Endpoints)
        {
            try
            {
                var data = Abi.ReadRangeCall(
                    Registry, Container, path, start, (ulong)length);
                using var callCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                callCts.CancelAfter(RangeCallTimeout);
                var hex = await CallAsync(endpoint, data, callCts.Token);
                var bytes = Abi.DecodeBytes(hex);
                if (bytes.Length != length)
                    throw new InvalidDataException(
                        $"readRange {path} {start}+{length} returned {bytes.Length} B");
                return bytes;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                last = ex;
            }
        }
        throw new InvalidOperationException(
            $"readRange {path} {start}+{length} failed on all RPCs: {last?.Message}", last);
    }

    private async Task<string> CallAsync(
        RpcEndpoint endpoint, string data, CancellationToken ct)
    {
        var request = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = Interlocked.Increment(ref requestId),
            method = "eth_call",
            @params = new object[] { new { to = Registry, data }, "latest" }
        });

        Exception? last = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var content = new StringContent(request, Encoding.UTF8, "application/json");
                using var response = await http.PostAsync(endpoint.Url, content, ct);
                if (response.Content.Headers.ContentLength is > 4L * 1024 * 1024)
                    throw new InvalidDataException("RPC response exceeds 4 MB");
                var body = await response.Content.ReadAsStringAsync(ct);
                if (!response.IsSuccessStatusCode)
                    throw new HttpRequestException(
                        $"HTTP {(int)response.StatusCode} from {endpoint.Url}");

                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (root.TryGetProperty("error", out var error))
                    throw new InvalidDataException(
                        "RPC error: " + (error.TryGetProperty("message", out var m)
                            ? m.GetString()
                            : error.ToString()));
                if (!root.TryGetProperty("result", out var result)
                    || result.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException("RPC result missing");
                var hex = result.GetString() ?? "";
                if (!hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || hex.Length <= 2)
                    throw new InvalidDataException("RPC returned empty result");
                return hex;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                last = ex;
                if (attempt == 0)
                    await Task.Delay(250, ct);
            }
        }
        throw new InvalidOperationException(endpoint.Url + ": " + last?.Message, last);
    }

    private static string Sha256Hex(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static int requestId;

    private sealed record RpcEndpoint(string Url, string Operator);
}

internal sealed record TapeManifest(string Fallback, IReadOnlyList<string> Paths);

internal sealed record TapeFileResult(
    string Path,
    byte[] Bytes,
    string Sha256,
    ulong ChainSize,
    ulong ChunkCount,
    string ContentType);
