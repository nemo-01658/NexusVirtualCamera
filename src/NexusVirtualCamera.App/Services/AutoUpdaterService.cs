using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NexusVirtualCamera.App.Services;

public sealed record ReleaseAssetInfo(
    string Name,
    string DownloadUrl,
    long Size,
    string? ExpectedSha256);

public sealed record GitHubReleaseInfo(
    string TagName,
    string Version,
    string Name,
    string Body,
    string HtmlUrl,
    DateTimeOffset? PublishedAt,
    ReleaseAssetInfo? MsiAsset);

public sealed record UpdateDownloadProgress(
    long BytesReceived,
    long TotalBytes,
    double BytesPerSecond,
    int Percentage);

public sealed record VerifiedDownloadResult(
    string FilePath,
    string ComputedSha256,
    string? ExpectedSha256,
    bool? HashMatched,
    string? SignerSubject);

public sealed class AutoUpdaterService
{
    private const string LatestReleaseApiUrl = "https://api.github.com/repos/nemo-01658/NexusVirtualCamera/releases/latest";
    private const string FallbackMsiUrl = "https://github.com/nemo-01658/NexusVirtualCamera/releases/latest/download/NexusVirtualCamera-Setup.msi";

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("NexusVirtualCamera", "1.0"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    public static string NormalizeVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "0.0.0";

        var trimmed = raw.Trim().TrimStart('v', 'V');
        var plusIdx = trimmed.IndexOf('+');
        if (plusIdx >= 0) trimmed = trimmed[..plusIdx];
        var dashIdx = trimmed.IndexOf('-');
        if (dashIdx >= 0) trimmed = trimmed[..dashIdx];
        return string.IsNullOrWhiteSpace(trimmed) ? "0.0.0" : trimmed;
    }

    public static int CompareVersions(string a, string b)
    {
        var partsA = NormalizeVersion(a).Split('.').Select(p => int.TryParse(p, out var n) ? n : 0).ToArray();
        var partsB = NormalizeVersion(b).Split('.').Select(p => int.TryParse(p, out var n) ? n : 0).ToArray();
        var len = Math.Max(partsA.Length, partsB.Length);
        for (var i = 0; i < len; i++)
        {
            var va = i < partsA.Length ? partsA[i] : 0;
            var vb = i < partsB.Length ? partsB[i] : 0;
            if (va != vb)
                return va.CompareTo(vb);
        }
        return 0;
    }

    public async Task<GitHubReleaseInfo> CheckLatestReleaseAsync(CancellationToken cancellationToken = default)
    {
        using var response = await Http.GetAsync(LatestReleaseApiUrl, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"GitHub release check returned HTTP {(int)response.StatusCode}.");

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = doc.RootElement;

        var tagName = root.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() ?? "v0.0.0" : "v0.0.0";
        var version = NormalizeVersion(tagName);
        var name = root.TryGetProperty("name", out var nameProp) && !string.IsNullOrWhiteSpace(nameProp.GetString())
            ? nameProp.GetString()!
            : tagName;
        var body = root.TryGetProperty("body", out var bodyProp) ? bodyProp.GetString() ?? string.Empty : string.Empty;
        var htmlUrl = root.TryGetProperty("html_url", out var htmlProp)
            ? htmlProp.GetString() ?? "https://github.com/nemo-01658/NexusVirtualCamera/releases"
            : "https://github.com/nemo-01658/NexusVirtualCamera/releases";

        DateTimeOffset? publishedAt = null;
        if (root.TryGetProperty("published_at", out var pubProp) &&
            DateTimeOffset.TryParse(pubProp.GetString(), out var parsedDate))
        {
            publishedAt = parsedDate;
        }

        ReleaseAssetInfo? msiAsset = null;
        string? shaAssetUrl = null;

        if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetsProp.EnumerateArray())
            {
                var assetName = asset.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                var url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() ?? string.Empty : string.Empty;
                var size = asset.TryGetProperty("size", out var s) && s.TryGetInt64(out var bytes) ? bytes : 0L;

                string? digest = null;
                if (asset.TryGetProperty("digest", out var d) && d.GetString() is string rawDigest &&
                    rawDigest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                {
                    digest = rawDigest["sha256:".Length..].Trim().ToLowerInvariant();
                }

                if (assetName.EndsWith(".msi", StringComparison.OrdinalIgnoreCase))
                {
                    if (msiAsset is null || assetName.Contains("NexusVirtualCamera", StringComparison.OrdinalIgnoreCase))
                        msiAsset = new ReleaseAssetInfo(assetName, url, size, digest);
                }
                else if (assetName.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase) &&
                         assetName.Contains("msi", StringComparison.OrdinalIgnoreCase))
                {
                    shaAssetUrl = url;
                }
            }
        }

        msiAsset ??= new ReleaseAssetInfo("NexusVirtualCamera-Setup.msi", FallbackMsiUrl, 0, null);

        var expectedSha = msiAsset.ExpectedSha256;
        if (string.IsNullOrWhiteSpace(expectedSha) && !string.IsNullOrWhiteSpace(shaAssetUrl))
        {
            try
            {
                var shaText = await Http.GetStringAsync(shaAssetUrl, cancellationToken);
                var match = Regex.Match(shaText, @"\b([a-fA-F0-9]{64})\b");
                if (match.Success)
                    expectedSha = match.Groups[1].Value.ToLowerInvariant();
            }
            catch
            {
                // Fallback to body or unverified check if checksum file cannot be fetched
            }
        }

        if (string.IsNullOrWhiteSpace(expectedSha) && !string.IsNullOrWhiteSpace(body))
        {
            var bodyMatch = Regex.Match(body, @"sha-?256[:\s`]+([a-fA-F0-9]{64})", RegexOptions.IgnoreCase);
            if (bodyMatch.Success)
                expectedSha = bodyMatch.Groups[1].Value.ToLowerInvariant();
        }

        msiAsset = msiAsset with { ExpectedSha256 = expectedSha };
        return new GitHubReleaseInfo(tagName, version, name, body, htmlUrl, publishedAt, msiAsset);
    }

    public async Task<VerifiedDownloadResult> DownloadAndVerifyAsync(
        ReleaseAssetInfo asset,
        IProgress<UpdateDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"NexusVirtualCamera-Setup-{Guid.NewGuid():N}.msi");
        try
        {
            using var response = await Http.GetAsync(asset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();

            var totalBytes = response.Content.Headers.ContentLength ?? asset.Size;
            await using (var remoteStream = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var fileStream = File.Create(tempPath))
            {
                var buffer = new byte[64 * 1024];
                long received = 0;
                var startedAt = Stopwatch.GetTimestamp();
                var lastReportAt = startedAt;

                while (true)
                {
                    var read = await remoteStream.ReadAsync(buffer, cancellationToken);
                    if (read == 0)
                        break;

                    await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    received += read;

                    var now = Stopwatch.GetTimestamp();
                    var elapsedSinceLast = Stopwatch.GetElapsedTime(lastReportAt, now).TotalMilliseconds;
                    if (elapsedSinceLast >= 80 || (totalBytes > 0 && received >= totalBytes))
                    {
                        lastReportAt = now;
                        var totalSec = Math.Max(0.05, Stopwatch.GetElapsedTime(startedAt, now).TotalSeconds);
                        var pct = totalBytes > 0 ? Math.Clamp((int)Math.Round(received * 100.0 / totalBytes), 0, 100) : 0;
                        progress?.Report(new UpdateDownloadProgress(received, totalBytes, received / totalSec, pct));
                    }
                }
            }

            string computedSha;
            await using (var verifyStream = File.OpenRead(tempPath))
            {
                var hashBytes = await SHA256.HashDataAsync(verifyStream, cancellationToken);
                computedSha = Convert.ToHexString(hashBytes).ToLowerInvariant();
            }

            bool? hashMatched = null;
            if (!string.IsNullOrWhiteSpace(asset.ExpectedSha256))
            {
                hashMatched = string.Equals(computedSha, asset.ExpectedSha256, StringComparison.OrdinalIgnoreCase);
                if (hashMatched == false)
                {
                    throw new InvalidDataException(
                        $"SHA-256 verification failed. Expected {asset.ExpectedSha256}, computed {computedSha}. Update aborted.");
                }
            }

            string? signerSubject = null;
            try
            {
#pragma warning disable SYSLIB0057
                using var cert = X509Certificate.CreateFromSignedFile(tempPath);
                signerSubject = cert.Subject;
#pragma warning restore SYSLIB0057
            }
            catch
            {
                // Unsigned community MSI or no Authenticode signature
            }

            return new VerifiedDownloadResult(tempPath, computedSha, asset.ExpectedSha256, hashMatched, signerSubject);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }
    }

    public static void LaunchMsiUpgradeAndRelaunch(string msiPath, string? appExecutablePath = null)
    {
        var exePath = string.IsNullOrWhiteSpace(appExecutablePath)
            ? Process.GetCurrentProcess().MainModule?.FileName
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Nexus Virtual Camera", "NexusVirtualCamera.exe")
            : appExecutablePath;

        var installProcess = Process.Start(new ProcessStartInfo
        {
            FileName = "msiexec.exe",
            Arguments = $"/i \"{msiPath}\" /passive /norestart",
            UseShellExecute = true,
            Verb = "runas"
        });

        var escapedMsi = msiPath.Replace("'", "''");
        var escapedExe = exePath.Replace("'", "''");
        var waitCmd = installProcess is not null
            ? $"Wait-Process -Id {installProcess.Id} -ErrorAction SilentlyContinue"
            : "Start-Sleep -Seconds 8";

        Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-WindowStyle Hidden -NoProfile -ExecutionPolicy Bypass -Command \"{waitCmd}; Remove-Item -LiteralPath '{escapedMsi}' -Force -ErrorAction SilentlyContinue; if (Test-Path -LiteralPath '{escapedExe}') {{ Start-Process -FilePath '{escapedExe}' }}\"",
            CreateNoWindow = true,
            UseShellExecute = false
        });
    }
}
