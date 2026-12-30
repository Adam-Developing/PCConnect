using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using PCConnect.Client;
using PCConnect.Core.Contracts;

namespace PCConnect.Companion.Services;

/// <summary>
/// Downloads a self-hosted Windows <c>.exe</c> installer directly from the
/// PCConnect server, verifies its <c>MZ</c> header and optional SHA-256 digest,
/// and launches it so the user can update with one click.
/// </summary>
public sealed class DesktopSelfUpdater(HttpClient? httpClient = null)
{
    private readonly HttpClient _http = httpClient ?? CreateDefaultHttpClient();

    public static bool IsDirectExeRelease(DesktopReleaseInfo? release, string? fallbackUrl)
    {
        var candidate = release?.DownloadUrl ?? fallbackUrl;
        if (!PcConnectClient.IsSafeHttpsUrl(candidate))
        {
            return false;
        }

        return Uri.TryCreate(candidate, UriKind.Absolute, out var uri) &&
            uri.AbsolutePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<string> DownloadAndVerifyInstallerAsync(
        DesktopReleaseInfo release,
        IProgress<int>? progress = null,
        CancellationToken ct = default)
    {
        if (!PcConnectClient.IsSafeHttpsUrl(release.DownloadUrl))
        {
            throw new InvalidOperationException("The update download URL must use HTTPS.");
        }

        var safeFileName = BuildSafeFileName(release);
        var updatesDir = Path.Combine(Path.GetTempPath(), "PCConnect-Updates");
        Directory.CreateDirectory(updatesDir);

        var finalPath = Path.Combine(updatesDir, safeFileName);
        var partPath = finalPath + ".part";
        if (File.Exists(partPath))
        {
            File.Delete(partPath);
        }

        try
        {
            using (var response = await _http.GetAsync(release.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                response.EnsureSuccessStatusCode();
                var totalBytes = response.Content.Headers.ContentLength ?? release.SizeBytes ?? -1;

                await using var source = await response.Content.ReadAsStreamAsync(ct);
                await using var dest = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

                var buffer = new byte[81920];
                long received = 0;
                var lastReported = -1;

                while (true)
                {
                    var read = await source.ReadAsync(buffer, ct);
                    if (read <= 0)
                    {
                        break;
                    }

                    await dest.WriteAsync(buffer.AsMemory(0, read), ct);
                    received += read;

                    if (totalBytes > 0)
                    {
                        var pct = (int)Math.Clamp((received * 100L) / totalBytes, 0, 100);
                        if (pct != lastReported)
                        {
                            lastReported = pct;
                            progress?.Report(pct);
                        }
                    }
                }
            }

            await VerifyDownloadedInstallerAsync(partPath, release.Sha256, ct);
            progress?.Report(100);

            File.Move(partPath, finalPath, overwrite: true);
            return finalPath;
        }
        catch
        {
            try
            {
                if (File.Exists(partPath))
                {
                    File.Delete(partPath);
                }
            }
            catch
            {
                // Best-effort temp cleanup.
            }

            throw;
        }
    }

    public static async Task VerifyDownloadedInstallerAsync(
        string filePath,
        string? expectedSha256,
        CancellationToken ct = default)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        if (stream.Length < 64)
        {
            throw new InvalidOperationException("The downloaded update file is incomplete or empty.");
        }

        var magic = new byte[2];
        var read = await stream.ReadAsync(magic.AsMemory(0, 2), ct);
        if (read < 2 || magic[0] != (byte)'M' || magic[1] != (byte)'Z')
        {
            throw new InvalidOperationException("The downloaded file is not a valid Windows executable (.exe).");
        }

        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            stream.Position = 0;
            var actualHash = await SHA256.HashDataAsync(stream, ct);
            var actualHex = Convert.ToHexStringLower(actualHash);
            var expectedHex = expectedSha256.Trim().ToLowerInvariant();
            if (!string.Equals(actualHex, expectedHex, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The downloaded update failed SHA-256 integrity verification.");
            }
        }
    }

    public static void LaunchInstaller(string installerExePath)
    {
        if (!File.Exists(installerExePath))
        {
            throw new FileNotFoundException("Downloaded installer could not be found.", installerExePath);
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = installerExePath,
            UseShellExecute = true,
        });
    }

    private static string BuildSafeFileName(DesktopReleaseInfo release)
    {
        var raw = !string.IsNullOrWhiteSpace(release.FileName)
            ? release.FileName
            : Uri.TryCreate(release.DownloadUrl, UriKind.Absolute, out var uri)
                ? Path.GetFileName(uri.AbsolutePath)
                : $"PCConnect-Setup-{release.Version}.exe";

        var name = Path.GetFileName(raw.Trim());
        foreach (var bad in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(bad, '_');
        }

        if (string.IsNullOrWhiteSpace(name) || !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            name = $"PCConnect-Setup-{release.Version}.exe";
        }

        return name;
    }

    private static HttpClient CreateDefaultHttpClient() => new()
    {
        Timeout = TimeSpan.FromMinutes(10),
    };
}
