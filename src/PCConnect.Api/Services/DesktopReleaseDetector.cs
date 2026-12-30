using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using PCConnect.Api.Configuration;
using PCConnect.Core.Contracts;
using PCConnect.Core.Versioning;

namespace PCConnect.Api.Services;

/// <summary>
/// Scans a configured server directory (default <c>/app/releases</c>) for
/// self-hosted Windows <c>.exe</c> installers and optional <c>latest.json</c>
/// metadata so dropping a new installer on the server advertises it immediately
/// via <c>GET /v2/meta/discovery</c> without rebuilding Docker or pushing to GitHub.
/// </summary>
public sealed partial class DesktopReleaseDetector(
    IOptions<DiscoveryOptions> options,
    ILogger<DesktopReleaseDetector> logger)
{
    private static readonly TimeSpan StatThrottle = TimeSpan.FromSeconds(5);
    private static readonly JsonSerializerOptions ManifestJson = new() { PropertyNameCaseInsensitive = true };

    private readonly object _gate = new();
    private DateTimeOffset _lastStatUtc = DateTimeOffset.MinValue;
    private string _cachedFingerprint = string.Empty;
    private DesktopReleaseInfo? _cachedRelease;
    private readonly Dictionary<string, (long Length, long LastWriteTicks, string Sha256, string? PeVersion)> _fileCache =
        new(StringComparer.Ordinal);

    public DesktopReleaseInfo? GetLatestRelease()
    {
        var opts = options.Value;
        var dir = opts.DesktopReleasesDirectory?.Trim();
        var baseUrl = opts.DesktopReleasesBaseUrl?.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(baseUrl) || !IsSafeHttpsUrl(baseUrl))
        {
            return null;
        }

        var now = DateTimeOffset.UtcNow;
        lock (_gate)
        {
            if (now - _lastStatUtc < StatThrottle)
            {
                return _cachedRelease;
            }

            _lastStatUtc = now;

            try
            {
                if (!Directory.Exists(dir))
                {
                    _cachedFingerprint = string.Empty;
                    _cachedRelease = null;
                    return null;
                }

                var manifestPath = Path.Combine(dir, "latest.json");
                var exeFiles = Directory.EnumerateFiles(dir, "*.exe", SearchOption.TopDirectoryOnly)
                    .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var fingerprint = BuildFingerprint(manifestPath, exeFiles);
                if (string.Equals(fingerprint, _cachedFingerprint, StringComparison.Ordinal))
                {
                    return _cachedRelease;
                }

                var resolved = ResolveRelease(dir, manifestPath, exeFiles, baseUrl);
                _cachedFingerprint = fingerprint;
                _cachedRelease = resolved;
                return resolved;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                logger.LogWarning(ex, "Could not scan desktop releases directory {Directory}", dir);
                return _cachedRelease;
            }
        }
    }

    private DesktopReleaseInfo? ResolveRelease(
        string dir,
        string manifestPath,
        List<string> exeFiles,
        string baseUrl)
    {
        if (File.Exists(manifestPath))
        {
            var manifest = TryReadManifest(manifestPath);
            if (manifest is not null)
            {
                var fromManifest = BuildFromManifest(dir, manifest, exeFiles, baseUrl);
                if (fromManifest is not null)
                {
                    return fromManifest;
                }
            }
        }

        DesktopReleaseInfo? best = null;
        foreach (var exePath in exeFiles)
        {
            var fileInfo = new FileInfo(exePath);
            if (!fileInfo.Exists || fileInfo.Length <= 0)
            {
                continue;
            }

            var meta = GetOrInspectFile(fileInfo);
            var version = PickBestVersion(fileInfo.Name, meta.PeVersion);
            if (version is null)
            {
                continue;
            }

            var candidate = new DesktopReleaseInfo(
                Version: version,
                DownloadUrl: $"{baseUrl}/{Uri.EscapeDataString(fileInfo.Name)}",
                FileName: fileInfo.Name,
                SizeBytes: fileInfo.Length,
                Sha256: meta.Sha256,
                Notes: null,
                PublishedAt: new DateTimeOffset(fileInfo.LastWriteTimeUtc, TimeSpan.Zero));

            if (best is null || IsBetterCandidate(candidate, best))
            {
                best = candidate;
            }
        }

        return best;
    }

    private DesktopReleaseInfo? BuildFromManifest(
        string dir,
        LatestManifest manifest,
        List<string> exeFiles,
        string baseUrl)
    {
        string? fileName = null;
        FileInfo? matchedFile = null;

        if (!string.IsNullOrWhiteSpace(manifest.FileName))
        {
            var safeName = Path.GetFileName(manifest.FileName.Trim());
            if (!string.IsNullOrEmpty(safeName) && safeName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                var candidatePath = Path.Combine(dir, safeName);
                if (File.Exists(candidatePath))
                {
                    matchedFile = new FileInfo(candidatePath);
                    fileName = safeName;
                }
            }
        }
        else if (exeFiles.Count > 0)
        {
            matchedFile = exeFiles
                .Select(static p => new FileInfo(p))
                .OrderByDescending(static f => f.LastWriteTimeUtc)
                .FirstOrDefault();
            fileName = matchedFile?.Name;
        }

        string? downloadUrl = null;
        if (!string.IsNullOrWhiteSpace(manifest.DownloadUrl) && IsSafeHttpsUrl(manifest.DownloadUrl))
        {
            downloadUrl = manifest.DownloadUrl.Trim();
        }
        else if (fileName is not null)
        {
            downloadUrl = $"{baseUrl}/{Uri.EscapeDataString(fileName)}";
        }

        if (string.IsNullOrWhiteSpace(downloadUrl))
        {
            return null;
        }

        string? peVersion = null;
        long? sizeBytes = manifest.SizeBytes;
        string? sha256 = string.IsNullOrWhiteSpace(manifest.Sha256) ? null : manifest.Sha256.Trim().ToLowerInvariant();
        DateTimeOffset? publishedAt = manifest.PublishedAt;

        if (matchedFile is not null)
        {
            var meta = GetOrInspectFile(matchedFile);
            peVersion = meta.PeVersion;
            sizeBytes ??= matchedFile.Length;
            sha256 ??= meta.Sha256;
            publishedAt ??= new DateTimeOffset(matchedFile.LastWriteTimeUtc, TimeSpan.Zero);
        }

        var normalizedVersion = ClientVersionComparer.Normalize(manifest.Version)
            ?? (fileName is not null ? PickBestVersion(fileName, peVersion) : null);

        if (normalizedVersion is null)
        {
            return null;
        }

        var notes = string.IsNullOrWhiteSpace(manifest.Notes) ? null : manifest.Notes.Trim();
        return new DesktopReleaseInfo(
            Version: normalizedVersion,
            DownloadUrl: downloadUrl,
            FileName: fileName,
            SizeBytes: sizeBytes,
            Sha256: sha256,
            Notes: notes,
            PublishedAt: publishedAt);
    }

    private (long Length, long LastWriteTicks, string Sha256, string? PeVersion) GetOrInspectFile(FileInfo fileInfo)
    {
        if (_fileCache.TryGetValue(fileInfo.FullName, out var cached) &&
            cached.Length == fileInfo.Length &&
            cached.LastWriteTicks == fileInfo.LastWriteTimeUtc.Ticks)
        {
            return cached;
        }

        string sha256;
        string? peVersion;
        using (var stream = new FileStream(fileInfo.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            peVersion = PeVersionReader.TryReadVersion(stream, out var parsed) ? parsed : null;
            stream.Position = 0;
            var hash = SHA256.HashData(stream);
            sha256 = Convert.ToHexStringLower(hash);
        }

        var entry = (fileInfo.Length, fileInfo.LastWriteTimeUtc.Ticks, sha256, peVersion);
        _fileCache[fileInfo.FullName] = entry;
        return entry;
    }

    private LatestManifest? TryReadManifest(string manifestPath)
    {
        try
        {
            var json = File.ReadAllText(manifestPath);
            return JsonSerializer.Deserialize<LatestManifest>(json, ManifestJson);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Ignoring invalid desktop release manifest {Path}", manifestPath);
            return null;
        }
    }

    private static string BuildFingerprint(string manifestPath, List<string> exeFiles)
    {
        var sb = new StringBuilder();
        if (File.Exists(manifestPath))
        {
            var info = new FileInfo(manifestPath);
            sb.Append("latest.json|").Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks).Append(';');
        }

        foreach (var exe in exeFiles)
        {
            var info = new FileInfo(exe);
            sb.Append(info.Name).Append('|').Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks).Append(';');
        }

        return sb.ToString();
    }

    private static bool IsBetterCandidate(DesktopReleaseInfo candidate, DesktopReleaseInfo current)
    {
        if (ClientVersionComparer.TryCompare(candidate.Version, current.Version, out var cmp) && cmp != 0)
        {
            return cmp > 0;
        }

        return (candidate.PublishedAt ?? DateTimeOffset.MinValue) > (current.PublishedAt ?? DateTimeOffset.MinValue);
    }

    public static string? PickBestVersion(string fileName, string? peVersion)
    {
        var normalizedPe = ClientVersionComparer.Normalize(peVersion);
        string? bestFileNameVersion = null;
        var baseName = Path.GetFileNameWithoutExtension(fileName);
        foreach (Match match in FilenameVersionRegex().Matches(baseName))
        {
            var candidate = ClientVersionComparer.Normalize(match.Groups[1].Value);
            if (candidate is null)
            {
                continue;
            }

            if (bestFileNameVersion is null ||
                (ClientVersionComparer.TryCompare(candidate, bestFileNameVersion, out var fcmp) && fcmp > 0))
            {
                bestFileNameVersion = candidate;
            }
        }

        if (normalizedPe is null)
        {
            return bestFileNameVersion;
        }

        if (bestFileNameVersion is null)
        {
            return normalizedPe;
        }

        // Inno Setup defaults to 0.0.0.0 / 1.0.0.0 if VersionInfoVersion is omitted;
        // prefer an explicit higher version carried in the filename in that case.
        if (ClientVersionComparer.TryCompare(normalizedPe, "1.0.0", out var peFloor) && peFloor <= 0 &&
            ClientVersionComparer.TryCompare(bestFileNameVersion, normalizedPe, out var cmpFloor) && cmpFloor > 0)
        {
            return bestFileNameVersion;
        }

        if (ClientVersionComparer.TryCompare(bestFileNameVersion, normalizedPe, out var cmp) && cmp > 0)
        {
            return bestFileNameVersion;
        }

        return normalizedPe;
    }

    private static bool IsSafeHttpsUrl(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps;

    [GeneratedRegex(@"(?<!\d)(\d+\.\d+(?:\.\d+){0,2})(?!\d)")]
    private static partial Regex FilenameVersionRegex();

    private sealed record LatestManifest(
        string? Version = null,
        string? FileName = null,
        string? DownloadUrl = null,
        string? Notes = null,
        long? SizeBytes = null,
        string? Sha256 = null,
        DateTimeOffset? PublishedAt = null);
}

/// <summary>
/// Pure-managed Win32 PE <c>RT_VERSION</c> (<c>VS_FIXEDFILEINFO</c>) reader so
/// the Linux API container can extract version info directly from Windows
/// <c>.exe</c> installers without spawning external tools.
/// </summary>
public static class PeVersionReader
{
    private const uint PeSignature = 0x00004550; // "PE\0\0"
    private const ushort Pe32Magic = 0x010B;
    private const ushort Pe32PlusMagic = 0x020B;
    private const uint RtVersionTypeId = 16;
    private const uint VsFixedFileInfoSignature = 0xFEEF04BD;
    private const int MaxVersionResourceBytes = 64 * 1024;

    private readonly record struct SectionHeader(uint VirtualAddress, uint VirtualSize, uint PointerToRawData, uint SizeOfRawData);

    public static bool TryReadVersion(Stream stream, out string version)
    {
        version = string.Empty;
        try
        {
            if (!stream.CanSeek || stream.Length < 128)
            {
                return false;
            }

            stream.Position = 0;
            Span<byte> dosHeader = stackalloc byte[64];
            if (!ReadExact(stream, dosHeader) || dosHeader[0] != (byte)'M' || dosHeader[1] != (byte)'Z')
            {
                return false;
            }

            var eLfanew = BinaryPrimitives.ReadUInt32LittleEndian(dosHeader[0x3C..0x40]);
            if (eLfanew < 64 || eLfanew > stream.Length - 24)
            {
                return false;
            }

            stream.Position = eLfanew;
            Span<byte> coffHeader = stackalloc byte[24];
            if (!ReadExact(stream, coffHeader) || BinaryPrimitives.ReadUInt32LittleEndian(coffHeader[0..4]) != PeSignature)
            {
                return false;
            }

            var sectionCount = BinaryPrimitives.ReadUInt16LittleEndian(coffHeader[6..8]);
            var optionalHeaderSize = BinaryPrimitives.ReadUInt16LittleEndian(coffHeader[20..22]);
            if (sectionCount == 0 || sectionCount > 128 || optionalHeaderSize < 120)
            {
                return false;
            }

            var optStart = stream.Position;
            Span<byte> optHeaderPrefix = stackalloc byte[2];
            if (!ReadExact(stream, optHeaderPrefix))
            {
                return false;
            }

            var magic = BinaryPrimitives.ReadUInt16LittleEndian(optHeaderPrefix);
            var dataDirOffset = magic switch
            {
                Pe32Magic => 96,
                Pe32PlusMagic => 112,
                _ => -1,
            };

            if (dataDirOffset < 0 || optionalHeaderSize < dataDirOffset + 24)
            {
                return false;
            }

            // DataDirectory[2] is the Resource Table (each entry is 8 bytes).
            stream.Position = optStart + dataDirOffset + 16;
            Span<byte> resourceDirEntry = stackalloc byte[8];
            if (!ReadExact(stream, resourceDirEntry))
            {
                return false;
            }

            var resourceRva = BinaryPrimitives.ReadUInt32LittleEndian(resourceDirEntry[0..4]);
            var resourceSize = BinaryPrimitives.ReadUInt32LittleEndian(resourceDirEntry[4..8]);
            if (resourceRva == 0 || resourceSize == 0)
            {
                return false;
            }

            var sectionsStart = optStart + optionalHeaderSize;
            if (sectionsStart + (long)sectionCount * 40 > stream.Length)
            {
                return false;
            }

            stream.Position = sectionsStart;
            var sections = new SectionHeader[sectionCount];
            Span<byte> secBuf = stackalloc byte[40];
            for (var i = 0; i < sectionCount; i++)
            {
                if (!ReadExact(stream, secBuf))
                {
                    return false;
                }

                sections[i] = new SectionHeader(
                    VirtualAddress: BinaryPrimitives.ReadUInt32LittleEndian(secBuf[12..16]),
                    VirtualSize: BinaryPrimitives.ReadUInt32LittleEndian(secBuf[8..12]),
                    PointerToRawData: BinaryPrimitives.ReadUInt32LittleEndian(secBuf[20..24]),
                    SizeOfRawData: BinaryPrimitives.ReadUInt32LittleEndian(secBuf[16..20]));
            }

            if (!TryRvaToOffset(sections, resourceRva, out var rsrcBaseOffset, stream.Length))
            {
                return false;
            }

            // Level 1: root directory -> find RT_VERSION (type id = 16).
            if (!TryFindDirectoryEntryOffset(stream, rsrcBaseOffset, RtVersionTypeId, out var typeSubdirRva, out var isTypeSubdir) ||
                !isTypeSubdir)
            {
                return false;
            }

            // Level 2: resource name/id -> first entry.
            if (!TryGetFirstDirectoryEntry(stream, rsrcBaseOffset + typeSubdirRva, out var nameSubdirRva, out var isNameSubdir) ||
                !isNameSubdir)
            {
                return false;
            }

            // Level 3: language -> first data entry.
            if (!TryGetFirstDirectoryEntry(stream, rsrcBaseOffset + nameSubdirRva, out var dataEntryRelOffset, out var isDataSubdir) ||
                isDataSubdir)
            {
                return false;
            }

            var dataEntryPos = rsrcBaseOffset + dataEntryRelOffset;
            if (dataEntryPos < 0 || dataEntryPos + 8 > stream.Length)
            {
                return false;
            }

            stream.Position = dataEntryPos;
            Span<byte> dataEntry = stackalloc byte[8];
            if (!ReadExact(stream, dataEntry))
            {
                return false;
            }

            var versionDataRva = BinaryPrimitives.ReadUInt32LittleEndian(dataEntry[0..4]);
            var versionDataSize = BinaryPrimitives.ReadUInt32LittleEndian(dataEntry[4..8]);
            if (versionDataSize < 52 || !TryRvaToOffset(sections, versionDataRva, out var versionDataOffset, stream.Length))
            {
                return false;
            }

            var toRead = (int)Math.Min(Math.Min(versionDataSize, MaxVersionResourceBytes), stream.Length - versionDataOffset);
            if (toRead < 52)
            {
                return false;
            }

            stream.Position = versionDataOffset;
            var block = new byte[toRead];
            if (!ReadExact(stream, block))
            {
                return false;
            }

            // Locate VS_FIXEDFILEINFO signature 0xFEEF04BD on a 4-byte boundary.
            for (var offset = 0; offset <= block.Length - 28; offset += 4)
            {
                if (BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(offset, 4)) != VsFixedFileInfoSignature)
                {
                    continue;
                }

                var fileVerMs = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(offset + 8, 4));
                var fileVerLs = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(offset + 12, 4));
                var prodVerMs = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(offset + 16, 4));
                var prodVerLs = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(offset + 20, 4));

                var prodVer = FormatPackedVersion(prodVerMs, prodVerLs);
                var fileVer = FormatPackedVersion(fileVerMs, fileVerLs);

                if (!string.Equals(prodVer, "0.0.0", StringComparison.Ordinal))
                {
                    version = prodVer;
                    return true;
                }

                if (!string.Equals(fileVer, "0.0.0", StringComparison.Ordinal))
                {
                    version = fileVer;
                    return true;
                }
            }

            return false;
        }
        catch
        {
            version = string.Empty;
            return false;
        }
    }

    private static string FormatPackedVersion(uint ms, uint ls)
    {
        var major = ms >> 16;
        var minor = ms & 0xFFFF;
        var build = ls >> 16;
        var rev = ls & 0xFFFF;
        return rev > 0 ? $"{major}.{minor}.{build}.{rev}" : $"{major}.{minor}.{build}";
    }

    private static bool TryRvaToOffset(SectionHeader[] sections, uint rva, out long fileOffset, long fileLength)
    {
        foreach (var sec in sections)
        {
            var span = Math.Max(sec.VirtualSize, sec.SizeOfRawData);
            if (rva >= sec.VirtualAddress && rva < sec.VirtualAddress + span)
            {
                var delta = rva - sec.VirtualAddress;
                if (delta < sec.SizeOfRawData)
                {
                    var candidate = (long)sec.PointerToRawData + delta;
                    if (candidate >= 0 && candidate < fileLength)
                    {
                        fileOffset = candidate;
                        return true;
                    }
                }
            }
        }

        fileOffset = 0;
        return false;
    }

    private static bool TryFindDirectoryEntryOffset(
        Stream stream,
        long dirOffset,
        uint targetId,
        out long entryRelativeOffset,
        out bool isSubdirectory)
    {
        entryRelativeOffset = 0;
        isSubdirectory = false;
        if (dirOffset < 0 || dirOffset + 16 > stream.Length)
        {
            return false;
        }

        stream.Position = dirOffset;
        Span<byte> header = stackalloc byte[16];
        if (!ReadExact(stream, header))
        {
            return false;
        }

        var namedCount = BinaryPrimitives.ReadUInt16LittleEndian(header[12..14]);
        var idCount = BinaryPrimitives.ReadUInt16LittleEndian(header[14..16]);
        if (idCount == 0 || namedCount + idCount > 4096)
        {
            return false;
        }

        var firstIdOffset = dirOffset + 16 + (long)namedCount * 8;
        if (firstIdOffset + (long)idCount * 8 > stream.Length)
        {
            return false;
        }

        stream.Position = firstIdOffset;
        Span<byte> entry = stackalloc byte[8];
        for (var i = 0; i < idCount; i++)
        {
            if (!ReadExact(stream, entry))
            {
                return false;
            }

            var id = BinaryPrimitives.ReadUInt32LittleEndian(entry[0..4]);
            if (id != targetId)
            {
                continue;
            }

            var offsetRaw = BinaryPrimitives.ReadUInt32LittleEndian(entry[4..8]);
            isSubdirectory = (offsetRaw & 0x80000000u) != 0;
            entryRelativeOffset = offsetRaw & 0x7FFFFFFFu;
            return true;
        }

        return false;
    }

    private static bool TryGetFirstDirectoryEntry(
        Stream stream,
        long dirOffset,
        out long entryRelativeOffset,
        out bool isSubdirectory)
    {
        entryRelativeOffset = 0;
        isSubdirectory = false;
        if (dirOffset < 0 || dirOffset + 24 > stream.Length)
        {
            return false;
        }

        stream.Position = dirOffset;
        Span<byte> header = stackalloc byte[16];
        if (!ReadExact(stream, header))
        {
            return false;
        }

        var namedCount = BinaryPrimitives.ReadUInt16LittleEndian(header[12..14]);
        var idCount = BinaryPrimitives.ReadUInt16LittleEndian(header[14..16]);
        if (namedCount + idCount == 0)
        {
            return false;
        }

        Span<byte> entry = stackalloc byte[8];
        if (!ReadExact(stream, entry))
        {
            return false;
        }

        var offsetRaw = BinaryPrimitives.ReadUInt32LittleEndian(entry[4..8]);
        isSubdirectory = (offsetRaw & 0x80000000u) != 0;
        entryRelativeOffset = offsetRaw & 0x7FFFFFFFu;
        return true;
    }

    private static bool ReadExact(Stream stream, Span<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = stream.Read(buffer[total..]);
            if (read <= 0)
            {
                return false;
            }

            total += read;
        }

        return true;
    }
}
