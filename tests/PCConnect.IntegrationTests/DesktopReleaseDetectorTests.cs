using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PCConnect.Api.Configuration;
using PCConnect.Api.Services;
using Shouldly;
using Xunit;

namespace PCConnect.IntegrationTests;

public sealed class DesktopReleaseDetectorTests
{
    [Fact]
    public void Detector_picks_highest_versioned_exe_computes_sha256_and_supports_latest_json()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"pcconnect_releases_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var oldExe = Path.Combine(dir, "PCConnect-Setup-5.0.0.exe");
            var newExe = Path.Combine(dir, "PCConnect-Setup-5.2.1.exe");
            var oldBytes = new byte[256];
            oldBytes[0] = (byte)'M';
            oldBytes[1] = (byte)'Z';
            var newBytes = new byte[320];
            newBytes[0] = (byte)'M';
            newBytes[1] = (byte)'Z';
            newBytes[42] = 7;

            File.WriteAllBytes(oldExe, oldBytes);
            File.WriteAllBytes(newExe, newBytes);

            var expectedSha = Convert.ToHexStringLower(SHA256.HashData(newBytes));
            var options = Options.Create(new DiscoveryOptions
            {
                DesktopReleasesDirectory = dir,
                DesktopReleasesBaseUrl = "https://pcconnect.adamdeveloping.co.uk/downloads/v2",
            });

            var detector = new DesktopReleaseDetector(options, NullLogger<DesktopReleaseDetector>.Instance);
            var detected = detector.GetLatestRelease();

            detected.ShouldNotBeNull();
            detected!.Version.ShouldBe("5.2.1");
            detected.FileName.ShouldBe("PCConnect-Setup-5.2.1.exe");
            detected.DownloadUrl.ShouldBe("https://pcconnect.adamdeveloping.co.uk/downloads/v2/PCConnect-Setup-5.2.1.exe");
            detected.SizeBytes.ShouldBe(320);
            detected.Sha256.ShouldBe(expectedSha);

            // Adding a latest.json manifest overrides version and notes.
            File.WriteAllText(
                Path.Combine(dir, "latest.json"),
                """{"fileName":"PCConnect-Setup-5.2.1.exe","version":"5.3.0","notes":"Faster sync"}""");

            var detector2 = new DesktopReleaseDetector(options, NullLogger<DesktopReleaseDetector>.Instance);
            var fromManifest = detector2.GetLatestRelease();
            fromManifest.ShouldNotBeNull();
            fromManifest!.Version.ShouldBe("5.3.0");
            fromManifest.Notes.ShouldBe("Faster sync");
            fromManifest.Sha256.ShouldBe(expectedSha);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public void PickBestVersion_prefers_explicit_filename_over_default_pe_version()
    {
        DesktopReleaseDetector.PickBestVersion("PCConnect-Setup-5.1.0.exe", "1.0.0.0").ShouldBe("5.1.0");
        DesktopReleaseDetector.PickBestVersion("PCConnect-Setup.exe", "5.4.2.0").ShouldBe("5.4.2");
        DesktopReleaseDetector.PickBestVersion("PCConnect-Setup-5.1.0.exe", "5.4.2").ShouldBe("5.4.2");
        DesktopReleaseDetector.PickBestVersion("PCConnect-Setup.exe", null).ShouldBeNull();
    }

    [Fact]
    public void PeVersionReader_returns_false_safely_for_non_pe_files()
    {
        using var ms = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("not a pe binary"));
        PeVersionReader.TryReadVersion(ms, out _).ShouldBeFalse();
    }
}
