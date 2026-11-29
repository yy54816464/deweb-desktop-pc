using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;

namespace DeWebPcShellPoc;

/// <summary>
/// Minimal ABI codec for the handful of registry calls the shell needs.
/// Every offset and length from an RPC response is treated as untrusted input.
/// </summary>
internal static class Abi
{
    private const int MaxDynamicBytes = 16 * 1024 * 1024;

    public static string FileInfoCall(string registryAddress, string container, string path) =>
        "0x6c609107" + EncodeArgs(
            WordAddress(container),
            WordUInt(0x40),
            EncodeStringTail(path));

    public static string ReadRangeCall(
        string registryAddress, string container, string path, ulong start, ulong length) =>
        "0x15a4cae2" + EncodeArgs(
            WordAddress(container),
            WordUInt(0x80),
            WordUInt(start),
            WordUInt(length),
            EncodeStringTail(path));

    public static string ReadCall(string registryAddress, string container, string path) =>
        "0xccaa7afb" + EncodeArgs(
            WordAddress(container),
            WordUInt(0x40),
            EncodeStringTail(path));

    public static string PathCountCall(string registryAddress, string container) =>
        "0xb554782b" + WordAddress(container);

    public static string PathsRangeCall(
        string registryAddress, string container, ulong start, ulong count) =>
        "0xb056072c" + EncodeArgs(
            WordAddress(container),
            WordUInt(start),
            WordUInt(count));

    public static string FallbackPathCall(string registryAddress, string container) =>
        "0xa76c7713" + WordAddress(container);

    public static ulong DecodeUInt(string hex)
    {
        var data = HexToBytes(hex);
        RequireWords(data, 1);
        return ReadUInt64(data, 0, "uint");
    }

    public static string DecodeString(string hex)
    {
        var data = HexToBytes(hex);
        RequireWords(data, 1);
        return ReadStringAt(data, ReadOffset(data, 0, "string offset"));
    }

    public static IReadOnlyList<string> DecodeStringArray(string hex)
    {
        var data = HexToBytes(hex);
        RequireWords(data, 1);
        var arrayStart = ReadOffset(data, 0, "array offset");
        if (arrayStart < 0 || arrayStart + 32L > data.Length)
            throw new InvalidDataException("array offset out of bounds");
        var count = ReadLength(data, arrayStart, "array length");
        if (count > 100_000)
            throw new InvalidDataException("array too long");
        if (arrayStart + 32L + (long)count * 32 > data.Length)
            throw new InvalidDataException("array offsets out of bounds");

        var elementBase = arrayStart + 32;
        var result = new List<string>(count);
        for (var i = 0; i < count; i++)
        {
            var relative = ReadOffset(data, (elementBase + i * 32) / 32, "array element offset");
            var position = elementBase + relative;
            result.Add(ReadStringAt(data, position));
        }
        return result;
    }

    public static FileInfo DecodeFileInfo(string hex)
    {
        var data = HexToBytes(hex);
        RequireWords(data, 5);
        var size = ReadUInt64(data, 0, "file size");
        var contentType = ReadStringAt(data, ReadOffset(data, 1, "content type offset"));
        var sha = Convert.ToHexString(data.AsSpan(64, 32)).ToLowerInvariant();
        var updatedAt = ReadUInt64(data, 3, "updatedAt");
        var chunkCount = ReadUInt64(data, 4, "chunkCount");
        return new FileInfo(size, contentType, sha, updatedAt, chunkCount);
    }

    public static byte[] DecodeBytes(string hex)
    {
        var data = HexToBytes(hex);
        RequireWords(data, 1);
        var offset = ReadOffset(data, 0, "bytes offset");
        var length = ReadLength(data, offset, "bytes length");
        if (length > MaxDynamicBytes)
            throw new InvalidDataException("ABI bytes too large: " + length);
        if (offset + 32L + length > data.Length)
            throw new InvalidDataException("ABI bytes out of bounds");
        return data.AsSpan(offset + 32, length).ToArray();
    }

    public static string WordUInt(ulong value) =>
        value.ToString("x64", CultureInfo.InvariantCulture);

    public static string WordAddress(string address)
    {
        var h = address.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? address[2..]
            : address;
        if (h.Length != 40 || !IsHex(h))
            throw new ArgumentException("bad address", nameof(address));
        return h.ToLowerInvariant().PadLeft(64, '0');
    }

    public static byte[] HexToBytes(string hex)
    {
        var h = hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? hex[2..] : hex;
        if (h.Length == 0)
            throw new InvalidDataException("empty ABI result");
        if ((h.Length & 1) != 0 || !IsHex(h))
            throw new InvalidDataException("bad ABI hex");
        return Convert.FromHexString(h);
    }

    private static string EncodeArgs(params string[] parts) => string.Concat(parts);

    private static string EncodeStringTail(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length > MaxDynamicBytes)
            throw new ArgumentException("string too long", nameof(value));
        var padded = (bytes.Length + 31) / 32 * 32;
        var sb = new StringBuilder(64 + padded * 2);
        sb.Append(WordUInt((ulong)bytes.Length));
        sb.Append(Convert.ToHexString(bytes).ToLowerInvariant());
        sb.Append('0', padded * 2 - bytes.Length * 2);
        return sb.ToString();
    }

    private static void RequireWords(byte[] data, int words)
    {
        if (data.Length < words * 32)
            throw new InvalidDataException("ABI result too short");
    }

    private static ulong ReadUInt64(byte[] data, int wordIndex, string what)
    {
        var span = data.AsSpan(wordIndex * 32, 32);
        if (span[..24].IndexOfAnyExcept((byte)0) >= 0)
            throw new InvalidDataException(what + " exceeds uint64");
        return (ulong)new BigInteger(span, isUnsigned: true, isBigEndian: true);
    }

    private static int ReadOffset(byte[] data, int wordIndex, string what)
    {
        var value = ReadUInt64(data, wordIndex, what);
        if (value > int.MaxValue)
            throw new InvalidDataException(what + " too large");
        return (int)value;
    }

    private static int ReadLength(byte[] data, int offset, string what)
    {
        if (offset < 0 || (offset & 31) != 0 || offset + 32L > data.Length)
            throw new InvalidDataException(what + " out of bounds");
        var value = ReadUInt64(data, offset / 32, what);
        if (value > int.MaxValue)
            throw new InvalidDataException(what + " too large");
        return (int)value;
    }

    private static string ReadStringAt(byte[] data, int offset)
    {
        if (offset < 0 || (offset & 31) != 0 || offset + 32L > data.Length)
            throw new InvalidDataException("string offset out of bounds");
        var length = ReadLength(data, offset, "string length");
        if (length > MaxDynamicBytes)
            throw new InvalidDataException("string too large");
        if (offset + 32L + length > data.Length)
            throw new InvalidDataException("string out of bounds");
        return Encoding.UTF8.GetString(data, offset + 32, length);
    }

    private static bool IsHex(string s)
    {
        foreach (var c in s)
        {
            if (!Uri.IsHexDigit(c))
                return false;
        }
        return true;
    }

    internal sealed record FileInfo(
        ulong Size,
        string ContentType,
        string Sha256,
        ulong UpdatedAt,
        ulong ChunkCount);
}
