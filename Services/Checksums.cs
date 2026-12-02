using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Bilbo.Services;

/// <summary>SHA-256, SHA-1 and MD5 of one file (lowercase hex).</summary>
public sealed record FileHashes(string Sha256, string Sha1, string Md5)
{
    /// <summary>The algorithm whose hash equals <paramref name="hash"/> (any case, spaces ignored), or null.</summary>
    public string? Match(string hash)
    {
        var h = Checksums.Normalize(hash);
        if (h.Length == 0) return null;
        if (h == Sha256) return "SHA-256";
        if (h == Sha1) return "SHA-1";
        if (h == Md5) return "MD5";
        return null;
    }
}

/// <summary>One line of a checksum list file: the expected hash and the file it is for (relative to the list).</summary>
public sealed record ChecksumEntry(string Hash, string FileName);

public static partial class Checksums
{
    /// <summary>Reads the file once and computes all three hashes. Reports bytes read about every 100 ms.</summary>
    public static async Task<FileHashes> ComputeAsync(string path, IProgress<long>? progress = null, CancellationToken token = default)
    {
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1, FileOptions.SequentialScan | FileOptions.Asynchronous);
        var buffer = new byte[1 << 20];
        long done = 0, nextReport = Environment.TickCount64 + 100;
        int n;
        while ((n = await stream.ReadAsync(buffer, token)) > 0)
        {
            var chunk = buffer.AsSpan(0, n);
            sha256.AppendData(chunk);
            sha1.AppendData(chunk);
            md5.AppendData(chunk);
            done += n;
            if (Environment.TickCount64 >= nextReport) { progress?.Report(done); nextReport = Environment.TickCount64 + 100; }
        }
        progress?.Report(done);
        return new FileHashes(Hex(sha256.GetHashAndReset()), Hex(sha1.GetHashAndReset()), Hex(md5.GetHashAndReset()));
    }

    static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    /// <summary>A pasted hash without spaces, colons or dashes, in lowercase.</summary>
    public static string Normalize(string hash) => HashNoise().Replace(hash.Trim(), "").ToLowerInvariant();

    [GeneratedRegex(@"[\s:\-]")]
    private static partial Regex HashNoise();

    /// <summary>File extensions of checksum lists that <see cref="ParseList"/> reads.</summary>
    public static readonly string[] ListExtensions = [".sha256", ".sha1", ".md5", ".sha256sum", ".sha1sum", ".md5sum", ".sha256sums", ".checksums"];

    public static bool IsList(string path) =>
        ListExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)
        || Path.GetFileName(path).Equals("SHA256SUMS", StringComparison.OrdinalIgnoreCase)
        || Path.GetFileName(path).Equals("MD5SUMS", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reads checksum lines in the two common formats: "hash  name" / "hash *name" (sha256sum, md5sum) and
    /// "SHA256 (name) = hash" (BSD, certutil-style tools). Comments and lines that are neither are skipped.
    /// A line with just a hash (a single-file .sha256) gets <paramref name="defaultName"/>.
    /// </summary>
    public static List<ChecksumEntry> ParseList(IEnumerable<string> lines, string? defaultName = null)
    {
        var result = new List<ChecksumEntry>();
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';')) continue;
            if (BsdLine().Match(line) is { Success: true } bsd)
                result.Add(new ChecksumEntry(bsd.Groups["hash"].Value.ToLowerInvariant(), bsd.Groups["name"].Value));
            else if (GnuLine().Match(line) is { Success: true } gnu)
                result.Add(new ChecksumEntry(gnu.Groups["hash"].Value.ToLowerInvariant(), gnu.Groups["name"].Value.Trim()));
            else if (defaultName != null && HashOnly().IsMatch(line))
                result.Add(new ChecksumEntry(line.ToLowerInvariant(), defaultName));
        }
        return result;
    }

    [GeneratedRegex(@"^(?:SHA-?256|SHA-?1|MD5)\s*\((?<name>.+)\)\s*=\s*(?<hash>[0-9a-fA-F]{32,64})$", RegexOptions.IgnoreCase)]
    private static partial Regex BsdLine();

    [GeneratedRegex(@"^\\?(?<hash>[0-9a-fA-F]{32}|[0-9a-fA-F]{40}|[0-9a-fA-F]{64})\s+\*?(?<name>.+)$")]
    private static partial Regex GnuLine();

    [GeneratedRegex(@"^([0-9a-fA-F]{32}|[0-9a-fA-F]{40}|[0-9a-fA-F]{64})$")]
    private static partial Regex HashOnly();
}
