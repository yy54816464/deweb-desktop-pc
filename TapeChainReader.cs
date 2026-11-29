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
    public const string ExpectedSha256 = TrustKeys.ExpectedSha256;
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
    private TapeManifest? manifestCache;
    private DateTime manifestAtUtc;

    public TapeChainReader()
    {
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("DeWEB-PC-PoC", "0.1"));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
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
        // Strict mode may preload a compiled/policy-approved hash before the
        // chain query. Android-aligned default mode always resolves the current
        // on-chain fileInfo first so an old cache cannot hide an update.
        if (!forceRefresh && ProfileSettings.StrictMainHash
            && IsMainRequest(requestedPath)
            && TryReadMainCache(out var cachedMain))
            return cachedMain;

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
            var cacheKey = path + "|" + info.Sha256.ToLowerInvariant();
            if (!forceRefresh
                && !IsMainRequest(path)
                && fileCache.TryGetValue(cacheKey, out var hit)
                && DateTime.UtcNow - hit.At < CacheTtl)
                return hit.File;
            if (!forceRefresh && !ProfileSettings.StrictMainHash
                && IsMainRequest(requestedPath)
                && TryReadAnyMainCache(info.Sha256, out var currentCached))
                return currentCached;
            var bytes = await ReadAllBytesAsync(path, info.Size, ct);
            var actual = Sha256Hex(bytes);
            if ((ulong)bytes.Length != info.Size)
                throw new InvalidDataException(
                    $"{path}: on-chain size {info.Size} != decoded {bytes.Length}");
            if (!string.Equals(actual, info.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    $"{path}: on-chain sha256 {info.Sha256[..12]}… != decoded {actual[..12]}…");
            if (pin && !string.Equals(actual, ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                if (ProfileSettings.StrictMainHash)
                {
                    var isMain = string.Equals(path, MainPath, StringComparison.Ordinal);
                    if (!isMain || !await MainHashPolicy.IsAllowedAsync(actual, ct))
                        throw new InvalidDataException(
                            "chain sha256 does not match the shell's pinned main hash or signed policy");
                    Log.Write("chain: main hash accepted by signed policy " + actual[..12] + "…");
                }
                else
                {
                    // Android-aligned mode: the current chain fileInfo hash is
                    // the source of truth after the 2-operator RPC consensus
                    // and the on-chain byte/hash check above.
                    Log.Write("chain: following current main hash " + actual[..12] + "…");
                }
            }

            var result = new TapeFileResult(
                path, bytes, actual, info.Size, info.ChunkCount, info.ContentType);
            fileCache[cacheKey] = (result, DateTime.UtcNow);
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

    private static bool TryReadMainCache(out TapeFileResult? result)
    {
        result = null;
        var accepted = MainHashPolicy.CachedAcceptedHashes();
        var candidates = new List<string>();
        if (MainHashPolicy.HasCachedPolicy())
        {
            if (accepted.Contains(ExpectedSha256)) candidates.Add(ExpectedSha256);
        }
        else
        {
            candidates.Add(ExpectedSha256);
        }
        foreach (var hash in accepted)
            if (!candidates.Contains(hash, StringComparer.OrdinalIgnoreCase))
                candidates.Add(hash);
        foreach (var expected in candidates.Take(8))
        {
            try
            {
                var path = MainCacheFileFor(expected);
                if (!File.Exists(path)) continue;
                var bytes = File.ReadAllBytes(path);
                var hash = Sha256Hex(bytes);
                if (!string.Equals(hash, expected, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(path); } catch { }
                    Log.Write("chain: rejected tampered main cache");
                    continue;
                }
                result = new TapeFileResult(
                    MainPath, bytes, hash, (ulong)bytes.Length,
                    (ulong)Math.Ceiling(bytes.Length / (double)RangeBytes), "text/html");
                Log.Write("chain: main cache hit · " + bytes.Length + " B");
                return true;
            }
            catch (Exception ex)
            {
                Log.Write("chain: main cache read failed: " + ex.Message);
            }
        }
        return false;
    }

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
            .ToArray();
        var results = await Task.WhenAll(tasks);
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
